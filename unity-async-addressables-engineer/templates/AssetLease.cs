// AssetLease.cs — the borrow token returned by IAssetService.AcquireAsync.
// Type-checked outside the Editor against UniTask 2.5.11 and Addressables 1.21.21 / 2.11.2 / 5.0.0
// (details in README.md); never run or tested. Adapt it, then validate against your package pins.
//
// WHAT A LEASE OWNS: exactly one claim on one registry entry — the entry for (address, T), which is why
// it keeps the TYPED id. It does NOT own the AsyncOperationHandle (AssetService does), it does NOT own
// the asset, and it does NOT own any instance made from the asset. Disposing it drops that one claim and
// nothing else — which is why two leases on the same entry are correct rather than a double release. It
// is also the only per-consumer-idempotent release there is: IAssetService.Release is per entry, so a
// second call there drops somebody else's claim, while a second Dispose here does nothing.
//
// WHEN A LEASE IS THE RIGHT MODEL: the lifetime is genuinely lexical — a cutscene, an export routine, a
// one-shot fullscreen loader, an async init step. Then the release site is unmissable and a missing
// `using` is a compile-time warning rather than a runtime leak.
//
// WHEN IT IS THE WRONG MODEL: the lifetime is a phase. A prefab a pool needs for the whole battle cannot
// live in a `using` block without the block becoming the battle. Hoisting the lease into a field to fix
// that turns it back into a claim you take and drop by hand, with extra ceremony — hand it to an
// IAssetScope instead (scope.Own(lease)), which releases it at a named lifecycle edge.
//
// See ../references/asset-ownership.md §3 for the model comparison.

using System;
using System.Threading;
using Cysharp.Threading.Tasks;

namespace Game.Assets
{
    /// <summary>
    /// Concrete <see cref="IAssetLease{T}"/>. Safe against double dispose; throws on use after dispose.
    /// </summary>
    /// <example>
    /// Lexical borrow — the release site is the closing brace:
    /// <code>
    /// using (var lease = await _assets.AcquireAsync(Ids.CutsceneBackdrop, ct))
    /// {
    ///     var sprite = lease.Value;
    ///     await PlayAsync(sprite, ct);     // if this throws, `using` still drops the claim
    /// }
    /// // C# 8 form: using var lease = await _assets.AcquireAsync(Ids.CutsceneBackdrop, ct);
    /// </code>
    /// Phase-scoped borrow — the scope releases it, in the right order, at teardown:
    /// <code>
    /// var lease = scope.Own(await _assets.AcquireAsync(Ids.MinionPrefab, scope.Token));
    /// var pool  = scope.Own(new PrefabPool(lease, poolRoot, defaultCapacity: 16, maxSize: 64));
    /// </code>
    /// <para>
    /// `await using` needs an <c>IAsyncDisposable</c> (or a pattern-matched <c>DisposeAsync</c>), which
    /// this type deliberately does not implement — see the note at the bottom of this file. Asset
    /// release is synchronous (<c>Addressables.Release</c> returns void), so `using` is sufficient; only
    /// teardown that must AWAIT something (a scene unload, a drain of in-flight loads) needs the async
    /// form, and that belongs to <see cref="AssetScope"/>, not to a lease.
    /// </para>
    /// <para>
    /// UniTask's <c>disposable.AddTo(cancellationToken)</c> registers <c>Dispose()</c> on cancellation
    /// and is a legitimate release hook (<c>lease.AddTo(destroyCancellationToken)</c>). Cost to state in
    /// review: the callback runs synchronously inside <c>Cancel()</c>, so for a destroy token the
    /// release runs during destruction.
    /// </para>
    /// </example>
    public sealed class AssetLease<T> : IAssetLease<T> where T : UnityEngine.Object
    {
        readonly IAssetService _service;
        readonly AssetId<T> _id;   // typed: the registry entry is (address, T), and Release looks it up by both
        T _value;
        bool _disposed;

        /// <param name="value">The already-loaded asset. The claim was taken by the service before this
        /// lease existed; this constructor takes no reference of its own.</param>
        /// <param name="service">The single owner of the underlying handle. The lease calls back into it
        /// exactly once, from <see cref="Dispose"/>.</param>
        /// <param name="id">The claim this lease will drop. Must be the typed id the claim was taken
        /// with: the same address under another <typeparamref name="T"/> names another entry.</param>
        public AssetLease(T value, IAssetService service, AssetId<T> id)
        {
            _value = value ?? throw new ArgumentNullException(nameof(value));
            _service = service ?? throw new ArgumentNullException(nameof(service));
            _id = id;
        }

        /// <summary>
        /// The leased asset. Throws after disposal instead of handing back a reference whose asset may
        /// already be a destroyed UnityEngine.Object — release does not free memory immediately, so a
        /// stale reference keeps working for a while and then stops, usually at the next scene change.
        /// That delay is exactly why this throws early.
        /// </summary>
        public T Value
        {
            get
            {
                if (_disposed) throw new ObjectDisposedException($"AssetLease<{typeof(T).Name}>({_id.Key})");
                return _value;
            }
        }

        /// <summary>True once disposed. For assertions in development builds, not for control flow.</summary>
        public bool IsDisposed => _disposed;

        /// <summary>
        /// Drops this lease's single claim. Idempotent: a second call is a no-op.
        /// </summary>
        /// <remarks>
        /// Idempotence lives HERE, at the owner, not at the handle. <c>AsyncOperationHandle</c> is a
        /// struct whose <c>Release()</c> nulls only the local copy, so guarding with <c>IsValid()</c>
        /// cannot tell "already released by me" from "still held by someone else" — a flag can.
        /// <para>
        /// Dropping the last claim does not unload anything by itself; the service's retention policy
        /// decides when the Addressables handle is released. Do not read "I disposed the lease" as
        /// "memory came back": memory returns when the containing AssetBundle's refcount reaches zero,
        /// and then the whole bundle unloads with <c>unloadAllLoadedObjects: true</c>.
        /// </para>
        /// </remarks>
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _value = null;
            _service.Release(_id);   // the typed Release<T>: drops the claim on the (address, T) entry
        }
    }

    /// <summary>
    /// Optional: an async-disposable lease, for projects whose teardown must await something.
    /// </summary>
    /// <remarks>
    /// <c>await using</c> works on this type. C# 8 binds <c>await using</c> by PATTERN — an accessible
    /// <c>DisposeAsync()</c> whose result can be awaited — so <c>UniTask DisposeAsync()</c> is enough, and
    /// <c>System.IAsyncDisposable</c> (whose method returns <c>ValueTask</c>) is not needed. The class
    /// also implements UniTask's own <c>IUniTaskAsyncDisposable</c> (namespace
    /// <c>Cysharp.Threading.Tasks</c>; one member, <c>UniTask DisposeAsync()</c>), so it can be handed to
    /// anything that tears down async-disposables through that interface, and <c>await using</c> binds
    /// through the interface as well. Both forms compile against UniTask 2.5.11.
    /// <para>
    /// The plain <see cref="AssetLease{T}"/> above avoids the question entirely, and asset release has
    /// nothing to await. Reach for an async lease only when disposal genuinely awaits — for example a
    /// lease over a loaded scene, where teardown is <c>UnloadSceneAsync</c> and the scene "must have
    /// been activated to be unloaded" [Addressables 2.7].
    /// </para>
    /// </remarks>
    public sealed class AsyncAssetLease<T> : IUniTaskAsyncDisposable where T : UnityEngine.Object
    {
        readonly Func<UniTask> _releaseAsync;
        readonly T _value;
        int _disposed;   // Interlocked: async disposal can be entered twice from two continuations

        public AsyncAssetLease(T value, Func<UniTask> releaseAsync)
        {
            _value = value ?? throw new ArgumentNullException(nameof(value));
            _releaseAsync = releaseAsync ?? throw new ArgumentNullException(nameof(releaseAsync));
        }

        public T Value => Volatile.Read(ref _disposed) != 0
            ? throw new ObjectDisposedException($"AsyncAssetLease<{typeof(T).Name}>")
            : _value;

        /// <summary>Idempotent async release. The second caller returns immediately and does NOT wait
        /// for the first one's teardown — if callers need to observe completion, await the first task.</summary>
        public UniTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return UniTask.CompletedTask;
            return _releaseAsync();
        }
    }
}
