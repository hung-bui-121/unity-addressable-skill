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
//  * Cancelling the await never stops the operation. No shipped Addressables line (1.x–4.x) has a
//    Cancel/Abort member on AsyncOperationHandle, and the HTTP download is not aborted either — the only
//    webRequest.Abort() on the bundle load path is the group's Timeout/BundleTimeout.
//  * autoReleaseWhenCanceled defaults to FALSE. With the default, a cancelled await leaves the handle
//    running and unowned: that parameter name is the single highest-yield thing to grep for in a review.
//    It exists only in UniTask 2.5.2+ (spelled autoReleaseWhenCancelled in 2.5.2 only) and is silently
//    IGNORED when the token is already cancelled at call time (UniTask issue #684) — which is why every
//    helper below checks the token before creating a handle and releases in its own catch instead.
//  * Exactly one release path per await: UniTask's autoReleaseWhenCanceled, Addressables 4.0's
//    ToAwaitable(ct), or your own catch/finally. Never two — a second release throws
//    Exception("Attempting to use an invalid operation handle") from inside your cleanup.
//  * IProgress<float> reports GetDownloadStatus().Percent in UniTask 2.5.6+ and handle.PercentComplete in
//    <= 2.5.5. Bytes vs evenly-weighted sub-operations: the same code means two different progress bars.
//  * Known upstream hazard, unfixed through 2.5.11: a cancelled Addressables await returns the pooled
//    awaiter source to the pool WITHOUT unsubscribing from the still-running handle's Completed event
//    (UniTask issue #649). Symptoms: an await returns the wrong asset for a key; handle.IsDone == false
//    right after the await returned; a load that never resumes. Mitigations (pick one deliberately) are
//    in ../references/async-patterns.md — the shared-load path in AssetService.cs avoids it by never
//    cancelling the Addressables await at all.
//
// WITHOUT UNITASK: handle.Task exists, but "The AsyncOperationHandle.Task property is not available on
// WebGL as multi-threaded operations are not supported on that platform"
// (@1.17/manual/AddressableAssetsAsyncOperationHandle.html — quote the 1.x manual, because the @2.7 API page
// for Task no longer repeats the caveat), and its
// TaskCompletionSource is created with TaskCreationOptions.RunContinuationsAsynchronously (package source,
// AsyncOperationBase.cs at mirror tag 2.8.1), so the continuation after
// `await handle.Task` is not guaranteed to resume on the Unity main thread — that, not speed, is the
// portability argument for the PlayerLoop-driven awaiter. On Unity 6 + Addressables 4.0.0+ the
// first-party path is `await handle.ToAwaitable(ct)` / `ToAwaitable(this)`: it releases exactly once on
// cancellation under Interlocked guards, but it "assumes sole ownership of the reference", so it is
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
        /// <para><c>autoReleaseWhenCanceled</c> is deliberately NOT passed: this method's catch is the
        /// single release path, it works on UniTask &lt;= 2.5.1 which has no such parameter, and it also
        /// covers the already-cancelled-token case that the parameter silently skips.</para>
        /// </remarks>
        public static async UniTask<AsyncOperationHandle<T>> LoadRetainedAsync<T>(
            string key, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();      // BEFORE creating the handle (UniTask issue #684)

            var handle = Addressables.LoadAssetAsync<T>(key);   // the operation is queued now
            try
            {
                await handle.ToUniTask(cancellationToken: ct);
                return handle;
            }
            catch
            {
                // Releasing an in-flight handle is legal and documented: the reference drops now, the
                // operation keeps its own reference until it completes, then self-destroys. The
                // IsValid() guard covers a handle already released by another path.
                if (handle.IsValid()) Addressables.Release(handle);
                throw;
            }
        }

        /// <summary>
        /// Awaits a typed handle with a lifetime token, releasing NOTHING. Use it when some other object
        /// already owns the handle (it was tracked with a scope or a registry before this await).
        /// </summary>
        /// <remarks>
        /// If nothing else owns the handle, this call is a leak by construction on the cancel path. That
        /// is the review question for every <c>WithCancellation</c>/<c>ToUniTask</c> hit in a codebase:
        /// who owns this handle, and who releases it if the token trips?
        /// <para><c>cancelImmediately</c> is left at its default. Setting it true costs a
        /// <c>CancellationToken.Register</c> per await, permanently allocates the awaiter source for each
        /// cancelled await (2.5.6+ deliberately does not return it to the pool), and runs your
        /// continuation — including any <c>finally</c> that releases — synchronously on the canceller's
        /// stack and thread. Cancelling from <c>OnDestroy</c> then runs release code during destruction;
        /// cancelling from a worker thread runs main-thread-only Addressables API off the main thread.</para>
        /// </remarks>
        public static UniTask<T> AwaitOwnedElsewhereAsync<T>(this AsyncOperationHandle<T> handle,
                                                             CancellationToken ct)
            => handle.ToUniTask(cancellationToken: ct);

        /// <summary>
        /// Awaits an untyped handle (download, dependency preload) reporting progress.
        /// </summary>
        /// <remarks>
        /// Untyped-specific trap: if the handle is already invalid — typically because it was created
        /// with <c>autoReleaseHandle: true</c> and completed before this await — the untyped
        /// <c>ToUniTask</c> returns <c>UniTask.CompletedTask</c>, so a FAILED download awaits as success.
        /// The typed overload throws instead. Create download handles with
        /// <c>autoReleaseHandle: false</c> and own them explicitly (see
        /// <see cref="IAssetService.DownloadAsync"/>).
        /// <para>Progress meaning is version-scoped (see the header): with <c>DownloadStatus.Percent</c> a
        /// fully-cached cohort reads 0 until <c>IsDone</c>, then 1 — formula and doc-vs-source note in
        /// ../references/addressables-runtime.md §1.</para>
        /// </remarks>
        public static UniTask AwaitWithProgressAsync(this AsyncOperationHandle handle,
                                                     IProgress<float> progress, CancellationToken ct)
        {
            if (!handle.IsValid())
                throw new InvalidOperationException(
                    "handle is invalid before the await: it was released, auto-released on completion, or never started");
            return handle.ToUniTask(progress, cancellationToken: ct);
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
