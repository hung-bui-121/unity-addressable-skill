// AssetService.cs — reference implementation of IAssetService.
// Type-checked outside the Editor against UniTask 2.5.11 and Addressables 1.21.21 / 2.11.2 / 5.0.0
// (details in README.md); never run or tested. Adapt it, then validate against your package pins.
// Mechanism and citations: ../references/asset-ownership.md, ../references/addressables-runtime.md.
//
// INVARIANTS. Break one and the comments below stop being true.
// I1  Ownership is assigned before the first await: LoadAssetAsync queues the operation immediately and no
//     shipped version (1.x through 5.0) can cancel it, so nothing awaitable or throwable sits between handle
//     creation and the statement that stores it. That is why LoadAsync is NOT an async method.
// I2  One handle per registry entry — per (address, requested type) — in one field, released from one
//     place (ReleaseEntry). Release is idempotent at the OWNER (Entry.Released), never at the handle: the
//     handle is a struct whose Release() nulls only the local copy, and a second release after the
//     operation is destroyed throws a bare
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
// The registry is keyed by (address, requested type) — the pair LoadAssetAsync<T> itself selects by, and
// the pair ResourceManager keys its own operation cache by (LocationCacheKey(location, desiredType)). One
// address can therefore be resident as two types at once: LoadAsync<Sprite> and LoadAsync<Texture2D> are
// two entries with two handles and separate claims, because they are two different objects (the
// sub-asset and the main asset). The price: TryGet and Release find an entry only under the T its claim
// was taken with.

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
        /// <summary>Registry identity: the address AND the type it was requested as. Ordinal on the
        /// address, reference equality on the Type. <c>IEquatable</c> so the dictionary and the idle set
        /// compare without boxing.</summary>
        readonly struct EntryKey : IEquatable<EntryKey>
        {
            public readonly string Address;
            public readonly Type Type;
            public EntryKey(string address, Type type) { Address = address; Type = type; }

            public bool Equals(EntryKey other) =>
                ReferenceEquals(Type, other.Type)
                && string.Equals(Address, other.Address, StringComparison.Ordinal);
            public override bool Equals(object obj) => obj is EntryKey other && Equals(other);
            public override int GetHashCode()
            {
                unchecked   // string.GetHashCode is ordinal, Type.GetHashCode is per runtime type object
                {
                    const int HASH_MULTIPLIER = 397;
                    return ((Address != null ? Address.GetHashCode() : 0) * HASH_MULTIPLIER)
                           ^ (Type != null ? Type.GetHashCode() : 0);
                }
            }
        }

        sealed class Entry
        {
            public EntryKey Key;                  // (address, requested type); Key.Address for messages
            public AsyncOperationHandle Handle;   // the ONLY stored copy. Typed->untyped conversion adds no
                                                  // reference: a second key to the same lock, not a lease.
            public UnityEngine.Object Asset;      // set on success; read by TryGet and resident hits
            public int Claims;                    // GAME refcount (I3)
            public UniTaskCompletionSource<UnityEngine.Object> Pending;  // non-null while in flight
            public bool Released;                 // owner-level idempotence (I2)
        }

        readonly Dictionary<EntryKey, Entry> _entries = new Dictionary<EntryKey, Entry>();
        readonly HashSet<EntryKey> _idle = new HashSet<EntryKey>();   // Claims == 0, retained until Trim()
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
            // ^ Check the token BEFORE creating a handle: nothing queued can be cancelled, so a requester
            //   that is already gone must not start an operation. In code that hands a token to ToUniTask
            //   this is also the only defence against UniTask #684 (an already-cancelled token returns
            //   FromCanceled before any release logic — the cancel-storm leak in fast UI navigation); this
            //   class never passes a token to a handle await, so it is not exposed to it.

            // A null address used to be rejected by the string-keyed dictionary; the struct key would let
            // it through to Addressables, so say it here: this is a default(AssetId<T>), never a load.
            if (id.Key == null)
                throw new ArgumentNullException(nameof(id), "AssetId has no key (default(AssetId<T>)?)");

            // typeof(T) is half of the identity: the same address requested as another type is another
            // entry (another object), never a type mismatch on this one.
            var key = new EntryKey(id.Key, typeof(T));
            if (_entries.TryGetValue(key, out var existing))
            {
                existing.Claims++;              // game refcount only: no second Addressables reference (I3)
                _idle.Remove(key);

                if (existing.Pending == null)
                {
                    // Unity's != null first: it is also false for an asset DESTROYED underneath us, which
                    // a bare `is T` would happily hand out as resident.
                    if (existing.Asset != null && existing.Asset is T resident)
                        return UniTask.FromResult(resident);   // no await, no new handle, no frame cost
                    // The entry was loaded AS T, so getting here means a dead asset reference, and every
                    // way to one is outside this class (I6): its bundle unloaded underneath the registry (a
                    // foreign release, AssetBundle.Unload(true)), or the object itself destroyed
                    // (Object.DestroyImmediate(asset, true), Resources.UnloadAsset). Not papered over with a
                    // reload: the outside destroy is the bug. The entry stays unusable — every load of it
                    // throws here — until its remaining claims drop to zero and Trim() evicts it; only then
                    // does a load start a fresh entry.
                    ReleaseClaim(existing);                    // unwind the claim we just took
                    throw new InvalidOperationException(
                        $"Address '{id.Key}' is registered as a resident {typeof(T).Name}, but its asset " +
                        "reference is null or destroyed: something outside AssetService unloaded its bundle " +
                        "or destroyed the object. The entry stays unusable until its claims are released " +
                        "and Trim() runs.");
                }
                return AwaitClaimAsync<T>(existing, existing.Pending.Task, ct);
            }

            var entry = new Entry
            {
                Key = key,
                Claims = 1,
                Pending = new UniTaskCompletionSource<UnityEngine.Object>(),  // awaitable many times,
            };                                                               // from many callers
            _entries.Add(key, entry);
            var pending = entry.Pending.Task;   // captured before anything can complete it

            AsyncOperationHandle<T> handle;
            try { handle = Addressables.LoadAssetAsync<T>(id.Key); }   // operation queued NOW
            catch { _entries.Remove(key); throw; }                     // nothing created, nothing to release
            entry.Handle = handle;              // OWNER ASSIGNED (I1). No await, nothing throwable, between.

            DriveAsync(entry, handle).Forget(_onLoadFailed);
            return AwaitClaimAsync<T>(entry, pending, ct);
        }

        // Drives the shared load exactly once, UNCANCELLED on purpose — no token reaches this await.
        // Cancelling it could not stop the operation, would strand every other waiter on the completion
        // source, and as the polled-token shape (through UniTask 2.5.11) would be exposed to the
        // pooled-source cross-talk of UniTask #649, where a cancelled Addressables await leaves a stale
        // Completed subscription that can resolve a LATER await with an OLDER operation's result.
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
                // The owned-preempt shape (../references/async-patterns.md §3.2). AttachExternalCancellation
                // cancels THIS await only ("Ignore task result when cancel raised first"): the inner work
                // keeps running and its outcome is discarded. A leak generator anywhere the awaiter owns
                // the handle — correct here precisely because it does not: the Entry owned the handle
                // before anyone awaited (I1/I5). Its cost: cancellation is observed synchronously, so the
                // continuation — the catch below, ReleaseClaim included — runs inside the canceller's
                // cts.Cancel(), on its stack and thread. That is registry bookkeeping only, no
                // Addressables call, but the registry is not thread-safe: cancel on the main thread.
                var asset = await pending.AttachExternalCancellation(ct);
                if (asset is T typed) return typed;
                // Defensive, assert-style: the entry's key carries typeof(T), so its one shared load was
                // started as LoadAssetAsync<T> and this cannot fail unless the registry's keying is broken.
                throw new InvalidOperationException(
                    $"Address '{entry.Key.Address}' loaded as {asset?.GetType().Name ?? "null"}, " +
                    $"requested as {typeof(T).Name}: the registry entry is keyed by another type.");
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
            return new AssetLease<T>(asset, this, id);   // typed id: disposal drops exactly that claim
        }

        public bool TryGet<T>(AssetId<T> id, out T asset) where T : UnityEngine.Object
        {
            // e.Asset != null also filters an asset destroyed by a bundle unload underneath us: Unity's
            // == null covers destroyed objects.
            // (address, T): an entry loaded as another type is a different entry, so not a hit here.
            if (_entries.TryGetValue(new EntryKey(id.Key, typeof(T)), out var e) && e.Pending == null
                && e.Asset != null && e.Asset is T typed)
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
            // operation is NOT in the keyed registry: every InstantiateAsync call is its own operation
            // with its own refcount [Addressables 1.17], so "one handle per entry" does not apply to it.
            var handle = Addressables.InstantiateAsync(id.Key, parent,
                                                       instantiateInWorldSpace: false, trackHandle: true);
            try
            {
                // land-then-check: no token on the handle await, so it always runs to completion, and the
                // token is read once the instantiate has landed. This method owns the handle until it
                // returns the instance, so on a cancel the instance EXISTS and is ours to undo: the throw
                // goes to the catch below, which releases the handle and thereby destroys the instance.
                var go = await handle.ToUniTask();
                ct.ThrowIfCancellationRequested();
                _liveInstances++;
                return go;
            }
            catch
            {
                // The single release path, for a cancel after landing and for a failed instantiate alike
                // (a failed operation still holds a reference). Releasing an instantiate handle destroys
                // the instance as well as decrementing (ReleaseInstance(handle) is literally
                // handle.Release()). autoReleaseWhenCanceled is never passed.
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

        public async UniTask PreloadAsync<T>(IReadOnlyList<AssetId<T>> ids, IProgress<float> progress,
                                             CancellationToken ct) where T : UnityEngine.Object
        {
            ThrowIfDisposed();
            var taken = 0;   // claims THIS call holds: ids[0 .. taken). A failed LoadAsync unwinds its own.
            try
            {
                for (var i = 0; i < ids.Count; i++)
                {
                    // Typed on purpose — never LoadAssetAsync<UnityEngine.Object>. The type argument
                    // participates in location matching and decides WHICH object of a multi-object asset
                    // comes back: for a sprite address, <UnityEngine.Object> yields the main asset, a
                    // Texture2D, and a later LoadAsync<Sprite> would find nothing it can use. Going through
                    // the typed LoadAsync<T> warms exactly the (address, T) entry the consumer will ask for.
                    await LoadAsync(ids[i], ct);
                    taken++;
                    if (progress == null) continue;
                    // A sink is user code: a throw from it must not be mistaken for a failed load and
                    // unwind a preload that is going fine.
                    try { progress.Report((i + 1f) / ids.Count); }
                    catch (Exception ex) { Debug.LogException(ex); }
                }
            }
            catch
            {
                // ALL OR NOTHING. The caller gets an exception, not a count, so it cannot know which claims
                // to give back: drop the ones this call took, then rethrow. Each release is contained —
                // nothing in the unwind may replace the exception that is already on its way out.
                for (var j = 0; j < taken; j++)
                {
                    try { Release(ids[j]); }
                    catch (Exception ex) { Debug.LogException(ex); }
                }
                throw;
            }
            // Sequential on purpose; on success every claim taken here is owed one Release. Bounded
            // concurrency, and why breadth beyond Max Concurrent Web Requests ("set this value between 2
            // and 4") buys queueing rather than throughput, is in ../references/async-patterns.md §2.
        }

        public async UniTask<long> GetDownloadSizeAsync(IReadOnlyList<AssetId> ids, CancellationToken ct)
        {
            ThrowIfDisposed();
            ct.ThrowIfCancellationRequested();
            var handle = Addressables.GetDownloadSizeAsync((IEnumerable)ToKeys(ids));
            // owned-preempt: the finally below owns the handle, so the WAIT may stop the moment the token
            // is cancelled (inside the canceller's cts.Cancel(), which is where that finally then runs)
            // while the query finishes by itself. Nothing reads the handle after an abandoned await.
            try { return await handle.ToUniTask().AttachExternalCancellation(ct); }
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
                //
                // owned-preempt: the finally below owns the handle, so a cancel or a caller's timeout stops
                // the WAIT at once — inside the canceller's cts.Cancel(), where that finally then runs —
                // while the transfer carries on. Through the glue helper rather than inline because the
                // progress is polled off the handle await, which is never cancelled: the helper also stops
                // the reports when the wait ends, instead of when the operation lands.
                await handle.AwaitOwnedPreemptAsync(progress, ct);
            }
            finally
            {
                // Every path: success, failure, cancel (in flight is legal — the operation keeps its own
                // reference until it completes). Release before loading: "the returned handle must be
                // released before Assets can be loaded from the downloaded bundles", and holding it keeps
                // those bundles referenced.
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

        public void Release<T>(AssetId<T> id) where T : UnityEngine.Object
        {
            // Unknown entry — wrong address, or the right address under another T: ignored on purpose.
            // Over-releasing must never reach Addressables' counter. That is ALL this protects; see
            // ReleaseClaim for what it does not.
            if (_entries.TryGetValue(new EntryKey(id.Key, typeof(T)), out var entry)) ReleaseClaim(entry);
        }

        void ReleaseClaim(Entry entry)
        {
            // This guard protects the ADDRESSABLES count, not other consumers' claims. It keeps Claims
            // from going below zero (a fault releases the entry once, for all), so a surplus call can
            // never turn into a second Addressables.Release. It cannot know WHOSE claim it is dropping:
            // claims are per entry, not per consumer, so consumer A releasing twice while B still holds a
            // claim takes B's, and the next Trim() unloads an asset B is using. The only
            // per-consumer-idempotent path is a lease (AssetLease.Dispose guards its own single call) —
            // which is why LoadAsync + Release belongs only where an IDisposable cannot be held.
            if (entry.Claims == 0) return;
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
            public string Key;                  // the address
            public Type Type;                   // the type it was requested as: with Key, the entry identity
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
                    Key = e.Key.Address,
                    Type = e.Key.Type,
                    Claims = e.Claims,
                    InFlight = e.Pending != null,
                    HandleValid = valid,
                    Status = valid ? e.Handle.Status : AsyncOperationStatus.None,
                });
            }
        }
    }
}
