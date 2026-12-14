# Pitfalls — symptom-driven anti-pattern catalog

> **Read this when** you have a *symptom* ("memory keeps growing", "pink objects after a level change", "the patch is 800 MB") or a
> suspicious code shape and want the known failure modes fast. Triage only: smell → mechanism → what the team observes → detection →
> fix. No theory; every entry links to the sibling file that owns the mechanism. Version-sensitive entries carry a scope — probe the
> project's pins first ([sources.md](sources.md) §3). Review checklists and the write-up shape: [review-checklist.md](review-checklist.md).

**Contents** · [Symptom index](#symptom-index) · [Async and exceptions AS1–AS9](#async-and-exceptions) · [Cancellation CN1–CN8](#cancellation) ·
[Ownership and release OW1–OW12](#ownership-and-release) · [Instantiate and pooling IN1–IN5](#instantiate-and-pooling) ·
[Concurrency CC1–CC3](#concurrency) · [Packing PK1–PK6](#packing) · [Remote and patch RM1–RM8](#remote-and-patch) ·
[Testing and verification VF1–VF3](#testing-and-verification)

Entry IDs are a two-letter category plus a number (`AS4`, `CN4`, `OW2`). They are deliberately not single letters: `P1`–`P3` are this skill's *severities* ([review-checklist.md](review-checklist.md) §5), and `A1`–`A3` / `I1`–`I6` are the invariants of [async-patterns.md](async-patterns.md) and [asset-ownership.md](asset-ownership.md). Cite a pitfall as `pitfalls.md CN4`.

Three facts every entry leans on, stated once:

- **Addressables has no cancel API** in any shipped line (member list verified at 1.21.21, 1.29.0, 2.11.x, 3.1.0, 4.0.1, 5.0.0). Cancelling an await stops the waiter; the load, its dependency graph and its HTTP transfer run to completion. [Addressables 1.x–5.0]
- **The handle exists before the first `await`.** Between `Addressables.LoadAssetAsync(...)` returning and the handle being registered with an owner there must be no `await` and no throwing path.
- **Release is not free memory.** Memory returns when the containing AssetBundle's refcount hits zero; the bundle then unloads with `unloadAllLoadedObjects: true`, so released objects are *destroyed*, later, far from the defect.

---

## Symptom index

| What the team reports | Start at |
|---|---|
| Memory grows across scene/screen cycles, never comes down | OW1, OW4, CN1, CN2, IN1, PK1 |
| OOM only on the low-spec device | OW4, PK1, PK3, CC2 |
| Pink / mesh-less objects after a transition | OW2, OW3, IN4, IN5 |
| `MissingReferenceException` after an await | AS1, CN3, PK1 |
| `"Attempting to use an invalid operation handle"` | OW2, CN3, OW11, RM4; after a boot timeout/retry: OW12; right after an upgrade to Addressables 4.x/5.x: AS9 |
| Intermittently the *previous* screen's asset appears | CN4, AS3 |
| Feature silently does nothing; no error visible to QA | AS2, AS5, AS6, OW8 |
| Hitch on **every** screen open, not just the first | IN5, PK1 |
| Multi-second freeze or hard hang (incl. WebGL) | AS7, AS8, RM2 |
| Loading bar hits 100%, then gameplay stutters | RM5, CC2 |
| "We parallelised it and it got no faster" | CC1, CC2, CC3 |
| Build got *bigger* after splitting groups | PK6, PK4 |
| Patch huge for a small content change | PK3, RM7, RM3 |
| Live update does nothing / serves stale content | RM2, RM3, RM6 |
| Works in the editor, fails in QA/device builds | VF1, VF2, VF3 |

---

## Async and exceptions

### AS1 — Never use `async void` for an asset load
**Smell** `async void LoadAndShow()`, `async void OnEnable()`, `AddListener(async () => …)`.
**Why it is wrong** No completion to await, so no join point at teardown and no caller that can cancel; the exception escapes to Unity's `SynchronizationContext` and never reaches `UniTaskScheduler.UnobservedTaskException`, so a crash reporter hooked there misses it. [UniTask 2.x]
**Symptom in a build** Bare unhandled-exception logs with no correlation to a screen; loads landing after the owner is gone (`MissingReferenceException`, UI that populates after being closed); refcounts stuck non-zero.
**Detect** `rg -n "async void" --glob "*.cs"` — only message signatures Unity itself invokes are defensible, and their bodies should delegate with a token.
**Fix** `async UniTask` when a caller joins; `async UniTaskVoid` + `.Forget(handler)` for genuine fire-and-forget; `UniTask.Action`/`UniTask.UnityAction` for delegate-shaped callbacks.
**See** [unitask.md](unitask.md) §5 · [async-patterns.md](async-patterns.md) §4

### AS2 — Never accept `.Forget()` without naming where the exception lands
**Smell** `LoadStuffAsync().Forget();` with no handler and no global sink.
**Why it is wrong** `Forget()` publishes to `UniTaskScheduler.PublishUnobservedTaskException`, which by default only writes a log at `LogType.Exception`; `PropagateOperationCanceledException` is `false`, so **cancellation is silent**. [UniTask 2.5.x, source-verified]
**Symptom in a build** A network failure is indistinguishable from "still loading"; cancellations that were real bugs never surface; QA files "the icon just doesn't appear".
**Detect** `rg -n "\.Forget\(\s*\)"` then `rg -n "UnobservedTaskException|PropagateOperationCanceledException"` — zero hits for the second is a systemic finding, not a per-site one.
**Fix** `Forget(ex => log.Error(...))`, or one project-wide sink routed to telemetry that names the key and scope; `PropagateOperationCanceledException = true` in dev builds. A forgotten body that owns a handle also needs a `finally`.
**See** [unitask.md](unitask.md) §5 · [async-patterns.md](async-patterns.md) §4

### AS3 — Never store a bare `UniTask<T>` and await it twice
**Smell** `Dictionary<string, UniTask<GameObject>> _inFlight;` or `await t; … await t;`
**Why it is wrong** A `UniTask` is single-consumption. The second await throws `InvalidOperationException("Token version is not matched, can not await twice or get Status after await.")` — or, if the pooled source was recycled and the version matches again, silently resolves against an unrelated operation. [UniTask 2.x]
**Symptom in a build** Intermittent wrong-asset bugs and token-mismatch exceptions under load; load-order dependent, unreproducible in isolation.
**Detect** `rg -n "Dictionary<[^>]*UniTask" --glob "*.cs"`; fields/properties typed `UniTask`/`UniTask<T>`; any `.Status` read after an `await`.
**Fix** Store something multi-await safe: `UniTaskCompletionSource<T>`, `AsyncLazy<T>` via `UniTask.Lazy` (**with** AS4's eviction), or `.Preserve()` for a function-local fan-out. Better still, store the `AsyncOperationHandle<T>` — it is also the ownership token.
**See** [unitask.md](unitask.md) §4 · [asset-ownership.md](asset-ownership.md) §5

### AS4 — Never cache a faulted load
**Smell** `_cache[key] = UniTask.Lazy(() => LoadAsync(key));` or an in-flight dictionary whose entries are removed only on success.
**Why it is wrong** `AsyncLazy` runs the factory once (double-checked lock + `Interlocked.Exchange` of the factory to null) and stores the exception via `TrySetException` — the failure is permanent for the session. [UniTask 2.5.x, source-verified]
**Symptom in a build** One transient CDN hiccup permanently breaks an asset; the retry button can never work; identical stack traces every attempt.
**Detect** `rg -n "UniTask\.Lazy|AsyncLazy|_inFlight|_pending|_loading" --glob "*.cs"`, then look for the removal-on-failure path. Absence is the finding.
**Fix** Evict on fault; decide retry policy at the service boundary (AS6). For local content, caching a fault is arguably fine (a missing local key is a build bug); for remote content it never is.
```csharp
async UniTask<T> RunAsync()                  // the stored value must be multi-await safe (AS3)
{
    try { return await factory(); }
    catch { _inFlight.Remove(key); throw; }  // never leave a faulted entry in the cache
}
```
**See** [asset-ownership.md](asset-ownership.md) §5 · [templates/AssetService.cs](../templates/AssetService.cs)

### AS5 — Never wrap a load in a bare `catch (Exception)`
**Smell** `try { await LoadAsync(ct); } catch (Exception e) { Debug.LogError(e.Message); }`
**Why it is wrong** It swallows `OperationCanceledException`, turning "the screen closed" into "load succeeded with null" and corrupting ownership state (release never happens, or happens twice). It also discards the typed Addressables exception, which UniTask deliberately rethrows unwrapped via `ExceptionDispatchInfo`. [UniTask 2.5.x]
**Symptom in a build** "Asset didn't load" with no actionable log; retry loops against a permanently invalid key; nulls appearing downstream.
**Detect** `rg -n "catch \(Exception|catch \{" --glob "*.cs"` inside async load paths.
**Fix** `catch (Exception ex) when (!(ex is OperationCanceledException))`, release in `finally`, let cancellation propagate.
**See** [unitask.md](unitask.md) §5 · [async-patterns.md](async-patterns.md) §6

### AS6 — Read `OperationException`; have a typed failure policy
**Smell** `if (handle.Status == AsyncOperationStatus.Succeeded) { use it }` with no `else`; no `ResourceManager.ExceptionHandler` anywhere.
**Why it is wrong** `OperationException` is "null unless Status is failed" and holds the real cause; failed operations still hold resources and still need releasing. Failure classes need different policies: `InvalidKeyException` is a build error (fail fast), network is retryable, corrupt cache is clear-and-retry-once. [Addressables 1.x–4.x]
**Symptom in a build** Retry logic hammering an invalid key forever; silent nulls; no telemetry saying which key failed and why.
**Detect** `rg -n "OperationException|InvalidKeyException|ExceptionHandler|AsyncOperationStatus" --glob "*.cs"` — near-zero hits in a project with remote content is the finding.
**Fix** One typed failure policy at the service boundary; register `ResourceManager.ExceptionHandler` for telemetry; release the handle on the failure path.
**See** [addressables-runtime.md](addressables-runtime.md) §2 · [async-patterns.md](async-patterns.md) §6

### AS7 — Do not call `WaitForCompletion()` on content that can be remote
**Smell** `var a = Addressables.LoadAssetAsync<T>(key).WaitForCompletion();` outside editor tooling or tests.
**Why it is wrong** Documented: do not call it on an operation that will fetch a remote bundle; **all active load operations complete** when it is called on any one of them; unsupported on WebGL (the wait loop starves the web request); named deadlocks (successive scene loads; during `Awake` while a scene is mid-load — use `Start`); scene activation cannot complete synchronously; returns `default(TObject)` on failure *and* for `autoReleaseHandle: true` operations even on success. [Addressables 2.5/2.7 docs; API exists 1.17.4-preview+; on Unity ≤2020.1 it also waits for all other pending async operations]
**Symptom in a build** Multi-second freeze or hard hang on device; a WebGL hang; a silent `null` that looks exactly like a missing key.
**Detect** `rg -n "WaitForCompletion" --glob "*.cs"`; for each hit resolve whether the key can land in a remote group (group paths + profile variables) and whether the site can run in `Awake` or on WebGL. Profiler: one long main-thread block containing loading markers. **Do not send anyone to `AsyncOperationHandle.IsWaitingForCompletion`** — it does not exist on Unity 2021.1+ builds or on 4.0+ ([addressables-runtime.md](addressables-runtime.md) §1).
**Fix** Async all the way. If a sync boundary is unavoidable, preload so the operation is already `Active`, and document the local-only constraint at the call site. Never on scene operations, never on WebGL.
**See** [addressables-runtime.md](addressables-runtime.md) §1 · [profiling.md](profiling.md) §4

### AS8 — Do not build the service on `handle.Task`
**Smell** `await handle.Task;`, `Task.WhenAll(h1.Task, h2.Task)`, an asset service whose public surface is `Task<T>`.
**Why it is wrong** Documented: "The `AsyncOperationHandle.Task` property is not available on the Unity WebGL platform, which doesn't support multitasking." Its `TaskCompletionSource` uses `RunContinuationsAsynchronously`, so the continuation is not guaranteed to be on the main thread; failure surfaces as `AggregateException` or a `default`/partial `Result` rather than a throw; no cancellation, no PlayerLoop timing control. [Addressables 1.20 operations doc + package source mirror]
**Symptom in a build** WebGL build breaks; main-thread assertions; allocation that does not disappear when the team "switches to UniTask".
**Detect** `rg -n "\.Task\b" --glob "*.cs"` near handles; `rg -n "Task<" --glob "*.cs"` in the asset-service API.
**Fix** One async currency, named at the call site: `handle.ToUniTask(...)` in a UniTask codebase on any Addressables version, or `ToAwaitable(ct)` [Addressables 4.0.0+] where the first-party path is wanted. Do not rely on a bare `await handle` to pick it — which awaiter that binds to changes at 4.0 (AS9). Convert to `Task` only at a genuine third-party edge.
**See** [unitask.md](unitask.md) §1 and §7

### AS9 — Do not leave a bare `await handle` in a UniTask codebase on Addressables 4.0+
**Smell** `await handle;` / `await Addressables.LoadAssetAsync<T>(key);` in a project that upgraded to Addressables 4.x or 5.x and still uses UniTask — especially next to a `catch`/`finally` that releases, or with a registry that also holds the handle.
**Why it is wrong** From 4.0.0 `AsyncOperationHandle` and `AsyncOperationHandle<T>` have an *instance* `GetAwaiter()` ("Declared as an instance member (rather than only an extension method) so that `await` works without requiring a `using`…"), and an instance method always beats UniTask's extension `GetAwaiter`. The same source line now awaits Unity's `Awaitable` through `ToAwaitable()`, with no compile error and no warning. What changes: (a) failure throws `AsyncOperationHandleException<T>` and **releases the caller's reference**, handing a fresh one to `e.Handle` — so an existing `catch { Release(handle); }` now releases a reference it no longer owns, and with a registry holding the same handle the driver has released the *registry's* reference; (b) the awaitable "can only be awaited once"; (c) no `PlayerLoopTiming`, no `IProgress`. [Addressables 4.0.0 → 5.0.0; binding compile-checked on 5.0.0 with UniTask 2.5.11, release-on-failure read from `AwaitableOperationDriver.cs` at 5.0.0]
**Symptom in a build** After the package upgrade only: `"Attempting to use an invalid operation handle"` or a refcount-already-zero error from a failure path that used to be clean; a `catch (InvalidKeyException)` that stops matching because the thrown type is now `AsyncOperationHandleException<T>`; a cached asset that vanishes after one consumer's load failed.
**Detect** `rg -n "await\s+\w*[Hh]andle\w*\s*;|await Addressables\.\w+\(" --glob "*.cs"` on a project whose resolved Addressables is ≥ 4.0. Hover the `await` in the IDE: the awaiter type is `Awaitable<T>.Awaiter`, not `UniTask<T>.Awaiter`.
**Fix** Say which awaiter you mean at every handle await. UniTask semantics: `await handle.ToUniTask();` (extension method, unaffected by the instance `GetAwaiter`). First-party semantics: `await handle.ToAwaitable(ct)` and let it be the *sole* owner — do not also register or release that handle.
**See** [unitask.md](unitask.md) §7.3 · [addressables-runtime.md](addressables-runtime.md) §0

---

## Cancellation

### CN1 — Release on the cancel path; cancelling frees nothing
**Smell** `await Addressables.LoadAssetAsync<T>(key).WithCancellation(ct);` with no registry and `autoReleaseWhenCanceled` left at its default `false`.
**Why it is wrong** On cancellation UniTask calls `core.TrySetCanceled(...)` and releases the handle **only if** `autoReleaseWhenCanceled == true`. By default the await stops, the operation runs to completion, refcount +1, owned by nobody. [parameter exists UniTask 2.5.2+ — spelled `autoReleaseWhenCancelled` in 2.5.2 only; ≤2.5.1 cannot release on cancel through the extension at all, so those projects must always register first]
**Symptom in a build** Rapid navigation (open/close a screen, spam scene changes) leaks one increment per cancelled load; peak memory rises monotonically; later, a leaked handle blocks a catalog update (RM2).
**Detect** `rg -n "WithCancellation\(|ToUniTask\(" --glob "*.cs"` — every hit must pass `autoReleaseWhenCanceled: true` or be preceded by registration. `rg -n "autoReleaseWhenCanceled"` returning zero in a cancelling codebase is systemic.
**Fix** Exactly one releaser: your own owner (preferred), UniTask's `autoReleaseWhenCanceled: true`, or `ToAwaitable(ct)` [Addressables 4.0.0+]. Never two — the second throws (OW2). With an owner in place, do not cancel the handle await at all (CN4):
```csharp
var handle = Addressables.LoadAssetAsync<GameObject>(key);   // handle exists now
scope.Track(handle);                                         // owner assigned before any await
var prefab = await handle.ToUniTask();                       // land-then-check: not cancelled
ct.ThrowIfCancellationRequested();                           // the scope still holds the receipt
```
**See** [unitask.md](unitask.md) §6 · [async-patterns.md](async-patterns.md) §3 · [asset-ownership.md](asset-ownership.md) §1

### CN2 — Check the token before creating the handle
**Smell** `return await h.WithCancellation(ct, cancelImmediately: true, autoReleaseWhenCanceled: true);` where `ct` may already be cancelled at call time.
**Why it is wrong** `ToUniTask`/`WithCancellation` early-return `UniTask.FromCanceled` **before** any release logic runs, so the handle leaks despite the flag (UniTask issue #684). [present UniTask 2.5.2 → 2.5.11 and master]
**Symptom in a build** A leak that correlates with fast cancel/re-open cycles and vanishes when the user moves slowly — so it never reproduces in a scripted test.
**Detect** Cancel a screen's token then immediately re-enter, with a dev-build `loads − releases` counter per key. Code-side: any load reachable from an already-cancelled path (list scrolling, spawn churn).
**Fix**
```csharp
ct.ThrowIfCancellationRequested();            // BEFORE the handle exists — nothing to leak yet
var handle = Addressables.LoadAssetAsync<T>(key);
registry.Track(handle);                       // registry.Release() untracks + IsValid()-guarded release
T asset;
try   { asset = await handle.ToUniTask(); }   // land-then-check: no token on the handle await (CN4)
catch { registry.Release(handle); throw; }    // failed operations release too
ct.ThrowIfCancellationRequested();            // cancelled meanwhile: the registry still owns it
return asset;
```
**See** [unitask.md](unitask.md) §6 · [async-patterns.md](async-patterns.md) §3

### CN3 — Do not touch a released handle, and do not release before the drain
**Smell** `Addressables.Release(h);` with a later `h.Result`/`h.Status`; or a scope `Dispose()` that cancels its token and clears its handle dictionary in the same synchronous block.
**Why it is wrong** Releasing an in-flight handle is legal and documented (the operation self-references, finishes, then destroys itself), but release **invalidates the handle**: a continuation that resumes afterwards and reads `Result`/`Status` throws `System.Exception("Attempting to use an invalid operation handle")`. `IsDone` returns `true` for an invalid handle — the getter is literally `return !IsValid() || InternalOp.IsDone;` (mirror `AsyncOperationHandle.cs`, both the typed and untyped structs) — so `while (!h.IsDone)` loops read *released* as *finished* and fall straight through. [Addressables 1.21–4.x, source-verified at 4.0.1]
**Symptom in a build** Invalid-handle exceptions and NREs during scene/scope transitions, only when transitions are fast; or a `finally` releasing what the registry already released.
**Detect** `rg -n "Addressables\.Release|\.Release\(\)" --glob "*.cs"` and read what runs after each; audit every scope `Dispose`/`DisposeAsync` for ordering.
**Fix** Two-phase, awaited teardown: **cancel → drain the in-flight set → release → dispose**. Track in-flight tasks in a set and `await UniTask.WhenAll(inflight)` with `SuppressCancellationThrow()` before releasing.
**See** [async-patterns.md](async-patterns.md) §3 · [templates/AssetScope.cs](../templates/AssetScope.cs)

### CN4 — Do not pass the token to the handle await on UniTask 2.5.2–2.5.11
**Smell** `handle.ToUniTask(cancellationToken: ct)` / `WithCancellation(ct)` (the **polled-token** shape) anywhere a cancel can be followed by another load of the same type: list scrolling, spawn/despawn churn, fast UI navigation, timeout-then-retry.
**Why it is wrong** The pooled `AsyncOperationHandleConfiguredSource<T>` returns to the pool while the abandoned operation still holds its `Completed` subscription; when that operation lands, the stale callback resolves a *later* unrelated await of the same `T` with the older result (UniTask issue #649, closed *not planned*, unfixed). [present 2.5.2 → 2.5.11 and master; mechanism read from source, end-to-end repro is the reporter's]
**Symptom in a build** "Sometimes the prefab/icon from the previous screen appears"; `handle.IsDone == false` immediately after the await returned. Intermittent, load-order dependent.
**Detect** `rg -n "WithCancellation\(|ToUniTask\([^)]*cancellationToken" --glob "*.cs"` over `Assets/` **and** vendored plugins — one such site is enough to poison every other await of the same `T`, including token-less ones, because they share one source pool. In dev builds, after every handle await assert `handle.IsDone` and assert the returned asset's identity against the requested key.
**Fix** Own the handle first, then use **land-then-check** (await uncancelled, re-check the token) — or **owned-preempt** (`.AttachExternalCancellation(ct)`) where the wait must stop now. Shapes, costs and grading: [async-patterns.md](async-patterns.md) §3.2. Patching the vendored UniTask file (unsubscribe on the cancel path) is the alternative; reproduce before recommending a fork.
**See** [unitask.md](unitask.md) §7 · [sources.md](sources.md) §6

### CN5 — Give timeouts an unscaled clock and a transport-level partner
**Smell** `cts.CancelAfterSlim(TimeSpan.FromSeconds(30));` guarding a download in a game that sets `Time.timeScale = 0` while paused.
**Why it is wrong** The default `DelayType.DeltaTime` timer does not advance at `timeScale = 0`, so the timeout never fires. And a fired timeout cancels only your await — the only lever that actually aborts a transfer is the group's `Request Timeout`. [UniTask 2.x + Addressables 1.x–4.x]
**Symptom in a build** Downloads that hang forever when paused or backgrounded; "our 30 s timeout never triggers".
**Detect** `rg -n "CancelAfterSlim|CancelAfter\(|TimeoutController|\.Timeout\(" --glob "*.cs"`; then group inspector → *Content Packing & Loading* → Advanced Options → **Request Timeout**, **Retry Count**.
**Fix** `cts.CancelAfterSlim(ts, DelayType.Realtime)` for anything network-facing **and** a real per-group `Request Timeout`. One `TimeoutController` per concurrent operation; a cancelled CTS stays cancelled, so create a new one per screen/request — a reused one makes every later load cancel instantly, and leak (CN2).
**See** [async-patterns.md](async-patterns.md) §6 · [remote-content.md](remote-content.md) §6.3

### CN6 — Do not cancel with `cancelImmediately: true` from `OnDestroy` or a worker thread
**Smell** `cancelImmediately: true` plus a `cts.Cancel()` inside `OnDestroy`, or on a thread-pool continuation.
**Why it is wrong** With that flag cancellation is observed inside `cts.Cancel()`, so your continuation — including `finally { Addressables.Release(...) }` and any `Object.Destroy` — runs on the canceller's stack and thread. `ResourceManager` is main-thread API; Addressables' own 4.0 awaitable documents "Expected to be canceled on the main thread". The flag also costs a `CancellationToken.Register` per await and keeps cancelled sources out of the pool. [flag exists UniTask 2.5.0+; treat as reliable 2.5.6+]
**Symptom in a build** Errors only during scene unload or object destruction; different behaviour with Enter Play Mode Settings enabled; sporadic native crashes near cancellation.
**Detect** `rg -n "cancelImmediately" --glob "*.cs"`, then find every `Cancel()` site and ask which Unity callback and thread it runs on.
**Fix** Prefer default polled cancellation for handle awaits. If a background thread must cancel, `await UniTask.SwitchToMainThread()` first. If cancelling in `OnDestroy`, let release happen on the next PlayerLoop tick and null-check Unity objects in the continuation.
**See** [unitask.md](unitask.md) §6.4 · [async-patterns.md](async-patterns.md) §3

### CN7 — Do not claim cancellation saves bandwidth
**Smell** A product decision or comment: "we cancel the download when the player leaves the screen, so we don't pay for those bytes."
**Why it is wrong** The request is not aborted. Cancellation touches the waiter and the reference count, never the transfer; the bytes are fetched and, on success, the bundle still lands in the cache. [Addressables 1.x–4.x]
**Symptom in a build** CDN egress far above the product model; data-usage complaints on metered connections.
**Detect** A network trace, not logs: cancel mid-download and compare bytes transferred with bytes stored.
**Fix** To actually stop a transfer: the group's `Request Timeout`, chunked delivery (`DownloadDependenciesAsync` per chunk, so there is a boundary at which you simply do not start the next chunk), or a custom provider / `WebRequestOverride` transport you control.
**See** [remote-content.md](remote-content.md) §6.3

### CN8 — Do not wrap a load in `AttachExternalCancellation` or `.Timeout()`
**Smell** `await LoadAsync(key).AttachExternalCancellation(ct);` / `.Timeout(TimeSpan.FromSeconds(5))` where the inner method creates the handle and returns the asset.
**Why it is wrong** Both abandon the inner task by design: its result **and** its later exception are discarded, so the handle it created is unreachable and nothing can release it. [UniTask 2.x, source-verified]
**Symptom in a build** A guaranteed leak per timeout/cancel plus swallowed inner failures — invisible on the happy path.
**Detect** `rg -n "AttachExternalCancellation|\.Timeout\(|TimeoutWithoutException" --glob "*.cs"`; check whether the awaited expression produces a resource.
**Fix** Thread a real `CancellationToken` into the load method. `AttachExternalCancellation` is correct only where abandoning the wait strands nothing: a wait with no resource result, or a handle that already has an owner before the await (the **owned-preempt** shape — including the *shared-load* case, where it cancels one requester's await without touching the shared operation). It observes cancellation synchronously inside `cts.Cancel()`, so CN6's canceller's-stack rule applies to it too.
**See** [async-patterns.md](async-patterns.md) §3.3 · [asset-ownership.md](asset-ownership.md) §5

---

## Ownership and release

### OW1 — Name the handle, not just the asset
**Smell** `var prefab = await Addressables.LoadAssetAsync<GameObject>(key);` — the handle is never named.
**Why it is wrong** Refcount +1 with no owner. The only remaining exit is `Release(asset)`, which requires the original object identity ("not the current instance of the asset") that a pooling or instantiation layer will not preserve. UniTask issue #91 verbatim.
**Symptom in a build** Memory rises across scene cycles; bundles never unload; later a stale C# reference to a "released" asset becomes a destroyed object at an unpredictable moment.
**Detect** `rg -n "await Addressables\.(Load|Instantiate)" --glob "*.cs"` — every hit is a candidate; confirm with the Addressables Profiler module (**Handles** ≥ 1 at a known-idle point for content nothing uses).
**Fix** Name the handle, register it with an owner *before* awaiting, release through the owner (CN1's snippet).
**See** [asset-ownership.md](asset-ownership.md) §1 · [addressables-runtime.md](addressables-runtime.md) §2

### OW2 — Give every handle exactly one release site
**Smell** `Release` in both `OnDisable` and `OnDestroy`; a manager and a component releasing the same handle; `autoReleaseWhenCanceled: true` **plus** `finally { Release(h); }`; a typed field and an untyped copy of the same handle.
**Why it is wrong** `AsyncOperationHandle` is a **struct**, and `Release()` is exactly two statements — `InternalOp.DecrementReferenceCount(); m_InternalOp = null;` (mirror `AsyncOperationHandle.cs`, 4.0.1). It nulls the internal operation of *the copy you called it on* only, so every other copy stays a live-looking value that will decrement again. Duplicate loads of one key share one underlying operation (stated in the 1.x memory manual — three handles, ref-count three; the rewritten 2.x page no longer says it), so an over-decrement steals someone else's reference; the next `Acquire` throws `"Cannot increment reference count on operation … because it has already been destroyed"`. [Addressables 1.21–4.x]
**Symptom in a build** `"Attempting to use an invalid operation handle"` thrown from your own release site — often from inside `finally`, replacing the original exception; assets unloaded while in use, so objects survive without meshes or materials.
**Detect** Count release sites per handle: `rg -n "Addressables\.Release|\.Release\(\)|ReleaseAsset\(" --glob "*.cs"`. More than one site for one handle, or a release not guarded by ownership state, is a finding.
**Fix** One owner per handle, stored once; idempotent release that clears the field. For genuinely multi-owner content give each owner its own handle via `ResourceManager.Acquire` (it "returns a new handle to the operation that must also be released").
```csharp
void SafeRelease(ref AsyncOperationHandle<GameObject> h)
{
    if (!h.IsValid()) return;   // false once this owner released it
    Addressables.Release(h);
    h = default;                // other struct copies stay dangerous — do not pass handles around
}
```
**See** [asset-ownership.md](asset-ownership.md) §4 · [addressables-runtime.md](addressables-runtime.md) §1

### OW3 — Release the handle, not the object
**Smell** `Addressables.Release(myPrefab);` / `Addressables.Release(loadedSprite);`
**Why it is wrong** `Release<TObject>(TObject obj)` is a lookup keyed on the result object registered with `TryAdd` — it releases the **first** handle recorded for that object, cannot unwind an `Acquire()`, and for anything Addressables did not produce it logs `"Addressables.Release was called on an object that Addressables was not previously aware of. Thus nothing is being released"` and does nothing. [Addressables 2.5/2.7 docs + source mirror]
**Symptom in a build** That error string in device logs; a release that appears to succeed and never decrements; double-release detection made impossible (you cannot ask an asset "am I still owned?").
**Detect** `rg -n "Addressables\.Release\(" --glob "*.cs"` and check each argument's type; grep device logs for the string.
**Fix** Handle-based release exclusively in production code; reserve `Release(object)` for a trivial one-load-one-object case.
**See** [addressables-runtime.md](addressables-runtime.md) §2

### OW4 — Give the static handle cache an owner, a budget and a reset hook
**Smell** `static readonly Dictionary<string, AsyncOperationHandle<GameObject>> s_Cache = new();` populated on demand, never trimmed.
**Why it is wrong** It is a session-lifetime retention policy disguised as a cache: since memory frees only at bundle refcount zero, one retained handle per bundle pins every asset in that bundle for the session. With Enter Play Mode Options / *Disable Domain Reload* the static also survives play-mode exit while `ResourceManager` state resets (VF3).
**Symptom in a build** Peak memory ratchets up and never comes down; OOM on low-memory devices after enough content variety; editor release errors on the second Play.
**Detect** `rg -n "static.*Dictionary<.*AsyncOperationHandle" --glob "*.cs"`; `rg -n "\[RuntimeInitializeOnLoadMethod\]|\[InitializeOnLoad\]"` to find (or fail to find) the reset hook. Then ask for the budget in bytes — retention with no stated budget cannot be wrong, which is itself the finding.
**Fix** A scope-shaped owner, an eviction policy with hysteresis (idle grace period, or LRU with a floor, to avoid churn), an explicit reset hook, and a per-scope budget measured at bundle granularity on the lowest-spec target.
**See** [asset-ownership.md](asset-ownership.md) §4 and §7 · [profiling.md](profiling.md) §3.1

### OW5 — Pair load and release on the same lifecycle edge
**Smell** `OnEnable() { LoadAsync().Forget(); }` … `OnDestroy() { Addressables.Release(_handle); }`
**Why it is wrong** Asymmetric lifetimes: `OnEnable`/`OnDisable` can cycle many times per `OnDestroy`, so N loads meet one release → N−1 leaked increments. The mirror variant is flagged by the official sample itself — `FilteredReferences.cs` releases in `OnDisable` and comments that this "may be dangerous, as we are releasing the asset without knowing if the instances still exist."
**Symptom in a build** Leak on UI show/hide and pooling churn; or the opposite — instances rendering without meshes/materials after a premature release.
**Detect** Any file where load and release sit in different lifecycle pairs: `rg -n -A20 "void OnEnable" --glob "*.cs" | rg -n "Load"`, then locate the matching release callback.
**Fix** One non-re-entrant edge (`Awake`/`OnDestroy`), or hand lifetime to a scope and let the component only ask for what is resident. Note `destroyCancellationToken` is destroy-scoped, not disable-scoped [Unity 2022.2+], so `OnEnable` work needs a per-enable CTS.
**See** [asset-ownership.md](asset-ownership.md) §3 · [async-patterns.md](async-patterns.md) §5

### OW6 — Stop scattering string addresses
**Smell** `Addressables.LoadAssetAsync<GameObject>("Enemy_Goblin_01")` in 14 files.
**Why it is wrong** No compile-time validation, no rename safety, and no way to *enumerate* the content a feature needs — which is exactly the input to preload manifests, download gates and bundle layout. A key that matches more than one asset silently loads only the first (OW9).
**Symptom in a build** `InvalidKeyException` at runtime on a renamed address, on a device, in one locale or branch, with no build-time signal.
**Detect** `rg -n "Addressables\.(Load|Instantiate)\w*Async<[^>]*>\(\s*\"" --glob "*.cs"`; count distinct literal keys and the files they span.
**Fix** Ranked: (1) `AssetReference`/`AssetReferenceT<T>` fields in ScriptableObject catalogs — GUID-based, edit-time validated, enumerable — passed *as keys* to `Addressables.LoadAssetAsync` so each consumer owns a handle (OW11); (2) generated typed id constants; (3) raw literals only inside the service's own tests/tools. Validate keys at build time with `LoadResourceLocationsAsync`.
**See** [asset-ownership.md](asset-ownership.md) §2 · [addressables-runtime.md](addressables-runtime.md) §3

### OW7 — Keep `Addressables.*` out of gameplay and `Update`
**Smell** `using UnityEngine.AddressableAssets;` in 60 gameplay files; a load called from `Update`, a spawner, or a per-frame system.
**Why it is wrong** A load is a queued operation with dependency resolution, possible bundle load and possible web request, and gameplay code has no lifetime that can own the result. Called per frame it re-loads the same key until the first completes, and each call stacks the refcount — a leak per frame, not merely waste. Scattered call sites also make ownership, catalog scheduling (RM2) and testing unanswerable.
**Symptom in a build** Frame hitches at gameplay moments rather than at the loading screen; an unbounded request queue on remote content.
**Detect** `rg -n -B30 "Addressables\." --glob "*.cs" | rg -n "void Update|void FixedUpdate|void LateUpdate"`; structurally, `rg -l "UnityEngine\.AddressableAssets|UnityEngine\.ResourceManagement" --glob "*.cs"` against the intended owning assembly.
**Fix** Hoist loads into a preload stage owned by a scope; give gameplay a synchronous `TryGet` that returns false rather than loading. Enforce with an asmdef boundary so the compiler is the reviewer.
**See** [asset-ownership.md](asset-ownership.md) §2 · [templates/IAssetService.cs](../templates/IAssetService.cs)

### OW8 — Decide `releaseDependenciesOnFailure` explicitly
**Smell** `var list = await Addressables.LoadAssetsAsync<Sprite>(label, null);` then `foreach (var s in list) s.x;`
**Why it is wrong** **The flagless overloads are not `false` — they are `true`**, i.e. the atomic path: one failed asset fails the whole operation, already-loaded assets are released and `Result` is null. Only an explicit `false` yields the partial list with nulls, and only that path leaves the handle for you to release. Either way one handle owns the whole set — no per-element release exists. Contract and citations: [addressables-runtime.md](addressables-runtime.md) §2, the `LoadAssetsAsync` row.
**Symptom in a build** On the default (`true`) path: `Result` is null, so the `foreach` itself throws `NullReferenceException` the moment one sprite in the set fails. On an explicit `false` path: a UI rendering 9 of 10 icons with no error, and NREs surfacing far from the load. Typically only on a device with a partly corrupt cache — i.e. only in the field.
**Detect** `rg -n "LoadAssetsAsync" --glob "*.cs"` — check for an explicit flag, a null filter over the result, and a deliberate `MergeMode` (`Intersection` with a typo'd label silently yields an empty set).
**Fix** Pass the flag explicitly and justify it — never rely on the flagless overload to mean what you assume: `true` (also the default) when the set is atomic (a character needs all its parts), then null-check `Result` and treat failure as scope-level; `false` when partial content is meaningful, then filter nulls, report which keys failed, **and release the handle yourself** because the `false` path does not.
**See** [addressables-runtime.md](addressables-runtime.md) §2 and §3

### OW9 — Do not pass a label to `LoadAssetAsync`
**Smell** `LoadAssetAsync<Sprite>("ui_icons")` where `ui_icons` is a label, or a key assembled from a category name.
**Why it is wrong** The API makes no type distinction between address and label; if the key resolves to more than one asset, "only the first asset found is loaded", chosen by catalog order — so it can change between builds. No exception, no log. [Addressables 2.7 doc]
**Symptom in a build** A wrong-but-plausible asset; a bug that appears after an unrelated rebuild.
**Detect** Cross-check every literal key against the Groups window's labels; resolve each `rg -n "LoadAssetAsync<"` hit's key kind.
**Fix** `LoadAssetsAsync` for label queries; `LoadResourceLocationsAsync` first when you must assert exactly one match.
**See** [addressables-runtime.md](addressables-runtime.md) §3

### OW10 — Probe existence with `LoadResourceLocationsAsync`, not `try/catch`
**Smell** `try { await Addressables.LoadAssetAsync<T>(key); } catch (InvalidKeyException) { /* not present */ }`
**Why it is wrong** One exception per miss, log spam, an order of magnitude more expensive than a locator query, and it masks genuine load failures behind "the key must be missing".
**Symptom in a build** Log noise that hides real errors; slow "do we have this?" paths at startup.
**Detect** `rg -n "catch \(InvalidKeyException" --glob "*.cs"`.
**Fix** `LoadResourceLocationsAsync` "always completes successfully" with an empty list on a miss — and its handle still needs releasing.
```csharp
var probe = Addressables.LoadResourceLocationsAsync(key, typeof(GameObject));
try     { if ((await probe).Count == 0) return null; }   // empty list, not an exception
finally { Addressables.Release(probe); }                 // probe handles are handles too
```
**See** [addressables-runtime.md](addressables-runtime.md) §3

### OW11 — Do not load the same `AssetReference` twice
**Smell** An `AssetReference` field on a shared ScriptableObject/config; a component calling `reference.LoadAssetAsync<T>()` in `OnEnable`.
**Why it is wrong** `AssetReference` caches exactly **one** handle: the second call logs `"Attempting to load AssetReference that has already been loaded..."` and returns `default(AsyncOperationHandle<T>)`, which throws when awaited. The first consumer's `ReleaseAsset()` invalidates it for everyone. `InstantiateAsync` on a reference does not populate that handle, so `IsValid()` stays false and `ReleaseAsset()` only warns `"Cannot release a null or unloaded asset."` [Addressables 2.5 docs + source mirror at 4.0.1; `AssetReference`'s handle was made public at **1.14.2** — CHANGELOG "Made the AsyncOperationHandle in AssetReference public."]
**Symptom in a build** Invalid-handle exceptions on the second enable, or for the second consumer of a shared config; cleanup that silently does nothing.
**Detect** `rg -n "\.LoadAssetAsync<|\.ReleaseAsset\(|\.InstantiateAsync\(" --glob "*.cs"` on `AssetReference` fields; any such field on a ScriptableObject shared between consumers.
**Fix** Pass the reference as a *key*: `Addressables.LoadAssetAsync<T>(reference)` — the source's own XML doc says so: "This cannot be used a second time until the first load is released. If you wish to call load multiple times on an AssetReference, use `Addressables.LoadAssetAsync{TObject}(object)` and pass your AssetReference in as the key." Each consumer then owns its own handle; release instances with `Addressables.ReleaseInstance(go)`.
**See** [addressables-runtime.md](addressables-runtime.md) §3

### OW12 — Do not release a handle Addressables still shares: `InitializeAsync` and `CheckForCatalogUpdates`
**Smell** `var h = Addressables.InitializeAsync(autoReleaseHandle: false); try { await … } finally { Addressables.Release(h); }` in code that can run twice (a retry, a second system at boot) or after any other Addressables call; `CheckForCatalogUpdates(autoReleaseHandle: false)` released in a `finally` that also runs when the wait was cancelled or timed out.
**Why it is wrong** These two calls do not hand out a private reference. (1) Once initialization has started, `InitializeAsync` returns the stored `m_InitializationOperation` as-is while it is valid — **no reference is added**, and the caller cannot tell whether it was first. The first Addressables call of any kind starts initialization by itself, so "I called it first" is rarely provable. A second caller that releases drops a reference it never had. (2) `CheckForCatalogUpdates` stores the check in a field and, when the next check starts, **releases the previous one itself** if that handle is still valid. A check released in flight is still valid (the running operation holds its own reference), so the next check's release is one too many. `[AddressablesImpl.cs, package source 1.21.21 / 2.11.2 / 5.0.0]` Refcount effect traced from source, not reproduced in a player.
**Symptom in a build** Intermittent, only after a timeout-and-retry at boot or on a slow first launch: `"Attempting to use an invalid operation handle"` from an await that was fine a moment ago; an initialization or catalog check that is destroyed while running and whose awaiters see a default/garbage result.
**Detect** `rg -n "InitializeAsync\(\s*(autoReleaseHandle:\s*)?false|CheckForCatalogUpdates\(\s*(autoReleaseHandle:\s*)?false" --glob "*.cs"`, then read what releases the handle and whether that path can run after a cancel, a timeout or a second call.
**Fix** *Initialize:* let Addressables keep its creation reference and take your own — `var init = Addressables.InitializeAsync(autoReleaseHandle: true); Addressables.ResourceManager.Acquire((AsyncOperationHandle)init);` immediately, then release that one reference in your `finally`. Balanced whoever started initialization, and whether the wait completes or is abandoned. If you only need "is it up", `await Addressables.InitializeAsync().ToUniTask()` and release nothing. Retry only a **timed-out** initialize (it is still pending and shared): once the initialization operation has *failed*, Addressables never runs it again in that process — `hasStartedInitialization` is never reset, and the next call returns a completed operation built from whatever locators exist (or throws if there are none) — so treat a failed initialize as permanent until restart. *Catalog check:* release only a landed check — `finally { if (check.IsValid() && check.IsDone) Addressables.Release(check); }`; an abandoned one is released by Addressables when the next check starts. `UpdateCatalogs`, `GetDownloadSizeAsync` and `DownloadDependenciesAsync` return a handle per call; the ordinary "own it, release it once" rule applies to them.
**See** [addressables-runtime.md](addressables-runtime.md) §3 · [../templates/LoadingPipeline.cs](../templates/LoadingPipeline.cs) (initialize and catalog stages)

---

## Instantiate and pooling

### IN1 — Do not call `InstantiateAsync` per spawn
**Smell** `Addressables.InstantiateAsync(key, pos, rot)` in a spawner, weapon, VFX system, loop, or a pool's `createFunc`.
**Why it is wrong** Each call creates a **unique operation** and increments dependent-asset refcounts — three calls on one address give a refcount of three and three release obligations — whereas `LoadAssetAsync` + `Object.Instantiate` increments "only once, for the initial load". Instantiation itself is synchronous, so you pay the spike *and* the bookkeeping, and a spawn cannot be same-frame in general. [wording documented on the Addressables 1.x MemoryManagement page; absent from the rewritten 2.x page — cite the 1.x page and say so]
**Symptom in a build** Per-spawn allocation and operation churn; ≥1 frame spawn latency; Profiler-module **Handles** for the prefab growing with spawn count.
**Detect** `rg -n "InstantiateAsync\(" --glob "*.cs"` and classify each by spawn frequency; any hit in a loop or per-frame path is a finding.
**Fix** Load once, retain the prefab reference for the pool's lifetime, `Object.Instantiate` per spawn. Keep `InstantiateAsync(trackHandle: true)` for one-off low-frequency content where one operation per instance is a fair price for a working `ReleaseInstance(go)` path — that, and only that, is what `trackHandle` buys — and say that you are trading refcount hygiene for convenience.
**See** [addressables-runtime.md](addressables-runtime.md) §4 · [templates/PrefabPool.cs](../templates/PrefabPool.cs)

### IN2 — Do not `Object.Destroy` a tracked Addressables instance
**Smell** `Destroy(go)` on an object produced by `InstantiateAsync`.
**Why it is wrong** The GameObject dies, the refcount does not — and since the instance→handle map was keyed on the now-destroyed object, that reference can no longer be released through the instance path at all. The bundle is pinned for the process lifetime.
**Symptom in a build** Handles for the prefab grow with spawn count and never return to zero; memory only a restart clears.
**Detect** Trace the provenance of every `Destroy`/`DestroyImmediate` argument; compare Profiler-module Handles with the live instance count.
**Fix** `Addressables.ReleaseInstance(go)` (it destroys the object too), or keep the per-instance handle and release that — or stop using `InstantiateAsync` for pooled objects (IN1).
**See** [addressables-runtime.md](addressables-runtime.md) §4

### IN3 — Check `ReleaseInstance`'s bool
**Smell** `Addressables.ReleaseInstance(go);` as a bare statement.
**Why it is wrong** It returns `false` — silently — when the instance came from plain `Object.Instantiate`, was created with `trackHandle: false`, or is null. The handle overloads always return `true`, so checking those is meaningless; that asymmetry is worth flagging. [bool return added 1.1.3-preview]
**Symptom in a build** A cleanup path that looks correct and releases nothing.
**Detect** `rg -n "ReleaseInstance\(" --glob "*.cs"` — flag every unchecked call.
**Fix**
```csharp
if (!Addressables.ReleaseInstance(go))   // false = Addressables never tracked this instance
    Object.Destroy(go);                  // official sample idiom (SelfDestruct.cs) — WRONG inside a pool,
                                         // where the instance must return to the pool instead
```
**See** [addressables-runtime.md](addressables-runtime.md) §4 · [asset-ownership.md](asset-ownership.md) §6

### IN4 — Destroy instances before releasing the prefab handle
**Smell** A pool warmed from a loaded prefab whose handle is released by a *different* owner (scope teardown, cache eviction, `OnDestroy`) while pooled instances still exist.
**Why it is wrong** The instances depend on subassets owned by that handle. Documented outcome: the asset unloads and the copies "still exist as GameObjects in the scene, but without Meshes, Materials, or other assets that they depend on."
**Symptom in a build** After a transition, respawned pooled objects render pink/invisible/mesh-less. No exception, no log.
**Detect** Compare the prefab-handle release site with the pool's `Clear()`/drain site. `rg -n "ObjectPool<|LinkedPool<|GenericPool" --glob "*.cs"`, then trace each pool's prefab source: a pool whose lifetime is not strictly inside the handle's lifetime is a finding.
**Fix** Make the pool own (or `ResourceManager.Acquire`) the prefab reference so ordering is structural, not conventional.
```csharp
public async UniTask DisposeAsync()          // teardown order is not negotiable
{
    _cts.Cancel();                            // 1. no Get() can race the teardown
    await DrainOutstandingAsync();            // 2. every issued instance is back in the pool
    _pool.Clear();                            // 3. actionOnDestroy → Object.Destroy each instance
    if (_prefabHandle.IsValid())              // 4. only now may the prefab reference go
        Addressables.Release(_prefabHandle);
}
```
**See** [asset-ownership.md](asset-ownership.md) §6 · [templates/PrefabPool.cs](../templates/PrefabPool.cs)

### IN5 — Do not release assets in `OnDisable` on pooled objects
**Smell** `OnDisable() { Addressables.Release(_handle); }` on a pooled prefab; or one pool fed by both `Object.Instantiate` and `InstantiateAsync`.
**Why it is wrong** `OnDisable` fires on every despawn, so each despawn/respawn crosses refcount zero — documented asset churn ("release an object that's the last item in an AssetBundle, and then immediately reload either that asset or another asset in the bundle"). And `ReleaseInstance` (destroys + decrements) is not interchangeable with `pool.Release` (deactivates + retains): a pooled object must never reach the former, a tracked instance must never reach a pool that will `Object.Destroy` it.
**Symptom in a build** A hitch on *every* spawn or screen open, not just the first; Profiler module shows one bundle cycling `Loading → Active → Released → Loading`.
**Detect** Profiler-module status transitions (easier than reading code); in code, a `Release` in a hide/despawn path with no cache between it and the next load. Check `ObjectPool<T>` settings: `collectionCheck: true` catches double-release, with an Editor-only caveat that decides whether it helps in QA — [asset-ownership.md](asset-ownership.md) §6. And when the pool is at `maxSize`, further returned instances are **destroyed** via `actionOnDestroy` ([ObjectPool<T>.Release](https://docs.unity3d.com/ScriptReference/Pool.ObjectPool_1.Release.html)) — so a pool sized under peak concurrency degrades into instantiate/destroy churn while still looking like a pool. > Unverified: that `maxSize` defaults to 10000 — the ScriptReference constructor page does not print default parameter values. Read the default off the `ObjectPool<T>` constructor signature in the Editor (or pass it explicitly, which is better practice anyway) before quoting a number. [UnityEngine.Pool 2021.1+]
**Fix** Bind lifetime to the pool/scope, not to active state; add a retention window or LRU floor so close→reopen does not cross zero; one instance provenance per pool.
**See** [asset-ownership.md](asset-ownership.md) §6 · [profiling.md](profiling.md) §3

---

## Concurrency

### CC1 — Ask whether sequential awaits are independent before parallelising
**Smell** `await LoadA(); await LoadB(); await LoadC();` over unrelated content.
**Why it is wrong** Conditionally wrong: it serialises independent latency, but sequential loading can be strictly better for peak memory, and on a saturated link or disk the parallel version buys nothing. This is a *question* until you know which limiter binds.
**Symptom in a build** Loading wall clock ≈ the sum rather than the max of the individual times; File Access module shows `Reads in Flight = 1` with idle gaps.
**Detect** Consecutive awaits with no data dependency; then measure `MaxConcurrentWebRequests` (**default set to 3 at Addressables 1.20.0**, clamped 1–1024; Unity's settings reference: "2 to 4 concurrent downloads are recommended to reach the best download speeds"), File Access bandwidth and Reads in Flight, and `Application.Integrate Assets in Background` against the `backgroundLoadingPriority` cap. The queue does **not** cover local loads: the bundle provider calls `AssetBundle.LoadFromFileAsync` unless *Use UnityWebRequest for Local Asset Bundles* is on (source-verified, mirror `AssetBundleProvider.cs`).
**Fix** Bounded parallelism with the critical-path item first; report *both* wall clock and peak memory, on device, before and after.
**See** [async-patterns.md](async-patterns.md) §2 · [profiling.md](profiling.md) §5

### CC2 — Bound every `WhenAll`, and own the handles before it runs
**Smell** `await UniTask.WhenAll(keys.Select(k => LoadAsync(k, ct)));` over a data-driven key list.
**Why it is wrong** Three compounding problems: (a) beyond the concurrency limiter the extra requests only queue, so breadth buys queueing, not throughput; (b) peak memory is the sum of everything in flight, at *bundle* granularity; (c) on the first failure `WhenAll` sets that exception and returns immediately — siblings are neither cancelled nor awaited, their exceptions are dropped, and their handles complete **unowned**. [UniTask 2.5.x, exception path source-verified; the cancellation-of-one-child path was not separately verified]
**Symptom in a build** No wall-clock improvement, a peak-memory spike at the loading screen, and a leak that appears *only on the error path* — invisible in happy-path tests.
**Detect** `rg -n "WhenAll|WhenEach" --glob "*.cs"`: is the cardinality bounded and known? is there a limiter? does each child register its handle before awaiting? Induce a failure and count `loads − releases` — it should be zero, not (batch − 1).
**Fix** Register first, then await, so fail-fast is harmless to ownership; bound the degree of parallelism (worked pattern in [async-patterns.md](async-patterns.md) §2.3).
```csharp
foreach (var key in keys)
{
    var h = Addressables.LoadAssetAsync<T>(key);
    scope.Track(h);                                    // scope teardown releases whatever landed,
    tasks.Add(h.ToUniTask());                          // regardless of which sibling threw (no token: CN4)
}
await UniTask.WhenAll(tasks);
```
**See** [async-patterns.md](async-patterns.md) §2 · [unitask.md](unitask.md) §4

### CC3 — Cancel and release the losers of a `WhenAny` race
**Smell** `await UniTask.WhenAny(loadFromCache, loadFromNetwork);` with no shared CTS and no cleanup.
**Why it is wrong** Losers keep running; their handles are created after the race resolved and are unreachable. A *failing* loser can also win the race and surface its exception as if the winner failed. [UniTask 2.x]
**Symptom in a build** A leak per race plus misattributed errors.
**Detect** `rg -n "WhenAny" --glob "*.cs"` — look for a linked CTS cancelled after the race and a release path for late results.
**Fix** One linked `CancellationTokenSource` for all branches, cancelled after `WhenAny` returns, and still release whatever the losers produce (registration up front; `autoReleaseWhenCanceled: true` only covers the polled-token shape, which CN4 rules out here — a race is cancel-then-reuse by construction).
**See** [async-patterns.md](async-patterns.md) §2 · [unitask.md](unitask.md) §4

---

## Packing

### PK1 — Do not treat release as memory recovery
**Smell** "We release correctly, so memory is fine"; an expectation that releasing one asset shrinks the resident set.
**Why it is wrong** "Unity doesn't unload released assets from memory immediately, as the memory that an asset uses isn't freed until the AssetBundle it belongs to is also unloaded", and "you can load an AssetBundle, or its partial contents, but you can't unload part of an AssetBundle." One retained asset pins its whole bundle plus every bundle its dependencies live in. Memory recovery is a *topology* property, not an ownership property. [Addressables 1.x–2.x docs]
**Symptom in a build** Correct-looking refcounts with a resident set far above what gameplay uses; Profiler module showing `Released` rows while the owning bundle is still `Active`.
**Detect** Profiler module: the bundle row's **Handles** must reach 0 *and* every dependent bundle too; the "Assets not loaded" view shows content you never requested but are paying for. Memory Profiler snapshot diff at the same baseline before/after N cycles, *Show Unchanged* off.
**Fix** Fix ownership first, then split groups by lifetime and co-load probability — a packing change, verified by a rebuild and a report comparison, not a code change.
**See** [bundle-packing.md](bundle-packing.md) §3 · [profiling.md](profiling.md) §3

### PK2 — Do not ship LZMA for locally loaded content
**Smell** A group with `Asset Bundle Compression = LZMA` and a *local* build/load path; LZMA anywhere on WebGL.
**Why it is wrong** Two separate mechanisms, and it is worth keeping them separate. (1) **Load cost, local or remote:** "LZMA compresses the entire content section of the AssetBundle file as a single stream" and "you must decompress the entire file into RAM to read an asset from archives compressed with LZMA" — so a local LZMA group pays whole-archive decompression CPU and a transient full-size RAM copy on first access, for no download benefit at all, because a local bundle is never downloaded. (2) **Storage cost, remote only:** a *downloaded* LZMA bundle is recompressed on the way into the bundle cache — "For downloaded bundles, LZMA avoids the slow load time by recompressing the downloaded bundle when storing it in the AssetBundle cache" — and `Caching.compressionEnabled` (default `true`, "fast LZ4 algorithm") makes that LZ4, so cached size ≠ downloaded size. LZMA is unsupported on the Web platform: "The Web platform doesn't support LZMA compression. Use LZ4 compression instead." And compression does **not** change the in-memory size of loaded content, so "LZMA to save memory" is always wrong. [Unity Manual 6000.1 AssetBundle compression formats; Addressables 2.x Content Packing & Loading schema; `Caching.compressionEnabled` ScriptReference; Addressables 1.19 FAQ for the in-memory statement]
**Symptom in a build** First-load spikes and a transient RAM peak on the local path; on remote content, cached storage that does not match the download size you budgeted; on WebGL, load failures.
**Detect** Group inspector → *Content Packing & Loading* → **Asset Bundle Compression** against the group's paths; CPU timeline at first load.
**Fix** LZ4 (or Uncompressed where storage is cheap and load latency matters) for local; LZMA only for remote-only groups where download bytes dominate. Decide per group from measured build size and device load time.
**See** [bundle-packing.md](bundle-packing.md) §2 · [remote-content.md](remote-content.md) §4

### PK3 — Split volatile content from immutable content
**Smell** Seasonal/event/skin assets in the same group as shared shaders, skeletons, core environments.
**Why it is wrong** The patch unit is the bundle **file**: any edit re-hashes the whole bundle, republishing immutable neighbours; in a static group, edits also drag their transitive dependents into the content-update group.
**Symptom in a build** A patch dominated by a bundle whose content mostly did not change — "2 KB texture tweak, 50 MB download".
**Detect** Diff the Build Layout Reports of build N and N+1: which bundles changed hash, and did anything in them actually change? The content-update preview window listing entries you never edited is the same signal.
**Fix** Group by update cadence first, then by co-load probability: shared-immutable content in a group you genuinely never touch; volatile content in small groups whose whole-bundle reissue is cheap.
**See** [content-update.md](content-update.md) §6 · [bundle-packing.md](bundle-packing.md) §3

### PK4 — Do not run the duplicate-dependency Fix on a shipped project
**Smell** Analyze → *Check Duplicate Bundle Dependencies* → **Fix Selected Rules** on a live project.
**Why it is wrong** It moves all duplicates into one new isolation group with fresh schema settings — compression, paths and update restriction you did not choose — changing bundle count, dependency fan-out and update restrictions at once. Multi-object assets (FBX) are documented false positives and the fix can leave neither group with the full asset; some duplication is intentional (region/locale/platform-exclusive cohorts). The rule also triggers a full build, so it is not a cheap CI lint. [Addressables 1.21 / 2.5 Analyze docs]
**Symptom in a build** A patch containing far more bundles than the change set; shared content suddenly local or non-updatable; total size moving the wrong way.
**Detect** Diff group layout before/after; inspect the new group's compression, paths and update restriction; rebuild and compare total size, bundle count and per-load bundle dependency counts.
**Fix** Treat the rule's **report** as the deliverable; move shared dependencies by hand into purpose-built groups whose settings match their volatility and locality. Use the Report window's Duplicated Assets view for routine monitoring.
**See** [bundle-packing.md](bundle-packing.md) §5

### PK5 — Do not conclude anything about packing without a build report
**Smell** "Pack Separately is faster", "fewer bundles is better", "10 MB per bundle is optimal" — with no report.
**Why it is wrong** Bundle contents, implicit assets, duplication, dependency fan-out and patch size are build *outputs*; none is inferable from group settings or folder taxonomy. No official source gives a bundle-size target, and Unity's guidance is explicitly conditional on platform and usage.
**Symptom in a build** Repacking work that changes nothing measurable, or makes total size worse (PK6).
**Detect** Ask for the artifact: `Library/com.unity.addressables/buildReports` via the Report window [Addressables 1.21.8+, Unity 2022.2+], or the `buildlayout` file (`.txt`/`.json`) with **Debug Build Layout** enabled in Preferences — from a build of the actual target platform.
**Fix** Observation → Build Layout evidence → hypothesis → packing change → rebuild → compare the same fields. Name which of total size / bundle count / catalog size / bundles loaded per scenario / peak memory / duplicated bytes / patch size / download completion rate / build time the change improves *and* worsens.
**See** [bundle-packing.md](bundle-packing.md) §6 and §7 · [profiling.md](profiling.md) §1

### PK6 — Do not "fix" duplication by splitting everything apart
**Smell** Pack Separately over hundreds of assets; "we made every dependency Addressable".
**Why it is wrong** Every non-Addressable shared material/texture/shader is copied into each bundle that references it, so splitting *creates* duplication; and hundreds of bundles add per-bundle memory overhead, catalog bloat, download queueing at the concurrency limit, and wider fan-out so more bundles load per request. Marking a *folder* Addressable does not give per-asset bundles either — the whole folder becomes one bundle.
**Symptom in a build** Total build size grows while asset count does not; catalog grows; more bundles loaded per gameplay scenario.
**Detect** Report window → **Duplicated Assets** and "Data from Other Assets"; catalog size in StreamingAssets; per-load bundle count in the Profiler module.
**Fix** Make *shared* dependencies Addressable — in their own group, grouped by co-usage — not all dependencies; keep all sprites of one atlas in one bundle and mark the SpriteAtlas itself Addressable.
**See** [bundle-packing.md](bundle-packing.md) §4 and §7

---

## Remote and patch

### RM1 — Gate remote content on a fresh download size
**Smell** Remote keys going straight into `LoadAssetAsync`; no `GetDownloadSizeAsync`, no progress, no consent; or a `long _downloadSize` computed once at boot.
**Why it is wrong** Download and load are separate stages. `GetDownloadSizeAsync` returns bytes *still needed*, accounting for the cache — so the number is cache-relative and stale after any cache change, catalog update or OS eviction. On **WebGL it always returns the full AssetBundle size regardless of caching**, and Addressables has no disk-space guard. [Addressables 2.5 doc; the call only became a real async operation in 2.7.0, so a spike on the confirmation screen on ≤2.6.x may be the size call itself]
**Symptom in a build** A "loading" spinner that is actually a multi-MB cellular download; failures on metered connections; store-policy problems; download failures deep into a preload on a nearly full device.
**Detect** `rg -n "GetDownloadSizeAsync|DownloadDependenciesAsync|GetDownloadStatus" --glob "*.cs"` — zero hits in a project with remote groups is systemic. Cross-check which groups are actually remote.
**Fix** The staged gate: catalog check → size (queried immediately before the prompt) → storage/connectivity check → consent if required → `DownloadDependenciesAsync` with byte progress → verify → load → warm up → enter. Size storage from *cached* bytes, not downloaded bytes (LZMA is recompressed to LZ4 in cache).
**See** [remote-content.md](remote-content.md) §4.6 · [async-patterns.md](async-patterns.md) §1

### RM2 — Update catalogs only where the live handle set is empty
**Smell** `UpdateCatalogs()` on app resume, on a timer, or behind a "check for updates" button reachable during gameplay.
**Why it is wrong** Updating a catalog while content from the related bundles is loaded is documented as conflict-prone ("there might be conflicts between the loaded AssetBundles and the updated versions"), and the update is documented to block all other Addressables requests while it runs (the package source does not enforce that — [remote-content.md](remote-content.md) §3.4 — so nothing sequences it for you). A retained `LoadContentCatalogAsync` handle makes the update return the cached operation instead of a fresh download. [Addressables 2.1 doc]
**Symptom in a build** Mixed-version content, wrong or missing assets after a live update, an update that appears to succeed but serves the old catalog, or a multi-second freeze on a slow CDN.
**Detect** `rg -n "UpdateCatalogs|CheckForCatalogUpdates|LoadContentCatalogAsync" --glob "*.cs"` and trace *when* each runs relative to scope lifetimes; check **Unique Bundle Ids** in `AddressableAssetSettings` and whether catalog handles auto-release.
**Fix** Only at a boundary where the live set is provably empty (bootstrap/title, after all gameplay scopes are disposed) — which requires the ownership registry. `CheckForCatalogUpdates` defaults to `autoReleaseHandle: true`, so copy its `Result` in the `Completed` callback or pass `false`. Enable *Unique Bundle Ids* only if updating while loaded is unavoidable, and state the documented cost, which is **memory, not only patch size**: it "can increase memory consumption since you will still have the original AssetBundles in memory after loading the updated ones." The documented alternatives are the ones to try first — "update the catalog before loading assets or unload the AssetBundles before the updating the catalog."
**See** [remote-content.md](remote-content.md) §3.4 · [content-update.md](content-update.md) §5

### RM3 — Archive `addressables_content_state.bin` per release
**Smell** The file lives only in `Assets/` on `main`, overwritten by each build; a human picks it in a file dialog.
**Why it is wrong** It is the only diff base for *Update a Previous Build*. Without the released build's copy the next "patch" is a full content build with new bundle filenames — every client re-downloads everything. Patching against the wrong copy (a previous *patch* rather than the released *build*) silently uses a wrong bundle-identity baseline, and an update build does **not** advance the file.
**Symptom in a build** A patch that is effectively a full download; `Original: {0}  Current: {1}` catalog-path errors; content that never reaches live clients.
**Detect** Ask for the artifact path of the file for the currently live build; a linear `git log` of overwrites is the smell. Compare `AddressablesContentState.playerVersion` with the shipped player's version.
**Fix** CI publishes it as an immutable artifact keyed `(platform, PlayerVersionOverride)`; branch per release; the update build selects it by path, never by dialog. Set **Player Version Override** so catalog names are deterministic rather than timestamped. [Build path of `addressables_content_state.bin` configurable **1.17.5-preview+** — CHANGELOG "Added option to set the build path of addressables_content_state.bin file."; serialization changed at **2.10.0** ("Replace deprecated BinaryFormatter"), and 4.0.1 source confirms the new format is detected by a leading marker — `LegacyFormatConverter.ContentStateVersionMarker = { 0x41, 0x43, 0x53, 0x01 }`, commented `Version marker for content state files (.bin): "ACS" + version 1` — so pre-2.10 files lack it and go through the legacy converter path]
**See** [content-update.md](content-update.md) §2 and §7

### RM4 — Release download handles; never await an auto-released one
**Smell** A long-lived field holding a `DownloadDependenciesAsync` handle "for progress"; or `await Addressables.DownloadDependenciesAsync(key, autoReleaseHandle: true);`
**Why it is wrong** "The returned handle must be released before Assets can be loaded from the downloaded bundles", and a retained download handle keeps those bundles referenced — inflating memory in the phase where you can least afford it. Conversely, awaiting an auto-released operation is unsafe: if it already completed or **failed**, the untyped awaiter sees an invalid handle and completes as *success*, and any `finally { Release }` double-releases. [Addressables 2.5 docs; UniTask 2.5.x awaiter behaviour source-verified]
**Symptom in a build** "Peak memory doubled after we added a preload step"; gameplay proceeding after a download that logged an error; invalid-handle throws in the same frame.
**Detect** `rg -n "DownloadDependenciesAsync|autoReleaseHandle" --glob "*.cs"`; each hit needs an explicit flag and a release path.
**Fix** Own it, read status yourself, release in `finally`.
```csharp
var dl = Addressables.DownloadDependenciesAsync(key, autoReleaseHandle: false);
try
{
    while (!dl.IsDone) { ui.ShowBytes(dl.GetDownloadStatus()); await UniTask.NextFrame(ct); }
    if (dl.Status == AsyncOperationStatus.Failed) throw dl.OperationException;
}
finally { if (dl.IsValid()) Addressables.Release(dl); }   // must precede loading from these bundles
```
**See** [addressables-runtime.md](addressables-runtime.md) §6 · [remote-content.md](remote-content.md) §4.6

### RM5 — Drive download UI from bytes, not `PercentComplete`
**Smell** `progressBar.value = handle.PercentComplete;` on a download screen; or `if (size == 0) EnterGameplay();`
**Why it is wrong** `PercentComplete` is evenly weighted across sub-operations, so a 1 MB and a 400 MB bundle each count for half — the bar jumps then hangs. And a download size of 0 means *cached on disk*, not bundle loaded, asset loaded, shaders warmed or textures uploaded. UniTask's `IProgress` for handle awaits also reports `PercentComplete` on ≤2.5.5 and `GetDownloadStatus().Percent` on 2.5.6+ — the same code means different things across that boundary.
**Symptom in a build** A bar that leaps to 50% and stalls; a bar that reaches 100% and is followed by hitching; local content reporting ~0 until completion.
**Detect** `rg -n "PercentComplete" --glob "*.cs"`; check which metric each progress surface uses.
**Fix** `GetDownloadStatus()` (`DownloadedBytes`/`TotalBytes`) for download UI — knowing that a fully-cached cohort reads 0 until `IsDone`, then 1 — formula and doc-vs-source note in [addressables-runtime.md](addressables-runtime.md) §1. Keep `PercentComplete` for logs, and model download → load → instantiate → warm-up separately in the UI.
**See** [addressables-runtime.md](addressables-runtime.md) §1 · [async-patterns.md](async-patterns.md) §1.2 · [remote-content.md](remote-content.md) §4.6

### RM6 — Keep the environment out of the built catalog
**Smell** A literal hostname in the profile's `RemoteLoadPath`; a release process that is "someone switches the active profile"; `CcdManager` configured after something already touched Addressables.
**Why it is wrong** The remote load path is baked into the catalog at content-build time, so one build can never serve both staging and production — teams then rebuild per environment, invalidating bundle hashes and the content-state pairing. Any `Addressables` call initializes the system against the profile-baked values, so a late `CcdManager` assignment is ignored. The documented default remote load path is `localhost`.
**Symptom in a build** An app that works on the office network and nowhere else; a staging build pulling production content, intermittently; a patch published to a URL no installed player queries (`"Current 'Remote Catalog Load Path' does not match load path of original player."`).
**Detect** Grep the built catalog's internal ids for a literal hostname (or read the group inspector's Path Preview); log resolved paths, `CcdManager` values and the first bundle URL at init; assert the active profile in the build script against an allowlist.
**Fix** Profiles are per-environment and immutable per release; CI sets `activeProfileId` explicitly and asserts it against the content state file. Where the host must be runtime-decided use a static-property path variable or `InternalIdTransformFunc`, and keep `[BuildTarget]` bracketed — platform *is* a build-time fact. One explicit bootstrap sets `CcdManager` before anything touches Addressables.
**See** [remote-content.md](remote-content.md) §2 · [content-update.md](content-update.md) §7

### RM7 — Do not size a patch as a byte delta
**Smell** An estimate of the form "patch size ≈ size of changed assets".
**Why it is wrong** The delivery unit is the bundle file: a 2 KB texture tweak inside a 50 MB non-static bundle is a 50 MB download. Hash-in-filename bundles re-hash their dependents when a shared bundle changes, so one edit can cascade; an editor patch bump alone changes bundle bytes unless *Strip Unity Version From AssetBundles* is enabled [Addressables 1.18.9+]; non-deterministic group population or dated bundle names make every build a full download.
**Symptom in a build** Patch estimates wrong by an order of magnitude; "another 400 MB" complaints.
**Detect** Size the patch as the sum of bundle **files** whose names/hashes changed between two Build Layout Reports, validated with `GetDownloadSizeAsync` against a realistically cached client. Two builds from the same commit producing different hashes is its own finding.
**Fix** Split by volatility (PK3); freeze `Internal Bundle Id Mode`, `Internal Asset Naming Mode`, `Contiguous Bundles` and naming settings for the life of a player release — changing them invalidates the content state file; keep group population deterministic.
**See** [content-update.md](content-update.md) §6 · [bundle-packing.md](bundle-packing.md) §8

### RM8 — Clean the bundle cache on a live-updating title
**Smell** No `CleanBundleCache` and no `UpdateCatalogs(autoCleanBundleCache: true)` anywhere; or `Caching.ClearCache()` wired to a support button.
**Why it is wrong** Superseded bundles accumulate and time-based eviction does not run on mobile, so device storage grows until the OS reclaims it or the user uninstalls. The opposite mistake is worse: `Caching.ClearCache()` wipes everything already downloaded, forcing a full re-download at the worst moment.
**Symptom in a build** "The app is 9 GB"; install/patch failures on storage-tight devices rather than any Addressables error; or a support flow that triggers a multi-GB re-download.
**Detect** `rg -n "CleanBundleCache|autoCleanBundleCache|ClearDependencyCacheAsync|Caching\.ClearCache" --glob "*.cs"`; report `Cache.spaceOccupied` in telemetry over an install's lifetime.
**Fix** `UpdateCatalogs(autoCleanBundleCache: true)` at the patch boundary, or `CleanBundleCache` after init/catalog load — releasing its handle. Use `ClearDependencyCacheAsync` narrowly for repair, via the `AsyncOperationHandle<bool>` overload and awaited (the `void` family gives no completion and no error, and an immediate reload races the clear). Gate `Caching.ClearCache()` behind a debug build.
**See** [remote-content.md](remote-content.md) §4.5

---

## Testing and verification

### VF1 — Do not verify ownership in Use Asset Database play mode
**Smell** CI and manual QA on *Use Asset Database (Fastest)*; a "verified fixed" claim with no stated play mode script.
**Why it is wrong** That mode "loads Assets directly through the Asset database for quick iteration with no analysis or AssetBundle creation" — no bundles, no dependency graph, no remote fetch, unrepresentative timing. Bundle refcounts, post-release destruction, download gating and catalog behaviour are *structurally* unreproducible there. [names are Use Asset Database / Simulate Groups / Use Existing Build on 1.19+; Fast / Virtual / Packed earlier. **Simulate Groups is a 1.x-only tier** — mirror evidence, and the caveat to confirm the dropdown in the project's own Editor before naming the tier, in [addressables-runtime.md](addressables-runtime.md) §8]
**Symptom in a build** Bugs that appear only in QA/device builds; "works in editor" reports.
**Detect** Groups window → **Play Mode Script**, and the CI configuration. Also check the Addressables Profiler module's prerequisites: Unity 2021+ (2022.2+ for detail), the Unity Profiling Core API package, **Debug Build Layout** enabled, **Use Existing Build**. On 1.x the equivalent is the Event Viewer (needs *Send Profiler Events* plus a new content build); that setting no longer exists on 2.x — removed with the Event Viewer in 2.0.3, which teams routinely waste a day looking for.
**Fix** On **1.x**, three tiers: Use Asset Database for iteration; **Simulate Groups** for ownership/refcount work (it routes through `ResourceManager` "as if they were loaded through bundles"); **Use Existing Build** for anything memory, timing, remote or Profiler-module related. On **2.x and above the middle tier is gone** (see the note above), so it is two tiers and every ownership/refcount claim has to be made under **Use Existing Build** — which is also the only mode the Addressables Profiler module supports. Assert refcounts at teardown in an integration test.
**See** [addressables-runtime.md](addressables-runtime.md) §8 · [profiling.md](profiling.md) §2

### VF2 — Do not ship a performance claim without a device measurement
**Smell** "We switched to UniTask so loading no longer allocates"; "Pack Together made it faster"; an Editor Profiler screenshot as evidence.
**Why it is wrong** Editor Play mode shares the process with the Editor and always reports more; `backgroundLoadingPriority` has no effect in the Editor; the async state machine is a **class** in debug builds and a **struct** in release builds; `GC.Alloc` sample *time* is synthetic (read bytes); Deep Profile reorders the top offenders. And UniTask only removes allocation from the await machinery — bundle metadata, decompression, texture upload, shader warm-up and instantiate spikes are untouched.
**Symptom in a build** Optimisations that do not reproduce on device; regressions shipped as improvements.
**Detect** Ask which build configuration, which device, which counter. No answer is the finding.
**Fix** State hypothesis / measurement / conclusion separately; measure in a release-code-optimised player build on the lowest-spec target; for build-time settings do an A/B rebuild and diff the same report fields. Disable UniTask Tracker stack-trace capture before timing anything ("performance impact: high").
**See** [profiling.md](profiling.md) §1 and §7 · [unitask.md](unitask.md) §1.3

### VF3 — Reset static state explicitly; do not trust domain reload
**Smell** Static caches, singletons or handle dictionaries with no reset hook in a project with *Enter Play Mode Options* / *Disable Domain Reload*; no shutdown path for in-flight loads.
**Why it is wrong** With domain reload disabled, statics survive play-mode exit while `ResourceManager` state resets. UniTask also tears its PlayerLoop runners down around the play-mode boundary: `PlayerLoopHelper` subscribes to `EditorApplication.playModeStateChanged` and, on `PlayModeStateChange.EnteredEditMode` **or** `ExitingEditMode`, does `runner.Run(); runner.Clear();` (and the same for the continuation queue) with the comment "run rest action before clear". So already-queued continuations get one flush, but anything that *would* have been scheduled after the clear — including a `finally` that was going to release a handle — never runs. "Release in `finally`" is therefore not sufficient on its own. [UniTask 2.5.11 `PlayerLoopHelper.cs` source-verified — note the states are `EnteredEditMode`/`ExitingEditMode`, not `ExitingPlayMode`]
**Symptom in a build** Editor-only release warnings on the second Play; stale statics; leaks that exist only in the editor and get dismissed as noise.
> Unverified: that the error `"Addressables.Release was called on an object that Addressables was not previously aware of…"` is *caused by* Enter Play Mode Options. The mechanism above is source-verified; the correlation comes from a community report whose issue-tracker page now 404s. Reproduce locally before asserting it to a team.
**Detect** `rg -n "RuntimeInitializeOnLoadMethod|InitializeOnLoad|EnterPlayModeOptions" --glob "*.cs"`; Project Settings → Editor → Enter Play Mode Settings; ask whether the app has a single shutdown entry point.
**Fix** One root scope disposed from an explicit shutdown path (`Application.quitting` / `OnApplicationQuit` / an editor play-mode-exit hook), plus a `[RuntimeInitializeOnLoadMethod]` reset for every static cache. Pair every `finally` with a token on every await *and* a registry that owns handles from creation, so ownership never depends on a continuation running.
**See** [asset-ownership.md](asset-ownership.md) §3 · [templates/AssetScope.cs](../templates/AssetScope.cs)
