// AddressablesUniTaskExtensions.cs — the thin glue, and nothing more.
// Type-checked outside the Editor against UniTask 2.5.11 and Addressables 1.21.21 / 2.11.2 / 5.0.0
// (details in README.md); never run or tested. Adapt it, then validate against your package pins.
//
// This file wraps ONLY verified UniTask surface. The awaiter itself lives in UniTask
// (Plugins/UniTask/Runtime/External/Addressables/AddressablesAsyncExtensions.cs), is gated on the
// UNITASK_ADDRESSABLE_SUPPORT define, and ships in its own asmdef — so the assembly containing this file
// must reference UniTask, UniTask.Addressables, Unity.Addressables and Unity.ResourceManager.
//
// The exact surface it provides (UniTask 2.5.6–2.5.11 / master):
//     UniTask.Awaiter    GetAwaiter(this AsyncOperationHandle handle)
//     UniTask<T>.Awaiter GetAwaiter<T>(this AsyncOperationHandle<T> handle)
//     UniTask    WithCancellation(this AsyncOperationHandle handle, CancellationToken ct,
//                                 bool cancelImmediately = false, bool autoReleaseWhenCanceled = false)
//     UniTask<T> WithCancellation<T>(this AsyncOperationHandle<T> handle, CancellationToken ct,
//                                 bool cancelImmediately = false, bool autoReleaseWhenCanceled = false)
//     UniTask    ToUniTask(this AsyncOperationHandle handle, IProgress<float> progress = null,
//                          PlayerLoopTiming timing = PlayerLoopTiming.Update,
//                          CancellationToken cancellationToken = default,
//                          bool cancelImmediately = false, bool autoReleaseWhenCanceled = false)
//     UniTask<T> ToUniTask<T>(this AsyncOperationHandle<T> handle, ... same parameter list ...)
// WithCancellation is a thin forwarder to ToUniTask; the only difference is defaults.
//
// FACTS THIS FILE IS BUILT ON
//  * Cancelling the await never stops the operation. No shipped Addressables line (1.x through 5.0) has a
//    Cancel/Abort member on AsyncOperationHandle, and the HTTP download is not aborted either — the only
//    webRequest.Abort() on the bundle load path is the group's Timeout/BundleTimeout.
//  * autoReleaseWhenCanceled defaults to FALSE. With the default, a cancelled await leaves the handle
//    running and unowned: that parameter name is the single highest-yield thing to grep for in a review.
//    It exists only in UniTask 2.5.2+ (spelled autoReleaseWhenCancelled in 2.5.2 only). The templates
//    never pass it — they compile on <= 2.5.1 — and release in the owner's catch/finally instead.
//  * Exactly one release path per await: UniTask's autoReleaseWhenCanceled, Addressables 4.0's
//    ToAwaitable(ct), or your own catch/finally. Never two — a second release throws
//    Exception("Attempting to use an invalid operation handle") from inside your cleanup.
//  * IProgress<float> reports GetDownloadStatus().Percent in UniTask 2.5.6+ and handle.PercentComplete in
//    <= 2.5.5. Bytes vs evenly-weighted sub-operations: the same code means two different progress bars.
//
// TWO UPSTREAM DEFECTS, AND THE RULE THEY PRODUCE (both read from AddressablesAsyncExtensions.cs, 2.5.11)
//  * UniTask issue #684 — an already-cancelled token. ToUniTask begins with
//    `if (cancellationToken.IsCancellationRequested) return UniTask.FromCanceled(cancellationToken);`,
//    before any release logic, so autoReleaseWhenCanceled is bypassed and a handle created first is left
//    running and unowned. Closed "not planned" 2026-05-18; unfixed in 2.5.11.
//  * UniTask issue #649 — the POLLED cancel path. In AsyncOperationHandleConfiguredSource<T> (and its
//    untyped twin) MoveNext sees the token, marks the source completed and calls TrySetCanceled; GetResult
//    then returns the source to the pool — and nowhere on that path is
//    `handle.Completed -= completedCallback`. The abandoned operation is still running. When it lands,
//    HandleCompleted fires on an instance that may already be serving a DIFFERENT await: it unsubscribes
//    that await from its own handle and resolves it on the spot — the typed source with the OLD
//    operation's result, the untyped one as succeeded while its own operation is still in flight.
//    Symptoms: the wrong asset for a key; handle.IsDone == false right after the await returned. Closed
//    "not planned", unfixed in 2.5.11; the fix, PR #773, was open and unmerged as of 2026-12.
//  * THEREFORE THE TEMPLATES NEVER PASS THE TOKEN TO THE HANDLE AWAIT. Of the four await shapes named in
//    ../references/async-patterns.md §3.2 they use two, and say which at every site:
//      land-then-check   `await h.ToUniTask(); ct.ThrowIfCancellationRequested();` — the default when the
//                        handle already has an owner. Cancellation is observed when the operation lands.
//      owned-preempt     `await h.ToUniTask().AttachExternalCancellation(ct);` — when the WAIT must stop
//                        now. Legal only if the handle is owned before the await; observed synchronously
//                        inside cts.Cancel(), on the canceller's stack and thread.
//    Not used: polled-token (`ToUniTask(cancellationToken: ct)`, `WithCancellation(ct)`) and
//    immediate-token (`cancelImmediately: true`) — the shapes that pass a token to `ToUniTask`.
//  * NOT CAUSING #649 IS NOT BEING SAFE FROM IT. ToUniTask rents its source from one pool per T (one pool
//    for all untyped handles) whether or not it was given a token, so a token-less await can still be the
//    VICTIM: while any site in the process passes a token to a handle await of the same T (or of any
//    untyped handle), that site's stale subscription can resolve one of these awaits early — a typed one
//    with the other operation's result. A project is clean only when no site does. (A handle that is
//    already done rents nothing: ToUniTask answers it on the spot.)
//
// WITHOUT UNITASK: handle.Task exists, but "The AsyncOperationHandle.Task property is not available on
// WebGL as multi-threaded operations are not supported on that platform"
// (@1.17/manual/AddressableAssetsAsyncOperationHandle.html — quote the 1.x manual, because the @2.7 API page
// for Task no longer repeats the caveat), and its
// TaskCompletionSource is created with TaskCreationOptions.RunContinuationsAsynchronously (package source,
// AsyncOperationBase.cs at mirror tag 2.8.1), so the continuation after
// `await handle.Task` is not guaranteed to resume on the Unity main thread — that, not speed, is the
// portability argument for the PlayerLoop-driven awaiter. On Unity 6 + Addressables 4.0.0+ the
// first-party path is `await handle.ToAwaitable(ct)` / `ToAwaitable(this)`. What its driver does, read from
// AwaitableOperationDriver.cs at 5.0.0 (the 4.x source was not read): it releases the caller's reference AT
// MOST ONCE — an Interlocked.Exchange flag — on whichever of FAILURE or CANCELLATION comes first, and at
// once when the token is already cancelled at the call; it skips that release when the handle is no longer
// valid or has a release-on-completion registered; and it never disposes the cancellation registration, so
// cancelling the token AFTER a successful await still releases the handle. The token's lifetime is the
// reference's lifetime: the overload "assumes sole ownership of the reference" (its own XML doc), so it is
// incompatible with a registry that also holds that handle — do not also release manually.

using System;
using System.Threading;
using Cysharp.Threading.Tasks;
using UnityEngine.AddressableAssets;
using UnityEngine.ResourceManagement.AsyncOperations;

namespace Game.Assets
{
    public static class AddressablesUniTaskExtensions
    {
        /// <summary>
        /// Loads an asset and returns the handle. The caller OWNS the returned handle and must release
        /// it exactly once; on failure or cancellation this method releases the handle itself and
        /// rethrows, so the caller never ends up owning a failed or abandoned operation.
        /// </summary>
        /// <remarks>
        /// Use this only when the caller really is the owner (a scope registry, a pool, a lease
        /// factory). If a keyed service owns the handle, go through the service — see
        /// <see cref="IAssetService"/> — because two owners is the double-release failure mode.
        /// <para>CANCELLATION is <b>land-then-check</b>: the token is not handed to the handle await, so
        /// it is observed when the load lands, not before — the latency is the rest of the load. Until
        /// this method returns it is the owner, so its catch is the single release path for a cancel, a
        /// failure and anything else. <c>autoReleaseWhenCanceled</c> is never passed.</para>
        /// </remarks>
        public static async UniTask<AsyncOperationHandle<T>> LoadRetainedAsync<T>(
            string key, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();      // BEFORE creating the handle: nothing queued can be
                                                    // cancelled, so a caller already gone starts nothing
            var handle = Addressables.LoadAssetAsync<T>(key);   // the operation is queued now
            try
            {
                await handle.ToUniTask();                // land-then-check: no token on the handle await
                ct.ThrowIfCancellationRequested();       // landed, but nobody is waiting: the catch releases
                return handle;
            }
            catch
            {
                // One release, for every way out: a cancel (the operation has landed and succeeded — this
                // drops this call's reference) or a failure (a failed operation still holds a reference).
                // The IsValid() guard covers a handle already released by another path.
                if (handle.IsValid()) Addressables.Release(handle);
                throw;
            }
        }

        /// <summary>
        /// The <b>land-then-check</b> shape: awaits a typed handle to completion, THEN observes the token.
        /// Releases NOTHING — use it when some other object already owns the handle (it was tracked with
        /// a scope or stored in a registry before this await).
        /// </summary>
        /// <remarks>
        /// PRECONDITION: the handle already has an owner. If nothing else owns it, the
        /// <see cref="OperationCanceledException"/> thrown here leaves a loaded asset nobody will release.
        /// That is the review question for every handle await in a codebase: who owns this handle, and
        /// who releases it if the token trips?
        /// <para>WHAT IT GUARANTEES: the handle await itself is never cancelled, so this shape never
        /// CAUSES the pooled-source cross-talk of UniTask #649, and whenever it returns or throws the
        /// operation has LANDED — provided no other site in the process passes a token to a handle
        /// await of the same <typeparamref name="T"/>; while one does, this await can be that defect's
        /// victim (see the header). The owner still holds the reference and releases it, on
        /// cancellation and on failure alike.</para>
        /// <para>WHERE THE TOKEN IS READ: in the continuation, which runs inside the handle's
        /// <c>Completed</c> invocation — Addressables' own update, or synchronously inside someone's
        /// <c>WaitForCompletion()</c> — not on a PlayerLoop tick of yours. So the owner's
        /// <c>catch</c> releases inside the operation's completion event. That is legal: the operation
        /// keeps its own reference until its callbacks have run.</para>
        /// <para>WHAT IT COSTS: cancel latency is the rest of the load, and it cannot pre-empt a hung
        /// transfer — that is the group's Request Timeout. When the wait itself must stop now, use
        /// <see cref="AwaitOwnedPreemptAsync{T}"/>.</para>
        /// </remarks>
        public static async UniTask<T> AwaitLandThenCheckAsync<T>(this AsyncOperationHandle<T> handle,
                                                                 CancellationToken ct)
        {
            var result = await handle.ToUniTask();   // no token: this await always runs to completion
            ct.ThrowIfCancellationRequested();
            return result;
        }

        /// <summary>
        /// The <b>owned-preempt</b> shape: stops the WAIT as soon as the token is cancelled, while the
        /// handle await underneath runs to completion. For a wait that must be pre-empted — a stage
        /// timeout, a retry loop, one requester of a shared load.
        /// </summary>
        /// <remarks>
        /// PRECONDITION: the handle is owned BEFORE this await — by a registry, or by the caller's
        /// enclosing <c>finally</c>. Nothing here releases it, and the operation's outcome is discarded
        /// once the token wins ("Ignore task result when cancel raised first"), so on an unowned handle
        /// this is the abandoned-load leak by construction.
        /// <para>COST: cancellation is observed SYNCHRONOUSLY, inside the canceller's
        /// <c>cts.Cancel()</c>. The caller's continuation — including the <c>catch</c>/<c>finally</c>
        /// that releases — runs on the canceller's stack and thread: cancelling from <c>OnDestroy</c>
        /// runs release code during destruction, and cancelling from a worker thread runs
        /// main-thread-only Addressables API off the main thread. It also costs one unpooled source and
        /// one token registration per await.</para>
        /// <para>What <c>AttachExternalCancellation</c> does, read from UniTask 2.5.11: a token that
        /// cannot be cancelled (<c>CancellationToken.None</c>) returns the inner task unchanged; an
        /// already-cancelled token forgets the inner task and returns a cancelled one; otherwise the
        /// inner task is awaited to its end in the background, so its source goes back to the pool by
        /// the normal path — which is why this shape never causes UniTask #649 (it can still be its
        /// victim, see the header).</para>
        /// <para>CALL IT INSIDE THE <c>try</c> WHOSE <c>finally</c> OWNS THE HANDLE. A token that is
        /// already cancelled is answered here, before the handle await is created, so no inner task is
        /// left forgotten (its late failure would be published as unobserved). The cancellation still
        /// arrives as an <see cref="OperationCanceledException"/> at the <c>await</c>, and that
        /// <c>finally</c> is what releases.</para>
        /// </remarks>
        public static UniTask<T> AwaitOwnedPreemptAsync<T>(this AsyncOperationHandle<T> handle,
                                                           CancellationToken ct)
        {
            if (ct.IsCancellationRequested) return UniTask.FromCanceled<T>(ct);   // nothing started
            return handle.ToUniTask().AttachExternalCancellation(ct);
        }

        /// <summary>
        /// The <b>owned-preempt</b> shape for an untyped handle (download, dependency preload), reporting
        /// progress. Precondition, cost and call-inside-the-try rule: as
        /// <see cref="AwaitOwnedPreemptAsync{T}"/>.
        /// </summary>
        /// <remarks>
        /// Untyped-specific trap: if the handle is already invalid — typically because it was created
        /// with <c>autoReleaseHandle: true</c> and completed before this await — the untyped
        /// <c>ToUniTask</c> returns <c>UniTask.CompletedTask</c>, so a FAILED download awaits as success.
        /// The typed overload throws instead. Create download handles with
        /// <c>autoReleaseHandle: false</c> and own them explicitly (see
        /// <see cref="IAssetService.DownloadAsync"/>).
        /// <para>Progress is handed to <c>ToUniTask(progress)</c> — no token — so UniTask keeps polling
        /// it every frame until the OPERATION lands, which after a cancellation is later than this
        /// await. The gate below stops the reports at the moment the wait ends, so a sink bound to a
        /// closed screen is not called again.</para>
        /// <para>Progress meaning is version-scoped (see the header): with <c>DownloadStatus.Percent</c> a
        /// fully-cached cohort reads 0 until <c>IsDone</c>, then 1 — formula and doc-vs-source note in
        /// ../references/addressables-runtime.md §1.</para>
        /// </remarks>
        public static async UniTask AwaitOwnedPreemptAsync(this AsyncOperationHandle handle,
                                                           IProgress<float> progress, CancellationToken ct)
        {
            if (!handle.IsValid())
                throw new InvalidOperationException(
                    "handle is invalid before the await: it was released, auto-released on completion, or never started");
            ct.ThrowIfCancellationRequested();   // before attaching: no inner task is created, none forgotten
            if (progress == null)
            {
                await handle.ToUniTask().AttachExternalCancellation(ct);
                return;
            }
            var gate = new ProgressGate(progress);
            try { await handle.ToUniTask(gate).AttachExternalCancellation(ct); }
            finally { gate.Close(); }
        }

        /// <summary>Forwards progress until closed. One per progress-reporting owned-preempt await.</summary>
        sealed class ProgressGate : IProgress<float>
        {
            IProgress<float> _inner;
            public ProgressGate(IProgress<float> inner) { _inner = inner; }
            public void Close() => _inner = null;
            public void Report(float value)
            {
                var inner = _inner;   // one read: Close() runs wherever the wait ended, even mid-report
                if (inner == null) return;
                // The sink is USER CODE and may throw — here, inside UniTask's PlayerLoop poll of the
                // handle. Contained and logged, as in BoundedLoader: progress is cosmetic.
                try { inner.Report(value); }
                catch (Exception ex) { UnityEngine.Debug.LogException(ex); }
            }
        }

        /// <summary>
        /// Releases a handle once and clears the caller's field. Pass the FIELD by ref, not a copy.
        /// </summary>
        /// <remarks>
        /// <c>AsyncOperationHandle</c> is a struct and <c>Release()</c> nulls only the copy it was called
        /// on, so every other copy (a field, a dictionary value, a captured local, a list element) still
        /// reports <c>IsValid()</c> while the refcount is above zero and can decrement again — stealing a
        /// reference another consumer still needs. Clearing the one storage location is what prevents
        /// that; <c>IsValid()</c> alone cannot, because it cannot distinguish "already released by me"
        /// from "still held by someone else".
        /// <para>Never guard ownership with <c>IsDone</c>: it is <c>!IsValid() || op.IsDone</c>, so a
        /// released handle reports <c>IsDone == true</c>.</para>
        /// </remarks>
        public static void SafeRelease(ref AsyncOperationHandle handle)
        {
            if (handle.IsValid()) Addressables.Release(handle);
            handle = default;
        }

        /// <inheritdoc cref="SafeRelease(ref AsyncOperationHandle)"/>
        public static void SafeRelease<T>(ref AsyncOperationHandle<T> handle)
        {
            if (handle.IsValid()) Addressables.Release(handle);
            handle = default;
        }

        /// <summary>
        /// Minimal <see cref="IProgress{Single}"/> adapter. UniTask's guidance is narrower than "avoid
        /// lambdas": "You should not use standard <c>new System.Progress&lt;T&gt;</c>, because it causes
        /// allocation every time. Use <c>Cysharp.Threading.Tasks.Progress</c> instead" (UniTask README,
        /// master) — and <c>Progress.Create&lt;float&gt;(v =&gt; …)</c> already satisfies that, wrapping the
        /// lambda in exactly one allocation. This class exists only because it also keeps the last reported
        /// value. Either way: one instance per progress consumer (a loading screen), not one per load.
        /// </summary>
        public sealed class FloatProgress : IProgress<float>
        {
            readonly Action<float> _sink;
            public float Last { get; private set; }

            public FloatProgress(Action<float> sink)
            {
                _sink = sink ?? throw new ArgumentNullException(nameof(sink));
            }

            public void Report(float value)
            {
                Last = value;
                _sink(value);   // called from the PlayerLoop timing the await was created with
            }
        }
    }
}
