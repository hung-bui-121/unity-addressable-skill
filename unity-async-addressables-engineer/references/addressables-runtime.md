# Addressables runtime API and handle mechanics

**Read this when** you need to know what an Addressables call actually does to reference counts and memory: which member of `AsyncOperationHandle` is safe to touch after a release, what `LoadAssetsAsync` owns, whether `InstantiateAsync` or `LoadAssetAsync + Object.Instantiate` fits a spawn pattern, what `ReleaseInstance` returns and when it silently fails, what `DownloadDependenciesAsync` guarantees and what it does not, and why an editor repro of a refcount bug proves nothing. This file is the mechanics of the API. Ownership *design* (services, leases, scopes, game-level refcounts, pooling policy) lives in [asset-ownership.md](asset-ownership.md); download/CDN *strategy* lives in [remote-content.md](remote-content.md); UniTask awaiter internals live in [unitask.md](unitask.md).

## Contents

- [0. Probe the version first](#0-probe-the-version-first)
- [1. AsyncOperationHandle as an ownership token](#1-asyncoperationhandle-as-an-ownership-token)
- [2. Reference counting mechanics](#2-reference-counting-mechanics)
- [3. Keys, labels, AssetReference, locations](#3-keys-labels-assetreference-locations)
- [4. Load vs Instantiate](#4-load-vs-instantiate)
- [5. Scenes](#5-scenes)
- [6. Download and catalog API surface](#6-download-and-catalog-api-surface)
- [7. The five stages people conflate](#7-the-five-stages-people-conflate)
- [8. Editor Play Mode Scripts: what each one hides](#8-editor-play-mode-scripts-what-each-one-hides)
- [9. Review questions and detection recipes](#9-review-questions-and-detection-recipes)

---

## 0. Probe the version first

Five Addressables major lines are in the field, and they answer ownership questions differently: doc lines exist for 1.x up to 1.28/1.29, 2.x up to 2.9/2.11, plus 3.1, 4.0 and 5.0. The newest release when this file was last checked (2026-12) is **5.0.0**; it changes no public API relative to 4.2.0, so every "4.0+" below also describes 5.0. Package `package.json` reports `"unity": "2019.4"` at Addressables 1.21.21, `"2021.3"` at 1.29.0 and `"6000.0"` at 2.11.x, 4.0.1 and 5.0.0.

Four behavioural forks matter most in this file:

| Fork | Versions | Consequence for review |
|---|---|---|
| `SceneReleaseMode` on `LoadSceneAsync` | **2.0+** only; the identifier does not occur anywhere in `Runtime/Addressables.cs` or `SceneInstance.cs` at 1.28.2 or **1.29.0** (the last 1.x line) and occurs 9 times at 2.0.3 | scene-handle lifetime is configurable on 2.x, hard-wired on 1.x |
| `AsyncOperationHandle.ReferenceCount` public read-only | **4.0.0+**. On the handle it is `internal int ReferenceCount` at 1.19.19 / 1.21.21 / 2.7.6 / 2.9.1 / 2.11.1 / 3.1.0 (mirror source). Do not confuse it with `AsyncOperationBase.ReferenceCount`, a *different* member that is `protected internal` and appears in the 1.20.0 changelog's **protected** API list — protected on the operation base is still not public on the handle | on ≤3.x you cannot assert refcounts in code — use the Profiler module |
| `await handle`, `GetAwaiter()`, `ToAwaitable(CancellationToken)`, `ToAwaitable(MonoBehaviour)` | **4.0.0+** | on ≤3.x the awaiting story is UniTask's or a coroutine's. On 4.0+ the handle's *instance* `GetAwaiter()` outranks UniTask's extension, so an unchanged `await handle` silently switches to Unity's `Awaitable` — which releases the caller's reference on failure and throws `AsyncOperationHandleException` ([unitask.md](unitask.md) §7.3, [pitfalls.md](pitfalls.md) AS9) |
| `WebRequestOverride` / `MaxConcurrentWebRequests` default 3 | **1.19.4+** / **1.20.0+** (setting added 1.14.2) | affects what "parallel download" can even mean |

Never answer a version-sensitive question with "latest". Run the version-probe procedure in [sources.md](sources.md) (read `Packages/manifest.json`, or `Window > Package Manager`) before asserting any row above.

---

## 1. AsyncOperationHandle as an ownership token

`AsyncOperationHandle<TObject>` and `AsyncOperationHandle` are **structs** (`struct AsyncOperationHandle<TObject> : IEnumerator, IEquatable<...>` over `AsyncOperationBase<TObject> m_InternalOp; int m_Version; string m_LocationName;`). Copying a handle copies a key to the lock; it does **not** copy ownership and does **not** add a reference. Treat the handle as *the receipt for one reference*, and keep exactly one copy of that receipt per lease.

### Member surface a reviewer must recognise

| Member | What it actually is | Reviewer reading | Safe on a released handle? |
|---|---|---|---|
| `IsValid()` | `m_InternalOp != null && m_InternalOp.Version == m_Version` — a *version check against a pooled operation*, not a null check on an asset | the only cheap "is my receipt still mine" test | **Yes** (returns false) |
| `IsDone` | `!IsValid() \|\| InternalOp.IsDone` | **lies**: a released handle reports `true`. Any `while (!IsDone)` loop treats *released* as *finished* | Yes, misleadingly |
| `Status` | `AsyncOperationStatus` (`None`/`Succeeded`/`Failed`), whose own doc comments are "the operation is still in progress" / "the operation succeeded" / "the operation failed" | `None` means still running, so `Status == None` is the not-yet-finished test — but it **throws on a released handle**, unlike `IsDone`, so guard with `IsValid()` first | **No — throws** |
| `Result` | the loaded object(s) | reading it after release is a bug, not a `default` | **No — throws** |
| `OperationException` | "null unless Status is failed" | the failure detail; also logged independently by `ResourceManager.ExceptionHandler` | **No — throws** |
| `PercentComplete` | "evenly weighted between all sub-operations" | **not** bytes. A 1 MB and a 400 MB bundle each count 50% | **No — throws** |
| `GetDownloadStatus()` | `DownloadStatus { DownloadedBytes, TotalBytes, IsDone, Percent }`. The actual expression is `Percent => (TotalBytes > 0) ? ((float)DownloadedBytes / (float)TotalBytes) : (IsDone ? 1.0f : 0f)`, so **`TotalBytes == 0` yields `0` until `IsDone` is true and `1` from then on** — a fully-cached cohort reads **0** for the whole operation and then jumps straight to 1 the moment it completes. (The @2.7 API page's "If TotalBytes == 0, 1 is returned" omits the `IsDone` gate; the `IsDone` field comment is the accurate one: it "is used to determine if the computed Percent should be 0 or 1 when TotalBytes is 0.") | the correct download UX source, but a fully-cached preload reads 0% until the operation reports done — do not build "0 bytes ⇒ bar is full on frame 1" on it | **No — throws** (routes through `InternalOp`) |
| `Completed` / `CompletedTypeless` | deferred event: "if this is assigned on a completed operation, the callback is deferred until the LateUpdate of the current frame" | "the callback never fired because it was already done" is **not** a real failure mode; "it fired a frame later than assumed" is | n/a |
| `Destroyed` | fires when the operation is destroyed (refcount hit 0) | the only event that means *memory is actually going away* | n/a |
| `Task` | lazily created `TaskCompletionSource` constructed with `TaskCreationOptions.RunContinuationsAsynchronously` (since **1.18.4**; read in package source at 1.21.21 and mirror source 2.7.6); "The `AsyncOperationHandle.Task` property isn't available on the WebGL platform, which doesn't support multitasking" [that sentence is on the Operations page through @2.1; the restructured @2.7 page drops it, so cite @2.1 for the wording] | continuation is **not guaranteed on the main thread** — the core reason production code wraps handles in UniTask | **No — throws** |
| `GetDependencies(List<AsyncOperationHandle>)` | dependency operations | useful for diagnostics dumps | **No — throws** |
| `Release()` | `InternalOp.DecrementReferenceCount(); m_InternalOp = null;` | nulls **only this copy** | **No — throws** (this is how double release surfaces) |
| `ReleaseHandleOnCompletion()` | on 1.x–3.x the whole body is `Completed += op => op.Release();`. **[4.0.0+]** it additionally calls `InternalOp.MarkReleaseOnCompletionRegistered()` first, which is what lets 4.0's `Awaitable` driver see that the reference is already owned by a release-on-completion listener. Related 4.0.x defect: unsubscribing from the **non-generic** handle's `Completed` did not remove the callback (fixed **4.1.0**) | a footgun on *load* operations: releases the asset the instant the load finishes | n/a |
| `WaitForCompletion()` | synchronous completion | see the caveat list below | Guarded |
| `implicit operator AsyncOperationHandle` | typed → untyped | documented: "This does not increment the reference count." A stored untyped copy is a second key, not a second lease | n/a |
| `Convert<T>()` | untyped → typed; declared **only on the non-generic `AsyncOperationHandle`**. "Converts handle to be typed.  This does not increment the reference count." | "A runtime exception happens if you try to cast a non-generic handle to a generic handle of a wrong type" — so the converted handle is another key to the same lease, not a second lease | n/a |
| `Acquire()` | **`internal`** on the handle | the public path is `Addressables.ResourceManager.Acquire(...)` | n/a |
| `ReferenceCount` | public read-only, "Returns 0 if the handle is not valid" | **[Addressables 4.0.0+ only]** the only in-code refcount assertion | Yes (returns 0) |
| `AsyncOperationHandle.IsWaitingForCompletion` | a **`static`** flag on the *non-generic* handle, not a per-handle property. `internal static bool` at 1.19.19; **`public static bool` with an `internal set` from 1.20.0 through 3.1.0; removed outright at 4.0.0** (present 1.21.21 / 2.3.16 / 2.7.6 / 3.1.0, gone 4.0.0 / 4.0.1 / 5.0.0). Both the field and every assignment sit inside `#if !UNITY_2021_1_OR_NEWER`, so on Unity 2021.1+ it is compiled out / never set | do **not** reach for it to detect re-entrant sync waits: it does not exist on Unity 2021.1+ builds of 1.x–3.x, and does not exist at all on 4.0+. The 1.20.0 CHANGELOG line "Made the following API public: AsyncOperationHandle.IsWaitingForCompletion" is what makes it look usable; it is not. It is also absent from the 1.21 / 2.7 / 4.0 API member pages. The re-entrancy signal that does exist is the `ResourceManager.Update` throw below | n/a |

[member list and quoted descriptions: Addressables 2.7 / 4.0 API pages; struct bodies verified in the package source mirror `needle-mirror/com.unity.addressables` — a mirror, not a Unity repository]

### The invalid-handle rules

Every throwing member above routes through one getter:

```csharp
internal AsyncOperationBase<TObject> InternalOp
{
    get
    {
        if (m_InternalOp == null || m_InternalOp.Version != m_Version)
            throw new Exception("Attempting to use an invalid operation handle");
        return m_InternalOp;
    }
}
```

Four consequences to enforce in review:

1. It throws a **bare `System.Exception`**, not `InvalidOperationException`. Never review-approve `catch (InvalidOperationException)` as the guard. [verified in the mirror at 1.21.21 and 4.0.1]
2. **After `Release()` the handle is invalid and reading `Result` is a bug.** The correct guard on any path that can run after a release — cancellation continuation, `OnDestroy`, a pooled object's callback — is `if (!handle.IsValid()) return;`.
3. **`Release()` itself throws on a second call**, because it goes through `InternalOp`. `Addressables.Release(handle)` has no `IsValid()` guard on that path. By contrast `Addressables.Release<TObject>(TObject obj)` and `ReleaseInstance(null)` only *log*. So "blind release is harmless" is false for handles and merely noisy for objects.
4. **A struct copy is not invalidated by someone else's `Release()`** unless the refcount reached zero (which bumps `m_Version`). Two copies of a handle whose refcount is 2 both report `IsValid()` and both can be released — a silent double-decrement of a reference another consumer still needs.

`IncrementReferenceCount` throws once the operation is destroyed: `"Cannot increment reference count on operation {0} because it has already been destroyed"`. **Acquire before hand-off, never after** — an `Acquire()` racing a final `Release()` throws rather than resurrecting the asset.

### Cancellation, as a runtime-API fact

There is **no cancellation API on `AsyncOperationHandle` in any shipped version, 1.x through 5.0** (verified against the 4.0 API member list, mirror source at 1.21.21, 1.29.0, 2.11.1, 3.1.0, 4.0.1, and package source at 2.11.2 and 5.0.0). The runtime mechanics that follow:

- `AsyncOperationBase` starts at `m_referenceCount = 1` and `Start()` takes an extra self-reference (`IncrementReferenceCount(); // keep a reference until the operation completes`). **You therefore cannot destroy an in-flight operation by releasing your handle.**
- Releasing in flight is the documented substitute: *"You can't cancel `Addressables.LoadAssetsAsync` once started. However, releasing the handle before it has finished decrements the handle reference count and automatically releases it when the load is complete."* [verbatim in package docs @1.13–@1.21 and @2.0–@2.6; the sentence is absent from the restructured page at @2.11/@4.0 — the mechanism is still source-verified at 4.0.1, but do not cite the sentence against 2.7+ docs]
- The HTTP download is **not** aborted. The only `webRequest.Abort()` on the bundle load path is the group `Timeout`/`BundleTimeout` path. A "we cancel the download to save bandwidth" claim is false; the bytes are still fetched. The only genuine stop-the-transfer levers are the group timeout and chunking the download so there is a boundary at which you decline to start the next chunk.

Everything about *which* UniTask flag releases what (`autoReleaseWhenCanceled`, `cancelImmediately`, the already-cancelled-token leak, the pooled-awaiter cross-talk) is in [unitask.md](unitask.md) and [async-patterns.md](async-patterns.md). The runtime-side rule this file enforces: **register the handle with its owner on the line after creation, before the first `await`**, so ownership never depends on a continuation running.

```csharp
// Ownership: `scope` owns the handle from creation. The await can be dropped at play-mode exit,
// or fail, or resume after the request was cancelled — the scope still holds the only receipt and
// releases at teardown. Await shape: land-then-check (async-patterns.md §3.2).
// Full owner implementation: ../templates/AssetScope.cs
public static async UniTask<T> LoadOwnedAsync<T>(string key, AssetScope scope, CancellationToken ct)
    where T : UnityEngine.Object
{
    ct.ThrowIfCancellationRequested();                       // never create a handle for an already-dead request
    AsyncOperationHandle<T> handle = Addressables.LoadAssetAsync<T>(key);
    scope.Track(handle);                                     // owner recorded BEFORE any await
    T asset;
    try
    {
        asset = await handle.ToUniTask();                    // not cancelled: the operation cannot be stopped anyway
    }
    catch
    {
        scope.Release(handle);                               // failed operations still hold a reference
        throw;                                               // "Unity releases any assets that it loaded during a failed operation"
    }
    ct.ThrowIfCancellationRequested();                       // cancelled while loading: the scope keeps the receipt
    return asset;                                            // and releases it at teardown
}
```

`WaitForCompletion()` was added in **1.17.4-preview** ("Added WaitForCompletion() on AsyncOperationHandles. This allows async operation to be executed synchronously", changelog 2021-01-27) and is present at 1.20 / 1.21 / 2.7 / 4.0. It is the wrong tool at runtime. The documented caveats, in the words the docs actually use:

- "All active asset load operations are completed when `WaitForCompletion` is called on any asset load operation" — unconditional, not "may".
- "Avoid calling `WaitForCompletion` on operations that can take a significant amount of time, such as those that must download data. Calling `WaitForCompletion` can cause frame hitches and interrupt UI responsiveness." @2.7 adds: "Don't call `WaitForCompletion` on an operation that's going to fetch and download a remote `AssetBundle`."
- "WebGL doesn't support `WaitForCompletion`" — "Because WebGL is single-threaded, the tight loop blocks the web request and the operation is never allowed to finish."
- Scene *load*: "Calling `WaitForCompletion` on an operation returned from `Addressables.LoadSceneAsync` doesn't completely load the scene, even if `activateOnLoad` is set to `true`" — "the scene activation must be done asynchronously."
- Scene *unload*: "Unity can't unload a scene synchronously. Calling `WaitForCompletion` on a scene unload doesn't unload the scene or any assets."
- **Successive scene loads with `WaitForCompletion` on the second can deadlock**; the documented fix is "either load successive scenes asynchronously, or add a delay between scene load requests."
- Do not call it during `Awake` while the scene is not yet fully loaded — it "can block the main thread and prevent other asynchronous operations … from completing."
- On **Unity 2020.1 or earlier**, "Unity also waits for all other pending asynchronous operations to finish" [this sentence lives on the *Operations* page @1.20, not on the Synchronous page; it is absent from the @1.20/@1.21/@2.7 Synchronous pages].

`ResourceManager.Update` additionally throws `"Reentering the Update method is not allowed.  This can happen when calling WaitForCompletion on an operation while inside of a callback."` (two spaces after the first period — verbatim in source). Accept `WaitForCompletion` only in editor tooling, tests, and build scripts.

---

## 2. Reference counting mechanics

Documented rule: loading increments, releasing decrements, and "when the reference count of an Addressable returns to zero, it can be unloaded" — "mirror every call to a load method with a call to a release method." [Addressables 2.7 `memory-assets.html`; same rule back through 1.x `MemoryManagement.html`]

### Operation → refcount effect → who must release

| Call | Handles returned | Refcount effect | Who must release | Trap |
|---|---|---|---|---|
| `LoadAssetAsync<T>(key)` | 1 typed | +1 on the asset and its dependency bundles | whoever stored the handle | a label passed as `key` silently loads "only the first asset found" |
| `LoadAssetsAsync<T>(...)` | **1** handle owning **all** results (`AsyncOperationHandle<IList<T>>`; 8 overloads at 2.7) | +1 per loaded asset, all under one handle | one release frees the whole set | **no per-element release exists.** The overloads without the parameter pass **`releaseDependenciesOnFailure: true`** (mirror 4.0.1 `Addressables.cs`; 1.11.2 CHANGELOG "By default, the new parameter is true"), so the **default is atomic**: on failure "the entire operation fails. The operation releases any assets and dependencies it had already loaded", and `Result` is **null** — null-check `Result` before enumerating it or the `foreach` itself throws `NullReferenceException`. Pass `releaseDependenciesOnFailure: false` and the operation instead succeeds partially — "the `Result` instance contains an `IList` with entries for failed locations as null and successful loads as valid `TObject`" — so **every element needs a null check**, and note the parameter's position differs by overload (`(string key, bool releaseDependenciesOnFailure, Action<TObject> callback = null)` vs `(object key, Action<TObject> callback, bool releaseDependenciesOnFailure)`) |
| `LoadResourceLocationsAsync(...)` | 1 (`IList<IResourceLocation>`) | operation-level; always succeeds, empty list on miss | release per the mirror-every-load rule | the only safe existence probe |
| `LoadSceneAsync(...)` | 1 (`SceneInstance`) | +1 on the scene and its dependencies | scene handle owner; `UnloadSceneAsync` defaults `autoReleaseHandle: true` | releasing at refcount 0 unloads the scene **[1.15.1+]** |
| `InstantiateAsync(..., trackHandle: true)` | 1 **unique** operation per call | +1 per **instance**: "calling InstantiateAsync three times on the same address results in all dependent assets having a ref-count of three" | `ReleaseInstance(go)` or the per-instance handle | every pooled object carries its own handle |
| `InstantiateAsync(..., trackHandle: false)` | 1 | +1, but **no instance→handle map entry** | you, via the stored handle only | `ReleaseInstance(go)` returns `false` **silently** |
| `LoadAssetAsync<T>` + `Object.Instantiate` | 1 | **+1 total, regardless of instance count** | the single handle's owner | releasing early: instances "lose their subassets despite remaining as GameObjects" |
| `DownloadDependenciesAsync(...)` | 1 untyped, `autoReleaseHandle` **defaults to `false`** | keeps the downloaded bundles referenced | you — "the returned handle must be released before Assets can be be loaded from the downloaded bundles" (sic; this sentence is on the **API page** for `DownloadDependenciesAsync` from **2.1.0**, not in the manual and not in 1.x docs — cite it with that scope) | a retained download handle is a classic "peak memory doubled after we added a preload step" |
| `GetDownloadSizeAsync(key)` | 1 (`long`) — **no `autoReleaseHandle` overload** | operation-level | you, always | forgetting it is a slow drip across a long session |
| `LoadContentCatalogAsync(...)` | 1 (`IResourceLocator`); `autoReleaseHandle` overload exists | operation-level | you (or the auto-release overload) | see the unverified note below |
| `InitializeAsync()` / `(bool autoReleaseHandle)` | 1 (`IResourceLocator`) — **shared**: while initialization is in flight every caller gets the same handle and no reference is added (pitfalls.md OW12) | operation-level | auto-release, or you if you passed `false` **and** your call is the one that started initialization | documented reason for `false`: "To access the handle in a coroutine or Task-based function, pass `false` to the `InitializeAsync(bool)` overload of this function. Otherwise, the Addressables system releases the `AsyncOperationHandle<TObject>` object before control returns to your code." |
| `CheckForCatalogUpdates(bool autoReleaseHandle = true)` | 1 (`List<string>`) | operation-level | auto by default | Addressables releases the *previous* check itself when the next one starts, if that handle is still valid — so never release a check that has not landed (pitfalls.md OW12) |
| `UpdateCatalogs(...)` | 1 (`List<IResourceLocator>`), `autoReleaseHandle = true` | operation-level | auto by default | documented to block all other Addressables requests while it runs; not enforced in package source 1.21.21 / 2.11.2 / 5.0.0 ([remote-content.md](remote-content.md) §3.4) — sequence it yourself |
| `CleanBundleCache(...)` | 1 (`bool`) | operation-level | you — release it "to reduce the reference and allow catalog to be uncached for updating" | only bundles loaded through `UnityWebRequest` are in that cache |
| `ClearDependencyCacheAsync(key)` — `void` family | **none** | n/a | nothing to release, nothing to await | fire-and-forget: no completion, no error |
| `ClearDependencyCacheAsync(key, bool autoReleaseHandle)` | 1 (`bool`) | operation-level | per the flag | use this family whenever a re-download follows |
| `ResourceManager.Acquire<T>(handle)` `[1.22.2+ / 2.2.2+]` | **a new handle** ("This handle must also be released") | +1 | the acquirer, separately | the non-generic `void Acquire(AsyncOperationHandle)` exists on every version and still increments — keep your own copy. On 1.21.x and earlier it is the *only* overload: `var h2 = rm.Acquire(h);` is a compile error there (CS0029, compile-checked against 1.21.21) |

> Unverified: whether the `IList<IResourceLocation>` returned by `LoadResourceLocationsAsync` (and the locator returned by `LoadContentCatalogAsync`) remains *usable as a load key* after its handle is released. Partial source evidence at 2.7.6: `LoadResourceLocationKeyOp.Execute` completes with a plain `new List<IResourceLocation>()` it allocated itself, and the `IResourceLocation` objects come from the locators held in `Addressables.ResourceLocators` rather than from the operation — so the C# objects do not dangle when the op is destroyed. What is *not* established is whether the providers still accept them. Verify empirically on your version: release the handle, then `LoadAssetAsync<T>(retainedLocation)` and check `Status`; or read `AddressablesImpl.LoadResourceLocationsAsync` / `LoadAssetAsync(IResourceLocation)` under `Library/PackageCache/com.unity.addressables@*/Runtime/AddressablesImpl.cs`.

Repeated loads of one key **share one operation**, and the 1.x memory manual states it outright rather than implying it: *"If you call `LoadAssetAsync` three times with the same address, you will get three different instances of an `AsyncOperationHandle` struct back, all referencing the same underlying operation. That operation has a ref-count of three for the corresponding Asset."* [verbatim @1.14 and @1.17 `MemoryManagement.html`; the restructured 2.x `memory-assets.html` no longer carries the sentence, so cite the 1.x page and re-check on 2.x/4.x if a design leans on it]. Contrast with the sentence that immediately follows it there: *"Calling `InstantiateAsync` three times on the same address results in all dependent assets having a ref-count of three. Unlike calling `LoadAssetAsync` three times, however, each `InstantiateAsync` call returns an `AsyncOperationHandle` pointing to a unique operation."* The review consequence of sharing: an over-decrement is not confined to your lease — it steals a reference another consumer still holds.

> Unverified: whether that sharing also de-duplicates two *concurrently pending* loads of the same key, as opposed to a second load issued after the first completed. No fetched page addresses the pending case. Measure before designing around it: load the same key twice in one frame under **Use Existing Build** and read the Addressables Profiler module's **Handles** column.

> Unverified: refcount arithmetic for sub-object loads (a sprite from an atlas, a mesh from a model, `SubObjectName` on `AssetReference`). Check the `Sprite Land` sample in `Unity-Technologies/Addressables-Sample`, or count Handles in the Profiler module before/after.

### `Release(object)` is not `Release(handle)`

`Addressables.Release<TObject>(TObject obj)` is a dictionary lookup:

```csharp
// AddressablesImpl: registration happens on completion
if (m_resultToHandle.TryAdd(handle.Result, handle))
    handle.Destroyed += m_OnHandleDestroyedAction;
// Release<TObject>(TObject obj): TryGetValue → handle.Release(), else
// LogError("Addressables.Release was called on an object that Addressables was not previously aware of.  Thus nothing is being released");
```

Three review consequences: (a) it releases **one** reference on **one** handle and cannot unwind an `Acquire()`; (b) `TryAdd` keeps only the **first** handle per result object, so if two operations produce the same result object the second is unreachable through this path; (c) releasing something Addressables never produced logs an error and does nothing. Prefer `Release(handle)` in production code; treat `Release(object)` as a convenience for the trivial one-load-one-object case.

### Bundle-level refcounting: when memory actually goes away

| Fact | Source scope | Review consequence |
|---|---|---|
| "When you load an asset from an AssetBundle, the AssetBundle's reference count increases and when you release the asset, the AssetBundle reference count decreases." | 2.7 **`memory-assets.html`** (this sentence is *not* on `memory-assetbundles.html` — that page is about TypeTree/overhead trade-offs) | asset refcounts are not the unit of memory |
| "When an AssetBundle's reference count returns to zero, that means none of the assets contained in the AssetBundle are in use. Unity then unloads the AssetBundle and all the assets contained in it from memory." | 2.7 `memory-assets.html` | one retained asset pins the whole bundle |
| "You can load an AssetBundle, or its partial contents, but you can't unload part of an AssetBundle." | verified at **1.28 `memory-assets.html`**; not found on the 2.7 `memory-assets.html` / `memory-assetbundles.html` pages, so cite 1.28 for the wording | over-broad bundles are a **packing** defect, not a code defect → [bundle-packing.md](bundle-packing.md) |
| "Unity doesn't unload released assets from memory immediately, because the memory that an asset uses isn't freed until the AssetBundle it belongs to is also unloaded." | 1.22 `MemoryManagement.html`, and again at 1.28 `memory-assets.html` | a leaked release is invisible in a short play session |
| Addressables unloads with `m_AssetBundle.UnloadAsync(true)` — `unloadAllLoadedObjects: true` | mirror source 2.7.6, `Runtime/ResourceManager/ResourceProviders/AssetBundleProvider.cs` (the call site, plus the XML comment "Releases the asset bundle via AssetBundle.Unload(true).") | released objects are eventually **destroyed**, not merely GC-eligible |
| Loading an Addressable asset also loads the AssetBundles its dependencies live in. The worked example on the page is "BundleA contains Addressable assets RootAsset1 and RootAsset2. RootAsset2 references DependencyAsset3, which is in BundleB." — so requesting `RootAsset1` can still pull BundleB in | 2.7 `memory-assetbundles.html` (example verified verbatim; the one-line summary is a paraphrase, not a quote) | a refcount review that ignores bundle topology mis-predicts peak memory |
| "Asset churn happens if you release an object that's the last item in an AssetBundle, and then immediately reload either that asset or another asset in the bundle." [1.22 `MemoryManagement.html`] — hence "keep assets for as long as possible before unloading them" [1.28 `memory-assets.html`] | 1.22 / 1.28 | the official justification for scope/lease ownership over per-call load/release |

**Why a released asset can still appear to work, and why that is not evidence.** The reference is gone but the bundle's count is still non-zero, so the objects remain in memory and every code path that touches them succeeds. When the bundle's count finally reaches zero — typically at the next scene transition — `UnloadAsync(true)` destroys them, and a cached C# reference becomes a destroyed `UnityEngine.Object`: it compares `== null` and throws on member access. The failure therefore appears far from the defect, in a different scene, often only on the second or third loop.

Distinguish the three levels explicitly in any review write-up:

- **Hypothesis**: "this `LoadAssetAsync` leaks a reference because no release site pairs with it."
- **Measurement**: Addressables Profiler module, at a known-idle point (back at the main menu after one gameplay loop): the **Handles** count for the asset ("Number of Addressables handles that actively hold onto the content") should be 0; the gameplay bundles should be absent or `Released`; "Assets not loaded" ("assets that are within a loaded AssetBundle, but not actively loaded") should not show large resident content you never requested. Repeat after N loops to separate a leak from a one-shot. On **[4.0.0+]** you can additionally assert `handle.ReferenceCount` in code; on 1.x–3.x you cannot.
- **Conclusion**: only after the counts move. "It still works" and "no errors in the log" are both consistent with a leak.

Detail: the release path on **failure** differs. In `AsyncOperationBase.Complete`, the failed branch calls `ReleaseDependencies()` **only if `releaseDependenciesOnFailure` is true**, removes the op from the operation cache, and registers a deferred completion callback *without* the extra ref-count bump the success path uses — so the callback runs one deferred `LateUpdate` later. Release failed handles too: "Unity releases any assets that it loaded during a failed operation, but releasing the handle still clears the handle's instance data", and "If an operation is unsuccessful, it's best practice to still release the operation handle." A `try/finally` that releases only on success leaks the operation object.

---

## 3. Keys, labels, AssetReference, locations

| Key type | Accepted by | Behaviour worth flagging |
|---|---|---|
| address `string` | everything taking `object key` / `string key` | scattered string literals are untraceable; centralise per [asset-ownership.md](asset-ownership.md) |
| label `string` | same overloads — **no type distinction at the API** | with `LoadAssetAsync`, "if the key resolves to more than one asset, only the first asset found is loaded" — chosen by catalog order, so it can change between builds. Silent wrong-asset bug |
| `AssetReference` / `AssetReferenceT<T>` | passable as `object key`, plus its own methods | see the internal-handle trap below |
| `IResourceLocation` | `LoadAssetAsync`, `LoadAssetsAsync`, `InstantiateAsync`, `LoadSceneAsync`, `DownloadDependenciesAsync` | "An intermediate object containing asset load information and dependencies"; members `InternalId`, `ProviderId`, `Dependencies`, `DependencyHashCode`, `HasDependencies`, `Data`, `PrimaryKey`, `ResourceType` |
| `IEnumerable` of keys + `MergeMode` | `LoadAssetsAsync`, `LoadResourceLocationsAsync`, `DownloadDependenciesAsync`, `GetDownloadSizeAsync` | see MergeMode |

`Addressables.MergeMode`: `None` — "Use to indicate that no merge should occur. The first set of results will be used."; `UseFirst` — "Use to indicate that the merge should take the first set of results."; `Union` — "the merge should take the union of the results."; `Intersection` — "the merge should take the intersection of the results." `None` and `UseFirst` are not merely similar: the enum declares `None = 0` and `UseFirst = 0`, the *same* underlying value, and its doc comment reads "UseFirst (or None) takes the results from the first key". They are indistinguishable at runtime. [descriptions: Addressables 2.7 API; numeric values: mirror source 2.7.6 `Runtime/Addressables.cs`]

**What an empty `Intersection` actually does depends on the call, and this matters.** In `AddressablesImpl.GetResourceLocations(keys, type, merge, out locations)`, a key that resolves to nothing under `Intersection` sets `locations = null` and returns `false` (the source comment is literally "if entries for a key are not found, the intersection is empty"). From there:

- `LoadAssetsAsync(keys, callback, mode, …)` returns a **failed** operation carrying `InvalidKeyException(keys, type, mode, …)` — which is why `InvalidKeyException` has a `MergeMode` property at all. It is *not* silent, and `ResourceManager.ExceptionHandler` logs it as well.
- `LoadResourceLocationsAsync(keys, mode, type)` is the silent one: its op ignores the `false` return, substitutes `new List<IResourceLocation>()` and completes **successfully with an empty list**. This is the path where a typo'd label produces no exception and no log — so a probe built on `LoadResourceLocationsAsync` must check `Result.Count`, not just `Status`.

Missing keys: `LoadAssetAsync` fails with `InvalidKeyException` (`Key`, `Type`, `MergeMode` properties). `LoadResourceLocationsAsync` is the existence probe: "The operation always completes successfully and the operation handle's `Result` object always contains a valid IList instance. If no assets matched the specified keys, the list in `Result` is empty." A `try { await LoadAssetAsync } catch (InvalidKeyException)` used as an existence check starts a real load operation, pollutes the log (Addressables installs `LogException` as the `ResourceManager.ExceptionHandler` during init, so the failure is logged *and* thrown), and masks genuine load failures. No fetched source quantifies the cost difference, so do not claim a multiplier — the structural argument is enough. Auditing what a shipped build can load: enumerate `Addressables.ResourceLocators` → `IResourceLocator.Keys` / `AllLocations`.

### The `AssetReference` internal-handle trap

`AssetReference` caches exactly **one** handle in a field and refuses to load twice:

```csharp
public virtual AsyncOperationHandle<TObject> LoadAssetAsync<TObject>()
{
    AsyncOperationHandle<TObject> result = default(AsyncOperationHandle<TObject>);
    if (m_Operation.IsValid())
        Debug.LogError("Attempting to load AssetReference that has already been loaded...");
    else { result = Addressables.LoadAssetAsync<TObject>(RuntimeKey); OperationHandle = result; }
    return result;
}
```

- Documented remark: "This cannot be used a second time until the first load is released. If you wish to call load multiple times on an AssetReference, use `Addressables.LoadAssetAsync<TObject>(object)` and pass your AssetReference in as the key."
- The second call **returns `default(AsyncOperationHandle<TObject>)`** — an invalid handle — so awaiting it or reading `.Result` throws `"Attempting to use an invalid operation handle"`.
- `IsValid()` / `IsDone` / `Asset` are proxies for that one cached handle. `Asset` "is only set after the AsyncOperationHandle returned from LoadAssetAsync completes. **It will not be set if only InstantiateAsync is called.** It will be set to null if release is called."
- `AssetReference.InstantiateAsync` forwards to `Addressables.InstantiateAsync(RuntimeKey, …, trackHandle: true)` and does **not** populate the cached handle. So after instantiating, `reference.IsValid()` is still `false` and `ReleaseAsset()` just warns `"Cannot release a null or unloaded asset."` Instances must go through `Addressables.ReleaseInstance(go)`.
- `AssetReference.OperationHandle` is public from **[1.14.2+]**, not later: the changelog entry "Made the AsyncOperationHandle in AssetReference public." is under **1.14.2**, and the property is listed on the @1.14 `AssetReference` API page but absent from the @1.13 one. Its documented meaning: "The AsyncOperationHandle currently being used by the AssetReference."

Review rule: an `AssetReference` field on a **shared** ScriptableObject or config asset is a shared single-slot handle. The first consumer's `ReleaseAsset()` invalidates it for everyone, and a component that loads in `OnEnable` breaks on the second enable. Fix: pass the reference as a key to `Addressables.LoadAssetAsync<T>(...)` so each call owns its own handle, or funnel through a service keyed by `RuntimeKey`.

---

## 4. Load vs Instantiate

### Decision table

| | `LoadAssetAsync<GameObject>` + `Object.Instantiate` (+ pool) | `InstantiateAsync(trackHandle: true)` | `InstantiateAsync(trackHandle: false)` |
|---|---|---|---|
| Who owns the prefab handle | **you** — one handle for N instances | Addressables, one operation **per instance** | you, one handle per instance |
| Who owns the instance | you (`Object.Destroy`) | Addressables (`ReleaseInstance` destroys it) | you (destroy **and** release the handle) |
| Refcount per spawn | **0** — "+1 total regardless of instance count" | +1 per call | +1 per call |
| Cleanup call | `Object.Destroy(go)` per instance, one `Release(handle)` at the end | `Addressables.ReleaseInstance(go)` | `Object.Destroy(go)` **and** `Release(handle)` |
| `ReleaseInstance(go)` works? | no — returns `false` (Addressables never made it) | yes | **no** — documented: returns false for instances "created with `trackHandle==false`" |
| Repeated-spawn cost | one operation, then plain engine instantiate | "Addressables.InstantiateAsync has some associated overhead" per call, plus one live operation object per instance | same overhead plus manual bookkeeping |
| Dominant failure mode | releasing the handle while instances live → "those instances lose their subassets despite remaining as GameObjects" (present but pink/invisible) | `Object.Destroy` on the instance orphans the reference until the scene the instance belonged to unloads: `ResourceManager.CleanupSceneInstances(scene)` then decrements every tracked instance op whose `Result` is already `null` **and** whose recorded scene matches (mirror source 2.7.6). Reparent the instance into another scene or `DontDestroyOnLoad` it — or never unload that scene — and the leak is permanent. `m_resultToHandle` is also keyed on the now-destroyed object, so `ReleaseInstance(go)` can no longer find it | `ReleaseInstance` silently returns `false`; leak with no log |
| Fits | pooling, N instances of one prefab, one auditable ownership point | low spawn counts, irregular lifetimes: a UI popup, a boss, a cutscene prop | rare — only when you deliberately own both halves |

`InstantiateAsync` overloads (6, all returning `AsyncOperationHandle<GameObject>`) take `IResourceLocation` or `object key`, plus `(Transform parent, bool instantiateInWorldSpace)`, `(Vector3, Quaternion, Transform)`, or `InstantiationParameters`, and end with `bool trackHandle = true` — "If true, Addressables will track this request to allow it to be released via the result object." Tracking is wired **on completion** (`handle.CompletedTypeless += m_OnHandleCompleteAction`), not at call time.

**Instantiation itself is synchronous**: "the instantation itself is synchronous. The asynchronous aspect of this API comes from all the loading-related activity" [1.14]. `InstantiateAsync` on already-loaded content still spends its whole cost on the main thread in one frame. It does not spread a batch spawn across frames, so it buys you the bookkeeping without buying the frame budget.

### `ReleaseInstance` semantics

```csharp
public static bool ReleaseInstance(GameObject instance)                        // meaningful bool
public static bool ReleaseInstance(AsyncOperationHandle handle)                 // ALWAYS true
public static bool ReleaseInstance(AsyncOperationHandle<GameObject> handle)     // ALWAYS true
```

The handle overloads are literally `handle.Release(); return true;` — identical to `Addressables.Release(handle)`, so checking their bool is meaningless. The `GameObject` overload warns and returns `false` for `null`, and returns `false` **with no log** when the instance is not in `m_resultToHandle`. Documented, in full: "If you call `Addressables.ReleaseInstance` on an instance that was not created using the Addressables API, or was created with `trackHandle==false`, the system detects that and returns false to indicate that the method was unable to release the specified instance. **The instance will not be destroyed in this case.**" And, for the same reason: "If you set `trackHandle` to `false`, you can only call `Addressables.ReleaseInstance` with the handle, not with the actual GameObject." A bare `Addressables.ReleaseInstance(go);` statement therefore has no failure signal at all *and* silently leaves the GameObject alive — flag it and require `if (!Addressables.ReleaseInstance(go)) { /* log with key + context, then Destroy and release the owning handle */ }`. That is exactly the idiom the official sample uses: `if (!Addressables.ReleaseInstance(gameObject)) Destroy(gameObject);` in `Basic/Basic AssetReference/Assets/Scripts/SelfDestruct.cs`.

`ReleaseInstance` **destroys** the GameObject as well as releasing the reference ("Releases and destroys an object that was created via Addressables.InstantiateAsync." — the XML summary on all three overloads; the destroy happens in `InstanceProvider.ReleaseInstance`, which uses `Object.Destroy` while playing and `Object.DestroyImmediate` otherwise). Both orderings of "release then destroy" and "destroy then release" are wrong: the first double-destroys, the second hands `ReleaseInstance` a destroyed reference that misses the map lookup.

### Load-once-retain-pool, with its cost

For high-frequency spawns the official recommendation is explicit: "if you need to instantiate the same objects hundreds of times per frame, consider loading via the Addressables API, then instantiating through other methods … call Addressables.LoadAssetAsync, then save the result and call GameObject.Instantiate() for that result" [1.14/1.17, carried into 2.x guidance]. The cost is stated in the same doc line: "releasing load handles prematurely risks unloading data needed by active instances."

So the recommendation is conditional, not absolute: **retain one handle for the pool's lifetime, and accept that the prefab's bundle (and every dependency bundle it drags in) stays resident for that lifetime** — a scene or a battle, not a frame. That is the trade: resident memory for the scope's duration, in exchange for zero per-spawn refcount traffic and no per-instance operation objects. It is the wrong trade when the prefab is huge, spawned once, and the scope is long — then `InstantiateAsync` per instance, released per instance, keeps peak memory lower.

Release in `OnDisable`/`Return` is forbidden. Pooled despawn is not a lifetime end, and releasing there produces the documented churn pattern (release → immediate reload from the same bundle → unload/reload cycle).

Ownership model, teardown order and the `ResourceManager.Acquire` variant: [asset-ownership.md](asset-ownership.md) §6; working implementation: [../templates/PrefabPool.cs](../templates/PrefabPool.cs).

---

## 5. Scenes

There are **8 `LoadSceneAsync` overloads** at 2.7 (four keyed by `object key`, four by `IResourceLocation`), and the documented relationship is: "The `loadMode`, `activateOnLoad`, and `priority` parameters correspond to parameters used in Unity's `SceneManager.LoadSceneAsync` method." The verified signature defaults are `loadMode = LoadSceneMode.Single`, `activateOnLoad = true` ("If false, the scene will load but not activate (for background loading)."), `priority = 100` ("Async operation priority for scene loading."), and — **[Addressables 2.0+ only]** — `releaseMode = SceneReleaseMode.ReleaseSceneWhenSceneUnloaded`. `LoadSceneParameters` overloads exist as an alternative to `loadMode` and also carry the 2D/3D physics mode. Note that the `SceneReleaseMode` overloads take it as a **required** parameter in a different position, so a call written against one overload will not silently pick up the other's defaults.

| Concern | Mechanics | Review action |
|---|---|---|
| `activateOnLoad: false` | Addressables: "Setting the `activateOnLoad` parameter to false blocks the `AsyncOperation` queue, including the loading of any other Addressable assets, until you activate the scene" — you unblock it by calling `SceneInstance.ActivateAsync()`. Engine: with `allowSceneActivation == false`, "Unity stops AsyncOperation.progress at 0.9", "AsyncOperation.isDone remains false", "While AsyncOperation.isDone is false, the AsyncOperation queue is stalled", and a subsequent `SceneManager.UnloadSceneAsync` is not started until activation | a loading screen that preloads a scene *and* loads UI assets concurrently stalls its own progress bar. Finish all other async work **before** the deferred scene load |
| `SceneInstance` | `Scene` property + `ActivateAsync()`, which returns a plain `UnityEngine.AsyncOperation` ("the scene loading AsyncOperation provided by the engine") | it is **not** refcounted and must not be released |
| `UnloadSceneAsync` | 5 overloads, `autoReleaseHandle` **defaults to `true`** (unlike `DownloadDependenciesAsync`). "The scene must have been activated to be unloaded." | a cancellation path that abandons a preloaded-but-unactivated scene leaks it **and** keeps the AsyncOperation queue stalled |
| Releasing a scene handle | unloads the scene when the refcount hits zero — a **fix**, not original behaviour: 1.15.1 "added unload scene to Release if ref count goes to zero" | on <1.15.1 do not reason about release-unloads-scene |
| `SceneReleaseMode` **[2.0+]** | enum summary "How to release the Addressable scene"; `ReleaseSceneWhenSceneUnloaded` ("Release the scene handle when the scene is unloaded") is the parameter default, vs `OnlyReleaseSceneOnHandleRelease` ("Do not release the scene handle on scene unload. Requires manual call to Release in order to ensure AssetBundle is unloaded properly"). Absent from mirror source at 1.28.2 and 1.29.0; present at 2.0.3. The runtime check is `SceneInstance.ReleaseSceneOnSceneUnloaded` inside `AddressablesImpl.OnSceneUnloaded` | `OnlyReleaseSceneOnHandleRelease` fits repeated load/unload of the same scene where you want its bundle resident; the documented cost is that forgetting the release *is* the leak |
| `LoadSceneMode.Single` | "If you load a scene with `LoadSceneMode.Single`, the Unity runtime unloads the current scene and calls `Resources.UnloadUnusedAssets`." | it can unload things you meant to keep, and the documented remedy is specific: "keep a reference to the scene load operation handle until you want to unload the scene manually. To do this, use `ResourceManager.Acquire` on the load operation handle" — plus the explicit warning that "Conventional methods of preserving the assets such as `Object.DontDestroyOnLoad` or `HideFlags.DontUnloadUnusedAsset` don't work." It is also **not** a garbage collector for Addressables: content with a non-zero refcount survives, so "Single mode will clean up the leak" is false |
| Additive scenes | each additively loaded scene is its own handle; unloading it destroys its GameObjects | see the handle-ownership note below |
| Non-Addressable scene referencing Addressable assets | "when a scene isn't addressable, any addressable assets placed directly in the hierarchy become implicit dependencies, duplicated in the built-in scene data" | a non-Addressable bootstrap scene with direct `GameObject`/`Material` fields ships those assets twice, and the duplicate is outside the refcount system entirely, so patching the Addressable copy does not update it. Confirm with a Build Layout Report → [bundle-packing.md](bundle-packing.md) |

**Handles held by objects inside the scene.** Unloading a scene destroys its GameObjects and runs their `OnDestroy`. If the *only* copy of a handle lives in a field on one of those components and its `OnDestroy` does not release, the reference becomes unreachable — the struct copy dies with the object while the operation's count stays raised. (Inference from the struct-copy and version-bump mechanics above, not a doc quote; it is exactly the shape the notes' global-static-dictionary and OnDisable/OnDestroy traps describe.) Two orderings also bite: releasing the scene handle before its objects' `OnDestroy` releases mean the scene's own bundle may unload while component cleanup is still running, and a component releasing an asset in `OnDisable` releases on every pooling deactivation. Bind handle lifetime to a scene-level scope object that is torn down explicitly after the scene unload completes, not to individual components; see [asset-ownership.md](asset-ownership.md).

> Unverified: what a *cancelled* scene-load await leaves behind (scene loaded? activated? handle recoverable?) and how `SceneReleaseMode` interacts with it. Not established in source. Verify empirically per version: cancel between `LoadSceneAsync` and activation, then check `SceneManager.sceneCount` and the Addressables Profiler module's scene entry.

---

## 6. Download and catalog API surface

Strategy (what to download, when, from where, cache and rollback policy) is [remote-content.md](remote-content.md). This is the API contract only.

| API | Guarantees | Explicitly does **not** | Release rule |
|---|---|---|---|
| `InitializeAsync()` / `(bool autoReleaseHandle)` → `AsyncOperationHandle<IResourceLocator>` | "The Addressables system initializes itself at runtime the first time you call an Addressables API function"; calling it explicitly lets you verify success before the first load | guarantee nothing about remote catalogs being current, or about content being downloaded | "To access the handle in a coroutine or Task-based function, pass `false` to the `InitializeAsync(bool)` overload of this function. Otherwise, the Addressables system releases the `AsyncOperationHandle<TObject>` object before control returns to your code." — then you release |
| `GetDownloadSizeAsync(object\|string\|IEnumerable)` → `AsyncOperationHandle<long>` | required download size in **bytes**, "dependencies included"; cache-aware — "Cached assets require no download and thus their download size will be 0" | mean anything about bundles being *loaded*, assets being *loaded*, or shaders being warm. 0 means *on disk* | **no `autoReleaseHandle` overload exists** — you must release |
| `DownloadDependenciesAsync(key\|locations\|keys+MergeMode, bool autoReleaseHandle = false)` → `AsyncOperationHandle` | bundles fetched into the cache so "the dependencies of assets you plan to load in performance-critical sections of code are downloaded and available beforehand" | load any asset; instantiate anything; warm any shader | **`autoReleaseHandle` defaults to `false`.** "The returned handle must be released before Assets can be be loaded from the downloaded bundles." A held handle keeps those bundles referenced — the usual cause of "peak memory doubled after we added a preload step" |
| `ClearDependencyCacheAsync(key)` (**`void`** family, 4 overloads) | clears cached bundles for that key | give you a handle, a completion signal, or an error | nothing to release — and nothing to await, so an immediate re-download races the clear |
| `ClearDependencyCacheAsync(key, bool autoReleaseHandle)` → `AsyncOperationHandle<bool>` | same, awaitable | clear *all* bundles — "For clearing all bundles, use methods from the `UnityEngine.Caching` class" | per the flag |
| `CleanBundleCache(IEnumerable<string> catalogsIds = null)` → `AsyncOperationHandle<bool>` | removes "any AssetBundles that are no longer referenced in the bundle cache"; `null` preserves entries for all currently loaded catalogs | touch bundles outside the UnityWebRequest cache — "Only AssetBundles loaded through UnityWebRequest are cached", so local bundles loaded with `AssetBundle.LoadFromFileAsync` are not there at all | release it "to reduce the reference and allow catalog to be uncached for updating" |
| `CheckForCatalogUpdates(bool autoReleaseHandle = true)` → `AsyncOperationHandle<List<string>>` | "the list of catalog ids that have an available update" | apply anything | auto by default |
| `UpdateCatalogs(catalogs, autoReleaseHandle)` / `(bool autoCleanBundleCache, catalogs, autoReleaseHandle)` → `AsyncOperationHandle<List<IResourceLocator>>` | swaps in new locators; `autoCleanBundleCache` "removes any nonreferenced bundles in the cache" | run concurrently with anything — **"When you call the UpdateCatalog function, all other Addressable requests are blocked until the operation is finished."** | auto by default |
| `LoadContentCatalogAsync(catalogPath, providerSuffix)` / `(catalogPath, bool autoReleaseHandle, providerSuffix)` → `AsyncOperationHandle<IResourceLocator>` | adds an extra catalog (DLC, per-environment); `providerSuffix` "if not null or empty, will be appended to all provider ids loaded from this data" | download the bundles that catalog references | per the overload |
| **`AddressableAssetSettings.MaxConcurrentWebRequests`** — *not* a `ResourceManager` member; there is no `ResourceManager.MaxConcurrentWebRequests` at 2.7.6 **[setting added 1.14.2; default set to 3 in 1.20.0]** | the editor-side property is documented as "The maximum number of concurrent web requests.  This value will be clamped from 1 to 1024." The Groups-window guidance is "To reach the best download speeds, set this value between 2 and 4." The runtime knob behind it is `public static void WebRequestQueue.SetMaxConcurrentRequests(int maxRequests)` with `internal static int s_MaxRequest = 3` | make parallel loads into parallel HTTP. `WebRequestQueue.QueueRequest` / `WaitForRequestToBeActive` (public) plus `DequeueRequest` (internal) inside the bundle provider means 50 parallel loads produce a **queue plus 50 live operation objects**, not 50 sockets | n/a (a build-time settings value plus a runtime static) |
| `ResourceManager.WebRequestOverride` (`Action<UnityWebRequest>`) **[1.19.4+]** | "override the web request options before being sent … add custom request headers or query strings … **This affects all downloads through Addressables including catalog files and asset bundles**" (e.g. an Authorization header for a private CCD bucket) | apply to a subset — it is global | n/a |
| `ResourceManager.InternalIdTransformFunc` (`Func<IResourceLocation, string>`) | rewrites internal ids before providers use them | apply retroactively — "You must assign the function before the relevant operation starts, otherwise the default URL is used" | n/a |
| `ResourceManager.ExceptionHandler` | "called whenever an IAsyncOperation.OperationException is set to a non-null value" | replace per-call handling; note Addressables installs its own `LogException` during init, so a failure is *both* logged and thrown — a `catch { }` hides only one channel | n/a |

`Addressables.RuntimePath` returns `BuildPath` under `UNITY_EDITOR` and `PlayerBuildDataPath` otherwise — the mechanical reason editor runs pass while a device build 404s.

```csharp
// Ownership: this method owns both handles and releases both; nothing escapes.
// Progress: GetDownloadStatus().Percent is bytes-based; PercentComplete is not.
// Full gate with storage/connectivity checks and consent: ../templates/PreloadGate.cs
public static async UniTask<long> PreloadAsync(object key, IProgress<float> progress, CancellationToken ct)
{
    var sizeHandle = Addressables.GetDownloadSizeAsync(key);      // no autoRelease overload exists
    long bytes;
    // owned-preempt (async-patterns.md §3.2): the finally owns the handle, so the wait may be abandoned.
    try { bytes = await sizeHandle.ToUniTask().AttachExternalCancellation(ct); }
    finally { if (sizeHandle.IsValid()) Addressables.Release(sizeHandle); }

    if (bytes == 0) return 0;                                     // cached ON DISK only — stages 2-5 still pending

    var download = Addressables.DownloadDependenciesAsync(key, autoReleaseHandle: false);
    try
    {
        await download.ToUniTask(progress: progress).AttachExternalCancellation(ct);
    }
    finally
    {
        // Must release before loading assets from these bundles, and on cancel/failure too.
        if (download.IsValid()) Addressables.Release(download);
    }
    return bytes;
}
```

Two traps this shape avoids: passing `autoReleaseHandle: true` and then also releasing (double release throws), and passing `autoReleaseHandle: true` and awaiting the **untyped** handle — if the operation self-released before the await, UniTask's untyped `ToUniTask` sees an invalid handle and completes as **success even for a failed download**. Details and version scope in [unitask.md](unitask.md).

Labels double as download cohorts: "Assign the same label (e.g. 'preload') to multiple assets, then use that label as the key to pre-download all related bundles and their dependencies." That makes label design a packing and patching decision, not just a query decision — [bundle-packing.md](bundle-packing.md), [content-update.md](content-update.md).

**It *can* be changed at runtime**, and this was previously recorded here as unverified — the setter exists: `Runtime/ResourceManager/ResourceProviders/WebRequestQueue.cs` at 2.7.6 declares `public static class WebRequestQueue` with `public static void SetMaxConcurrentRequests(int maxRequests)` over `internal static int s_MaxRequest = 3`, and `WebRequestQueue.SetMaxConcurrentWebRequests()` appears in the 1.20.0 changelog's new-public-API list (the shipped method name at 2.7.6 is `SetMaxConcurrentRequests`, so check the spelling against your version's source). The `AddressableAssetSettings.MaxConcurrentWebRequests` property is the build-time seed for it, clamped 1–1024.

> Unverified: whether calling `SetMaxConcurrentRequests` *mid-flight* re-balances already-queued requests or only affects subsequently queued ones. Read `WebRequestQueue.SetMaxConcurrentRequests` / `BeginWebRequest` in `Library/PackageCache/com.unity.addressables@*/Runtime/ResourceManager/ResourceProviders/WebRequestQueue.cs` for your version before relying on a mid-download change.

---

## 7. The five stages people conflate

| Stage | Completed by | Evidence it completed | Memory it costs | Still missing afterwards |
|---|---|---|---|---|
| 1. **Download bundle** | `DownloadDependenciesAsync`, or a load that hits an uncached remote bundle | `GetDownloadSizeAsync(key) == 0`; CDN log entry; `GetDownloadStatus().TotalBytes == DownloadedBytes` | disk only (UnityWebRequest cache) | the bundle is not open, no asset exists in memory |
| 2. **Load bundle** | implicitly, on the first asset load from that bundle | Addressables Profiler module lists the AssetBundle; its refcount ≥1 | bundle header + type trees + **every dependency bundle** the asset drags in | the specific assets are not deserialized |
| 3. **Load asset** | `LoadAssetAsync` / `LoadAssetsAsync` / scene load | handle `Status == Succeeded`; Profiler **Handles** ≥1 for the asset | texture/mesh/audio/serialized data appears here | no GameObject exists; nothing on the GPU |
| 4. **Instantiate** | `Object.Instantiate` or `InstantiateAsync` — **synchronous either way** | the GameObject exists; `Awake`/`OnEnable` ran ("Unity invokes `MonoBehaviour` methods like `Start()`, `OnEnable()`, and `OnDisable()` on the new instance") | components, transforms, per-instance copies | shaders not compiled/warmed, textures not uploaded, audio not decompressed |
| 5. **Warm-up** | your own code: shader variant warm-up, a throwaway render, audio pre-roll, IL2CPP/JIT first-pass | first-frame frame-time returns to budget in a device profile | GPU-side and codec-side residency | nothing — but Addressables does **none** of stage 5 for you |

Review rule: a loading state machine must name which stage each step completes. `if (size == 0) EnterGameplay();` skips only stage 1. Conversely `DownloadDependenciesAsync` completing does not mean assets are instantiated, resident in every runtime representation, decompressed, or that gameplay init is done. Stage-5 measurement belongs to [profiling.md](profiling.md).

---

## 8. Editor Play Mode Scripts: what each one hides

Official descriptions [quoted from the 1.15 / 1.16 `AddressableAssetsDevelopmentCycle.html`]. **There are three modes on 1.x but only two on 2.x+**: the @2.7 Groups-window reference documents only "Use Asset Database" and "Use Existing Build", and `Editor/Build/DataBuilders` at mirror tag 2.7.6 contains only the BuildScriptBase / FastMode / PackedMode / PackedPlayMode builders — no `BuildScriptVirtualMode.cs` (also absent at 2.3.16 / 3.1.0 / 4.0.x; present at 1.21.21). Confirm which entries your own Editor's **Play Mode Script** dropdown actually offers before reasoning about a mode:

- **Use Asset Database** — `BuildScriptFastMode`. Labelled **"Use Asset Database (faster)"** in the 1.15/1.16 manual; the @2.7 Groups-window page prints the label with **no parenthetical**, and the **"(Fastest)"** wording comes from the 2.x Profiler-module page rather than the Groups-window reference — so read the string off the Groups window rather than trusting any of those quotes. "loads Assets directly through the Asset database for quick iteration with **no analysis or AssetBundle creation**."
- **Simulate Groups (advanced)** **[Addressables 1.x only]** — `BuildScriptVirtualMode`. "analyzes content for layout and dependencies **without creating AssetBundles**. Assets load from the Asset database though the `ResourceManager`, **as if** they were loaded through bundles."
- **Use Existing Build (requires built groups)** — "most closely matches a deployed application build, but it requires you to build the data as a separate step" (`Build > New Build > Default Build Script`, or `AddressableAssetSettings.BuildPlayerContent()`).

Mapping (inference from those descriptions plus the mechanics in §2 — reason from it, do not quote it as doc text):

| Mode | Hides | Reveals | Can it reproduce a refcount/memory bug? |
|---|---|---|---|
| Use Asset Database | bundle-level refcounts, bundle load order, dependency-bundle bloat, remote paths/CDN errors, catalog problems, download size, CRC/cache issues, serialization differences | nothing about content architecture | **No.** No bundle is ever created, so no bundle ever unloads: "asset went null after release" is structurally unreproducible and refcount leaks are essentially invisible |
| Simulate Groups **[Addressables 1.x only]** | real bundle serialization, real download, real cache, real remote paths, real loaded-bundle memory footprint | which group/bundle an asset would come from, simulated layout and dependency graph; routes through `ResourceManager`, so operation/handle lifetimes and refcounts behave much closer to the real thing | Partly — good for layout and dependency reasoning during iteration, not for memory numbers |
| Use Existing Build | only that a **stale** content build silently tests yesterday's content | real bundles, real catalogs, real local/remote paths, real cache | **Yes** — the only mode where "released asset now destroyed", "remote catalog 404", "bundle CRC mismatch" and "content update broke the old player" appear |

On 2.x+ there are two tiers, not three, so every ownership/refcount claim must be made under **Use Existing Build**.

**Review rule:** any ownership or memory conclusion requires **Use Existing Build** with a *fresh* content build, and ideally a device build (`Addressables.RuntimePath` differs between editor and player). When a report says "this refcount bug cannot be reproduced" or "verified fixed", the first question is which play mode script was used; the second is when the content was last built. CI that only runs Fast Mode proves nothing about ownership.

---

## 9. Review questions and detection recipes

### Questions to ask about the codebase

1. Which Addressables line is this project on (1.x / 2.x / 3.x / 4.x / 5.x), and which Unity version? Every §0 row depends on it.
2. For each load call site: who stores the handle, and where is the matching release? Is the handle registered with its owner *before* the first `await`?
3. Are handles ever copied into more than one field/collection (including via the implicit typed→untyped conversion)? If yes, which copy is the lease?
4. Is any `Release(object)` used where `Release(handle)` was available? Is `Acquire` used anywhere, and are its extra releases accounted?
5. For instances: `InstantiateAsync` or `Load` + `Object.Instantiate`? Is the prefab handle's lifetime a strict superset of every instance's lifetime? Is any `Object.Destroy` applied to an `InstantiateAsync` result?
6. Is release ever in `OnDisable` on a pooled prefab (churn) or only in `OnDestroy` (misses additive scene-unload ordering)?
7. Are labels ever passed to `LoadAssetAsync` (silently loads the first match)? Is `releaseDependenciesOnFailure: false` used without null-checking every element?
8. Is `DownloadDependenciesAsync` released before assets are loaded from those bundles? Is `GetDownloadSizeAsync` released at all?
9. Is `UpdateCatalogs`/`CheckForCatalogUpdates` ever called while gameplay is live (blocks all Addressables requests)?
10. Is `activateOnLoad: false` used, and is any other async work in flight between load and `ActivateAsync`? Can a cancel path abandon an unactivated scene (unremovable, queue stalled)?
11. Does any code treat `IsDone` as "finished" (it is `true` for released handles) or `AssetReference.IsValid()` as "loaded" (false after `InstantiateAsync`)?
12. Which play mode script and which content build produced the evidence behind any "it works" / "it's fixed" claim?

### Detection greps

```bash
# Every load/own site (start the pairing audit here)
rg -n "Addressables\.(LoadAssetAsync|LoadAssetsAsync|InstantiateAsync|LoadSceneAsync|DownloadDependenciesAsync|GetDownloadSizeAsync|LoadResourceLocationsAsync|LoadContentCatalogAsync|InitializeAsync)" --glob '*.cs'
# Every release site — compare counts per file/class, not per repo
rg -n "Addressables\.(Release|ReleaseInstance)|\.ReleaseAsset\(\)|ReleaseHandleOnCompletion" --glob '*.cs'

# Discarded handle: awaited straight into a variable, no handle stored
rg -n "await\s+Addressables\.(Load|Instantiate)\w*Async" --glob '*.cs'
# Object-release instead of handle-release
rg -n "Addressables\.Release\((?!.*[Hh]andle)" -P --glob '*.cs'
# Bare ReleaseInstance with the bool ignored
rg -n "^\s*Addressables\.ReleaseInstance\(" --glob '*.cs'
# Destroy applied to Addressables-created instances (inspect provenance of the argument)
rg -n "(Object\.)?Destroy(Immediate)?\(" --glob '*.cs' -C2 | rg -n "Instantiate"

# Instantiate/pool smells
rg -n "trackHandle\s*:\s*false" --glob '*.cs'
rg -n "InstantiateAsync" --glob '*.cs' -C3 | rg -n "for\s*\(|foreach|Update\(\)|Spawn|CreateFunc|Pool"

# Ownership-state misuse
rg -n "\.IsDone" --glob '*.cs'                      # true for released handles
rg -n "static\s+.*(Dictionary|List)<[^>]*AsyncOperationHandle" --glob '*.cs'
rg -n "\.OperationHandle|AssetReference\w*\s+\w+\s*;" --glob '*.cs'

# Download / catalog
rg -n "autoReleaseHandle\s*:\s*true" --glob '*.cs'
rg -n "ClearDependencyCacheAsync\([^,)]*\)\s*;" --glob '*.cs'   # the void, un-awaitable family
rg -n "PercentComplete" --glob '*.cs'                            # should be GetDownloadStatus().Percent for downloads
rg -n "UpdateCatalogs|CheckForCatalogUpdates" --glob '*.cs'

# Sync / scene hazards
rg -n "WaitForCompletion\(\)" --glob '*.cs'
rg -n "activateOnLoad\s*:\s*false|allowSceneActivation" --glob '*.cs'
rg -n "await\s+\w+\.Task\b|Task\.WhenAll\(" --glob '*.cs'        # handle.Task: off-main-thread continuation, no WebGL

# Key hygiene
rg -n "releaseDependenciesOnFailure\s*:\s*false" --glob '*.cs'
rg -n "catch\s*\(\s*InvalidKeyException" --glob '*.cs'           # existence check by exception
rg -n "MergeMode\.(Intersection|Union)" --glob '*.cs'
```

**Pairing procedure.** Greps produce two sets, not a verdict. For each key/asset, walk: load site → the field or collection that stores the handle → every path that can reach the release → whether that path runs on failure, on cancellation, and on scene unload. Then confirm with measurement, in this order:

1. **Addressables Profiler module** at a known-idle point: **Handles** ("Number of Addressables handles that actively hold onto the content") should be 0 for gameplay content; **Status** should be `Released` or the bundle absent; toggle **Assets not loaded** to expose over-broad bundles. Repeat after N loops.
2. **Memory Profiler snapshot diff** across one full loop — bundle objects must return to baseline.
3. On **[4.0.0+]** only, `handle.ReferenceCount` assertions in dev builds. On 1.x–3.x this property does not exist; do not write code that pretends it does.

Full checklists and the review output template: [review-checklist.md](review-checklist.md). Symptom-first lookup ("prefabs are pink after returning from a level", "peak memory doubled after we added a preload"): [pitfalls.md](pitfalls.md).
