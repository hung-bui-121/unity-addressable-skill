// IAssetService.cs — the service seam.
//
// Reference implementation sketch for the unity-async-addressables-engineer skill.
// Type-checked outside the Editor against UniTask 2.5.11 and Addressables 1.21.21 / 2.11.2 / 5.0.0
// (details in README.md); never run or tested. Adapt it; validate every version-scoped comment against
// your project's package pins first (procedure: ../references/sources.md).
//
// Why the seam exists at all (../references/asset-ownership.md §2): the load-bearing property is not
// "there is an interface", it is that exactly ONE layer calls Addressables.Release and that layer can
// enumerate everything live. Without it you cannot answer who owns, who releases, what dedupes two
// consumers, or when a catalog update is safe — those become unanswerable, not merely inconvenient.
//
// Rules this surface enforces by construction:
//   * No AsyncOperationHandle anywhere in the public API. A handle is an ownership token; exposing it
//     exports the ownership problem back to the callers the service exists to protect.
//   * CancellationToken last on every async method, and it must be a real scope/lifetime token.
//     CancellationToken.None is the tell that a load has no lifetime.
//   * IProgress<float>, not a callback: UniTask's ToUniTask takes IProgress<float> natively and an
//     IProgress implementation avoids the per-report lambda allocation.
//   * Download and load are separate methods because they are separate stages. Downloading dependencies
//     puts bundles on disk; it loads nothing into memory. [Addressables 2.1 / 2.7]

using System;
using System.Collections.Generic;
using System.Threading;
using Cysharp.Threading.Tasks;
using UnityEngine;

namespace Game.Assets
{
    /// <summary>
    /// Typed address of one Addressable asset. A PROJECT type — Addressables ships no such thing.
    /// <para>
    /// Carry an <b>address</b>, never a label. A key that resolves to several assets makes
    /// <c>LoadAssetAsync</c> load "only the first asset found" with no error [Addressables 2.7], so a
    /// label in an <see cref="AssetId{T}"/> is a silent-wrong-asset bug. Labels are download cohorts:
    /// pass them to <see cref="IAssetService.DownloadAsync"/> / <see cref="IAssetService.GetDownloadSizeAsync"/>.
    /// </para>
    /// <para>
    /// Prefer generating these from the Addressables group data, or wrapping <c>AssetReference</c>
    /// fields in a ScriptableObject catalog (GUID-based, so renames survive, and enumerable for preload
    /// planning). Raw string literals at call sites are acceptable only inside this assembly's tests.
    /// </para>
    /// <para>
    /// <typeparamref name="T"/> is part of the identity, not decoration: the service's registry is keyed
    /// by (address, requested type), so the claim taken through an <c>AssetId&lt;Sprite&gt;</c> is found
    /// again — by <c>TryGet</c>, by <c>Release</c> — only through an <c>AssetId&lt;Sprite&gt;</c>.
    /// </para>
    /// </summary>
    public readonly struct AssetId<T> where T : UnityEngine.Object
    {
        public readonly string Key;
        public AssetId(string key) { Key = key; }
        /// <summary>The address alone, for the download-cohort methods. Never a way back into the
        /// registry: it has dropped the type the registry is keyed by.</summary>
        public AssetId Untyped => new AssetId(Key);
        public override string ToString() => Key;
    }

    /// <summary>A key with no type: an address OR a label. Used only by the download-cohort methods
    /// (<see cref="IAssetService.GetDownloadSizeAsync"/> / <see cref="IAssetService.DownloadAsync"/>),
    /// which move bundles to disk and load no typed object. Everything that touches the registry —
    /// load, preload, TryGet, release — takes the typed <see cref="AssetId{T}"/>.</summary>
    public readonly struct AssetId
    {
        public readonly string Key;
        public AssetId(string key) { Key = key; }
        public override string ToString() => Key;
    }

    /// <summary>
    /// A borrow of an already-loaded asset. Disposing the lease drops exactly one claim taken on the
    /// caller's behalf — never more, never someone else's.
    /// <para>
    /// Synchronous <see cref="IDisposable"/> is sufficient because <c>Addressables.Release</c> returns
    /// void. Implementation and the <c>await using</c> variant: <see cref="AssetLease{T}"/>.
    /// </para>
    /// </summary>
    public interface IAssetLease<out T> : IDisposable where T : UnityEngine.Object
    {
        /// <summary>The asset. Valid until this lease is disposed. Never store it past disposal:
        /// a released asset becomes a <i>destroyed</i> UnityEngine.Object once its bundle unloads.</summary>
        T Value { get; }
    }

    /// <summary>The service seam: the one layer that calls <c>Addressables.Release</c>.</summary>
    /// <remarks>
    /// CANCELLING THREAD — for every method below whose CANCELLATION note says the wait stops at once
    /// (<c>LoadAsync</c>, <c>AcquireAsync</c>, <c>PreloadAsync</c>, <c>GetDownloadSizeAsync</c>,
    /// <c>DownloadAsync</c>). The reference implementation delivers that cancellation synchronously: its
    /// own cleanup and then the caller's continuation run inside the canceller's <c>cts.Cancel()</c>, on
    /// its thread. For <c>GetDownloadSizeAsync</c> and <c>DownloadAsync</c> that cleanup calls
    /// <c>Addressables.Release</c>; for <c>LoadAsync</c>, <c>AcquireAsync</c> and <c>PreloadAsync</c> it
    /// is registry bookkeeping only. So cancel on the MAIN thread.
    /// <c>cts.CancelAfter(...)</c> and <c>new CancellationTokenSource(TimeSpan)</c> fire on a thread-pool
    /// timer: use UniTask's <c>cts.CancelAfterSlim(..., DelayType.Realtime)</c>, which fires on the
    /// PlayerLoop. And expect the result or exception of a pending call to arrive inside your own
    /// <c>Cancel()</c> call.
    /// </remarks>
    public interface IAssetService
    {
        /// <summary>
        /// Loads (or joins an in-flight load of) one asset and takes <b>one claim</b> for the caller.
        /// </summary>
        /// <remarks>
        /// OWNERSHIP: the service owns the Addressables handle; the caller owns one claim and owes
        /// exactly one <see cref="Release{T}(AssetId{T})"/> for it — normally by handing the matching
        /// <see cref="AcquireAsync{T}"/> lease to its scope instead. (The interface sketch in
        /// ../references/asset-ownership.md §2 shows <c>LoadAsync</c> as "caller owes nothing" because
        /// there the <i>scope</i> registry holds the handle. Here the registry lives inside the
        /// service, so the caller owes the claim. Pick one convention per project; never both.)
        /// <para>
        /// IDENTITY: an entry is (address, <typeparamref name="T"/>). <c>LoadAsync&lt;Sprite&gt;</c> and
        /// <c>LoadAsync&lt;Texture2D&gt;</c> on one address are two entries — two Addressables handles,
        /// two claim counts — because they are two different objects: the type argument participates in
        /// location matching and decides WHICH object of a multi-object asset comes back.
        /// </para>
        /// <para>
        /// CANCELLATION: cancels this caller's await only. The Addressables operation cannot be
        /// cancelled in any shipped version (there is no Cancel/Abort member on AsyncOperationHandle,
        /// 1.x through 5.0); it runs to completion, and other waiters on the same entry are unaffected.
        /// On cancellation the implementation unwinds <i>this</i> caller's claim and throws
        /// <see cref="OperationCanceledException"/>; the shared handle is not released. The reference
        /// implementation stops this wait at once, so the caller's continuation runs inside the
        /// canceller's <c>cts.Cancel()</c>, on its stack and thread — see CANCELLING THREAD on
        /// <see cref="IAssetService"/>.
        /// </para>
        /// <para>FAILURE: throws the operation's own exception (an <c>InvalidKeyException</c> stays an
        /// <c>InvalidKeyException</c>). The failed handle is released by the service and the entry is
        /// evicted — faults are never cached, so a retry can succeed.</para>
        /// </remarks>
        UniTask<T> LoadAsync<T>(AssetId<T> id, CancellationToken ct) where T : UnityEngine.Object;

        /// <summary>
        /// Same load, returned as a lease so the release site is unmissable.
        /// </summary>
        /// <remarks>
        /// OWNERSHIP: the caller owns the lease and MUST dispose it (one claim). Disposal is idempotent.
        /// A lease that is never disposed is exactly the leak <c>LoadAsync</c> allows and this method
        /// exists to prevent — but only when the lifetime is genuinely lexical. If the lifetime is a
        /// phase, hand the lease to that phase's <see cref="IAssetScope"/> instead of holding it in a
        /// field: a lease hoisted into a field is <c>LoadAsync</c> with extra ceremony.
        /// <para>CANCELLATION / FAILURE: as <see cref="LoadAsync{T}"/>. No lease is produced on either
        /// path, so there is nothing for the caller to clean up.</para>
        /// </remarks>
        UniTask<IAssetLease<T>> AcquireAsync<T>(AssetId<T> id, CancellationToken ct) where T : UnityEngine.Object;

        /// <summary>
        /// True if the asset is already resident, without starting any load.
        /// </summary>
        /// <remarks>
        /// OWNERSHIP: grants none. It answers "is this here right now, loaded as
        /// <typeparamref name="T"/>" (an entry loaded as <c>Texture2D</c> is not a hit for
        /// <c>TryGet&lt;Sprite&gt;</c>), so gameplay can stay synchronous and "load in Update" stops
        /// being expressible. If the caller needs the asset to
        /// <i>stay</i> resident it must take a claim (<see cref="LoadAsync{T}"/> /
        /// <see cref="AcquireAsync{T}"/>). Returns false for an asset whose bundle was unloaded
        /// underneath the registry (a destroyed UnityEngine.Object compares == null).
        /// </remarks>
        bool TryGet<T>(AssetId<T> id, out T asset) where T : UnityEngine.Object;

        /// <summary>
        /// Instantiates one instance through <c>Addressables.InstantiateAsync(..., trackHandle: true)</c>.
        /// </summary>
        /// <remarks>
        /// OWNERSHIP: the <b>instance</b> owns its own Addressables reference — each
        /// <c>InstantiateAsync</c> call is a unique operation with its own refcount increment
        /// [Addressables 1.17]. Release it with <see cref="DestroyInstance"/>:
        /// <c>trackHandle: true</c> wires the instance-&gt;handle map <c>ReleaseInstance</c> needs;
        /// scene-unload cleanup is a separate, flag-independent mechanism that only fires for instances
        /// already destroyed with that scene — do not rely on it
        /// (../references/asset-ownership.md §3). <see cref="Release{T}(AssetId{T})"/> does NOT apply to
        /// instances.
        /// <para>
        /// WHEN THIS IS THE WRONG METHOD: anything spawned often. One operation per spawn, one release
        /// obligation per spawn, and ≥1 frame of latency. For spawn-heavy content use
        /// <see cref="PrefabPool"/> (load once, retain one reference, <c>Object.Instantiate</c> many) —
        /// the official recommendation for "hundreds of times per frame" [Addressables 1.14 / 1.17].
        /// The cost of that choice is that <i>you</i> own destroy ordering.
        /// </para>
        /// <para>CANCELLATION: observed when the instantiate lands, not before (the reference
        /// implementation never cancels the handle await). The instance exists by then; the
        /// implementation releases the instantiate handle, which also destroys the instance, then
        /// throws.</para>
        /// </remarks>
        UniTask<GameObject> InstantiateAsync(AssetId<GameObject> id, Transform parent, CancellationToken ct);

        /// <summary>
        /// Releases and destroys an instance created by <see cref="InstantiateAsync"/>.
        /// </summary>
        /// <remarks>
        /// Returns false when the instance was not created by Addressables or was created with
        /// <c>trackHandle: false</c>. The map-miss path returns false <b>with no log</b>, so ignoring
        /// this bool leaves no signal at all. Never also call <c>Object.Destroy</c> on the instance:
        /// <c>ReleaseInstance</c> already destroys it.
        /// </remarks>
        bool DestroyInstance(GameObject instance);

        /// <summary>
        /// Loads a set of assets into memory ahead of time, taking <b>one claim per id</b>.
        /// </summary>
        /// <remarks>
        /// OWNERSHIP, ALL OR NOTHING: on success it is identical to N <see cref="LoadAsync{T}"/> calls —
        /// the caller owes one <see cref="Release{T}(AssetId{T})"/> per id, with the same
        /// <typeparamref name="T"/>. On cancellation or failure every claim this call took is dropped
        /// before the exception escapes, so the caller owes nothing and never has to work out how far
        /// the call got. This is a <i>memory</i> operation; see <see cref="DownloadAsync"/> for the
        /// disk/network stage. Do not mutate <paramref name="ids"/> while the call is in flight: the
        /// unwind releases by reading it again.
        /// <para>TYPED ON PURPOSE: preload goes through the typed <see cref="LoadAsync{T}"/>, so it warms
        /// exactly the (address, <typeparamref name="T"/>) entry a later <c>LoadAsync&lt;T&gt;</c> /
        /// <c>TryGet&lt;T&gt;</c> hits. The type argument participates in location matching and decides
        /// WHICH object of a multi-object asset you get: a sprite address preloaded as
        /// <c>UnityEngine.Object</c> yields the main asset, a <c>Texture2D</c>, which is not what
        /// <c>LoadAsync&lt;Sprite&gt;</c> asks for. A mixed set is one call per type.</para>
        /// <para>PROGRESS: reported per completed item, not per byte. Byte progress for downloads comes
        /// from <c>GetDownloadStatus()</c>, not from <c>PercentComplete</c>.</para>
        /// <para>CONCURRENCY: the reference implementation loads sequentially on purpose. Breadth beyond
        /// Max Concurrent Web Requests ("set this value between 2 and 4") buys queueing, not
        /// throughput, while multiplying peak memory and in-flight handle count.</para>
        /// </remarks>
        UniTask PreloadAsync<T>(IReadOnlyList<AssetId<T>> ids, IProgress<float> progress, CancellationToken ct)
            where T : UnityEngine.Object;

        /// <summary>
        /// Bytes still to download for these keys/labels, dependencies included.
        /// </summary>
        /// <remarks>
        /// OWNERSHIP: nothing durable. The size handle is released inside the call — there is no
        /// <c>autoReleaseHandle</c> overload for <c>GetDownloadSizeAsync</c> [Addressables 2.7], so the
        /// implementation's try/finally is mandatory, not stylistic.
        /// <para>Returns 0 when everything is already cached — <b>except on WebGL, where it always
        /// returns the full AssetBundle size regardless of caching</b> [Addressables 2.5]. A download
        /// gate that trusts a zero must special-case WebGL.</para>
        /// <para>CANCELLATION: stops the wait at once and releases the size handle; the query finishes
        /// by itself. The reference implementation does both inside the canceller's
        /// <c>cts.Cancel()</c> — see CANCELLING THREAD on <see cref="IAssetService"/>.</para>
        /// </remarks>
        UniTask<long> GetDownloadSizeAsync(IReadOnlyList<AssetId> ids, CancellationToken ct);

        /// <summary>
        /// Downloads the AssetBundles these keys/labels depend on. Loads nothing into memory.
        /// </summary>
        /// <remarks>
        /// OWNERSHIP: nothing durable. The implementation releases the download handle in a finally —
        /// "the returned handle must be released before Assets can be loaded from the downloaded
        /// bundles", and a retained download handle keeps those bundles referenced, which is a common
        /// cause of "peak memory doubled after we added a preload step" [Addressables 2.1 / 2.7].
        /// <para>CANCELLATION: stops the wait at once — the reference implementation releases the
        /// download handle and resumes the caller inside the canceller's <c>cts.Cancel()</c>, see
        /// CANCELLING THREAD on <see cref="IAssetService"/> — and it does <b>not</b> stop the transfer.
        /// The only <c>webRequest.Abort()</c> on the bundle load path is the group's
        /// <c>Timeout</c>/<c>BundleTimeout</c>. "We cancel the download to save bandwidth" is false —
        /// verify with a network trace, not with logs.</para>
        /// </remarks>
        UniTask DownloadAsync(IReadOnlyList<AssetId> ids, IProgress<float> progress, CancellationToken ct);

        /// <summary>
        /// Drops one claim taken by <see cref="LoadAsync{T}"/> / <see cref="PreloadAsync{T}"/>, on the
        /// entry for (address, <typeparamref name="T"/>) — pass the id the claim was taken with.
        /// </summary>
        /// <remarks>
        /// Reaching zero claims does NOT unload. Refcount-zero eviction with no hysteresis is the
        /// documented asset-churn case: release the last live asset of a bundle and immediately reload
        /// anything from that bundle, and Unity unloads and reloads the whole bundle [Addressables
        /// 1.22 / 2.7]. Zero-claim entries become eligible; the implementation unloads them when the
        /// owner asks, at a phase boundary.
        /// <para>
        /// THIS IS PER ENTRY, NOT PER CONSUMER — it is not safe to call twice. The only guard is that the
        /// claim count never goes below zero, which protects <i>Addressables'</i> count from being
        /// over-decremented; it does not protect other consumers' claims. A surplus call is ignored only
        /// once the count is already zero (or the id names no entry). If consumer A calls
        /// <c>Release</c> twice while consumer B still holds a claim, A's second call drops B's claim,
        /// and the next trim unloads an asset B is still using.
        /// </para>
        /// <para>
        /// The only per-consumer-idempotent path is a lease (<see cref="AcquireAsync{T}"/>): it drops
        /// its one claim once, however often it is disposed. So confine <c>LoadAsync</c> +
        /// <c>Release</c> to code that cannot hold an <see cref="IDisposable"/>, and everywhere else
        /// prefer handing leases to a scope.
        /// </para>
        /// </remarks>
        void Release<T>(AssetId<T> id) where T : UnityEngine.Object;
    }
}
