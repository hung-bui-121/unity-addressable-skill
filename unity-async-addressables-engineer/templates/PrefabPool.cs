// PrefabPool.cs — load once, retain ONE reference to the prefab, instantiate many.
// Type-checked outside the Editor against UniTask 2.5.11 and Addressables 1.21.21 / 2.11.2 / 5.0.0
// (details in README.md); never run or tested. Adapt it, then validate against your package pins.
//
// WHAT THIS POOL OWNS
//   1. exactly one reference to the prefab asset — either a lease on the keyed AssetService (model A) or
//      its own ResourceManager.Acquire'd handle (model B). It is released LAST, in Dispose.
//   2. every instance it created with Object.Instantiate. These are plain engine objects; Addressables
//      never sees them, so the pool destroys them with Object.Destroy.
// It does NOT own: the root Transform, instances handed out and never returned (a Get without a Return is
// a bug only the pool can detect — CountActive at teardown), or the scope that owns the pool.
//
// WHY THIS SHAPE: LoadAssetAsync + Object.Instantiate increments the Addressables refcount ONCE
// regardless of instance count [Addressables 1.20], while each InstantiateAsync call is a unique
// operation with its own increment and its own release obligation [Addressables 1.17]. Unity recommends
// exactly this for high-frequency spawning: "if you need to instantiate the same objects hundreds of
// times per frame, consider loading via the Addressables API, then instantiating through other methods"
// [Addressables 1.14 / 1.17].
//
// WHAT IT COSTS, stated honestly: the prefab's bundle — and every bundle its dependencies live in —
// stays resident for the pool's lifetime, because you cannot unload part of a bundle. That is the trade:
// resident memory for the phase, in exchange for zero per-spawn refcount traffic and no per-instance
// operation objects. It is the WRONG trade for a huge prefab spawned once inside a long-lived scope;
// there, InstantiateAsync per instance (released per instance) keeps peak memory lower.
// Instantiation itself is synchronous either way — pooling removes bookkeeping, warm-up moves the spike.
//
// UnityEngine.Pool requires Unity 2021.1+. Below that, the same ordering rules apply to a hand-rolled
// Stack<GameObject>; only the container changes.

using System;
using System.Collections.Generic;
using System.Threading;
using Cysharp.Threading.Tasks;
using UnityEngine;
using UnityEngine.AddressableAssets;
using UnityEngine.Pool;
using UnityEngine.ResourceManagement.AsyncOperations;

namespace Game.Assets
{
    public sealed class PrefabPool : IDisposable
    {
        readonly IAssetLease<GameObject> _lease;        // model (A): our claim on the service registry
        AsyncOperationHandle<GameObject> _ownHandle;    // model (B): our own Addressables reference
        readonly GameObject _prefab;
        readonly Transform _root;
        readonly ObjectPool<GameObject> _pool;
        readonly List<GameObject> _warmBuffer = new List<GameObject>();
        bool _disposed;

        /// <summary>
        /// Model (A), the default: the pool owns a lease, the service owns the handle. Ownership stays in
        /// one registry, so the Addressables refcount stays explicable from the code.
        /// <para>maxSize has no quotable default; pass measured peak concurrency
        /// (../references/asset-ownership.md §6).</para>
        /// </summary>
        public PrefabPool(IAssetLease<GameObject> prefabLease, Transform root,
                          int defaultCapacity, int maxSize)
        {
            _lease = prefabLease ?? throw new ArgumentNullException(nameof(prefabLease));
            _prefab = prefabLease.Value;
            _root = root;
            _pool = BuildPool(defaultCapacity, maxSize);
        }

        /// <summary>
        /// Model (B): the pool takes its OWN Addressables reference, so its lifetime is independent of
        /// whoever performed the load and the destroy ordering is structural rather than conventional.
        /// </summary>
        /// <remarks>
        /// <c>ResourceManager.Acquire</c> "increments the reference count of the operation handle". This
        /// constructor calls the NON-generic overload, <c>void Acquire(AsyncOperationHandle)</c>, because
        /// it exists on every Addressables version; the generic overload — which "returns a new handle to
        /// the operation that must also be released" — exists only in 1.22.2+ (1.x line) and 2.2.2+
        /// (2.x line), and what it returns is a copy of the same handle struct. Either way the pool holds
        /// one copy as the receipt for its +1 and releases that reference, and only that one, in
        /// <see cref="Dispose"/>. Call <c>ResourceManager.Acquire</c> BEFORE hand-off, never after:
        /// incrementing an operation whose count already reached zero throws
        /// <c>"Cannot increment reference count on operation … because it has already been destroyed"</c>.
        /// <para>Do not mix models: a project whose service keeps one handle per entry AND calls
        /// <c>ResourceManager.Acquire</c> per consumer has two counters, and one of them will be wrong
        /// (../references/asset-ownership.md §4).</para>
        /// <para>maxSize has no quotable default; pass measured peak concurrency
        /// (../references/asset-ownership.md §6).</para>
        /// </remarks>
        public PrefabPool(AsyncOperationHandle<GameObject> loadedPrefab, Transform root,
                          int defaultCapacity, int maxSize)
        {
            if (!loadedPrefab.IsValid())
                throw new ArgumentException("prefab handle is invalid (released, or never started)", nameof(loadedPrefab));
            if (loadedPrefab.Status != AsyncOperationStatus.Succeeded)
                throw new ArgumentException($"prefab handle has not succeeded: {loadedPrefab.Status}", nameof(loadedPrefab));

            _prefab = loadedPrefab.Result;
            _root = root;
            _pool = BuildPool(defaultCapacity, maxSize);   // can throw: ObjectPool rejects maxSize <= 0

            // The +1 comes LAST, after everything that can throw: a constructor that throws leaves no
            // object to Dispose, so a reference taken any earlier would have no owner and no release.
            // The non-generic Acquire: +1 on the OPERATION, on every Addressables version. The generic
            // Acquire<TObject> [1.22.2+ / 2.2.2+] is literally `InternalOp.IncrementReferenceCount();
            // return this;` — the same +1 plus a copy of the same struct — so taking the copy ourselves
            // is the same thing and also compiles below those versions.
            Addressables.ResourceManager.Acquire((AsyncOperationHandle)loadedPrefab);
            _ownHandle = loadedPrefab;   // our stored copy is the receipt for that +1: ours to release
        }

        ObjectPool<GameObject> BuildPool(int defaultCapacity, int maxSize) =>
            new ObjectPool<GameObject>(
                createFunc: () => UnityEngine.Object.Instantiate(_prefab, _root),
                actionOnGet: go => go.SetActive(true),
                actionOnRelease: go => go.SetActive(false),
                actionOnDestroy: go => UnityEngine.Object.Destroy(go),  // pool destroy is NOT
                                                                        // Addressables.ReleaseInstance
                collectionCheck: true,   // catches double-return; leave on outside measured hot paths
                defaultCapacity: defaultCapacity,
                maxSize: maxSize);       // over-limit returns are DESTROYED silently via actionOnDestroy,
                                         // so a pool sized under peak concurrency degrades into
                                         // instantiate/destroy churn while still looking like a pool.
                                         // Compare CountActive against measured peak.

        /// <summary>
        /// Convenience construction: take one claim on the prefab through the service, then warm up.
        /// </summary>
        /// <remarks>
        /// OWNERSHIP: on success the returned pool owns the lease and the caller owns the pool — hand it
        /// to the scope (<c>scope.Own(pool)</c>) so teardown order is enforced by the scope. On failure or
        /// cancellation nothing is returned and nothing leaks. Which object cleans up depends on how far
        /// construction got: if the pool never existed, the lease is disposed here; once the pool exists
        /// it owns the lease, so a throwing warm-up disposes the POOL — instances destroyed first, then
        /// the lease dropped, exactly once — before rethrowing.
        /// </remarks>
        public static async UniTask<PrefabPool> CreateAsync(IAssetService assets, AssetId<GameObject> id,
                                                           Transform root, int prewarm, int maxSize,
                                                           CancellationToken ct)
        {
            var lease = await assets.AcquireAsync(id, ct);
            PrefabPool pool;
            try
            {
                pool = new PrefabPool(lease, root, defaultCapacity: Mathf.Max(prewarm, 1), maxSize: maxSize);
            }
            catch
            {
                lease.Dispose();   // the pool never existed, so nobody else will drop this claim
                throw;
            }
            try
            {
                pool.Warm(prewarm);
            }
            catch
            {
                // The pool exists and owns the lease now, and the caller will never receive it. Dispose
                // the POOL, not the lease: that destroys what Warm already instantiated and then drops
                // the claim, in that order and once.
                pool.Dispose();
                throw;
            }
            return pool;
        }

        public int CountActive => _pool.CountActive;
        public int CountInactive => _pool.CountInactive;

        /// <summary>
        /// Instantiates <paramref name="count"/> instances now and parks them inactive.
        /// </summary>
        /// <remarks>
        /// Warm-up is a loading-screen concern: it converts per-spawn instantiation cost into one
        /// measurable up-front cost. It does NOT warm shaders, upload textures, or decompress audio —
        /// those are separate stages (../references/profiling.md).
        /// <para>Each warmed instance is activated once and deactivated once here, so Awake/OnEnable run
        /// during warm-up rather than during gameplay — usually what you want, occasionally not.</para>
        /// <para><c>defaultCapacity</c> does not pre-instantiate (documented —
        /// ../references/asset-ownership.md §10); this method is the warm-up.</para>
        /// <para>If an instantiate throws part-way, the instances already taken are still parked in the
        /// pool before the exception leaves — so the pool, not a local buffer, owns them and
        /// <see cref="Dispose"/> can destroy them.</para>
        /// </remarks>
        public void Warm(int count)
        {
            ThrowIfDisposed();
            _warmBuffer.Clear();
            try
            {
                for (var i = 0; i < count; i++) _warmBuffer.Add(_pool.Get());
            }
            finally
            {
                // Also on a throw: an instance left checked out here would be invisible to Dispose
                // (Clear() only destroys what is IN the pool) and would outlive the prefab reference.
                for (var i = 0; i < _warmBuffer.Count; i++) _pool.Release(_warmBuffer[i]);
                _warmBuffer.Clear();
            }
        }

        /// <summary>Takes an instance. Synchronous — no Addressables involvement, no frame of latency.</summary>
        public GameObject Get()
        {
            ThrowIfDisposed();
            return _pool.Get();
        }

        /// <summary>
        /// Returns an instance to the pool: deactivates and retains it.
        /// </summary>
        /// <remarks>
        /// This is NOT interchangeable with <c>Addressables.ReleaseInstance(go)</c>, which destroys the
        /// object and decrements a reference. A pooled instance must never reach <c>ReleaseInstance</c>
        /// (it would return false silently — these instances came from <c>Object.Instantiate</c> and are
        /// not in Addressables' instance map), and an <c>InstantiateAsync</c>-created object must never
        /// reach this pool, whose <c>actionOnDestroy</c> would destroy an object Addressables still
        /// tracks. A pool fed from both sources is a finding on its own.
        /// </remarks>
        public void Return(GameObject instance)
        {
            if (_disposed)
            {
                // The pool is gone; the caller's instance would otherwise dangle past the prefab release.
                if (instance != null) UnityEngine.Object.Destroy(instance);
                return;
            }
            _pool.Release(instance);
        }

        /// <summary>
        /// Destroys every instance, THEN releases the prefab reference. Idempotent.
        /// </summary>
        /// <remarks>
        /// Reversing those two steps produces the documented failure: releasing the load handle while
        /// instances exist leaves them "as GameObjects in the scene, but without Meshes, Materials, or
        /// other assets that they depend on" [Addressables 1.20] — pink or invisible objects, no
        /// exception, no log, usually first seen after a level transition.
        /// <para>The <c>CountActive != 0</c> assert is a real detector: it means someone still holds an
        /// instance whose subassets are about to disappear. Reclaiming outstanding instances needs a
        /// mechanism (the issuer registers them, or the producers are stopped first by cancelling the
        /// scope token) — not good intentions.</para>
        /// </remarks>
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            Debug.Assert(_pool.CountActive == 0,
                $"PrefabPool disposed with {_pool.CountActive} instances still checked out");

            _pool.Clear();                     // 1. actionOnDestroy for every pooled instance

            if (_lease != null)                // 2. our ONE reference, last
            {
                _lease.Dispose();              // model (A): drop the claim; the service owns the handle
            }
            else if (_ownHandle.IsValid())
            {
                Addressables.Release(_ownHandle);   // model (B): release only OUR acquired reference
                _ownHandle = default;               // clear the field: a stale struct copy is the whole
            }                                       // double-release failure mode
        }

        void ThrowIfDisposed()
        {
            if (_disposed) throw new ObjectDisposedException(nameof(PrefabPool));
        }
    }
}
