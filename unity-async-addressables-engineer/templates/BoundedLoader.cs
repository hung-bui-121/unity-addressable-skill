// BoundedLoader.cs — bounded-concurrency fan-out over N keys: ordered results, one token, an explicit
// failure policy, and no unowned handle on any path.
// Type-checked outside the Editor against UniTask 2.5.11 and Addressables 1.21.21 / 2.11.2 / 5.0.0
// (details in README.md); never run or tested. Adapt it, then validate against your package pins.
// Mechanism and citations: ../references/async-patterns.md §2 (limiters, degree, the WhenAll trap),
// ../references/asset-ownership.md §4 (ownership models).
//
// THE INVARIANT THIS FILE EXISTS FOR
//   This loader owns EVERY handle it starts, from the line after Addressables.LoadAssetAsync returns
//   until either the caller receives it (inside the returned batch) or this loader releases it. There is
//   no window in between, and no exit path — success, failure, cancellation — that leaves a started load
//   unreleased and unreachable.
//
//   That has to be said out loud because it is exactly what a raw UniTask.WhenAll over N loads gets
//   wrong. WhenAll is fail-fast: the first exception completes the outer promise, the siblings are
//   NEITHER cancelled NOR awaited, and their exceptions are dropped (TrySetException returns false)
//   [UniTask 2.x]. Add the fact that Addressables cannot be cancelled in any shipped version (1.x-4.x)
//   and every sibling still lands, refcounted, held by nobody: one failure in a batch of 40 strands up
//   to 39 assets and their bundles for the rest of the session.
//
//   So the workers below NEVER throw. They record per-slot outcomes, the WhenAll over the *workers*
//   therefore cannot fail-fast, and the accounting block after it always runs. "Fail-fast" here means
//   "stop STARTING new loads" — never "abandon what is in flight". In-flight loads are awaited (or
//   cancelled and released immediately, which is legal in flight: the reference drops now, the operation
//   keeps its own until it completes, then self-destroys). On the fail-fast path the caller receives
//   nothing, so this loader also releases the successes: it releases what the caller never receives.
//
// DEGREE IS A MEASUREMENT, NOT A CONSTANT. maxConcurrency comes from the File Access module's Reads in
// Flight and integration headroom, not from a rule of thumb; remote content starts at Unity's "between 2
// and 4" (Max Concurrent Web Requests, default 3 since Addressables 1.20.0) and local bundle IO is not
// covered by that setting at all. Breadth past the binding limiter buys queueing plus peak memory. Ordering
// note: put the critical-path key FIRST — an unordered list leaves the asset that gates gameplay queued
// behind 40 optional ones.

using System;
using System.Collections.Generic;
using System.Runtime.ExceptionServices;
using System.Threading;
using Cysharp.Threading.Tasks;
using UnityEngine;
using UnityEngine.AddressableAssets;
using UnityEngine.ResourceManagement.AsyncOperations;

namespace Game.Assets
{
    /// <summary>
    /// What the batch does when one item fails. There is no safe default; this is a project decision per
    /// call site, and the reviewer should be able to see which one was chosen.
    /// </summary>
    public enum BoundedLoadPolicy
    {
        /// <summary>Stop starting new loads at the first failure, release everything this loader
        /// produced (successes included), and rethrow the first exception. Right when the set is atomic —
        /// a level's required content, where 39 of 40 assets is not a playable state.</summary>
        FailFast,

        /// <summary>Load every key, keep per-item outcomes, deliver the successes. Right when the set is
        /// best-effort (icon sheets, optional decoration) and the caller can render a gap.</summary>
        CollectAll,
    }

    /// <summary>
    /// The result of one fan-out: assets in INPUT ORDER, per-item errors, and the handles behind them.
    /// </summary>
    /// <remarks>
    /// OWNERSHIP: this batch owns one Addressables handle per delivered asset and is the only release
    /// path for them. Dispose it exactly once — normally by handing it to the phase that needs the
    /// assets (<c>scope.Own(batch)</c>), which releases it in teardown order (../templates/AssetScope.cs).
    /// A batch that is never disposed is the leak this whole file exists to prevent.
    /// <para>This is model (B) of ../references/asset-ownership.md §4: the batch holds real Addressables
    /// references. If your project routes everything through <see cref="AssetService"/> (model A), make
    /// the worker below call <c>service.LoadAsync</c> and let this batch hold leases instead — one
    /// counter, not two.</para>
    /// </remarks>
    public sealed class BoundedLoadBatch<T> : IDisposable where T : UnityEngine.Object
    {
        readonly AsyncOperationHandle<T>[] _handles;   // the ONLY stored copies (a stale struct copy is
        readonly T[] _assets;                          // the whole double-release failure mode)
        readonly Exception[] _errors;
        bool _disposed;

        internal BoundedLoadBatch(AsyncOperationHandle<T>[] handles, T[] assets, Exception[] errors)
        {
            _handles = handles;
            _assets = assets;
            _errors = errors;
        }

        public int Count => _assets.Length;

        /// <summary>The asset at that input index, or null if this item failed (CollectAll only).</summary>
        public T this[int index]
        {
            get
            {
                if (_disposed) throw new ObjectDisposedException($"BoundedLoadBatch<{typeof(T).Name}>");
                return _assets[index];
            }
        }

        /// <summary>The exception for that input index, or null. Typed: an <c>InvalidKeyException</c>
        /// stays an <c>InvalidKeyException</c>, which is how a caller tells "broken build" (not
        /// retryable) from "CDN blipped" (retryable) — ../references/async-patterns.md §6.</summary>
        public Exception ErrorAt(int index) => _errors[index];

        public int FailedCount
        {
            get
            {
                var n = 0;
                for (var i = 0; i < _errors.Length; i++) if (_errors[i] != null) n++;
                return n;   // CollectAll only: FailFast never returns a batch at all
            }
        }

        /// <summary>Releases every handle in this batch exactly once. Idempotent.</summary>
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            for (var i = 0; i < _handles.Length; i++)
            {
                if (_handles[i].IsValid()) Addressables.Release(_handles[i]);
                _handles[i] = default;   // clear the slot: IsValid() cannot tell "already released by me"
                _assets[i] = null;       // from "still held by someone else"
            }
        }
    }

    public static class BoundedLoader
    {
        /// <summary>Loads every id with at most <paramref name="maxConcurrency"/> in flight, in input
        /// order.</summary>
        /// <remarks>
        /// PROGRESS is a COUNT (n of m keys), the honest currency for pipeline stage 5
        /// (../references/async-patterns.md §1.1, load). Bytes belong to the download stage and come from
        /// <c>GetDownloadStatus()</c> (../templates/PreloadGate.cs).
        /// <para>CANCELLATION: <paramref name="ct"/> stops new starts and cancels the in-flight awaits;
        /// it does not stop the Addressables operations (impossible) and does not stop any bytes already
        /// moving. Everything started is released before the <c>OperationCanceledException</c> escapes.</para>
        /// </remarks>
        public static async UniTask<BoundedLoadBatch<T>> LoadAsync<T>(
            IReadOnlyList<AssetId<T>> ids, int maxConcurrency, BoundedLoadPolicy policy,
            IProgress<float> progress, CancellationToken ct) where T : UnityEngine.Object
        {
            if (ids == null) throw new ArgumentNullException(nameof(ids));
            if (maxConcurrency < 1) throw new ArgumentOutOfRangeException(nameof(maxConcurrency));
            ct.ThrowIfCancellationRequested();
            // ^ BEFORE any handle exists. With an already-cancelled token ToUniTask returns
            //   UniTask.FromCanceled before any release logic runs, so autoReleaseWhenCanceled is
            //   silently bypassed and a handle created first leaks (UniTask #684, 2.5.2 -> 2.5.11).

            var count = ids.Count;   // slot per input index == results in INPUT ORDER, whoever loads them
            var handles = new AsyncOperationHandle<T>[count];
            var assets = new T[count];
            var errors = new Exception[count];
            var next = -1;
            var done = 0;
            var faulted = false;

            var degree = Mathf.Min(maxConcurrency, Mathf.Max(count, 1));
            var workers = new UniTask[degree];                 // one array, not one task per key
            for (var w = 0; w < degree; w++) workers[w] = WorkerAsync();

            // Fail-fast is NOT wanted here: WorkerAsync never throws, so this await always completes and
            // the accounting below always runs. That is the entire fix for the WhenAll trap in the header.
            await UniTask.WhenAll(workers);

            var cancelled = ct.IsCancellationRequested;
            if (cancelled || (faulted && policy == BoundedLoadPolicy.FailFast))
            {
                // Release everything still held — including loads that succeeded AFTER the failure or the
                // cancellation. The caller receives nothing on this path, so nobody else can.
                for (var i = 0; i < count; i++) ReleaseSlot(i);
                if (cancelled) throw new OperationCanceledException(ct);
                // The original typed exception, not a wrapper — and through ExceptionDispatchInfo, because
                // it was genuinely thrown inside a worker: a bare `throw ex` would restart its stack trace
                // here and lose where the load failed. Throw() never returns.
                ExceptionDispatchInfo.Capture(FirstError(errors)).Throw();
            }
            return new BoundedLoadBatch<T>(handles, assets, errors);

            async UniTask WorkerAsync()
            {
                while (true)
                {
                    // All workers run on the PlayerLoop (UniTask gives concurrency, never parallelism),
                    // so Interlocked is cheap insurance rather than a requirement.
                    var i = Interlocked.Increment(ref next);
                    if (i >= count) return;
                    if (ct.IsCancellationRequested) return;                          // stop starting
                    if (faulted && policy == BoundedLoadPolicy.FailFast) return;      // stop starting

                    AsyncOperationHandle<T> h;
                    try
                    {
                        h = Addressables.LoadAssetAsync<T>(ids[i].Key);   // operation queued NOW
                    }
                    catch (Exception ex)     // e.g. a synchronous key/type rejection: nothing was created
                    {
                        errors[i] = ex;
                        faulted = true;
                        Report();
                        continue;
                    }
                    handles[i] = h;   // OWNER ASSIGNED. No await and nothing throwable between the two
                                      // statements, or the leak window is open (async-patterns.md A2).
                    try
                    {
                        // The token IS passed: this handle is already owned by the array above, so a
                        // cancelled await cannot orphan it — this is the case where cancelling an
                        // Addressables await is safe. autoReleaseWhenCanceled is deliberately not passed:
                        // the catch below is the single release path, it covers failure too, and it
                        // compiles on UniTask <= 2.5.1 which has no such parameter.
                        // Cost of cancelling the await here: this call site is exposed to UniTask #649
                        // (pooled-awaiter cross-talk after a cancelled Addressables await). The mitigation
                        // menu, and what each one costs, is ../references/async-patterns.md §3.2.
                        assets[i] = await h.ToUniTask(cancellationToken: ct);
                    }
                    catch (Exception ex)
                    {
                        // Cancelled or failed, same obligation. A FAILED operation still holds a
                        // reference, so the failed handle must be released too.
                        ReleaseSlot(i);
                        if (!(ex is OperationCanceledException)) { errors[i] = ex; faulted = true; }
                        Report();
                        continue;   // the loop's own token/fault checks decide whether to keep going
                    }
                    Report();
                }
            }

            void ReleaseSlot(int i)
            {
                if (handles[i].IsValid()) Addressables.Release(handles[i]);
                handles[i] = default;   // clearing the storage location is what stops a stale struct copy
                assets[i] = null;       // from releasing a second time (that throws)
            }

            // A progress sink is USER CODE and may throw. Report() is called from inside the workers —
            // twice from catch blocks — so an exception escaping here would escape a worker, break the
            // never-throws invariant, fail-fast the WhenAll and skip the accounting above. It is therefore
            // contained and logged: progress is cosmetic, ownership is not. Keep the sink trivial anyway.
            void Report()
            {
                done++;
                if (progress == null) return;
                try { progress.Report(count == 0 ? 1f : (float)done / count); }
                catch (Exception ex) { Debug.LogException(ex); }
            }
        }

        static Exception FirstError(Exception[] errors)
        {
            for (var i = 0; i < errors.Length; i++) if (errors[i] != null) return errors[i];
            return new InvalidOperationException("bounded load failed with no recorded exception");
        }
    }
}
