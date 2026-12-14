# The review pass: intake, checklists, severity, output

**Read this when** you are actually running a review and need the running order, the pass/fail questions, or the
shape of the write-up. This file is **operational only** — every row points at the sibling file that owns the
theory, and none of it is re-explained here. Use §4 as the inner loop (it is the highest-yield thing in this
skill), §1 as the output contract, and §6 when the honest answer is "I need an artifact." Run the version probe in
[sources.md](sources.md) §3 before the first version-scoped sentence you write; findings without a version scope
get applied to the wrong branch later.

## Contents

- [0. Running order](#0-running-order)
- [1. Review output template](#1-review-output-template)
- [2. Intake: establish this before reviewing anything](#2-intake-establish-this-before-reviewing-anything)
- [3. Domain checklists](#3-domain-checklists)
- [4. Per-call-site micro-checklist (the inner loop)](#4-per-call-site-micro-checklist-the-inner-loop)
- [5. Severity](#5-severity)
- [6. Escalation triggers](#6-escalation-triggers)
- [7. Ten-minute triage sweep](#7-ten-minute-triage-sweep)

---

## 0. Running order

| # | Step | Output | Skip when |
|---|---|---|---|
| 1 | **Intake** (§2) | the four version numbers, platform set, local/remote, live-service or shipped-once, budget, which artifacts exist | never skip the versions; you may state the rest as an explicit assumption |
| 2 | **Route** | which sibling files this question actually touches (SKILL.md Step 1) | — |
| 3 | **Per-call-site loop** (§4) | one findings row per load site | there is no code under review (pure design question) |
| 4 | **Domain checklists** (§3) | only the sections the routing touched | — |
| 5 | **Severity sort** (§5) | correctness bugs first, then design risk, then measurable-only | — |
| 6 | **Escalate** (§6) | artifact requests with the conclusion each answer would license | the artifact already exists |
| 7 | **Write up** (§1) | the template, empty headings dropped | small factual API question — answer directly (SKILL.md "Triage first", class A) |

Calibration rule from SKILL.md: demanding a Build Layout Report before answering *"what does
`releaseDependenciesOnFailure` do?"* is a failure of calibration, not rigour. The reverse is equally wrong:
answering *"should we Pack Together?"* as if it were factual.

---

## 1. Review output template

Copy this skeleton. Drop headings that are genuinely empty rather than padding them.

```text
Diagnosis
Recommended architecture
Async / lifecycle concerns
Addressables ownership
Packing implications
Performance implications
Code / pseudocode
How to verify
Risks / trade-offs
```

| Heading | Belongs here | Does **not** belong here |
|---|---|---|
| **Diagnosis** | What is actually wrong, most severe first (§5 ordering), each with the concrete failure scenario — inputs/state → wrong behaviour. Version scope on every behavioural claim | fixes; praise; a list of everything you looked at; "consider maybe" hedging on a real defect |
| **Recommended architecture** | The ownership/lifetime model you are proposing *and why this one* over the alternatives ([asset-ownership.md](asset-ownership.md) §3); the scope map; where the service seam sits | a framework tour; every option surveyed with no pick |
| **Async / lifecycle concerns** | Cancellation semantics per call site, where exceptions are observed, teardown ordering (cancel → drain → release → dispose), lifecycle-edge mismatches ([async-patterns.md](async-patterns.md) §3, §5) | UniTask mechanics tutorials — link [unitask.md](unitask.md) |
| **Addressables ownership** | Per resource: who loads / who owns the handle / who retains / who releases / on which code path. Name the model in use and the one the code pretends to use | restating the interrogation questions without answering them |
| **Packing implications** | Group-topology consequences of the code change, and vice versa; label/cohort consequences. Say "no packing implication" when there is none | any strong packing verdict without a Build Layout Report — that is an §6 escalation, not a finding |
| **Performance implications** | Mechanism-level statements with version scope, each explicitly labelled *mechanism* / *hypothesis* / *measurement* ([profiling.md](profiling.md) §1) | unmeasured hypotheses phrased as optimizations; ms figures read off `GC.Alloc`; Editor numbers |
| **Code / pseudocode** | The corrected shape: `UniTask<T>`, `CancellationToken` last and threaded, the handle named and registered before the first `await`, `try/finally` or `using` around ownership (asset release is synchronous; `await using` only where teardown genuinely awaits, e.g. a scope's `DisposeAsync` — [asset-ownership.md](asset-ownership.md) §2), one release site. Under ~40 lines; point at [../templates/](../templates/) for the full thing | a whole framework; APIs you have not version-checked; snippets where the reader cannot see who releases |
| **How to verify** | The exact capture: which module, which column/field, which play mode, which device, what result would **refute** you. Build Layout field names from [bundle-packing.md](bundle-packing.md) §6; Profiler columns from [profiling.md](profiling.md) §2.2 | "profile it"; "check the Memory Profiler" |
| **Risks / trade-offs** | What the recommendation costs (memory, patch size, bundle count, teardown latency, build time), what you assumed, and what would change the answer | a disclaimer paragraph; repeating the diagnosis |

**Two rules that apply to every heading.**

1. **State assumptions inline, where they load-bear.** "Assuming these groups are remote (I could not read the
   profile), …". An assumption stated once at the top gets lost; one stated next to the claim it supports is
   auditable.
2. **Separate verified from hypothesized in the sentence, not in a footnote.** Three labels, used literally:
   *mechanism* (documented/source-verified, with version scope), *hypothesis* (a causal claim about *this*
   project that a named capture could refute), *measurement* (a capture that exists, with device + build type +
   play mode + content-build identity). A conclusion requires a hypothesis plus a measurement that could have
   refuted it and did not. Anything unverifiable gets the standing marker:

```text
> Unverified: <claim>. Verify via <doc URL pattern | source file + tag | editor window path | measurement>
> before relying on it.
```

---

## 2. Intake: establish this before reviewing anything

Most wrong reviews are wrong because one of these was assumed. Ask, or state the assumption in the write-up.

| # | Establish | How | Why the answer changes the review |
|---|---|---|---|
| 1 | **Unity / Addressables (resolved) / UniTask / settings present** | [sources.md](sources.md) §3 probe: `ProjectSettings/ProjectVersion.txt`, `Packages/packages-lock.json`, `Assets/Plugins/UniTask/package.json` or the git tag, `ls Assets/AddressableAssetsData` | Half the tools and most of the cancellation surface do not exist in half the shipped lines. UniTask is usually vendored — the manifest is not proof; use the file-level greps in [sources.md](sources.md) §3.3 |
| 2 | **Target platforms** | Player settings / build scripts | WebGL removes `handle.Task`, `WaitForCompletion`, the thread pool, LZMA and the file-system bundle cache; Switch/Steam-style platforms remove the content-update workflow entirely; mobile has no time-based cache eviction |
| 3 | **Local vs remote content** | group Build & Load Paths + **Path Preview**; group `.asset` path ids ([remote-content.md](remote-content.md) §2) | Decides whether download gating, catalogs, CDN, cache and patching are in scope at all. Also decides whether `WaitForCompletion` is merely bad or forbidden |
| 4 | **Live-service or shipped-once** | ask; corroborate with **Build Remote Catalog** and whether `addressables_content_state.bin` is archived per release | Shipped-once: patch size and update restrictions are out of scope. Live-service: they are the review. `Build Remote Catalog` off at release means the line can never be patched ([content-update.md](content-update.md) §1) |
| 5 | **Memory budget, in bytes, per scope, on the lowest-spec target** | ask for the number | A retention decision with no budget cannot be wrong, which is itself the finding ([asset-ownership.md](asset-ownership.md) §7) |
| 6 | **Which artifacts exist** | `ls Library/com.unity.addressables/` (buildlayout / buildlayout.json), `ls Library/com.unity.addressables/buildReports/`, any Profiler/Memory Profiler capture, the shipped catalog, the content state file | Determines whether packing/performance statements are findings or §6 requests. `buildlayout.json` is the 2.x name; `buildlayout`(+`.txt`) on 1.18–1.21 |
| 7 | **Play Mode Script the team tests in** | Groups window → Play Mode Script; plus CI config | **Use Asset Database (Fastest)** builds no bundles: refcount, unload, dependency-bloat and remote failures are structurally unreproducible, and the Addressables Profiler module refuses to run. Any "cannot reproduce" / "verified fixed" claim from that mode is void ([addressables-runtime.md](addressables-runtime.md) §8) |
| 8 | **Is Debug Build Layout enabled on the machine that builds release content, and does `buildReports` survive CI** | Edit > Preferences > Addressables; CI artifact list | Without it there is no build-layout evidence and the Profiler module cannot resolve runtime data — that is finding #1 before any packing conversation |
| 9 | **Where evidence came from** | ask: device or Editor, development or release build, clean install or warm cache, which frames | Editor Play mode shares the process with the Editor; `backgroundLoadingPriority` has no effect in the Editor; UniTask's state machine is a class in Debug and a struct in Release ([profiling.md](profiling.md) §7) |
| 10 | **Content build system** | AssetBundles, or **Content Directories** `[Addressables 3.x/4.x, gated at Unity 6000.6.0b1+]` | Content directories can unload individual assets, so "you cannot unload part of a bundle" and the whole bundle-memory model do not transfer, and the Profiler module has no data for those groups |

---

## 3. Domain checklists

Each row is pass/fail. A row you cannot answer from the code is a finding, not a gap in your understanding. Run
only the sections your routing touched.

### 3.1 Async and cancellation → [unitask.md](unitask.md), [async-patterns.md](async-patterns.md)

- [ ] No `async void` outside a Unity callback signature that genuinely forces it; forced sites delegate immediately to `async UniTaskVoid`/`UniTask` with a token.
- [ ] Every `.Forget()` has a named observation point: `Forget(handler)`, an internal `try/catch` that also releases, or a project-wide `UniTaskScheduler.UnobservedTaskException` subscription. "It logs to the console" counts only if someone reads device logs.
- [ ] `UniTaskScheduler.PropagateOperationCanceledException = true` in development builds — otherwise cancelled-and-leaked pipelines produce **zero** output.
- [ ] `CancellationToken` is the last parameter on every async method and threaded from a real lifetime root; no `CancellationToken.None` / `default(CancellationToken)` on a load.
- [ ] `ct.ThrowIfCancellationRequested()` **before** creating any handle — an already-cancelled token makes `ToUniTask` return `UniTask.FromCanceled` before release logic runs `[UniTask 2.5.2 → 2.5.11, issue #684]`.
- [ ] No `UniTask`/`UniTask<T>` stored in a field, property, dictionary or list (single-consume). Shared waits use `UniTaskCompletionSource<T>`, `AsyncLazy` (+ fault eviction) or `Preserve()` — never `AutoResetUniTaskCompletionSource`.
- [ ] No `catch (Exception)` around a load without the filter `when (!(ex is OperationCanceledException))`.
- [ ] Every handle await has a named shape ([async-patterns.md](async-patterns.md) §3.2): **land-then-check** or **owned-preempt**. A **polled-token** await (`ToUniTask(cancellationToken: ct)` / `WithCancellation(ct)`) is a finding on UniTask ≤ 2.5.11 — P1 where a cancel can be followed by another load of the same type *anywhere in the process* while the first is in flight, P2 otherwise. One such site can corrupt correctly written awaits elsewhere (shared source pool), so sweep the whole project and its plugins, not only the file under review.
- [ ] No `AttachExternalCancellation` / `.Timeout()` wrapped around a load *method* whose result is the only route to the handle. (`AttachExternalCancellation` on a handle that already has an owner is the **owned-preempt** shape, and is fine.)
- [ ] Timeouts use `DelayType.Realtime` (scaled `DeltaTime` never fires at `Time.timeScale == 0`); one `TimeoutController` per concurrent operation; a cancelled CTS is replaced, not reused.
- [ ] Every `cancelImmediately: true` site is justified: the continuation — including `Addressables.Release` — runs on the canceller's stack and thread `[UniTask 2.5.0+]`.
- [ ] Teardown order is **cancel → drain → release → dispose**, and the drain's token is *not* the one just cancelled.
- [ ] Nothing touches a Unity object after `SwitchToThreadPool` / `RunOnThreadPool(configureAwait: false)` without a `SwitchToMainThread` hop.
- [ ] Token roots exist per lifetime: `destroyCancellationToken` / `Application.exitCancellationToken` `[Unity 2022.2+]` or `GetCancellationTokenOnDestroy()`; a **per-enable/disable CTS** where loads start in `OnEnable` (destroy tokens are destroy-scoped).

### 3.2 Ownership and release → [asset-ownership.md](asset-ownership.md), [addressables-runtime.md](addressables-runtime.md)

- [ ] Every load site names its handle and registers it with an owner **before the first `await`**, with nothing throwable in between.
- [ ] Exactly **one** release site per handle; the owner's release is idempotent (`if (!_released)`), not the handle's — a second `Release()` throws a bare `System.Exception("Attempting to use an invalid operation handle")`.
- [ ] Release happens on the failure path too, and on cancel; failed operations still hold a reference.
- [ ] Exactly one cancel-path release owner per await: `autoReleaseWhenCanceled: true` `[UniTask 2.5.2+; spelled autoReleaseWhenCancelled in 2.5.2 only; absent ≤2.5.1]` **XOR** an owner `finally`/registry **XOR** `handle.ToAwaitable(ct)` `[Addressables 4.0.0+]`. Two is a double release.
- [ ] `Addressables.Release(handle)` rather than `Release(object)` in production code; every `Release(` argument read by eye.
- [ ] `ResourceManager.Acquire` sites balanced by their own releases (the generic overload returns a **new** handle that must also be released); acquire happens *before* hand-off.
- [ ] No static `Dictionary<..., AsyncOperationHandle>` without an eviction policy and a `[RuntimeInitializeOnLoadMethod]` reset (statics survive play-mode exit with Domain Reload disabled while `ResourceManager` state resets).
- [ ] Game-level refcount and Addressables refcount are not conflated: one handle per key from a registry, **or** one `Acquire` per consumer — never both.
- [ ] No shared-load cache stores a faulted operation (`AsyncLazy` caches faults permanently); a cancelling requester does not release or evict the shared entry.
- [ ] Load and release sit on the **same** lifecycle edge (not `OnEnable` load / `OnDestroy` release, which is N loads and 1 release; not `OnEnable`/`OnDisable` on pooled content, which is churn).
- [ ] `DownloadDependenciesAsync` handles released before assets load from those bundles (`autoReleaseHandle` defaults to **false**); `GetDownloadSizeAsync` handles released at all (no auto-release overload exists).
- [ ] No `AssetReference` field on a shared ScriptableObject/config used as a load slot — it caches one handle and the second load returns `default`.
- [ ] Nothing treats `IsDone` as "finished" (it is `true` for a released handle) or reads `Result`/`Status`/`OperationException` on a path that can run post-release; the guard is `IsValid()`.
- [ ] Retention is a **held handle** — not `DontDestroyOnLoad`, not `HideFlags`, not a `[SerializeField]`.
- [ ] Scoped/registered ownership is not defeated by an assembly boundary violation: the file list from `rg -l "UnityEngine\.AddressableAssets|UnityEngine\.ResourceManagement"` is contained in the asset-service assembly.

### 3.3 Instantiate and pooling → [addressables-runtime.md](addressables-runtime.md) §4, [asset-ownership.md](asset-ownership.md) §6

- [ ] Each spawn path is deliberately `InstantiateAsync(trackHandle: true)` (one operation and one refcount **per instance**) or `LoadAssetAsync` + `Object.Instantiate` (**+1 total** regardless of instance count) — and the choice matches spawn frequency.
- [ ] No `InstantiateAsync` inside a spawner, weapon, VFX system, loop or per-frame method.
- [ ] Every pool's lifetime is strictly inside its prefab handle's lifetime; the pool holds its own `Acquire`d reference so the ordering is structural. Teardown: stop producers → reclaim instances → `pool.Clear()` → release the prefab handle, in that order.
- [ ] No `Object.Destroy` on an `InstantiateAsync` result; no `ReleaseInstance` on a pooled `Object.Instantiate` copy; no pool fed from both provenances.
- [ ] No bare `Addressables.ReleaseInstance(go);` — the `GameObject` overload returns `false` **with no log** for untracked instances (`trackHandle: false`, or never Addressables-created). The handle overloads always return `true`, so checking those is meaningless.
- [ ] `ObjectPool<T>` `maxSize` exceeds measured peak concurrency (over-limit releases are destroyed via `actionOnDestroy`), `collectionCheck: true` outside measured hot paths, warm-up explicit rather than assumed from `defaultCapacity` `[Unity 2021.1+]`.
- [ ] Instantiation is understood as **synchronous** in both APIs — `InstantiateAsync` buys bookkeeping, not frame budget.

### 3.4 Concurrency → [async-patterns.md](async-patterns.md) §2, [profiling.md](profiling.md) §5

- [ ] Every `WhenAll` has bounded, known cardinality; data-driven batches use a fixed-degree fan-out.
- [ ] Each child of a fan-out registers its handle **before** awaiting — `WhenAll` is fail-fast and abandons siblings unowned (their exceptions are dropped, not even routed to `UnobservedTaskException`).
- [ ] No `WhenAny` racing loads (losers are never cancelled and a failing loser can win).
- [ ] The binding limiter is named before any parallelism recommendation: web-request queue, local IO, bandwidth vs latency, decompression CPU, main-thread integration, upload buffer, peak memory, dependency serialization, platform.
- [ ] `MaxConcurrentWebRequests` read from the settings asset *together with* the resolved version (default **500** on `[≤1.19.x]`, **3** from `[1.20.0]`; documented recommendation 2–4; clamp 1–1024). Note this gives **zero** protection against a `WhenAll` of local loads.
- [ ] `Application.backgroundLoadingPriority` known for this flow (`Low` 2 ms / `BelowNormal` 4 ms default / `Normal` 10 ms / `High` 50 ms per frame; **no effect in the Editor**), and `High` is only used behind a loading screen.
- [ ] Fan-out over remote keys is batched into **one** `DownloadDependenciesAsync` rather than N calls behind a 3-deep queue.
- [ ] The critical-path key is first in any unordered batch.
- [ ] Peak memory measured **both** ways before choosing; sequential is a legitimate winner on peak.
- [ ] Version hazards checked: parallel `LoadAssetAsync` + `DownloadDependenciesAsync` on the same content was a documented error/crash until `[2.10.0]`; cancelling a scene load mid-flight leaked bundles until `[2.3.1]`.

### 3.5 Group and packing → [bundle-packing.md](bundle-packing.md)

- [ ] A Build Layout Report from a **target-platform** build exists. If not, every packing statement is a hypothesis and the first finding is the missing report (§6).
- [ ] Per group: entry count, Bundle Mode and *actual* bundle count from the report agree with the team's mental model.
- [ ] No group mixes scenes with non-scene assets expecting one bundle (always ≥2); no folder entries under `PackSeparately` expecting per-asset granularity; `PackTogetherByLabel` groups have few, disjoint label sets (bundles follow unique label **sets**).
- [ ] No group lacks a `BundledAssetGroupSchema` (not built by the default script).
- [ ] `UseDefaultSchemaSettings` checked before quoting any group's compression/CRC/naming values.
- [ ] Shared dependencies (shaders, materials, atlases, skeletons, SO graphs) are explicit Addressables in one bundle, or duplication is a stated, justified choice (mutually exclusive cohorts).
- [ ] Commonly-wrong settings audited: LZMA on a local group; `AllPackedAssetsAndDependencies` used as a "speed" flag; CRC "Enabled, Including Cached" on large local bundles; `Dynamic` naming or `GroupGuidProjectIdEntriesHash` on an updateable group; `Use Asset Bundle Cache` off on a remote group; `Include In Build` off on a referenced group.
- [ ] The default group's paths are known — `unitybuiltinshaders` and the MonoScript bundle inherit them, and a local default group freezes their content until the next player build.
- [ ] `Unique Bundle IDs` off unless catalogs are updated mid-session; the team knows it inflates every patch.
- [ ] No numeric bundle-size target is being quoted as guidance; two builds of the same commit produce identical hashes (test it).

### 3.6 Remote content → [remote-content.md](remote-content.md)

- [ ] No environment/host baked in `[]` if it must change without a content rebuild; no `localhost`/LAN IP in a shipping profile.
- [ ] CI selects the profile explicitly, sets remote paths, **reads them back**, asserts an allowed-host regex, and logs the resolved paths. `SetValue` on a typo'd variable name is a silent no-op.
- [ ] `Build Remote Catalog` on, and the released build's `settings.json` catalog URL matches what CI publishes; `Player Version Override` per channel (unset ⇒ UTC-timestamped catalog names).
- [ ] Catalog check policy deliberate: automatic (default) or manual with a bounded `Catalog Download Timeout` (mirror default **0** = none; honored correctly from `[2.9.1]`), plus a "continue on the shipped catalog" offline fallback.
- [ ] `UpdateCatalogs` only at boot / a provably-empty-handle boundary — it **blocks every other Addressables request** and conflicts with loaded bundles. `CheckForCatalogUpdates` results copied out before releasing the handle.
- [ ] `InitializeAsync(false)` and `CheckForCatalogUpdates(false)` handles are not released on a path that can follow a cancel, a timeout or a second call — both are shared with Addressables, not per-call ([pitfalls.md](pitfalls.md) OW12).
- [ ] Secondary catalogs have a sibling `.hash` (else re-downloaded every session) and a deliberate `autoReleaseHandle` (with `false`, the same path returns the cached operation, never a fresh fetch).
- [ ] Hooks (`InternalIdTransformFunc`, `WebRequestOverride`, `CcdManager`) assigned **before any** Addressables call; auth minted per-request rather than at lookup where a queued download can outlive the signature.
- [ ] No `CertificateHandler` that returns `true` unconditionally.
- [ ] Bundle Naming Mode matches the CDN cache policy; `.hash` revalidated, hash-named bundles cached long; publish order bundles → catalog → **`.hash` last**, verified by a HEAD sweep of every internal id.
- [ ] Cache policy stated: `Use Asset Bundle Cache`, `Cache Clear Behavior`, CRC mode; someone calls `CleanBundleCache` / `UpdateCatalogs(autoCleanBundleCache: true)`; device storage measured, not derived from download size (cached LZMA is rewritten as LZ4 — disk > wire).
- [ ] A size/space/metered gate computed **fresh** at prompt time (`GetDownloadSizeAsync` is valid only for the current cache state; on **WebGL it returns the full bundle size regardless of caching**), with real product states for not-enough-space and consent-declined.
- [ ] Largest remote bundle fits the worst supported network — `UnityWebRequest` does **not** resume failed downloads.
- [ ] A rollback runbook exists, with a measured mean-time-to-rollback and a rehearsal date.

### 3.7 Content update and patch → [content-update.md](content-update.md)

- [ ] `addressables_content_state.bin` archived immutably **per released build per platform**, keyed `(platform, playerVersion)` — not a mutable file on `main` (`git log` showing a linear overwrite history is the smell).
- [ ] This patch is built against the **release's** state file (an update build does not advance it, so patch N+2 diffs against the release, not against N+1).
- [ ] The six preflight conditions are hard CI failures, including the editor-version **warning**: `playerVersion`, `editorVersion`, `Build Remote Catalog` then and now, `remoteCatalogLoadPath`, state-file existence and validity.
- [ ] `Prevent Updates` / `StaticContent` audited **against intent**, not against the team's description — the schema-reference page states the mapping backwards and was retired (404 in the 2.10 and 4.0 doc sets); the workflow/settings pages are correct. All local groups static.
- [ ] No group flag flipped mid-release-line (full-build-only), and no changes to `Internal Asset Naming Mode`, `Internal Bundle Id Mode`, `Contiguous Bundles`, `Non-Recursive Dependency Calculation`, `Strip Unity Version`, TypeTree options or catalog format since the release.
- [ ] No code / asmdef / namespace / class-name change, and no Unity or Addressables version change, since the release tag — each makes this a player build, not a patch.
- [ ] The check tool ran on a dedicated branch, and someone read the preview window's `Modified Group` rows as a **fan-out report** (rows nobody edited mean a shared dependency is dragging dependents in).
- [ ] Volatility split real: no group spans immutable-shared and weekly content; live-event packs are one small dated non-static bundle each, not one cumulative "events" group.
- [ ] The four patch numbers exist: bundle files changed, bytes of changed bundle files, `GetDownloadSizeAsync` total on a cached device, cold-install total.
- [ ] `≤ 2.10.0` + built-ins in a Prevent-Updates group is the documented cause of missing textures after a patch (fixed `[2.10.1]`).
- [ ] Not a platform with its own patcher (Switch/Steam-style), where content update builds should not be used at all.

### 3.8 Performance and memory → [profiling.md](profiling.md)

- [ ] Walk [profiling.md](profiling.md) §1.1 and say which of the 18 performance-surface items this review examined and which it did not.
- [ ] Every performance sentence is labelled mechanism / hypothesis / measurement, and every measurement carries device + OS + build type + play mode + content-build identity.
- [ ] Any build-setting claim has **two builds** and the same measurement on both.
- [ ] Leak claims use the §3.1 protocol in [profiling.md](profiling.md): same-session A/B snapshots around a return to the *same* baseline, N ≥ 3 cycles, `Show Unchanged` off.
- [ ] `WaitForCompletion` absent from any path that can coincide with other loads (it completes **all** active load operations), from remote content, and from WebGL; version bugs checked (`[1.19.17]`, `[2.0.8]`, `[2.2.2]`).
- [ ] Stall causes distinguished by fingerprint rather than guessed: `AssetBundle.asset/allAssets` marker (sync-over-async), `Application.Integrate Assets in Background` pegged at the cap (throttled by design), `AsyncUploadManager.AsyncBufferResized`, instantiate/`Awake` markers with no loading markers, first-draw shader spike, `UnloadUnusedAssets`, audio `Load In Background` off, `GC.Collect` on the frame.
- [ ] Scene work does not stall the queue: `activateOnLoad: false` is not held open for UI (progress sticks at 0.9, `isDone` stays false, the whole operation queue stalls).
- [ ] Allocation claims read **bytes**, not `GC.Alloc` duration, from a Release-code-optimized build; UniTask Tracker StackTrace off before timing.
- [ ] Memory claims quote **Resident** on mobile, and do not claim GPU savings from a snapshot (graphics memory is Untracked/estimated).
- [ ] Import-side memory checked before blaming Addressables: mesh/texture read-write copies, audio Load Type multipliers and the ~200 KB per Streaming clip baseline.
- [ ] Shader prewarm treated as a measured experiment — on DX12/Metal/Vulkan Unity's own docs say it may not remove the stall.

### 3.9 Observability → this section owns the "can anyone see it fail?" question

Nothing else in the skill will surface these; they are the difference between a bug you can diagnose from
telemetry and one that reproduces only on a QA device.

| # | Check | Where | Absence means |
|---|---|---|---|
| 1 | `UniTaskScheduler.UnobservedTaskException` subscribed and routed to the crash reporter | `rg -n "UnobservedTaskException"` | dropped async failures are console lines at best. `async void` bypasses `UniTaskScheduler` entirely, so a project-wide handler never sees those |
| 2 | `UniTaskScheduler.PropagateOperationCanceledException = true` in development builds | same grep | cancelled-and-leaked pipelines are **completely silent** (default `false`) |
| 3 | `ResourceManager.ExceptionHandler` registered for telemetry | `rg -n "ResourceManager\.ExceptionHandler"` | failed operations exist only as Addressables' own `Debug.LogError`. Set it **after** `InitializeAsync` on `[<1.15.1]` |
| 4 | Failures typed at the service boundary (`InvalidKeyException` = build bug; network = retry + user-visible state; corrupt cache = clear-and-retry-once) | the service | retry loops hammer permanently-invalid keys; a `catch (Exception) { log(e.Message); }` discards a perfectly typed exception |
| 5 | A dev-build `loads − releases` counter per key, or `handle.ReferenceCount` asserts `[Addressables 4.0.0+]` | `rg -n "ReferenceCount"` | a **game-level** counting bug is invisible to every Unity tool — the Profiler shows a legitimate `Handles == 1` |
| 6 | `Log Runtime Exceptions` known (Diagnostics; also records to `AsyncOperationHandle.OperationException`) | Addressables settings inspector | `[A2.x+]` teams still being told to enable *Send Profiler Events* are chasing a setting their package does not have (Event Viewer API/tool removed per the `2.0.3` mirror changelog) |
| 7 | User-facing states distinguish sizing / awaiting consent / downloading (bytes) / installing / retryable failure / permanent failure | UI code | one spinner collapses six states, and a `WhenAll` batch drops sibling exceptions so "one error in the log" ≠ "one thing failed" |
| 8 | `Addressables.WarnOnAddressablesUsageOutsidePlaymode` `[Addressables 3.0.0+]` considered | resolved version | editor-only misuse goes unnoticed |
| 9 | Automated regression tests that would catch a leak: open/close 100×, enable/disable 20×, load → unload → same baseline, quit mid-download, stop play mid-load twice | test assembly | `UniTask.ToCoroutine()` bridges an async test into `[UnityTest]` `[UniTask 2.x]`. Tests that only run under **Use Asset Database** prove nothing about ownership |
| 10 | Which tool sees which leak | — | **UniTask Tracker** finds awaits that never completed; the **Addressables Profiler module** finds handles never released. Neither substitutes for the other |

---

## 4. Per-call-site micro-checklist (the inner loop)

Run this on **one function at a time**. Every question is answerable by reading that function plus the field
declarations it touches. Nine questions; a fail on 1–5 is a correctness bug, not a style note.

| # | Question | Pass looks like | Fail looks like | Owner |
|---|---|---|---|---|
| 1 | **Is the handle named?** | `var h = Addressables.LoadAssetAsync<T>(key);` | `var asset = await Addressables.LoadAssetAsync<T>(key);` — the receipt is gone, so `Release(object)` is the only exit and any pooling/instancing layer breaks it | [addressables-runtime.md](addressables-runtime.md) §1 |
| 2 | **Is the owner assigned on the next line, before the first `await`, with nothing throwable between?** | `scope.Track(h);` / `_registry.Track(key, h);` immediately after creation | registration after the await, or inside a continuation — ownership then depends on a continuation running, which cancellation, play-mode exit and process death all prevent | [asset-ownership.md](asset-ownership.md) I1 |
| 3 | **Which token bounds this load, is it pre-checked, and which await shape observes it?** | a scope/destroy token threaded in as the last parameter; `ct.ThrowIfCancellationRequested()` before the handle is created; then **land-then-check** (await uncancelled, re-check the token on resume) or **owned-preempt** (`.AttachExternalCancellation(ct)` on an already-owned handle) | `CancellationToken.None`, `default`, or a token that is never observed after the await; no pre-check; a **polled-token** await on UniTask ≤ 2.5.11 (cross-talk hazard — grade it per §3.2) | [async-patterns.md](async-patterns.md) §3.2 |
| 4 | **Count the cancel-path release owners — is it exactly one?** | one of: an owner registry / `finally`, `autoReleaseWhenCanceled: true` (polled-token only), `ToAwaitable(ct)` `[Addressables 4.0.0+]` | zero (leak per cancelled load) or two (double release, which throws a bare `System.Exception` — often from inside `finally`, replacing the `OperationCanceledException`) | [unitask.md](unitask.md) §7.2 |
| 5 | **Does the failure path release, and is the catch filtered?** | `catch (Exception ex) when (!(ex is OperationCanceledException))` plus release in `finally` or the catch | `catch (Exception)` swallowing cancellation, or a `finally` that releases only on success — failed operations still hold a reference | [addressables-runtime.md](addressables-runtime.md) §2 |
| 6 | **Is any handle member read on a path that can run after a release?** | `if (!h.IsValid()) return;` at the top of every post-await / `OnDestroy` / pooled-callback path | reading `Result`/`Status`/`OperationException` post-release; a `while (!h.IsDone)` loop (a released handle reports `IsDone == true`); `catch (InvalidOperationException)` as the guard (it is a bare `System.Exception`) | [addressables-runtime.md](addressables-runtime.md) §1 |
| 7 | **If it creates instances: who owns the instance, who owns the prefab handle, and is the handle's lifetime a superset of every instance's?** | one retained prefab handle plus `Object.Instantiate`, destroyed by the pool/owner; or `InstantiateAsync(trackHandle: true)` released with `ReleaseInstance(go)` whose `bool` is checked | `Object.Destroy` on an `InstantiateAsync` result; prefab handle released while instances live (pink/mesh-less objects, no exception, no log); bare `ReleaseInstance(go);` | [addressables-runtime.md](addressables-runtime.md) §4 |
| 8 | **What lifecycle edge is this on, and is release on the same edge?** | `Awake`/`OnDestroy`, or handed to a scope disposed explicitly | `OnEnable` load + `OnDestroy` release (N loads, 1 release); `OnEnable`/`OnDisable` on pooled content (churn); a handle in a MonoBehaviour field on an object inside a scene that unloads | [asset-ownership.md](asset-ownership.md) §1 |
| 9 | **Can this function be re-entered per frame, per spawn or per open?** | called once from a preload stage; gameplay uses a synchronous `TryGet` | reachable from `Update`, a spawner, or a screen's open path with no in-flight join — each call refcounts, so it leaks per frame | [async-patterns.md](async-patterns.md) §7 |

Then one line per site in the findings: **site → owner → release path(s) → cancel-path owner → verdict**. Sites
with a clean row do not need prose.

```csharp
// PASS on all nine. Ownership is visible without leaving the function.
async UniTask<T> LoadOwnedAsync<T>(string key, IAssetScope scope, CancellationToken ct)
    where T : UnityEngine.Object
{
    ct.ThrowIfCancellationRequested();                  // Q3: never create a handle for a dead request
    var handle = Addressables.LoadAssetAsync<T>(key);   // Q1: named
    scope.Track(handle);                                // Q2: owner assigned, no await/throw in between
    T asset;
    try
    {
        asset = await handle.ToUniTask();               // Q3: land-then-check — the handle await is never
    }                                                   //     cancelled, so there is no pooled-source cross-talk
    catch
    {
        scope.Release(handle);                          // Q5: failed operations release too
        throw;                                          // typed exception preserved for the caller's policy
    }
    ct.ThrowIfCancellationRequested();                  // Q3: cancellation observed here, on the PlayerLoop
    return asset;
    // Q4: exactly one cancel-path owner — the scope. It still holds the only receipt and releases at
    // teardown (Q2 is why), so the throw above needs no release.
}
```

`scope`/registry implementation: [../templates/AssetScope.cs](../templates/AssetScope.cs); the service seam:
[../templates/AssetService.cs](../templates/AssetService.cs); leases:
[../templates/AssetLease.cs](../templates/AssetLease.cs); pooling:
[../templates/PrefabPool.cs](../templates/PrefabPool.cs). Validate every template against the project's resolved
package versions before recommending it.

---

## 5. Severity

Sort the Diagnosis section by this. The discriminator between P1 and P2 is: **can you write the concrete failure
scenario — inputs/state → wrong output, crash, leak or corrupt state?** If yes it is a correctness bug regardless
of how tidy the code looks. If you can only describe a *class* of future trouble, it is a design risk. If the
claim needs a number you do not have, it is measurable-only and belongs in §6 instead.

| Tier | Definition | Members |
|---|---|---|
| **P1 — correctness** | A reproducible defect with a stateable failure scenario | Load with no reachable release path (leak). Two release sites for one reference (double release → bare `System.Exception`, usually replacing the real exception). Cancel path with no release owner. Zero *or* two cancel-path owners. Unobserved exception (`async void`, `.Forget()` with no sink). Reading a released handle (`Result`/`Status`/`OperationException`, or an `IsDone` loop). Prefab handle released while instances live. `Object.Destroy` on an `InstantiateAsync` result / `ReleaseInstance` on a pooled copy. Cached bare `UniTask<T>` re-awaited. Cached faulted shared load. `catch (Exception)` swallowing `OperationCanceledException` around a load. `WaitForCompletion` on remote/uncached content or on WebGL, or on a path that coincides with other loads. Shared `AssetReference` used as a load slot. Post-await Unity object access with no lifetime token. `UpdateCatalogs` while gameplay content is loaded. `CertificateHandler` returning `true` unconditionally. Publishing `.hash` before the bundles it points at. Patching against the wrong state file. A code/asmdef/version change shipped as a content update |
| **P2 — design risk** | Correct today; the architecture makes P1s cheap to introduce and expensive to find | `Addressables.*` scattered through gameplay; string keys duplicated across files; static handle dictionary with no eviction or reset hook; no service seam and therefore no enumerable live-handle set (so no safe catalog-update window and no testable failure policy); retention with no stated budget; a game-level refcount *and* `Acquire` in the same system; groups mixing volatile and immutable content; local groups left non-static; `Build Remote Catalog` off or the state file unarchived on a live-service title; no rollback runbook; no download/consent gate on remote groups; CI that only runs **Use Asset Database**; `Debug Build Layout` off on the release-content machine; `Prevent Updates` configured from the retired schema-reference page; `Unique Bundle IDs` on with no mid-session catalog updates |
| **P3 — measurable-only** | The answer is a number nobody has taken. Report as a hypothesis plus the capture, or convert to an §6 request | Pack Together vs Separately; bundle size vs count; cohort boundaries; fan-out degree; compression choice; `MaxConcurrentWebRequests` value; sequential vs parallel; prewarm value; `backgroundLoadingPriority`; upload buffer/time slice; "is UniTask cheaper here"; any absolute MB/ms figure |
| **Not a finding** | Documented behaviour that reads like a bug, or a genuine question | `Completed` on an already-done handle deferred to `LateUpdate`. `DownloadStatus.Percent` on a fully-cached cohort reads 0 until `IsDone`, then 1 — formula and doc-vs-source note in [addressables-runtime.md](addressables-runtime.md) §1. Project code that drops the `IsDone` gate **is** a finding — every pre-`TotalBytes` poll then reports 100%. `PercentComplete` weighting sub-operations equally. Profiler `Status = Released` while still resident. `IsDone == true` for a released handle (a hazard to guard, not a defect to fix). Sequential awaits of independent loads (a §3.4 question). `Use Http Chunked Transfer` (deprecated and ignored on Unity 2019.3+). Duplication between mutually exclusive cohorts. A `ReleaseInstance` handle overload returning `true` |

Rules for writing severities down:

- **Version-scope every P1 whose mechanism is version-dependent.** "Double release throws
  `Exception("Attempting to use an invalid operation handle")` `[Addressables 1.21–5.0]`" is actionable; the same
  sentence unscoped gets misapplied to a 1.x branch where a fix does not exist.
- **A P1 that only fires on the error path is still a P1** — and it is invisible in happy-path tests. Say which
  path.
- **Do not inflate P3 to P2 to make it land.** "This is measurable-only; here is the one capture that decides it"
  is more persuasive than a confident guess, and it survives being wrong.
- **Do not deflate a P1 because the team disagrees.** If the codebase contradicts the invariant for a stated
  reason, engage with the reason and keep the severity.

---

## 6. Escalation triggers

Stop reviewing code and ask when the answer genuinely depends on an artifact or a decision. Always say what each
possible answer would license — that is what makes the request worth the user's time.

### 6.1 Artifacts

| Trigger | Ask for | If it exists | If it does not |
|---|---|---|---|
| Any packing verdict, duplication or download-size claim | **Build Layout Report** from a target-platform build with **Debug Build Layout** on: `Library/com.unity.addressables/buildlayout.json` (`buildlayout`/`.txt` on 1.18–1.21) + the `buildReports` file | Read *Explicit Assets*, *Bundle Dependencies* / *Expanded Bundle Dependencies*, *"Data from Other Assets"*, Summary bundle count / Total Build Size / Total MonoScript Size, and Potential Issues → **Duplicated Assets**. Large duplicated bytes ⇒ extract shared dependencies and **re-measure before touching Bundle Mode** | The first finding is "no build-layout evidence exists on the machine that builds release content". Everything packing-related is labelled hypothesis until it does |
| Any performance, stall or leak claim | A **device** capture from a **development** build in **Use Existing Build** with a *fresh* content build: CPU Timeline (Call Stacks on for allocations), File Access (**Reads in Flight**), Asset Loading, Addressables Profiler module, Memory Profiler A/B snapshots | Route by fingerprint ([profiling.md](profiling.md) §4.1, §6) | Deliverable is: the mechanism statement labelled as such + the single capture to take next + what each outcome would mean. Not a recommendation |
| "It works" / "cannot reproduce" / "verified fixed" on an ownership or memory issue | Which **Play Mode Script**, and when the content was last built | **Use Existing Build** + fresh content ⇒ the claim stands for that scenario | **Use Asset Database** ⇒ the claim is void: no bundle is created, so no bundle unloads and refcount leaks are structurally invisible. **Simulate Groups** ⇒ good for layout/refcount reasoning, not for memory numbers `[1.x only — on 2.x+ this tier does not exist, so the claim must be made under Use Existing Build; see addressables-runtime.md §8]` |
| Anything about patching, patch size, or "the patch did nothing" | The archived **`addressables_content_state.bin`** for the live build, its `playerVersion` and `remoteCatalogLoadPath`, the published catalog filenames, and the release's Build Layout Report | Assert `playerVersion`, `editorVersion`, `BuildRemoteCatalog`, catalog URL; then diff the two reports for which bundle hashes moved | If the file is lost, that release line **cannot be patched** — the review's scope changes to "how do we get back to a patchable state" (new player build, or the unverified full-build-over-live-catalog gamble). Say so before discussing bundle layout |
| Local vs remote, 404s, stale bytes, catalog behaviour | Group **Path Preview** / group `.asset` path ids; the CI log line with **resolved** remote paths; the released build's `settings.json`; `curl -I` on the catalog, `.hash` and two bundles from more than one POP | A `localhost`/LAN host or a `[]`-baked environment explains "works in the office, dead on device" and one-content-build-per-environment churn | Treat "we build with the prod profile" as unproven; the resolved-path assertion in CI is the fix that turns a live incident into a red build |
| Any version-sensitive claim | The four numbers ([sources.md](sources.md) §3) | Scope every claim to them | Name which fact is missing and which probe command supplies it; do not pick the version that makes the answer convenient |
| Group topology when no report exists | `AddressableAssetSettings.asset` + the group/schema assets, or the editor-only topology audit in [bundle-packing.md](bundle-packing.md) §10 | Read entry counts, Bundle Mode, distinct label sets, folder entries, `UseDefaultSchemaSettings`, `preventUpdates`, load paths | Ask for the audit output — it is cheap, editor-only and creates no runtime handles |

### 6.2 Decisions only the team can make

| Question | Why you cannot answer it | What each answer licenses |
|---|---|---|
| **Memory budget in bytes, per scope, on the lowest-spec target** | It is a product constraint | A number ⇒ retention, eviction and packing become falsifiable; peak-memory findings become findings. No number ⇒ the finding is "no budget exists", and every retention recommendation stays conditional |
| **Live-service or shipped-once** | Determines whether patching exists | Live-service ⇒ volatility layout, restriction audit, state-file archival and rollback are in scope, and packing is judged on patch granularity. Shipped-once ⇒ drop all of it and judge packing on peak memory and load time only |
| **Can you take a full player build?** | Gates the entire fix space | Yes ⇒ naming modes, id modes, TypeTree/Contiguous options, restriction flags and catalog format are all available. No ⇒ those are off the table and the only levers are group membership within the existing restriction layout |
| **Are mid-session catalog updates required?** | Decides `Unique Bundle IDs` | Yes ⇒ pay the standing patch-size tax, or unload all remote bundles first. No ⇒ turn it off and re-measure patch size against the last release |
| **Platform set, confirmed** | Removes whole techniques | WebGL ⇒ no `handle.Task`, no `WaitForCompletion`, no thread pool, no LZMA, no file-system bundle cache, and `GetDownloadSizeAsync` reports full size regardless of caching. Console ⇒ mandated writable cache location. Switch/Steam-style ⇒ no content-update workflow at all |
| **Target frame rate and whether the KPI is average or worst 1%** | A frame-time finding needs a threshold | Worst 1% ⇒ instantiate spikes, shader first-use and release bursts are findings. Average ⇒ they may be noise, and the review should target total load time instead |
| **Is the ownership model a deliberate choice or an accident?** | Changes the recommendation from "adopt a model" to "fix N sites" | Deliberate ⇒ argue within it, fix the sites. Accident ⇒ the structural finding is the missing service seam, and per-site fixes are palliative |

---

## 7. Ten-minute triage sweep

A deliberately small union of the highest-yield greps. The complete detection sets live in the owning files
([unitask.md](unitask.md) §8.2, [async-patterns.md](async-patterns.md) §8, [addressables-runtime.md](addressables-runtime.md) §9,
[asset-ownership.md](asset-ownership.md) §8, [bundle-packing.md](bundle-packing.md) §10,
[remote-content.md](remote-content.md) §9, [content-update.md](content-update.md) §9, [profiling.md](profiling.md) §9);
symptom-first triage is [pitfalls.md](pitfalls.md).

```bash
# Ownership: load sites vs release sites, per file. Any loading file that is not the service is a candidate.
rg -c "Addressables\.(Load|Instantiate)\w*Async" --glob '*.cs' Assets
rg -c "Addressables\.(Release|ReleaseInstance)" --glob '*.cs' Assets
rg -n "await\s+Addressables\.(Load|Instantiate)" --glob '*.cs' Assets      # handle discarded at line 1
rg -l "UnityEngine\.AddressableAssets|UnityEngine\.ResourceManagement" --glob '*.cs' Assets  # assembly boundary

# Cancellation and exception observation
rg -n "ToUniTask\(|WithCancellation\(" --glob '*.cs' Assets                # audit token + release policy per site
rg -n "autoReleaseWhenCanceled|autoReleaseWhenCancelled|autoReleaseHandle" --glob '*.cs' Assets
rg -n "CancellationToken\.None|default\(CancellationToken\)" --glob '*.cs' Assets
rg -n "async void|\.Forget\(\s*\)" --glob '*.cs' Assets
rg -n "UnobservedTaskException|PropagateOperationCanceledException|ResourceManager\.ExceptionHandler" --glob '*.cs' Assets

# Shapes that are bugs by construction
rg -n "Dictionary<[^>]*UniTask" --glob '*.cs' Assets                       # cached UniTask = single-await
rg -n "static.*(Dictionary|List)<[^>]*AsyncOperationHandle" --glob '*.cs' Assets
rg -n "WaitForCompletion\(" --glob '*.cs' Assets
rg -n "\.IsDone" --glob '*.cs' Assets                                      # true for released handles
rg -n "^\s*Addressables\.ReleaseInstance\(" --glob '*.cs' Assets           # bool ignored

# Stages, gates and catalog timing
rg -n "GetDownloadSizeAsync|DownloadDependenciesAsync|GetDownloadStatus" --glob '*.cs' Assets  # zero + remote = finding
rg -n "UpdateCatalogs|CheckForCatalogUpdates|LoadContentCatalogAsync" --glob '*.cs' Assets
rg -n "activateOnLoad\s*:\s*false" --glob '*.cs' Assets

# Configuration and artifacts
rg -n "m_StaticContent:|m_BundleMode:|m_Compression:" Assets/AddressableAssetsData/
rg -n "localhost|127\.0\.0\.1|192\.168\." Assets/AddressableAssetsData
ls Library/com.unity.addressables/ Library/com.unity.addressables/buildReports/ 2>/dev/null
git log --oneline -- "**/addressables_content_state.bin"                   # linear overwrites = no per-release archive
```

Editor windows to open, in this order: Groups (Play Mode Script, group inspectors, **Path Preview**) → Addressables
settings inspector (Build Remote Catalog, Player Version Override, Max Concurrent Web Requests, catalog options,
Diagnostics) → Edit > Preferences > Addressables (**Debug Build Layout**) → Addressables **Report**
`[1.21.8+ / Unity 2022.2+]` → Profiler (Addressables, File Access, Asset Loading modules) → **Window > UniTask
Tracker**. Do not send a `[2.x+]` team to the Event Viewer or *Send Profiler Events*, and do not claim the Analyze
tool is removed or deprecated — open the Addressables menu in *their* Editor and report what exists
([profiling.md](profiling.md) §2.3).
