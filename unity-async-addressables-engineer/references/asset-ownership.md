# Asset ownership and lifetime design

**Read this when** you must decide *who owns a loaded asset and for how long*, or when a review turns up a load whose release site you cannot name. Use it for: filling the ownership interrogation before recommending any async code; choosing between direct calls / service+Acquire-Release / leases / scopes / a ref-counted cache; separating your own refcount from Addressables'; sharing an in-flight load between N requesters; ordering pool teardown against a prefab handle release; and stating a per-scope memory budget.

API mechanics live elsewhere: handle members, `Release`/`ReleaseInstance` overloads, `InstantiateAsync` parameters, scene and download APIs are in [addressables-runtime.md](addressables-runtime.md). Cancellation propagation, `WhenAll`, and fire-and-forget policy are in [async-patterns.md](async-patterns.md). This file is only about **lifetime design**.

## Contents

1. [The ownership interrogation](#1-the-ownership-interrogation)
2. [The layering, and why scattered calls are a structural defect](#2-the-layering-and-why-scattered-calls-are-a-structural-defect)
3. [Ownership models compared](#3-ownership-models-compared)
4. [Game refcount vs Addressables refcount](#4-game-refcount-vs-addressables-refcount)
5. [Sharing in-flight loads: four different caches](#5-sharing-in-flight-loads-four-different-caches)
6. [Pooling](#6-pooling)
7. [Memory budget as an ownership concern](#7-memory-budget-as-an-ownership-concern)
8. [Review questions and detection recipes](#8-review-questions-and-detection-recipes)
9. [Version scopes that change the ownership answer](#9-version-scopes-that-change-the-ownership-answer)
10. [Unverified](#10-unverified)

---

## 1. The ownership interrogation

Fill this form for **every asset class** in the system under review (not every call site — group by asset and lifetime). A row you cannot answer from the code is the finding; do not soften it into a style suggestion.

| # | Question | The answer must name | If it cannot be answered |
|---|---|---|---|
| 1 | Who loads? | one layer / one type | loads are scattered; nothing below can be answered (§2) |
| 2 | Who owns the handle? | one object instance, not "the manager" | the refcount has no owner; leak or double-release is a matter of luck |
| 3 | Who retains, i.e. what keeps refcount ≥ 1? | a *held handle*, not an asset reference | `DontDestroyOnLoad` / `HideFlags` do **not** retain Addressable content. The documented statement is scoped to the `LoadSceneMode.Single` / `Resources.UnloadUnusedAssets` case: "Conventional methods of preserving the assets such as `Object.DontDestroyOnLoad` or `HideFlags.DontUnloadUnusedAsset` don't work" [Addressables 2.9 `UnloadingAddressableAssets.html`] — treat it as the rule anyway, since the Addressables refcount is what governs the bundle |
| 4 | Who releases? | exactly one site | two release sites = over-decrement (§4) |
| 5 | When is it released? | a named lifecycle edge (scope dispose, lease dispose, pool dispose) | release is "wherever someone remembered" |
| 6 | Can multiple consumers use it? | one handle + a registry, **or** one `ResourceManager.Acquire` per consumer — pick one | consumers release each other's reference |
| 7 | On cancellation? | who releases: `autoReleaseWhenCanceled`, an owner's `finally`, or (4.0+) `ToAwaitable(ct)` — exactly one | leak per cancelled load; the operation itself never stops |
| 8 | On exception? | the release path for a *failed* handle, and the typed failure policy | a failed operation still needs its handle released: "Unity releases any assets that it loaded during a failed operation, but releasing the handle still clears the handle's instance data" and "If an operation is unsuccessful, it's best practice to still release the operation handle." [Addressables 1.28 `AddressableAssetsAsyncOperationHandle.html`] |
| 9 | On GameObject destroy? | which token cancels the await, and whether the handle survives the object | post-await access to a destroyed object, plus an unowned handle |
| 10 | On scene unload / `LoadSceneMode.Single`? | what is `Acquire`d to survive it | `Single` triggers `Resources.UnloadUnusedAssets` [Addressables 1.21 / 2.5] |
| 11 | On app quit / editor play-mode exit? | an explicit root-scope dispose, not `finally` | on play-mode exit UniTask drains and **clears** pending PlayerLoop items, so a pending `await`'s `finally` never runs [UniTask 2.x] |
| 12 | What is the budget? | bytes, per scope, and the measurement | "retain with no stated budget" is always a finding |

Three structural invariants make rows 2-8 answerable. State them as invariants, because each one converts a class of bug into a compile-time or single-file concern:

- **I1 — Ownership is assigned before the first `await`.** `Addressables.LoadAssetAsync<T>(key)` returns a handle and queues the operation *before* anything is awaited, and the operation cannot be cancelled — Addressables has no `Cancel`/`Abort` member on `AsyncOperationHandle` in any shipped line 1.x-4.x. So between the expression that creates the handle and the statement that stores it in an owner there must be no `await` and no path that can throw.
- **I2 — Release is idempotent at the owner, not at the handle.** `AsyncOperationHandle` is a struct; `Release()` decrements and nulls **only the local copy** (`m_InternalOp = null`), so a second copy in a field/dictionary/lambda still looks releasable. Releasing that second copy silently over-decrements while the operation lives, and throws `Exception("Attempting to use an invalid operation handle")` once the operation has been destroyed and its `Version` bumped (verified in the package source mirror `needle-mirror/com.unity.addressables`, `AsyncOperationHandle.cs` / `AsyncOperationBase.cs`, 1.21.21-4.0.1). Never guard ownership with `IsDone`: `IsDone => !IsValid() || InternalOp.IsDone`, so a **released handle reports `IsDone == true`**.
- **I3 — Retention is a held handle.** Not an asset reference, not a `[SerializeField]`, not `DontDestroyOnLoad`. To retain something a second owner needs, use `Addressables.ResourceManager.Acquire(handle)` — summary "Increment reference count of operation handle." The generic `Acquire<TObject>(AsyncOperationHandle<TObject>)` returns "A new handle to the operation. This handle must also be released." but exists only on **1.22.2+ / 2.2.2+**; the **non-generic `Acquire(AsyncOperationHandle)` returns `void`**, exists on every version, and still increments, so with that overload you must keep your own copy of the handle to release later [Addressables 2.7 `ResourceManager.cs`, mirror source; the generic overload's absence compile-checked at 1.21.21]. Code that must build on 1.21 uses the non-generic form. `Acquire` before hand-off, never after: incrementing a destroyed operation throws `Exception(string.Format("Cannot increment reference count on operation {0} because it has already been destroyed", this))`.

### Worked example (filled)

Case: a battle boss. `Boss_Ashen` prefab is spawned once per battle; its minion prefab is pooled at ~40 concurrent instances; its portrait sprite is shown in the HUD and again on the post-battle screen, which outlives the battle.

| # | Question | `Boss_Ashen` prefab | `Minion_Ashen` prefab (pooled) | `Portrait_Ashen` sprite |
|---|---|---|---|---|
| 1 | Who loads? | `IAssetService` (only assembly referencing `UnityEngine.AddressableAssets`) | same | same |
| 2 | Who owns the handle? | `BattleScope`'s handle registry | `PrefabPool` (its own `Acquire`d handle) | `BattleFlowScope` registry (parent of `BattleScope`) |
| 3 | What retains it? | the registry's stored handle | the pool's `Acquire`d handle | the parent scope's stored handle |
| 4 | Who releases? | `BattleScope.Dispose()` | `PrefabPool.Dispose()` releases only *its* handle | `BattleFlowScope.Dispose()` |
| 5 | When? | after battle teardown, cancel-then-release | before the scope releases the shared handle | after the post-battle screen closes |
| 6 | Shared? | no | yes — pool has its own reference via `Acquire`, so both owners release independently | yes — one handle, held by the outer scope; HUD and result screen are consumers, not owners |
| 7 | On cancel? | scope CTS cancels the await; the registry releases in `Dispose` (not `autoReleaseWhenCanceled`, because the registry owns the reference) | pool construction is not cancellable — the prefab load is, and the scope owns it | same as boss |
| 8 | On exception? | `InvalidKeyException` = build bug, fail the battle load; network = retry with backoff; handle released either way | pool is never constructed; scope releases the load handle | portrait failure degrades to a placeholder; handle released |
| 9 | On GameObject destroy? | HUD/boss controllers hold no handles, so destroy is irrelevant to ownership | pooled instances are `Object.Instantiate` copies; their destruction is the pool's job | nothing holds it |
| 10 | On scene unload? | `BattleScope` disposal is sequenced *before* the scene change; nothing relies on `UnloadUnusedAssets` | pool disposed in the same sequence | survives because the parent scope holds the handle (not because of `DontDestroyOnLoad`) |
| 11 | On quit / play-mode exit? | root scope dispose from an explicit shutdown path; statics reset via `[RuntimeInitializeOnLoadMethod]` | same | same |
| 12 | Budget? | counted in the BattleScope budget; measured as bundle residency, not asset size (§7) | instances are runtime memory, not bundle memory — measured separately | counted in the session budget |

**Review questions.** Which scope does each asset class belong to? Does any asset's lifetime cross a scope boundary (if many do, the scope hierarchy is wrong, not the ownership model)? Is there any asset for which rows 4 and 5 name different objects in different code paths?

**Detection.** `rg -n "Addressables\.(Load|Instantiate)\w*Async" --glob "*.cs"` and, for each hit, try to name the owner from the surrounding 30 lines. If you cannot, that is finding #1 and everything else is downstream of it.

---

## 2. The layering, and why scattered calls are a structural defect

```
Gameplay / UI          no Addressables types, no string keys, no handles
      |                asks for typed things; passes its scope's CancellationToken
      v
IAssetService          async surface, key strategy, failure policy, download gate
      |
      v
Handle registry        leases / scopes / (optionally) a game-level cache
      |                THE ONLY CODE THAT CALLS Addressables.Release
      v
Addressables / ResourceManager
```

The load-bearing property is not "there is an interface". It is that **exactly one layer calls `Release`, and that layer can enumerate everything live**. Scattered `Addressables.LoadAssetAsync` calls in gameplay code are a structural defect rather than a style preference because each of the following is *unavailable*, not merely inconvenient:

| Property lost | Why it is structural | Concrete consequence |
|---|---|---|
| A single place that enforces release | The documented rule "mirror every call to a load function with a call to a release function" is text; no analyzer, no runtime enforcement ships in the package [Addressables 1.x / 2.x] | Every call site is an independent chance to leak; review cost scales with call sites, not with assets |
| One owner per key | Ownership is per-call-site, so two sites for one key mean two references and two release policies | Over-decrement (§4) or a permanent +1 |
| A shared in-flight join point | With no registry there is nowhere to store the pending operation | N awaiters cannot share one operation safely; a bare `UniTask<T>` cannot be awaited twice [UniTask 2.x] |
| A statable memory budget | Nothing can enumerate the resident set | Row 12 of the interrogation is permanently unanswerable; OOM is discovered on the lowest-spec device |
| A test seam | Gameplay depends on `ResourceManager` directly | No test runs without a content build; partial-failure and `InvalidKeyException` policies are untestable |
| One place for keys | String addresses duplicate across files | Renames break at runtime on a device; a key that resolves to several assets silently loads only one — "if the key resolves to more than one asset, only the first asset found is loaded" [Addressables 2.7 `load-assets.html`] |
| A safe catalog-update window | Nobody knows whether the live handle set is empty | `UpdateCatalogs` blocks all other Addressables requests while it runs, and updating a catalog whose bundles are already loaded risks conflicts [Addressables 2.1 / 2.7] — see [content-update.md](content-update.md) |

### Interface sketch

A starting point, not a prescription. Full implementations: [../templates/](../templates/) (service, scope registry, lease) and [../templates/PrefabPool.cs](../templates/PrefabPool.cs).

```csharp
// AssetId<T> / AssetId / IAssetLease<T> are PROJECT types, not Addressables APIs: a typed key
// wrapper (see the keying options below) and a borrow token. Addressables ships neither.
public interface IAssetService
{
    // Scope-owned: the caller's scope registry releases it. Caller owes nothing.
    UniTask<T> LoadAsync<T>(AssetId<T> id, CancellationToken ct) where T : Object;

    // Borrowed: the caller owns the lease and MUST dispose it.
    UniTask<IAssetLease<T>> AcquireAsync<T>(AssetId<T> id, CancellationToken ct) where T : Object;

    // Already-resident query. Never starts a load; lets gameplay stay synchronous.
    bool TryGet<T>(AssetId<T> id, out T asset) where T : Object;

    UniTask<GameObject> InstantiateAsync(AssetId<GameObject> id, Transform parent, CancellationToken ct);
    // Typed on purpose: preloading an address as UnityEngine.Object and later asking for it as Sprite
    // are two different loads (the main asset at a sprite's address is a Texture2D).
    UniTask PreloadAsync<T>(IReadOnlyList<AssetId<T>> ids, IProgress<float> progress, CancellationToken ct)
        where T : Object;
    UniTask<long> GetDownloadSizeAsync(IReadOnlyList<AssetId> ids, CancellationToken ct);
}

// Release is synchronous (Addressables.Release returns void), so a lease needs no async dispose
// unless its teardown must await something (a scene unload, a drain of in-flight loads).
public interface IAssetLease<out T> : IDisposable where T : Object { T Value { get; } }
```

Where teardown *does* await — a scope draining its in-flight loads, a lease over a loaded scene — `await using` works with a `UniTask`-returning `DisposeAsync()`: C# binds `await using` by pattern, and UniTask also ships `IUniTaskAsyncDisposable { UniTask DisposeAsync(); }` for when an interface is wanted. Neither needs `System.IAsyncDisposable` (compile-checked against UniTask 2.5.11; [../templates/AssetScope.cs](../templates/AssetScope.cs) is the worked case).

Two conventions are defensible and this sketch shows one: here the *scope* registry holds the handle, so `LoadAsync`'s caller owes nothing. In [../templates/IAssetService.cs](../templates/IAssetService.cs) the registry lives inside the service, so the caller owes one claim and normally hands the `AcquireAsync` lease to its scope. Pick one per project; never both.

Things to insist on in review:

- **No `AsyncOperationHandle` in the public surface.** It is an ownership token; exposing it exports the ownership problem back to the callers the service exists to protect.
- **`CancellationToken` last on every method** (UniTask's own convention), and a scope token — never `CancellationToken.None`.
- **`TryGet` is what kills "load in `Update`"**: gameplay can only obtain assets that are already resident, so per-frame loading stops being expressible.
- **Download and load are separate methods** because they are separate stages ([remote-content.md](remote-content.md)).
- **`IProgress<float>`, not a callback** — `ToUniTask` accepts `IProgress<float>` natively.
- **The registry key is (address, type), not the address.** `LoadAssetAsync<Sprite>(a)` and `LoadAssetAsync<Texture2D>(a)` are different operations with different results; a cache keyed by the string alone hands the second requester the first requester's object, or a failed cast.

The canonical load body, with I1 visible:

```csharp
// Inside the service. _registry is the only code that calls Addressables.Release.
public async UniTask<T> LoadAsync<T>(AssetId<T> id, CancellationToken ct) where T : Object
{
    ct.ThrowIfCancellationRequested();            // never create a handle for a request that is already dead
    var handle = Addressables.LoadAssetAsync<T>(id.Key);
    _registry.Track(id.Key, handle);              // owner assigned; no await, nothing throwable, in between
    T asset;
    try   { asset = await handle.ToUniTask(); }   // land-then-check: the handle await is never cancelled
    catch { _registry.Release(id.Key); throw; }   // failed operations hold a reference too; never cache a fault
    ct.ThrowIfCancellationRequested();            // cancelled while loading: the registry keeps the receipt
    return asset;
}
```

The await shape is **land-then-check** ([async-patterns.md](async-patterns.md) §3.2): passing the token to the handle await instead (`ToUniTask(cancellationToken: ct)`, the **polled-token** shape) is exposed to the pooled-awaiter cross-talk on UniTask ≤ 2.5.11 (issue #649, closed *not planned*, unfixed), and without a registry it would also need `autoReleaseWhenCanceled: true` — a flag that is spelled `autoReleaseWhenCancelled` in 2.5.2 only, absent ≤ 2.5.1, and bypassed when the token is already cancelled at call time (issue #684, closed *not planned*, unfixed). The ownership-side implication is the one that matters here: **ownership must never depend on a continuation running.**

**Detection.** `rg -l "UnityEngine\.AddressableAssets|UnityEngine\.ResourceManagement" --glob "*.cs"` — the file list should be contained in the asset-service assembly. Better than review: put `Addressables` behind an asmdef that gameplay assemblies do not reference, so the compiler enforces the boundary. Then `rg -n "CancellationToken\.None|default\(CancellationToken\)" --glob "*.cs"` to find loads with no lifetime.

---

## 3. Ownership models compared

| Model | Makes impossible to get wrong | Still allows to leak | Teardown story | Testability | Cost |
|---|---|---|---|---|---|
| **Direct call sites** — gameplay calls `Addressables.*` and releases where it remembers | nothing | everything: forgotten release, double release, per-frame loads, unowned cancels | none; teardown is a convention repeated per file | none — every test needs a content build | zero to write, unbounded to review; live handle set is unknowable |
| **Service + explicit claim/release** — callers owe a matching release | keys and failure policy centralised; the invariant is auditable in *one file* | forgotten release (now findable), double release if `Release(id)` is stringly-typed and not idempotent | one place to look, but release sites are still spread across callers | good: `FakeAssetService` with injectable delay/failure | callers must not have early-return/exception paths between acquire and release |
| **`IAsyncDisposable`/`IDisposable` lease (`using` / `await using`)** | a lease that is never disposed is a compile error; the release site is unmissable | disposal firing while instances still live (the pool hazard, §6); leases hoisted to fields, which reverts to the model above | lexical and local | good | only correct when the lifetime is genuinely lexical — which most of gameplay is not |
| **Scope-based** — `Application` / `Title` / `Lobby` / `Battle` / `Scene` / `UIScreen`, each owning a registry + CTS; DI child scopes | per-asset release sites disappear entirely; mid-load teardown is safe because handles are registered at creation; catalog-update windows and per-phase budgets become statable | a scope that is never disposed (the leak moved up a level and got harder to see); assets whose lifetime crosses scopes, if promoted by reaching into a sibling's registry | one `Dispose` per scope: cancel token → drain → release → dispose | good: assert the registry is empty after teardown | you must design a scope hierarchy that matches content phases; a mismatch produces promote/demote churn |
| **Game-level ref-counted cache** — `key → {handle, count}`, release at count 0 | sharing across scopes with dynamic lifetime | forgotten decrements (invisible to Unity tooling); churn without hysteresis; conflation with the Addressables count (§4) | eviction policy, not teardown | you can unit-test the counting, which you now have to | re-implements a facility Addressables already provides, with worse observability |

**Combining them** — this is the production answer, not a compromise:

- **Scopes for lifetime.** One registry + one `CancellationTokenSource` per phase. The default for anything with phases.
- **A refcount/registry cache for sharing** only where content genuinely crosses scopes. If lots of content crosses, fix the hierarchy first.
- **Leases for short-lived borrows** inside a scope — a cutscene, an export routine, an async init step. Leases compose correctly with `ResourceManager.Acquire`: each lease holds *its own* handle for the same operation, so two leases releasing independently is correct rather than a double release [Addressables 2.5 / 2.7].
- **`InstantiateAsync(trackHandle: true)`** stays available for genuinely one-off content, where one operation per instance is a fair price for a working `ReleaseInstance(go)` path. That is all `trackHandle` buys, per its documented description — "If true, Addressables will track this request to allow it to be released via the result object." The scene-unload cleanup is a *separate* mechanism and is **not** conditioned on `trackHandle`: `ResourceManager.CleanupSceneInstances(scene)`, called from `AddressablesImpl.OnSceneUnloaded`, decrements every tracked instance operation whose `Result` is already `null` and whose recorded scene matches (mirror source 2.7.6), and `m_TrackedInstanceOperations.Add` happens for every `ProvideInstance` call regardless of the flag. Do not sell `trackHandle: true` as the thing that gives you automatic release on scene unload. See §6 and [addressables-runtime.md](addressables-runtime.md).

Scope disposal order is not negotiable, and the reason is mechanical: cancellation cannot stop the operation, and release invalidates the handle. So **cancel the awaiters, drain, then release, then dispose the registry** — releasing first leaves continuations observing invalidated handles; disposing the registry first leaves late continuations with nowhere to release. Note that a DI container's scope token is typically cancelled *while* the scope is being torn down, so the drain must be owned by your code, not by the container.

**Review questions.** For each scope class: does a `Dispose`/`DisposeAsync` exist; does it cancel before releasing; is it called on *every* exit path including failure and quit? Is the scope token actually threaded into the loads (`CancellationToken.None` is the tell)?

---

## 4. Game refcount vs Addressables refcount

**Vocabulary — one word per concept, everywhere in this skill:**

- **handle** = the Addressables receipt (`AsyncOperationHandle`), the thing Addressables refcounts.
- **claim** = one unit of the game-level count a registry keeps per key (the word the templates use).
- **lease** = an `IDisposable` that owns exactly one claim.
- **`ResourceManager.Acquire`** = always written in full, never bare "acquire", because it means a second *Addressables* reference.

Keep them separate and say which one you are talking about, every time.

| | Addressables refcount | Game refcount |
|---|---|---|
| Owner | `ResourceManager` | your cache |
| Incremented by | `LoadAssetAsync`, `InstantiateAsync`, `LoadSceneAsync`, `ResourceManager.Acquire` | your `Acquire(key)` |
| Decremented by | `Addressables.Release(handle/asset)`, `ReleaseInstance`, scene unload | your `Release(key)` |
| Observable in | Addressables Profiler module, **Handles** column — "Number of Addressables handles that actively hold onto the content" [Addressables 2.5 / 2.7]; `AsyncOperationHandle.ReferenceCount` is public only in **4.0.0+** | nothing Unity ships |
| Granularity | per operation, and separately per AssetBundle | per key, as you defined it |

Conflating them produces exactly four failures:

1. **Double release.** The cache holds one handle for a key with `count == 3`; a consumer that was *handed the handle* releases it. The Addressables count drops while the cache still believes it owns the asset — and the cache's later release over-decrements. Because duplicate loads of one address share one underlying operation, an over-decrement steals somebody else's reference: "If you call `LoadAssetAsync` three times with the same address, you will get three different instances of an `AsyncOperationHandle` struct back, all referencing the same underlying operation. That operation has a ref-count of three for the corresponding Asset." [verbatim in the @1.14 and @1.17 `MemoryManagement.html` pages; the 2.x rewrite dropped the sentence — see §10].
2. **Premature unload.** The cache's count reaches 0 and it releases once, but N `InstantiateAsync` calls incremented the Addressables count independently: "Calling `InstantiateAsync` three times on the same address results in all dependent assets having a ref-count of three. Unlike calling `LoadAssetAsync` three times, however, each `InstantiateAsync` call returns an `AsyncOperationHandle` pointing to a unique operation." [verbatim @1.14 / @1.17 `MemoryManagement.html`]. The two counters disagree; whichever one you act on is wrong about the other.
3. **A leak invisible to tooling.** A forgotten decrement in *your* counter shows up in the Profiler module as a perfectly legitimate `Handles == 1`. The leak is real and the evidence points at correct behaviour. You cannot debug your own bookkeeping with Unity's profiler.
4. **Stale asset references.** Release does not free memory; memory is reclaimed when the containing AssetBundle's refcount hits zero, and Addressables then unloads the bundle with `UnloadAsync(true)` — the objects are *destroyed*, not merely collectable. A C# field still pointing at a released asset becomes a destroyed `UnityEngine.Object` at an unpredictable later moment, usually the next scene transition [Addressables 1.22 / 2.7 + package source mirror].

### Invariants for a correct game-level cache

Pick **one** of these two and be consistent. Never both.

- **(A) One Addressables handle per key, regardless of consumer count.** The cache is a *registry*: `key → handle`, plus whatever consumer bookkeeping you need for eviction and telemetry. Consumers never see the handle and never release. Exactly one `Addressables.Release` per key, from the registry. Cost: the Profiler's **Handles** column reads 1 for content with N consumers, so it reflects your registry and not your consumer count; your own counter is the only record of *who* holds it, and it is untooled.
- **(B) One `ResourceManager.Acquire` per consumer.** Each consumer (lease, pool, scope) gets its own handle and releases exactly its own. The Addressables count *is* your count, so over-release becomes structurally hard and the Profiler's Handles column is directly meaningful. Cost: you lose a single place to implement eviction hysteresis and per-key telemetry; and `Addressables.Release(object)` cannot unwind an `Acquire` (it resolves one handle from a result→handle map), so the object-based release overload must be banned project-wide.

Invariants common to both:

- One storage location per reference. Clear it (`handle = default;`) immediately after releasing.
- Release only through the owner; the owner's release is idempotent (`if (!_released) { _released = true; … }`), not the handle's.
- Never expose a handle across a system boundary by value.
- Release failed handles too — "If an operation is unsuccessful, it's best practice to still release the operation handle." [Addressables 1.28 `AddressableAssetsAsyncOperationHandle.html`].
- The registry is populated at handle creation (I1), never in a continuation.

### Eviction policy

The question is not "is eviction good", it is "what does crossing zero cost here". Asset churn is a documented failure mode: releasing the last item in a bundle and immediately reloading that or another asset from the same bundle forces an unload/reload cycle; the guidance is "keep assets for as long as possible before unloading them" [Addressables 1.22 / 2.7].

| Policy | Right when | Wrong when | Cost | Measurement that decides |
|---|---|---|---|---|
| **Never evict** (session retention) | the retained set provably fits the budget on the lowest-spec target; content is used in every session | content variety grows with progression, live events, or user-generated selection | resident memory at *bundle* granularity — one retained asset pins its whole bundle, and you cannot unload part of a bundle [Addressables 2.7] | Memory Profiler snapshot at peak on the lowest-spec device; Profiler module "Assets not loaded" showing large resident content you never asked for |
| **Evict at scope end** | content maps to phases; the default | genuinely cross-phase content, which should be promoted to the outer scope instead | one hitch at the phase boundary, plus N releases in one frame (budget them across frames if the transition frame spikes) | frame-time capture on the transition frame; Handles == 0 for phase content at an idle point after the phase |
| **LRU with a memory budget and a floor** | shared content with unpredictable demand, e.g. a VFX atlas used by a varying set of systems | the budget is not measured, or the floor is smaller than the working set — then it degrades into churn while *looking* like a cache | churn risk, plus bookkeeping Unity cannot see | Profiler module status transitions: the same bundle cycling Loading → Active → Released → Loading is churn, full stop |
| **Refcount-zero eviction with no hysteresis** | almost never | a close→reopen or despawn→respawn can cross zero | the documented churn case, verbatim | same as above |

If you keep an LRU: state the budget in bytes, state the floor, and make the retention window a number someone measured — the only numeric recommendation with an official source anywhere near this area is Max Concurrent Web Requests ("set this value between 2 and 4", default 3 since 1.20.0), and it is about downloads, not memory.

**Detection.** `rg -n "static.*(Dictionary|List)<[^>]*AsyncOperationHandle" --glob "*.cs"` — session-lifetime retention disguised as a cache, and statics survive play-mode exit when Enter Play Mode Options / Disable Domain Reload is on, while `ResourceManager` state resets. `rg -n "ResourceManager\.Acquire" --glob "*.cs"` then count `Acquire` sites against release sites. No regex reliably distinguishes `Release(handle)` from `Release(asset)`, so read every `Addressables.Release(` argument by eye and flag any that is an asset.

---

## 5. Sharing in-flight loads: four different caches

There are four things people call "caching a load", and they are four different ownership models. The mechanics of each awaiter primitive (`Preserve`, `UniTask.Lazy`/`AsyncLazy`, `UniTaskCompletionSource`) are in [unitask.md](unitask.md); what matters here is what each one *owns*.

| You cache | What that object owns | De-dupes in flight | Multi-consumer safe | What breaks if you pick this wrongly |
|---|---|---|---|---|
| a bare `UniTask<T>` | nothing | yes | **no** — a `UniTask` cannot be awaited twice; multiple awaits are undefined behaviour and throw `InvalidOperationException("Already continuation registered, …")` [UniTask 2.x] | the second requester crashes, intermittently, under load |
| `.Preserve()`d `UniTask<T>` / `AsyncLazy<T>` / `UniTaskCompletionSource<T>` | nothing — a *result*, not a reference | yes | yes | nobody releases. Also: `AsyncLazy` **caches faults permanently** (the factory is exchanged to null and the exception stored in a `UniTaskCompletionSource`), so one dropped packet breaks that asset for the session [UniTask 2.5.x] |
| the loaded asset `T` | nothing | no | yes | the classic leak: refcount +1 with no owner, and `Release(asset)` requires the *original* object which any pooling/instancing layer will not preserve |
| the `AsyncOperationHandle<T>` | **the reference** | yes (Addressables shares one operation per address) | yes | this is the ownership token; cache it, plus a task/completion-source cache **only for the in-flight window** |
| a lease | **the reference**, per consumer | yes | yes (one lease per consumer) | the composed answer: registry owns handles, leases hand out borrows |

Two consequences reviewers should say out loud:

1. **Your in-flight dictionary is not preventing a double bundle load.** Addressables already shares one underlying operation per address and stacks the count — stated outright at @1.14 / @1.17 `MemoryManagement.html`, dropped from the 2.x rewrite (§10). The dictionary prevents a double *handle*, gives the load one owner, and gives N awaiters a multi-await-safe thing to await. Teams that build it for the wrong reason usually get the ownership part wrong.
2. **The durable thing is the handle in the registry; the task is garbage once the load completes.** A task cache that outlives completion is just a weaker handle registry.

```csharp
// Three lookups, in this order. The registry owns handles; _inFlight owns nothing durable.
UniTask<T> SharedLoadAsync<T>(string key, CancellationToken ct) where T : Object
{
    if (_registry.TryGetCompleted<T>(key, out var resident))   // already loaded: no await, no new handle
        return UniTask.FromResult(resident);
    if (_inFlight.TryGetValue(key, out var pending))           // in flight: join it, do not load again
        return ((UniTaskCompletionSource<T>)pending).Task.AttachExternalCancellation(ct);

    var tcs = new UniTaskCompletionSource<T>();                // awaitable many times, from many callers
    _inFlight[key] = tcs;
    var handle = Addressables.LoadAssetAsync<T>(key);
    _registry.Track(key, handle);                              // owner assigned before the first await (I1)
    Drive().Forget(ex => _log.Error($"asset load failed: {key}", ex));   // exceptions observed HERE
    return tcs.Task.AttachExternalCancellation(ct);

    async UniTaskVoid Drive()
    {
        try
        {
            tcs.TrySetResult(await handle.ToUniTask());         // uncancelled: the op cannot be stopped anyway
        }
        catch (Exception ex)
        {
            _registry.Release(key);                            // failed handles must be released too
            tcs.TrySetException(ex);                           // and the entry must NOT survive as a fault
        }
        finally
        {
            _inFlight.Remove(key);                             // in-flight window ends here, success or not
        }
    }
}
```

Why this shape and not the obvious one:

- **The shared await is not cancelled.** Cancelling it cannot stop the operation, would strand the `UniTaskCompletionSource`, and (through 2.5.11) risks the pooled-awaiter cross-talk of UniTask #649. The load runs to completion; the registry owns the result.
- **Per-requester cancellation goes on the outside.** `AttachExternalCancellation` ignores the inner task's result when cancel wins — which is *exactly right here* and a guaranteed leak anywhere else. It is safe only because the awaiter owns nothing: the handle is owned by `_registry` before anyone awaits. Do not use it to "add cancellation" to a load whose handle escapes to the caller.
- **A cancelling requester must not evict or release.** If requester A cancels, evicts the entry and releases, requester B's await resolves against an invalidated handle. Cancellation of a shared load is a decision about *one awaiter*, never about the shared reference.
- **Never cache a faulted operation.** Evict on fault (above) and decide retry policy at the service boundary: `InvalidKeyException` is a build bug (fail fast, no retry); network is retry-with-backoff plus a user-visible state; corrupt cache is clear-and-retry-once. Note that Addressables also installs a global `ResourceManager.ExceptionHandler` that logs failed operations, so "it already logged" is not the same as "we handled it" — the log and the thrown exception are independent channels.
- **Whether the *last* requester leaving should release** is policy, not correctness: releasing invites churn if a new requester arrives a frame later; holding costs memory until the scope ends. Prefer scope-bounded retention with an idle grace period, and state the number.
- **Do not let cached handles straddle a catalog update.** A live handle is precisely what makes the update unsafe; see [content-update.md](content-update.md).

**Detection.** `rg -n "UniTask\.Lazy|AsyncLazy" --glob "*.cs"` — for each, find the fault-eviction path; absence is the finding. `rg -n "_inFlight|inFlight|_pending|_loading" --glob "*.cs"` — same question. `rg -n "\.Preserve\(\)" --glob "*.cs"` — a preserved task stored past completion is a weak registry. Any `Dictionary<string, UniTask` at all is a bug by construction (bare `UniTask` is single-await).

---

## 6. Pooling

For frequently spawned content the shape is: **load once → retain the prefab handle → instantiate many** — the official recommendation, not just a preference: "if you need to instantiate the same objects hundreds of times per frame, consider loading via the Addressables API, then instantiating through other methods … call `Addressables.LoadAssetAsync`, then save the result and call `GameObject.Instantiate()` for that result" [Addressables 1.14 / 1.17]. The ownership arithmetic behind it: `LoadAssetAsync` + `Object.Instantiate` increments the refcount **once regardless of instance count** [Addressables 1.20], while each `InstantiateAsync` call creates a **unique operation** and its own increment [Addressables 1.17].

The trade-off, stated honestly: `InstantiateAsync(trackHandle: true)` buys a working `ReleaseInstance(go)` path — that, and only that, is what the flag is documented to do ("If true, Addressables will track this request to allow it to be released via the result object."). The release-on-scene-unload behaviour people also attribute to `trackHandle` comes from `ResourceManager.CleanupSceneInstances`, applies to instance operations regardless of the flag, and only fires for instances whose GameObject was actually destroyed with that scene (mirror source 2.7.6). Load+pool buys one reference and synchronous spawns but makes *you* responsible for destroy ordering. Neither is universally right. Instantiation is synchronous in both cases, so pooling removes bookkeeping and per-call overhead — it does not remove the instantiation spike; warm-up does, by moving it.

### Teardown order is not negotiable

```
scope teardown:
  1. stop producers (cancel the scope token) so no Get() can race the teardown
  2. reclaim every outstanding instance into the pool      (assert CountActive == 0)
  3. pool.Clear()            -> runs actionOnDestroy for every pooled instance
  4. Addressables.Release(prefabHandle)                    LAST
```

Reverse 3 and 4 and you get the documented failure: releasing the load handle while instances exist leaves them "as GameObjects in the scene, but without Meshes, Materials, or other assets that they depend on" [Addressables 1.20] — pink/invisible objects, no exception, no log, usually first seen after a level transition. Make the ordering structural rather than conventional by giving the pool its own reference:

```csharp
sealed class PrefabPool : IDisposable                 // owned by the scope; see ../templates/PrefabPool.cs
{
    readonly AsyncOperationHandle<GameObject> _prefab;   // this pool's OWN reference
    readonly ObjectPool<GameObject> _pool;
    readonly Transform _root;

    public PrefabPool(AsyncOperationHandle<GameObject> loaded, Transform root, int capacity, int maxSize)
    {
        Addressables.ResourceManager.Acquire((AsyncOperationHandle)loaded);  // +1: pool lifetime is now
        _prefab = loaded;                    // independent of whoever performed the load. Non-generic
        _root = root;                        // Acquire: the handle-returning Acquire<T> is 1.22.2+/2.2.2+ only
        _pool = new ObjectPool<GameObject>(
            createFunc:      () => Object.Instantiate(_prefab.Result, _root),
            actionOnGet:     go => go.SetActive(true),
            actionOnRelease: go => go.SetActive(false),
            actionOnDestroy: go => Object.Destroy(go),   // pool destroy != Addressables.ReleaseInstance
            collectionCheck: true, defaultCapacity: capacity, maxSize: maxSize);
    }

    public GameObject Get() => _pool.Get();
    public void Return(GameObject go) => _pool.Release(go);

    public void Dispose()
    {
        Debug.Assert(_pool.CountActive == 0, "instances still checked out at pool teardown");
        _pool.Clear();                     // actionOnDestroy for every pooled instance
        Addressables.Release(_prefab);     // only ITS reference, and only after the instances are gone
    }
}
```

Points a review must check:

- **Warm-up is a loading-screen concern.** Create the instances explicitly (`n × Get()` then `Release()`) during the loading phase so the instantiation cost is paid once, measurably. `defaultCapacity` does **not** pre-instantiate, and this is documented, not merely suspected: it is "The default capacity of the pool at creation as a number of object instances. This is the starting capacity of the stack-like structure the pool uses for internal storage" and "Note that this does not mean this number of instances are created at construction: they're created individually on each call to `Get`, which invokes `createFunc`." [`ObjectPool<T>` constructor ScriptReference]. Warm-up also does **not** warm shaders, upload textures, or decompress audio; those are separate stages ([profiling.md](profiling.md)).
- **`ReleaseInstance` and `pool.Release` are not interchangeable.** `Addressables.ReleaseInstance(go)` destroys the object and decrements; `pool.Release(go)` deactivates and retains it. A pooled instance must never reach `ReleaseInstance`; an `InstantiateAsync`-created instance must never reach a pool whose `actionOnDestroy` calls `Object.Destroy` — you would be destroying an object Addressables still tracks. **A pool fed from both sources is a finding on its own.** The official sample's `if (!Addressables.ReleaseInstance(gameObject)) Destroy(gameObject);` is the right idiom for a self-destructing sample object and the wrong idiom for a pool, precisely because it makes the two provenances indistinguishable.
- **`collectionCheck: true` catches double-release in the Editor only.** The documented behaviour is "If true, collection checks are performed when an instance is returned to the pool and an exception is thrown if the instance is already in the pool.", but "These checks only run in the Editor, not in builds." — so leave it on outside measured hot paths and do not treat it as the shipping safeguard: a dev-build `CountActive`/provenance assert is. Exceeding `maxSize` silently destroys the returned instance — "Returns the instance back to the pool. If the pool has reached maximum size, the returned instance is destroyed" and `actionOnDestroy` is invoked (https://docs.unity3d.com/ScriptReference/Pool.ObjectPool_1.Release.html) — so a pool sized under peak concurrency degrades into instantiate/destroy churn while still looking like a pool. Compare `CountActive` ("Number of objects that have been created by the pool but are currently in use") against measured peak [`ObjectPool<T>` ScriptReference; `UnityEngine.Pool` is Unity 2021.1+]. **Unverified: the default value of `maxSize`** — the ScriptReference constructor page documents no defaults at all and its example passes an explicit value, so do not quote a number; pass `maxSize` explicitly, or read `Runtime/Export/Pool/ObjectPool.cs` in the Unity C# reference source for your version.
- **Step 2 needs a mechanism, not good intentions.** Either the pool tracks issued instances or every issuer registers them with the scope. `CountActive != 0` at teardown is a detectable bug — assert it in development builds.
- **Never release the prefab handle from a different owner than the one that owns the pool.** With the `Acquire` above, "different owner" cannot even be expressed.

**Detection.** `rg -n "ObjectPool<|LinkedPool<|GenericPool" --glob "*.cs"` then trace each pool's prefab source and its `Clear()`/dispose site; a pool whose lifetime is not strictly inside the prefab handle's lifetime is a finding. `rg -n "Addressables\.InstantiateAsync" --glob "*.cs"` and classify each hit by spawn frequency — any hit inside a spawner, weapon, VFX system, loop, or per-frame method is a finding. `rg -n "ReleaseInstance" --glob "*.cs"` — bare statements ignore the `bool`, which is the only signal that the instance was untracked; note the handle overloads always return `true`, so checking those is meaningless.

---

## 7. Memory budget as an ownership concern

A retention decision without a budget cannot be wrong, which is itself the finding. Budgets belong here rather than in [profiling.md](profiling.md) because the budget is what makes a *scope* a real design object instead of a naming convention.

| Retention tier | Typical content | Budget question | What makes it wrong |
|---|---|---|---|
| Session (`ApplicationScope`) | UI atlas, fonts, shared shaders, core SFX | how many bytes are we permanently spending on the lowest-spec target? | anything used by only some sessions; anything whose bundle also contains volatile content |
| Phase (`Lobby` / `Battle`) | level content, character sets, pooled prefabs | peak bytes *during* the phase, including in-flight loads | content that the next phase also needs (promote it, don't duplicate it) |
| Screen (`UIScreen`) | portraits, icons, previews | worst-case screen, plus the open/close cycle | content re-loaded per open (churn) rather than retained by the screen *stack* |
| Borrow (lease) | cutscene props, one-off previews | none — bounded by construction | a lease whose scope became the whole phase |

Three facts make budget-by-asset-size wrong, and budget-by-bundle right:

1. Release does not free memory; it is freed when the containing AssetBundle's refcount reaches zero [Addressables 1.22 / 2.7].
2. You cannot unload part of an AssetBundle [Addressables 2.7]. One retained asset pins the whole bundle.
3. Loading an asset loads every bundle its dependencies live in — the documented example loads all of BundleB when only RootAsset1 from BundleA was requested [Addressables 2.7].

So the budget is a **bundle residency** number, and it is a joint ownership/packing decision: map keys → groups → bundles with the Build Layout Report before believing any per-asset estimate ([bundle-packing.md](bundle-packing.md)).

Verification protocol (details and tool setup in [profiling.md](profiling.md)):

- Capture at a known-idle point — back at the main menu after one full gameplay loop, with **Use Existing Build** play mode (Use Asset Database creates no bundles at all, so refcount and unload behaviour are structurally unreproducible there).
- Assert: **Handles == 0** for phase content; the phase's AssetBundles absent or `Released`; "Assets not loaded" not showing large resident assets nobody asked for.
- Repeat for N loops to separate a leak from a one-shot.
- Peak memory: Memory Profiler snapshot at the in-phase peak on the **lowest-spec target device**, diffed against the same point after a second loop.
- On Addressables 4.0.0+ you can assert `handle.ReferenceCount` in code; on 1.x/2.x/3.x it is not public, so refcount assertions must go through the Profiler module.
- A development-only `loads vs releases` counter per key is the cheapest continuous signal, and it is the only one that can see a *game-level* counting bug at all.

**Detection.** `rg -n "Preload|Warm|Retain" --glob "*.cs"` to find the preload manifest, then ask for the number. A preload manifest should be data (a ScriptableObject) so it can be diffed and audited in review, not a method body.

---

## 8. Review questions and detection recipes

Ask, in this order:

1. Can you name the owner of every handle? (If not, stop here — §2.)
2. Is ownership assigned before the first `await` on every load path? (I1)
3. How many release sites exist per handle? (Must be one — I2.)
4. Which model is in use per asset class, and is any asset served by two models at once? (§3)
5. Is there a parallel game-level counter *and* `ResourceManager.Acquire`? (Pick one — §4.)
6. What is the eviction policy, in words, with a number? (§4)
7. What does the shared-load cache store, and what happens to a fault? (§5)
8. Does any pool's lifetime extend beyond its prefab handle's? (§6)
9. What is the budget per scope, and which measurement established it? (§7)
10. Is there exactly one shutdown path that disposes the root scope, and are statics resettable? (Row 11)

Detection recipes (run from the repo root; `rg` on `Assets/` and `Packages/`):

```sh
# 1. Unpaired load/release, per file. Any file that loads and never releases, and is not
#    the service/registry, is a finding.
rg -c "Addressables\.(Load|Instantiate)\w*Async" --glob "*.cs"
rg -c "Addressables\.Release|ReleaseInstance|\.Release\(\)" --glob "*.cs"

# 2. Awaited load with the handle discarded — every hit is a candidate; only OK inside a
#    service that resolved ownership another way.
rg -n "await Addressables\.Load" --glob "*.cs"

# 3. Static handle collections (session retention disguised as a cache) and the missing reset hook.
rg -n "static.*(Dictionary|List)<[^>]*AsyncOperationHandle" --glob "*.cs"
rg -n "RuntimeInitializeOnLoadMethod|InitializeOnLoad" --glob "*.cs"

# 4. Handles stored in MonoBehaviour fields: a reference owned by a component is bound to
#    OnDestroy, which usually mismatches the asset's real lifetime.
rg -l "AsyncOperationHandle" --glob "*.cs"      # then check each file for ": MonoBehaviour"

# 5. Load and release on mismatched lifecycle edges. OnEnable load + OnDestroy release = N loads,
#    1 release. OnEnable load + OnDisable release = churn on every show/hide — the shape the
#    official sample itself annotates as "may be dangerous".
rg -n -A20 "void OnEnable" --glob "*.cs" | rg "Load"
rg -n "void OnDisable|void OnDestroy" -A10 --glob "*.cs" | rg "Release"

# 6. Cancellable loads with no release owner. Zero hits on the parameter name in a
#    cancel-heavy codebase is a systemic finding.
rg -n "WithCancellation\(|ToUniTask\(" --glob "*.cs"
rg -n "autoReleaseWhenCanceled|autoReleaseWhenCancelled" --glob "*.cs"

# 7. Acquire/release imbalance. The generic overload returns a NEW handle that must also be
#    released; the non-generic returns void and still increments.
rg -n "ResourceManager\.Acquire" --glob "*.cs"

# 8. Retention by asset reference instead of by handle (does not retain across a Single-mode load).
rg -n "DontDestroyOnLoad" --glob "*.cs"

# 9. Assembly boundary: this file list should be contained in the asset-service assembly.
rg -l "UnityEngine\.AddressableAssets|UnityEngine\.ResourceManagement" --glob "*.cs"
```

Read by eye, not by regex: every `Addressables.Release(` argument. Asset-based release resolves one handle from a result→handle map, cannot unwind an `Acquire`, logs-and-does-nothing for objects Addressables never produced, and breaks under pooling/instancing — so a non-handle argument is a finding on its own.

Editor/tooling steps: Addressables **Groups** window → confirm the Play Mode Script (ownership work needs a non-AssetDatabase play mode — on 1.x **Simulate Groups** may suffice; on 2.x+ that tier does not exist, so use **Use Existing Build** ([addressables-runtime.md](addressables-runtime.md) §8); memory/timing claims need **Use Existing Build** — and the Profiler module itself is documented as unusable otherwise: "The Profiler module doesn't support the Play Mode Scripts **Use Asset Database (Fastest)**. The content must be built and using **Use Existing Build** based Play Mode Scripts."); Addressables **Profiler module** → Handles / Status / Source / "Assets not loaded" at an idle point — "Basic Profiler usage supported from Unity 2021 or newer. To view detailed Profiler information 2022.2 or newer is required", the **Unity Profiling Core API** package must be installed (Package Manager, "or though the Addressables preferences window when enabling **Debug Build Layout**"), and the exact preference path is "go to the Editor preferences, select Addressables preferences, then enable **Debug Build Layout**" [1.21 / 2.7 Profiler module pages]; **Memory Profiler** snapshot diff across N loops on device. Full setup in [profiling.md](profiling.md). Symptom-first triage (pink objects, ghost UI, monotonic memory) is in [pitfalls.md](pitfalls.md); the review write-up template is in [review-checklist.md](review-checklist.md).

---

## 9. Version scopes that change the ownership answer

Probe the project's versions before answering anything below — procedure in [sources.md](sources.md). Never say "latest".

| Fact | Scope | Ownership consequence |
|---|---|---|
| No cancel API on `AsyncOperationHandle` | Addressables 1.x through 5.0 | cancellation is always a decision about the waiter and the reference count, never about the work |
| `AsyncOperationHandle.ReferenceCount` public | **4.0.0+** (internal before) | refcount assertions in code are possible only on 4.0+; otherwise use the Profiler module's Handles column |
| `await handle`, `ToAwaitable(ct)`, `ToAwaitable(MonoBehaviour)` | **Addressables 4.0.0+** (unchanged through 5.0.0) | the awaitable *takes sole ownership*: it releases the caller's reference on cancel **and on failure**, and — because its token registration is never disposed — on a cancel that arrives *after success* too. Incompatible with a registry that also holds that handle; do not also release manually. A bare `await handle` in a UniTask codebase binds to this from 4.0 on, not to UniTask ([unitask.md](unitask.md) §7.3, [pitfalls.md](pitfalls.md) A9) |
| `SceneReleaseMode` on `LoadSceneAsync` | **2.0+**; the identifier is absent from mirror source at 1.28.2 and **1.29.0** (the last 1.x line) and present at 2.0.3 | who releases a scene handle is version-dependent; see [addressables-runtime.md](addressables-runtime.md) |
| `AssetReference.OperationHandle` public | **1.14.2+** — changelog "Made the AsyncOperationHandle in AssetReference public." is under 1.14.2, and the property is on the @1.14 API page but not the @1.13 one | before that, code cannot inspect or re-acquire the reference an `AssetReference` cached |
| `AsyncOperationHandle.IsWaitingForCompletion` | a **static** flag, `public` 1.20.0 → 3.1.0, **removed at 4.0.0**, and never assigned on Unity 2021.1+ (`#if !UNITY_2021_1_OR_NEWER`) | not usable as a "someone is sync-waiting" signal on any modern combination; do not build ownership diagnostics on it |
| `autoReleaseWhenCanceled` parameter | **UniTask 2.5.2+**; spelled `autoReleaseWhenCancelled` in **2.5.2 only**; absent **≤ 2.5.1** | on ≤2.5.1 there is no release-on-cancel at all — register the handle before awaiting, always |
| `autoReleaseWhenCanceled` ignored when the token is already cancelled (issue #684) | UniTask **2.5.2 → 2.5.11** and master (issue closed *not planned*; unfixed) | cancel storms (fast UI navigation) leak unless the code pre-checks the token *and* keeps a `finally`/registry |
| Pooled-awaiter stale `Completed` subscription after a cancelled Addressables await (issue #649) | UniTask **2.5.2 → 2.5.11** and master (issue closed *not planned*; unfixed) | never cancel the handle await itself: **land-then-check** for owned loads, **owned-preempt** where the wait must stop ([async-patterns.md](async-patterns.md) §3.2); the shared-load path (§5) is the second of those |
| `destroyCancellationToken`, `Application.exitCancellationToken` | **Unity 2022.2+** | below that, `this.GetCancellationTokenOnDestroy()` (which for GameObjects adds a hidden trigger component) |
| `UnityEngine.Pool` (`ObjectPool<T>`) | **Unity 2021.1+** | otherwise a hand-rolled pool, with the same ordering rules |
| Addressables Profiler module | Unity **2021+**, detailed **2022.2+**; 1.x projects use the Event Viewer (needs **Send Profiler Events** + a new content build) | how you prove a leak differs by version |

---

## 10. Unverified

Not unverified any more: repeated `LoadAssetAsync` calls on one address **do** share a single operation. "If you call `LoadAssetAsync` three times with the same address, you will get three different instances of an `AsyncOperationHandle` struct back, all referencing the same underlying operation. That operation has a ref-count of three for the corresponding Asset." [verified verbatim on the @1.14 and @1.17 `MemoryManagement.html` pages; the restructured 2.x `memory-assets.html` dropped it, so cite 1.x].

> Unverified: whether that sharing extends to **concurrent, still-pending** loads of the same key, as opposed to a second load issued after the first completed. No fetched page addresses two concurrently pending requests. Verify for your version by loading the same key twice in one frame under **Use Existing Build** and reading the Handles column in the Addressables Profiler module.

> Unverified: what happens to in-flight loads and downloads when a mobile app is backgrounded (row 11 of the interrogation). The research notes cover editor play-mode exit and quit, not OS backgrounding. The only documented lever that actually aborts a transfer is the group's `Timeout`/`BundleTimeout` (the sole `webRequest.Abort()` path in the bundle provider). Verify with a device network trace across a background/foreground cycle before promising any behaviour.

Resolved (was unverified): `ObjectPool<T>`'s `defaultCapacity` does **not** pre-instantiate. The constructor ScriptReference says it is "the starting capacity of the stack-like structure the pool uses for internal storage" and adds "Note that this does not mean this number of instances are created at construction: they're created individually on each call to `Get`, which invokes `createFunc`." Warm up explicitly (§6).

> Unverified: the default value of `maxSize` on the `ObjectPool<T>` constructor. The ScriptReference constructor page lists no default values for any parameter. Pass it explicitly rather than relying on a remembered number; if you need the value, read `Runtime/Export/Pool/ObjectPool.cs` in the Unity C# reference source for your editor version.

> Unverified: exact scope-disposal semantics of VContainer / Zenject child scopes (whether disposal awaits `IAsyncDisposable`, and the ordering of token cancellation against `IDisposable` disposal). Describe the pattern — child scope owns an `IDisposable` registry; disposing the scope disposes it — and confirm against the container's own documentation before relying on ordering.
