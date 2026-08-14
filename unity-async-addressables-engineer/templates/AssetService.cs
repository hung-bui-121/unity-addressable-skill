// AssetService.cs — reference implementation of IAssetService.
// NOT compiled or tested in this repository. Adapt it, then validate against your package pins.
// Mechanism and citations: ../references/asset-ownership.md, ../references/addressables-runtime.md.
//
// INVARIANTS. Break one and the comments below stop being true.
// I1  Ownership is assigned before the first await: LoadAssetAsync queues the operation immediately and no
//     shipped version (1.x-4.x) can cancel it, so nothing awaitable or throwable sits between handle
//     creation and the statement that stores it. That is why LoadAsync is NOT an async method.
// I2  One handle per key, in one field, released from one place (ReleaseEntry). Release is idempotent at
//     the OWNER (Entry.Released), never at the handle: the handle is a struct whose Release() nulls only
//     the local copy, and a second release after the operation is destroyed throws a bare
//     System.Exception("Attempting to use an invalid operation handle").
// I3  Entry.Claims (game refcount) and Addressables' refcount are different numbers, never evidence for
//     each other. Model (A) of asset-ownership.md §4: consumers hold claims and never see a handle. Do NOT
//     also call ResourceManager.Acquire per consumer (model B) — a second Addressables reference on top of
//     the claim count, and two counters means one of them is lying.
// I4  Faults are never cached: on failure the entry is evicted and its handle released (failed operations
//     still hold a reference [Addressables 1.28 / 2.7]; a cached fault kills the asset for the session).
// I5  A cancelling requester cancels only its own await — never the shared load (impossible), never the
//     shared handle (others may still be waiting).
// I6  Nothing outside this class calls Addressables.Release for keyed assets. Enforce with an asmdef
//     boundary so the compiler is the reviewer.
// One address maps to one runtime type; a resident entry of another type is a programmer error thrown
// synchronously. If an address must load as two types, key the registry by (address, type).

using System;
using System.Collections;
using System.Collections.Generic;
using System.Threading;
using Cysharp.Threading.Tasks;
using UnityEngine;
using UnityEngine.AddressableAssets;
using UnityEngine.ResourceManagement.AsyncOperations;

namespace Game.Assets
{
    public sealed class AssetService : IAssetService, IDisposable
    {
        sealed class Entry
        {
            public string Key;
            public AsyncOperationHandle Handle;   // the ONLY stored copy. Typed->untyped conversion adds no
                                                  // reference: a second key to the same lock, not a lease.
            public UnityEngine.Object Asset;      // set on success; read by TryGet and resident hits
            public int Claims;                    // GAME refcount (I3)
            public UniTaskCompletionSource<UnityEngine.Object> Pending;  // non-null while in flight
            public bool Released;                 // owner-level idempotence (I2)
        }

        readonly Dictionary<string, Entry> _entries = new Dictionary<string, Entry>();
        readonly HashSet<string> _idle = new HashSet<string>();   // Claims == 0, retained until Trim()
        readonly List<Entry> _scratch = new List<Entry>();
        readonly Action<Exception> _onLoadFailed;
        int _liveInstances;
        bool _disposed;

        /// <param name="onLoadFailed">
        /// The named place where a shared load's exception is observed; required, not optional.
        /// <c>.Forget()</c> with no handler publishes to <c>UniTaskScheduler.UnobservedTaskException</c>,
        /// which logs at <c>LogType.Exception</c> and drops <c>OperationCanceledException</c> entirely
        /// (<c>PropagateOperationCanceledException</c> is false by default), so cancellations are silent.
        /// Addressables also installs its own <c>ResourceManager.ExceptionHandler</c> that logs failures —
        /// two independent channels, so "it already logged" is not "we handled it".
        /// </param>
        public AssetService(Action<Exception> onLoadFailed)
        {
            _onLoadFailed = onLoadFailed ?? throw new ArgumentNullException(nameof(onLoadFailed));
        }

        // ---------------------------------------------------------------- load

        public UniTask<T> LoadAsync<T>(AssetId<T> id, CancellationToken ct) where T : UnityEngine.Object
        {
            ThrowIfDisposed();
            ct.ThrowIfCancellationRequested();
            // ^ Check the token BEFORE creating a handle. With an already-cancelled token UniTask's
            //   ToUniTask returns UniTask.FromCanceled before any release logic runs, so a handle created
            //   first leaks even with autoReleaseWhenCanceled: true (UniTask #684, 2.5.2 -> 2.5.11 and
            //   master). That is the cancel-storm leak in fast UI navigation.

            if (_entries.TryGetValue(id.Key, out var existing))
            {
                existing.Claims++;              // game refcount only: no second Addressables reference (I3)
                _idle.Remove(id.Key);

                if (existing.Pending == null)
                {
                    if (existing.Asset is T resident)
                        return UniTask.FromResult(resident);   // no await, no new handle, no frame cost
                    ReleaseClaim(existing);                    // unwind the claim we just took
                    throw new InvalidOperationException(
                        $"Address '{id.Key}' is resident as {existing.Asset?.GetType().Name ?? "null"}, " +
                        $"requested as {typeof(T).Name}. One address -> one type in this registry.");
                }
                return AwaitClaimAsync<T>(existing, existing.Pending.Task, ct);
            }

            var entry = new Entry
            {
                Key = id.Key,
                Claims = 1,
                Pending = new UniTaskCompletionSource<UnityEngine.Object>(),  // awaitable many times,
            };                                                               // from many callers
            _entries.Add(id.Key, entry);
            var pending = entry.Pending.Task;   // captured before anything can complete it

            AsyncOperationHandle<T> handle;
            try { handle = Addressables.LoadAssetAsync<T>(id.Key); }   // operation queued NOW
            catch { _entries.Remove(id.Key); throw; }                  // nothing created, nothing to release
            entry.Handle = handle;              // OWNER ASSIGNED (I1). No await, nothing throwable, between.

            DriveAsync(entry, handle).Forget(_onLoadFailed);
            return AwaitClaimAsync<T>(entry, pending, ct);
        }

        // Drives the shared load exactly once, UNCANCELLED on purpose: cancelling it could not stop the
        // operation, would strand every other waiter on the completion source, and (through UniTask
        // 2.5.11) risks the pooled-awaiter cross-talk of UniTask #649, where a cancelled Addressables
        // await leaves a stale Completed subscription that can resolve a LATER await with an OLDER
        // operation's result.
        async UniTask DriveAsync<T>(Entry entry, AsyncOperationHandle<T> handle) where T : UnityEngine.Object
        {
            var pending = entry.Pending;
            try
            {
                T asset = await handle.ToUniTask();
                entry.Asset = asset;
                entry.Pending = null;          // in-flight window closes; the handle is the durable owner
                pending.TrySetResult(asset);
            }
            catch (Exception ex)
            {
                ReleaseEntry(entry);           // I4: evict and release the failed handle
                entry.Pending = null;          // before waiters resume, so a retry starts a fresh entry
                pending.TrySetException(ex);   // channel 1: every waiter gets the typed exception
                throw;                         // channel 2: _onLoadFailed, which still fires when the
            }                                  //            last waiter already walked away
        }

        async UniTask<T> AwaitClaimAsync<T>(Entry entry, UniTask<UnityEngine.Object> pending,
                                            CancellationToken ct) where T : UnityEngine.Object
        {
            try
            {
                // AttachExternalCancellation cancels THIS await only ("Ignore task result when cancel
                // raised first"): the inner work keeps running and its outcome is discarded. A leak
                // generator anywhere the awaiter owns the handle — correct here precisely because it does
                // not: the Entry owned the handle before anyone awaited (I1/I5).
                var asset = await pending.AttachExternalCancellation(ct);
                if (asset is T typed) return typed;
                throw new InvalidOperationException(
                    $"Address '{entry.Key}' loaded as {asset?.GetType().Name ?? "null"}, requested as {typeof(T).Name}.");
            }
            catch
            {
                // This requester is out: cancelled, or the shared load failed. Drop ITS claim only —
                // never the shared handle (I5); on the failure path ReleaseEntry already released it once
                // for everyone.
                ReleaseClaim(entry);
                throw;
            }
        }

        public async UniTask<IAssetLease<T>> AcquireAsync<T>(AssetId<T> id, CancellationToken ct)
            where T : UnityEngine.Object
        {
            var asset = await LoadAsync(id, ct);   // takes the claim; unwinds it on cancel/fault
            return new AssetLease<T>(asset, this, id.Untyped);   // disposal drops exactly that claim
        }

        public bool TryGet<T>(AssetId<T> id, out T asset) where T : UnityEngine.Object
        {
            // e.Asset != null also filters an asset destroyed by a bundle unload underneath us: Unity's
            // == null covers destroyed objects.
            if (_entries.TryGetValue(id.Key, out var e) && e.Pending == null && e.Asset != null
                && e.Asset is T typed)
            {
                asset = typed;
                return true;
            }
            asset = null;
            return false;
        }

        // ---------------------------------------------------------------- instances

        public async UniTask<GameObject> InstantiateAsync(AssetId<GameObject> id, Transform parent,
                                                          CancellationToken ct)
        {
            ThrowIfDisposed();
            ct.ThrowIfCancellationRequested();

            // trackHandle: true wires the instance -> handle map ReleaseInstance needs; scene-unload
            // cleanup is a separate, flag-independent mechanism that only fires for instances already
            // destroyed with that scene — do not rely on it (../references/asset-ownership.md §3). This
            // operation is NOT in the per-key registry: every InstantiateAsync call is its own operation
            // with its own refcount [Addressables 1.17], so "one handle per key" does not apply to it.
            var handle = Addressables.InstantiateAsync(id.Key, parent,
                                                       instantiateInWorldSpace: false, trackHandle: true);
            try
            {
                var go = await handle.ToUniTask(cancellationToken: ct);
                _liveInstances++;
                return go;
            }
            catch
            {
                // Releasing an instantiate handle destroys the instance as well as decrementing
                // (ReleaseInstance(handle) is literally handle.Release()). Releasing in flight is legal:
                // the operation keeps its own reference until it completes, then self-destroys.
                // autoReleaseWhenCanceled is deliberately unused — this catch is the single release path.
                if (handle.IsValid()) Addressables.Release(handle);
                throw;
            }
        }

        public bool DestroyInstance(GameObject instance)
        {
            if (instance == null) return false;
            var released = Addressables.ReleaseInstance(instance);   // destroys AND decrements
            if (released) _liveInstances--;
            return released;   // false = not Addressables-created, or trackHandle:false. The map-miss path
                               // does not log, so this bool is the only signal there is.
        }

        // ---------------------------------------------------------------- preload / download

        public async UniTask PreloadAsync(IReadOnlyList<AssetId> ids, IProgress<float> progress,
                                          CancellationToken ct)
        {
            ThrowIfDisposed();
            for (var i = 0; i < ids.Count; i++)
            {
                // TODO(verify): whether LoadAssetAsync<UnityEngine.Object> resolves every address whose
                // declared type is a subclass — the type argument participates in location matching.
                // Check with Addressables.LoadResourceLocationsAsync(key, typeof(UnityEngine.Object))
                // returning a non-empty list, or preload through typed AssetId<T> overloads instead.
                await LoadAsync(new AssetId<UnityEngine.Object>(ids[i].Key), ct);
                progress?.Report((i + 1f) / ids.Count);
            }
            // Sequential on purpose; every claim taken here is owed one Release. Bounded concurrency, and
            // why breadth beyond Max Concurrent Web Requests ("set this value between 2 and 4") buys
            // queueing rather than throughput, is in ../references/async-patterns.md §2.
        }

        public async UniTask<long> GetDownloadSizeAsync(IReadOnlyList<AssetId> ids, CancellationToken ct)
        {
            ThrowIfDisposed();
            ct.ThrowIfCancellationRequested();
            var handle = Addressables.GetDownloadSizeAsync((IEnumerable)ToKeys(ids));
            try { return await handle.ToUniTask(cancellationToken: ct); }
            // Mandatory: GetDownloadSizeAsync has no autoReleaseHandle overload [Addressables 2.7].
            finally { if (handle.IsValid()) Addressables.Release(handle); }
        }

        public async UniTask DownloadAsync(IReadOnlyList<AssetId> ids, IProgress<float> progress,
                                            CancellationToken ct)
        {
            ThrowIfDisposed();
            ct.ThrowIfCancellationRequested();

            // autoReleaseHandle: false ON PURPOSE. With true, an operation that completed — or FAILED —
            // before the await makes the untyped ToUniTask see !IsValid() and return CompletedTask, so a
            // failed download awaits as success; and a finally-release then double-releases.
            var handle = Addressables.DownloadDependenciesAsync((IEnumerable)ToKeys(ids),
                                                               Addressables.MergeMode.Union,
                                                               autoReleaseHandle: false);
            try
            {
                // IProgress<float> here is GetDownloadStatus().Percent in UniTask 2.5.6+ and
                // handle.PercentComplete in <= 2.5.5 — bytes vs evenly-weighted sub-operations, which
                // changes what the progress bar means. With Percent, a fully-cached cohort reads 0 until
                // IsDone, then 1 — formula and doc-vs-source note in
                // ../references/addressables-runtime.md §1.
                await handle.ToUniTask(progress, cancellationToken: ct);
            }
            finally
            {
                // Release before loading: "the returned handle must be released before Assets can be
                // loaded from the downloaded bundles", and holding it keeps those bundles referenced.
                if (handle.IsValid()) Addressables.Release(handle);
            }
            // Downloaded is not loaded: bundles are on disk now, nothing is in memory.
        }

        static List<string> ToKeys(IReadOnlyList<AssetId> ids)
        {
            var keys = new List<string>(ids.Count);
            for (var i = 0; i < ids.Count; i++) keys.Add(ids[i].Key);
            return keys;
        }

        // ---------------------------------------------------------------- release

        public void Release(AssetId id)
        {
            // Unknown key: ignored on purpose. Over-releasing must never reach Addressables' counter.
            if (_entries.TryGetValue(id.Key, out var entry)) ReleaseClaim(entry);
        }

        void ReleaseClaim(Entry entry)
        {
            if (entry.Claims == 0) return;   // already unwound (a fault releases the entry once, for all)
            entry.Claims--;
            // Zero claims does NOT unload: refcount-zero eviction with no hysteresis is the documented
            // churn case. Trim() unloads, at a boundary the owner chooses.
            if (entry.Claims == 0 && !entry.Released) _idle.Add(entry.Key);
        }

        /// <summary>
        /// Unloads every entry with zero claims; returns how many were released. Call at a phase boundary
        /// (scope teardown, screen-stack pop), never per frame. This is the retention hysteresis, explicit
        /// and cheap to audit. For a timed window instead, state the number and prove the absence of churn
        /// in the Addressables Profiler module: the same bundle cycling Loading -> Active -> Released ->
        /// Loading is churn, full stop. N releases in one frame can also mean N bundle unloads in one
        /// frame — measure the transition frame before budgeting them across frames.
        /// </summary>
        public int Trim()
        {
            _scratch.Clear();
            foreach (var key in _idle)
                if (_entries.TryGetValue(key, out var e) && e.Claims == 0 && !e.Released) _scratch.Add(e);
            _idle.Clear();
            for (var i = 0; i < _scratch.Count; i++) ReleaseEntry(_scratch[i]);
            var n = _scratch.Count;
            _scratch.Clear();
            return n;
        }

        void ReleaseEntry(Entry entry)
        {
            if (entry.Released) return;      // idempotent at the OWNER, not at the handle (I2)
            entry.Released = true;
            _entries.Remove(entry.Key);
            _idle.Remove(entry.Key);
            entry.Asset = null;              // it is about to become a destroyed UnityEngine.Object
            if (entry.Handle.IsValid())      // IsValid, never IsDone: IsDone is `!IsValid() || op.IsDone`,
                Addressables.Release(entry.Handle);   // so a RELEASED handle reports IsDone == true
            entry.Handle = default;          // clearing the field is what stops a stale struct copy from
        }                                    // double-releasing later

        /// <summary>
        /// Releases every entry regardless of claims. Cancel your scope's token and drain the in-flight
        /// awaits FIRST (see <see cref="AssetScope"/>): releasing first leaves continuations observing
        /// invalidated handles.
        /// </summary>
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _scratch.Clear();
            foreach (var e in _entries.Values) _scratch.Add(e);   // snapshot: ReleaseEntry mutates _entries
            for (var i = 0; i < _scratch.Count; i++) ReleaseEntry(_scratch[i]);
            _scratch.Clear();
            _entries.Clear();
            _idle.Clear();
        }

        void ThrowIfDisposed()
        {
            if (_disposed) throw new ObjectDisposedException(nameof(AssetService));
        }

        // ---------------------------------------------------------------- diagnostics

        public struct EntryInfo
        {
            public string Key;
            public int Claims;                  // GAME refcount, not Addressables'
            public bool InFlight;
            public bool HandleValid;
            public AsyncOperationStatus Status; // substituted with None when the handle is invalid — but
                                                // Addressables documents None as "the operation is still in
                                                // progress" (@2.7 api/...AsyncOperationStatus.html), so read
                                                // this field only together with HandleValid/InFlight
        }

        public int LiveEntryCount => _entries.Count;
        public int LiveInstanceCount => _liveInstances;

        /// <summary>
        /// Snapshots the live set. Assert <c>LiveEntryCount == 0</c> after a phase teardown in development
        /// builds: cheapest continuous leak signal, and the only one that can see a <i>game-level</i>
        /// counting bug at all. Claims is not the Addressables refcount, which is unreadable from code
        /// before 4.0.0 (<c>AsyncOperationHandle.ReferenceCount</c> is public only in 4.0.0+) — read that
        /// in the Addressables Profiler module's Handles column (needs Debug Build Layout + Use Existing
        /// Build). <c>Status</c>/<c>DebugName</c> go through the handle's internal op and THROW on an
        /// invalid handle, hence the IsValid() guard.
        /// </summary>
        public void GetLiveEntries(List<EntryInfo> into)
        {
            into.Clear();
            foreach (var e in _entries.Values)
            {
                var valid = e.Handle.IsValid();
                into.Add(new EntryInfo
                {
                    Key = e.Key,
                    Claims = e.Claims,
                    InFlight = e.Pending != null,
                    HandleValid = valid,
                    Status = valid ? e.Handle.Status : AsyncOperationStatus.None,
                });
            }
        }
    }
}
