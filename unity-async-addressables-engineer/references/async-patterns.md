# Async composition patterns (loading pipelines, concurrency, cancellation propagation)

> **Read this when** you are reviewing or designing *how* async asset operations are composed: a loading
> screen / boot flow, a preload batch, "should this be `WhenAll`?", a cancellation or teardown bug, a
> `.Forget()` call site, a retry/timeout policy, or a load that outlives the object that started it.
> This file is about composition. The mechanics of the primitives are in [unitask.md](unitask.md); the
> per-API behaviour of loads/handles is in [addressables-runtime.md](addressables-runtime.md); *who
> releases what* is in [asset-ownership.md](asset-ownership.md). If a claim here depends on the project's
> package versions, probe them first — procedure in [sources.md](sources.md).

**Contents**
1. [Loading pipeline orchestration](#1-loading-pipeline-orchestration)
2. [Concurrency review discipline](#2-concurrency-review-discipline)
3. [Cancellation propagation design](#3-cancellation-propagation-design)
4. [Fire-and-forget policy](#4-fire-and-forget-policy)
5. [Lifecycle-bound operations](#5-lifecycle-bound-operations)
6. [Retry, timeout and failure policy](#6-retry-timeout-and-failure-policy)
7. [Composition anti-pattern quick table](#7-composition-anti-pattern-quick-table)
8. [Review questions and detection recipes](#8-review-questions-and-detection-recipes)

Three invariants used throughout, each sourced in the sections below:

- **A1.** Addressables has no cancel API in any shipped version. Verified at member level against the
  published API pages for `AsyncOperationHandle<T>` at **@1.21, @2.11, @3.1 and @4.0** — no `Cancel`, no
  `Abort`, in any of them (the single "Cancel" string on the @4.0 page is inside the `ToAwaitable(CancellationToken)`
  description) — and in package source at 1.21.21, 2.11.2 and **5.0.0**. Cancelling an await stops the
  *waiter*, never the work. `[Addressables 1.x–5.0]` For a version newer than that, re-read
  `Library/PackageCache/com.unity.addressables@*/Runtime/ResourceManager/AsyncOperations/AsyncOperationHandle.cs`.
- **A2.** The handle exists the moment `Addressables.LoadAssetAsync` returns — before any `await`.
  Between handle creation and handle registration with an owner there must be **no `await` and no path
  that can throw**, or the leak window is open.
- **A3.** Composition never creates concurrency; *calling* the methods does. `UniTask.WhenAll` starts
  nothing — its promise only attaches continuations to tasks that are already running
  (`UniTask.WhenAll.cs`). `[UniTask 2.x]`

---

## 1. Loading pipeline orchestration

### 1.1 The stage graph is the composition problem

Treat a loading flow as an explicit staged pipeline, not one long `async` method. Each stage has its own
failure mode, its own cancellation meaning, its own progress currency, and its own owner for what it
produces. Downloading is not loading; loading is not instantiating; instantiating is not warm.

| # | Stage | Representative API (details: [addressables-runtime.md](addressables-runtime.md)) | Failure shape | Cancel semantics | Progress currency | Owner of the product |
|---|---|---|---|---|---|---|
| 1 | Initialize | `Addressables.InitializeAsync()` | catalog/host unreachable → hard-fail the boot | no useful cancel. Retry helps only a *timed-out* init (still pending); a *failed* one is never re-run in-process, and the handle is shared — [pitfalls.md](pitfalls.md) OW12 | none (report "preparing") | none (no asset handle to own) |
| 2 | Catalog check / update | `CheckForCatalogUpdates` → `UpdateCatalogs` | network; a stale `LoadContentCatalogAsync` handle makes the update serve a cached op | cancelling the **check** = keep the old catalog; an `UpdateCatalogs` that has started cannot be skipped — abandoning its await does not abort the swap, so await it to completion ([remote-content.md](remote-content.md) §3.4) | none | catalog handles — release or `autoReleaseHandle: true` (see [remote-content.md](remote-content.md)) |
| 3 | Size / consent gate | `GetDownloadSizeAsync(key)` → `AsyncOperationHandle<long>` (Result = bytes still needed) | 0 bytes is a legitimate answer; "On the WebGL platform, this API always returns the size of the AssetBundle, even if the AssetBundle has been cached" `[Addressables 2.5 doc]` | cancel = do not enter content | bytes (one number, not a bar) | the size handle — release it |
| 4 | Download | `DownloadDependenciesAsync(key, autoReleaseHandle: false)` + `handle.GetDownloadStatus()` | retryable network class; bytes already fetched stay in cache at bundle granularity | await stops; **transfer does not** (A1) — the only abort lever is the group's `Request Timeout` | `DownloadedBytes / TotalBytes` | the download handle — release after reading `Result` |
| 5 | Load | `LoadAssetAsync<T>` / `LoadAssetsAsync` | `InvalidKeyException` = build/programmer error, not retryable; `LoadAssetsAsync` can partially fail | await stops; op completes and refcounts anyway | count (n of m keys) | the asset handles — scope/lease/registry |
| 6 | Instantiate | `Object.Instantiate(prefab)` from a retained handle, or `InstantiateAsync` | main-thread spike, not a "failure" | nothing to cancel per instance; cancel the batch | count of instances | instances (pool or scene) |
| 7 | Warm-up | shader prewarm APIs, pool prefill, first-use passes | prewarm may not remove the hitch on DX12/Metal/Vulkan `[Unity 6.x doc]` | cancellable between budgeted chunks | frames or items processed | whatever it warms |
| 8 | Activate | scene `activateOnLoad` / `ActivateAsync`, then gameplay start | activation blocks the operation queue while held | cancel before activation, not during | none — flip to "ready" | scene handle |

Cite these as "pipeline stage N (§1.1)"; the five "download / load bundle / load asset / instantiate / warm-up"
stages in [addressables-runtime.md](addressables-runtime.md) §7 are a different scheme — never cite a bare
stage number.

Stage-boundary rules a reviewer should enforce:

- **Do not collapse 4 into 5.** A completed `DownloadDependenciesAsync` means bytes are in the cache. It
  does not mean bundles are loaded, assets are resident, shaders are compiled, or textures are uploaded.
  A loading bar that hits 100% at the end of stage 4 will be followed by hitching.
- **Do not hold stage 8 open for UI.** With `activateOnLoad: false`, Addressables documents that the
  operation queue — *including the loading of any other Addressable assets* — is blocked until you
  activate; engine-side, `progress` stalls at 0.9 and `isDone` stays false `[Addressables 2.3 doc / Unity
  doc]`. "Hold the scene at 90% until the player taps Continue" silently stalls every other load.
- **Stage 3 can itself hitch.** `GetDownloadSizeAsync` only became a real async operation in Addressables
  **2.7.0** ("Changed `GetDownloadSizeAsync` to actually use an AsyncOperation and run the calculation as
  part of a coroutine"). A spike on the confirmation screen on ≤2.6.x is plausibly the size call, not the
  download `[mirror CHANGELOG]`.
- **Stage 2 is an ownership question, not a networking one.** Updating a catalog while content from the
  related bundles is loaded is documented as conflict-prone; schedule it only where the live handle set is
  provably empty. See [content-update.md](content-update.md).

### 1.2 Progress that does not lie

Three separate mistakes get made here. Name which one the code is making.

| Mistake | What the code does | Why it lies |
|---|---|---|
| Cross-stage averaging | one `IProgress<float>` threaded through every stage, or `(stage + pct) / stageCount` | stage durations differ by orders of magnitude; the bar's velocity is meaningless and it stalls where users notice |
| Trusting `PercentComplete` as time | maps `handle.PercentComplete` straight to the bar | it is a per-operation figure with no fixed relationship to wall-clock; summing or averaging it across operations has no defined meaning |
| Assuming UniTask's `progress` is load progress | `handle.ToUniTask(progress: p, …)` and labels it "Loading" | in **UniTask 2.5.6+** the awaiter reports `handle.GetDownloadStatus().Percent`; in **≤2.5.5** it reported `handle.PercentComplete`. The same call site changes meaning across that upgrade. And `DownloadStatus.Percent` is `(TotalBytes > 0) ? DownloadedBytes/TotalBytes : (IsDone ? 1f : 0f)`, so a fully-cached cohort reports **0** until the operation completes and then jumps to 1 — the @2.7 API page's "If TotalBytes == 0, 1 is returned" omits the `IsDone` gate ([addressables-runtime.md](addressables-runtime.md) §1) |

The shape that holds up: fixed per-stage weights, measured once on the target device, applied by a wrapper
that maps a stage-local 0..1 into a global span, with monotonic clamping.

```csharp
// One instance per stage, created once per pipeline run.
// Progress.Create<T> allocates an AnonymousProgress per call, so do not build these per asset.
sealed class StageProgress : IProgress<float>
{
    readonly Action<float> sink; readonly float offset, weight; float last;
    public StageProgress(Action<float> sink, float offset, float weight)
        { this.sink = sink; this.offset = offset; this.weight = weight; }
    public void Report(float v)
    {
        var g = offset + Mathf.Clamp01(v) * weight;
        if (g <= last) return;              // never regress: users read a stall as a hang
        last = g; sink(g);
    }
}
```

Progress cadence: an Addressables await polls progress from the PlayerLoop at the `PlayerLoopTiming` you
passed (default `Update`) — once per frame `[UniTask 2.5.x]`. That is the right cadence for a bar and the
wrong cadence for anything you intend to integrate or average.

Weights are data, not constants in code: derive them from `ProfilerMarker` timings per stage on the
slowest target device (recipe in [profiling.md](profiling.md)), store them alongside the content manifest,
and renormalize per content set. A weight table that was measured on a warm cache is wrong for a cold
install — carry both, and pick using the stage-3 byte count.

### 1.3 Orchestrator skeleton

```csharp
// Full version (consent UI, retry, telemetry, resume): ../templates/LoadingPipeline.cs
async UniTask RunAsync(string label, IAssetScope scope, Action<float> ui, CancellationToken ct)
{
    var dlProgress = new StageProgress(ui, offset: 0.00f, weight: 0.70f);   // weights: measured, not guessed
    var loadStep   = new StageProgress(ui, offset: 0.70f, weight: 0.25f);
    var warmStep   = new StageProgress(ui, offset: 0.95f, weight: 0.05f);

    var sizeHandle = Addressables.GetDownloadSizeAsync(label);              // stage 3
    long bytes;
    // owned-preempt (§3.2): the finally below owns the handle, so the wait may be abandoned safely.
    try     { bytes = await sizeHandle.ToUniTask().AttachExternalCancellation(ct); }
    finally { if (sizeHandle.IsValid()) Addressables.Release(sizeHandle); } // this handle is mine

    if (bytes > 0 && !await consent.AskAsync(bytes, ct)) return;            // gate, not a spinner
                                                                            // bytes == 0: nothing to fetch,
                                                                            // but stages 5-8 still run
    var dl = Addressables.DownloadDependenciesAsync(label, autoReleaseHandle: false); // stage 4
    try     { await dl.ToUniTask(progress: dlProgress).AttachExternalCancellation(ct); }
    finally { if (dl.IsValid()) Addressables.Release(dl); }                 // release after reading Result

    await LoadAllAsync(label, scope, loadStep, ct);                         // stage 5: scope owns the handles
    await WarmUpAsync(scope, warmStep, ct);                                 // stage 7: budgeted, cancellable
    ui(1f);                                                                 // only after stage 8 is safe
}
```

What a reviewer should see in this shape: every stage has a token; every handle created has exactly one
release site; `finally` releases the *infrastructure* handles (size, download) while the *asset* handles go
to a scope that survives the method; progress weights are visible in one place. What it does **not** do is
pretend the token stops the download (A1) — see §3.

---

## 2. Concurrency review discipline

### 2.1 The decision procedure

`await A(); await B(); await C();` over independent work is a *question*, not a defect (spec §17). Answer
it in this order and record the answer in the review:

1. **Are they actually independent?** Data dependency (B needs A's result) ends the discussion.
2. **Do they share bundles?** Overlapping dependencies mean the second load is mostly free once the first
   landed; parallelism buys little and raises peak residency. Evidence: Build Report dependency lists
   ([bundle-packing.md](bundle-packing.md)).
3. **Which limiter binds?** See the table in §2.2. If the binding limiter is downstream of your fan-out,
   breadth buys queueing, not throughput.
4. **What is the peak-memory budget?** Every in-flight load pins its bundle *and* every bundle that bundle
   references, and nothing unloads until refcounts hit zero. Breadth multiplies peak.
5. **What is the blast radius of one failure?** `UniTask.WhenAll` is fail-fast: the first exception
   completes the outer promise, siblings are **neither cancelled nor awaited**, and their exceptions are
   dropped by `TrySetException` returning `false` (`UniTask.WhenAll.cs`, `UniTaskCompletionSource.cs`)
   `[UniTask 2.x]`. Combined with A1, every sibling still lands, refcounted, with no one holding it —
   unless each child registered its handle before awaiting (A2).
6. **Then choose**, and name the measurement that would falsify the choice.

| Shape | Right when | Wrong when | Cost |
|---|---|---|---|
| Sequential | peak memory is the binding constraint; loads share bundles; you need deterministic critical-path ordering; you want a truthful per-item progress count | latency dominates and IO/CPU sit idle between items (File Access module: **Reads in Flight** = 1 with gaps) | wall clock ≈ Σ latency |
| `WhenAll` over a small, fixed, known set | 2–5 independent items whose combined residency fits the budget; a boot flow you have measured | the cardinality is data-driven ("all N characters") | one fault abandons the siblings (step 5) |
| Bounded parallel (§2.3) | data-driven batches of tens/hundreds; remote content (Unity recommends **2–4** concurrent web requests); any preload behind a loading screen | the batch is 3 items and the machinery is more code than the win | one more moving part; degree must come from measurement |
| Bounded parallel + `WhenEach` | you need per-item outcomes (release what landed, report which keys failed) rather than fail-fast | project is on UniTask **< 2.5.8** — `UniTask.WhenEach` does not exist there | per-item result objects |

### 2.2 The real limiters

Breadth only helps until it hits the first of these. Identify which one binds *before* recommending
parallelism, and cite the counter that shows it.

| Limiter | Applies to | Where it lives / value | Evidence to read |
|---|---|---|---|
| `MaxConcurrentWebRequests` | remote (http) bundle downloads only | `AddressableAssetSettings`, clamped 1–1024; internal `WebRequestQueue.s_MaxRequest` default **3**; **the settings default changed 500 → 3 in Addressables 1.20.0** (the serialized field in `AddressableAssetSettings`; the runtime-data class's own initializer still reads 500 at 1.21.21 and 5.0.0, which is what applies if runtime data was built without the setting); Unity's own guidance is "between 2 and 4" | requests beyond the limit are *queued*: Addressables Profiler module shows bundles sitting in `Queued` |
| Local bundle IO | local groups (`AssetBundle.LoadFromFileAsync` path) | **not** covered by `MaxConcurrentWebRequests` — that setting gives zero protection against a `WhenAll` of 200 local loads (unless the group enables *Use UnityWebRequest for Local Asset Bundles*) | File Access module: read bandwidth (MBps), per-file access time, **Reads in Flight** = achieved concurrency |
| Bandwidth vs latency | remote | a latency-bound link has idle gaps; a bandwidth-bound link is already saturated | Reads in Flight flat while wall clock grows ⇒ no gain from more breadth |
| Decompression CPU | all bundle loads | Unity worker threads — **not** UniTask. UniTask gives concurrency, never parallelism: only `UniTask.Run`/`SwitchToThreadPool` use the thread pool, and those do not work on WebGL | CPU **Timeline** view (Hierarchy hides worker threads) |
| Main-thread integration | GPU upload + audio prep of every async load | `Application.backgroundLoadingPriority`: `Low` = 2 ms, `BelowNormal` = 4 ms (default), `Normal` = 10 ms, `High` = 50 ms per frame; **no effect in the Editor** | `Application.Integrate Assets in Background` marker vs the cap. Pegged at the cap every frame ⇒ extra concurrency adds nothing |
| Async upload buffer | textures/meshes | `QualitySettings.asyncUploadTimeSlice` (1–33 ms), `asyncUploadBufferSize` (2–2047 MB, auto-grows) | `AsyncUploadManager.AsyncBufferResized` markers |
| Peak memory | everything in flight | breadth × dependency fan-out, at bundle granularity | Memory Profiler snapshot **peak** vs steady state |
| Dependency serialization | shared bundles | a shared dependency loads once; the second consumer waits on the same operation | Addressables already de-duplicates by key/location — your in-flight cache prevents duplicate *handles*, not duplicate bundle loads |
| Platform | WebGL/Web | no thread pool; `WaitForCompletion` unsupported; GC runs only at frame end so per-frame transient allocations pile up; contiguous heap | platform-specific; see [profiling.md](profiling.md) |
| Version hazards | ≤2.9.x / ≤2.3.0 | parallel `LoadAssetAsync` + `DownloadDependenciesAsync` for the same content: documented error/crash fixed in **2.10.0**. Cancelling a scene load mid-flight leaked bundles until **2.3.1** | ask for the version *before* diagnosing the code |

**Sequential is correct despite being slower** when peak memory is the binding constraint, when the items
share bundles (sequential reuse avoids simultaneous residency), or when a critical-path asset must not
queue behind optional content. Unity states both directions of the underlying trade explicitly: fewer,
larger bundles minimise *total* memory while many small bundles minimise *peak*. There is no winner to
quote — measure **time-to-first-playable and peak memory together**, on device, and report both.

### 2.3 Bounded-concurrency pattern

There is no UniTask semaphore, and `SemaphoreSlim.WaitAsync` returns a `Task` (allocating, and off the
PlayerLoop). The defensible primitive is a fixed-degree worker fan-out over a shared index.

```csharp
// Full version with per-item results and progress: ../templates/BoundedLoader.cs
async UniTask PreloadAsync(IReadOnlyList<string> keys, int degree,
                           IAssetScope scope, CancellationToken ct)
{
    var next = -1;
    var workers = new UniTask[degree];                       // one array, not one task per key
    for (var w = 0; w < degree; w++) workers[w] = WorkerAsync();
    await UniTask.WhenAll(workers);                          // fail-fast; see the note below

    async UniTask WorkerAsync()
    {
        while (true)
        {
            var i = Interlocked.Increment(ref next);         // all workers run on the PlayerLoop;
            if (i >= keys.Count) return;                     // Interlocked is cheap insurance, not required
            ct.ThrowIfCancellationRequested();               // BEFORE creating the handle — see §3.2
            var h = Addressables.LoadAssetAsync<GameObject>(keys[i]);
            scope.Track(h);                                  // owner assigned: no await, no throw between (A2)
            await h.ToUniTask();                             // land-then-check (§3.2): the await is not
        }                                                    // cancelled; the loop's token check stops the next start
    }
}
```

Why this composition is safe where a raw `WhenAll` over hundreds of keys is not: the `WhenAll` here is over
`degree` workers, so its fail-fast behaviour abandons at most `degree − 1` in-flight loads — and because
`scope.Track` runs before every await, the scope releases whatever those abandoned loads eventually produce.
Ownership does not depend on any continuation running. The `degree` comes from measurement (Reads in Flight,
integration-time headroom), never from a rule of thumb; for remote content start at Unity's 2–4 and check
whether achieved concurrency actually rises.

Ordering note: put the critical-path key first. Bounded parallelism with an unordered key list can leave the
one asset that gates gameplay behind 40 optional ones.

---

## 3. Cancellation propagation design

### 3.1 Token ownership

| Scope | Token source | Lifetime | Notes |
|---|---|---|---|
| Application | `Application.exitCancellationToken` `[Unity 2022.2+]` | quit / play-mode exit | cheapest root; does not guarantee your `finally` runs (§5) |
| Session / DI scope | one `CancellationTokenSource` owned by the scope | scope dispose | a CTS **cannot be reused after cancellation** — replace it, dispose the old one |
| Screen / battle / page | one CTS per *open*, not per request | close | the middle ground that keeps registration counts sane |
| Enable/disable cycle | a CTS created and cancelled per cycle | `OnDisable` | `destroyCancellationToken` is destroy-scoped, not disable-scoped |
| MonoBehaviour | `destroyCancellationToken` `[Unity 2022.2+]`, or `this.GetCancellationTokenOnDestroy()` | destroy | cache it *before* destruction; the `GameObject` overload adds a hidden `AsyncDestroyTrigger` component at runtime |
| Single request | a per-request CTS **linked** to the scope token | request end | must be disposed — see below |

Linking rules that bite:

- `CancellationTokenSource.CreateLinkedTokenSource` registers a callback on the **parent**; an undisposed
  per-request linked source accumulates on a long-lived scope token for the scope's lifetime, and linking to
  an already-disposed parent throws `ObjectDisposedException` (documented, .NET). Use
  `using var linked = CancellationTokenSource.CreateLinkedTokenSource(scopeToken, requestCts.Token);`.
- The `OperationCanceledException` carries the **linked** token, not the predecessor. You cannot tell *why*
  it cancelled by comparing tokens — check the predecessor tokens' status directly (documented, .NET).
  UniTask builds the exception from the token you passed (`core.TrySetCanceled(cancellationToken)`), so the
  same rule applies to UniTask awaits `[UniTask 2.x]`.
- `CancellationToken.ToUniTask()` returns `(UniTask, CancellationTokenRegistration)` — **dispose the
  registration** or the callback stays on the token `[UniTask 2.x]`.

### 3.2 The sequence that surprises people

```
t0  var h = Addressables.LoadAssetAsync<Sprite>(key);   // operation queued; refcount 1 (+1 self-ref)
t1  await h.ToUniTask(cancellationToken: ct);           // waiter attached (the polled-token shape, no owner)
t2  user closes the screen -> cts.Cancel()
t3  next Update tick: MoveNext() sees IsCancellationRequested
      -> if (autoReleaseWhenCanceled && h.IsValid()) Addressables.Release(h);
      -> core.TrySetCanceled(ct)                        // your await throws OCE, up to one frame late
t4  the DOWNLOAD AND LOAD CONTINUE. Addressables cannot be cancelled (A1).
t5  the operation completes, refcount stays >= 1, the asset and its bundle are resident
t6  nobody holds the handle -> leak until the process ends
```

Correct handling is a choice of **exactly one** owner of the cancel-path release, and saying which (with
the **land-then-check** shape below the await is never cancelled, so only the second row applies):

| Owner of release on cancel | Use when | Do not also |
|---|---|---|
| `autoReleaseWhenCanceled: true` `[UniTask 2.5.3+; spelled autoReleaseWhenCancelled in 2.5.2 only; absent ≤2.5.1]` | the awaiting method is the sole owner and the handle never escapes | release in `finally`, or `autoReleaseHandle: true`, or hand the handle to a registry — each combination is a double release, which throws `Exception("Attempting to use an invalid operation handle")` |
| your `finally` / scope registry | anything with a service, lease or scope — ownership stays greppable and covers exceptions too, not just cancellation | pass `autoReleaseWhenCanceled: true` |
| `handle.ToAwaitable(ct)` / `ToAwaitable(MonoBehaviour)` `[Addressables 4.0.0+]` | Unity 6 + Addressables 4.x, and the API may assume sole ownership of the reference | release manually; share the handle with a cache |

Two traps that make "I passed the flag" insufficient:

- **Already-cancelled token at call time.** `ToUniTask` starts with
  `if (cancellationToken.IsCancellationRequested) return UniTask.FromCanceled(cancellationToken);` — before
  any release logic. `autoReleaseWhenCanceled` is silently bypassed, so a cancel storm (fast UI navigation)
  leaks whenever the token trips between `LoadAssetAsync` and the `await`. Present in
  `[UniTask 2.5.2 → 2.5.11 and master]` (issue #684, opened 2025-10-19, closed as *not planned* — do not
  expect an upstream fix). Fix: `ct.ThrowIfCancellationRequested()` *before*
  creating the handle, and keep release in the owner regardless.
- **Pooled-awaiter cross-talk after a cancelled Addressables await.** The polled cancel path
  (`MoveNext` sees the token) completes the source and `GetResult` returns it to the pool **without**
  `handle.Completed -= completedCallback` (the plain `AsyncOperation` source in the same library does
  unsubscribe). The abandoned operation is still running; when it lands it calls `HandleCompleted` on an
  instance that may already be serving a *different* await of the same `T`, which then unsubscribes from
  the new handle and resolves with the old operation's result. Symptoms that follow from the code: the wrong asset for a key, and
  `handle.IsDone == false` right after `await` returned (the await was resolved by the *other* operation).
  "A load that never resumes" appears in reports but does not follow from this path — treat it as a
  separate hypothesis. The mechanism is
  read directly from `AddressablesAsyncExtensions.cs` `[UniTask 2.5.11; the file is unchanged since
  2024-09-24, so identical across 2.5.6 – 2.5.11]`; the end-to-end report is issue #649 (opened
  2025-01-24, **closed as *not planned*** by the stale bot — not fixed, and not a Cysharp-confirmed
  defect). The interleaving it needs is ordinary: screen A's `Sprite` loads are cancelled, screen B starts
  `Sprite` loads before A's operations land; or a download await times out and the retry starts while the
  first transfer is still running.

**The await shape.** Ownership decides who releases; the *shape of the await* decides when cancellation is
observed and whether the cross-talk above can happen. Name the shape in every review and in every snippet
you emit — these four names are used throughout this skill:

| Shape | Code | Cancellation observed | Causes cross-talk? `[UniTask ≤ 2.5.11]` | Precondition / cost |
|---|---|---|---|---|
| **land-then-check** — default for an asset load whose handle already has an owner | `var a = await h.ToUniTask();` then `ct.ThrowIfCancellationRequested();` | when the operation lands — the continuation runs inside the handle's `Completed` callback (Addressables' own update, main thread) | no — the handle await is never cancelled | cancel latency is the rest of the load, and it cannot pre-empt a hung transfer (that is the group's `Request Timeout`). Costs nothing at teardown: §3.4 already drains to exactly this point. The owner releases |
| **owned-preempt** — when the *wait* must stop now: a stage timeout, a retry loop, one requester of a shared load | `await h.ToUniTask().AttachExternalCancellation(ct);` | synchronously, inside `cts.Cancel()` | no — the inner await runs to completion and returns its source normally | legal **only** when the handle is owned before the await (a registry, or the enclosing `finally`); otherwise it is the abandoned-load leak. Your `catch`/`finally` run on the canceller's stack and thread; one unpooled source and one token registration per await. The inner await keeps running, so a `progress` sink passed to `ToUniTask` **keeps receiving reports after the wait was cancelled**, until the operation lands — gate the sink if a stale report matters (the template's `AwaitOwnedPreemptAsync(handle, progress, ct)` does) |
| **polled-token** | `await h.ToUniTask(cancellationToken: ct);` | next `timing` tick (≤ 1 frame late) | **yes** | what most codebases have. A finding by default — see below |
| **immediate-token** | `…ToUniTask(cancellationToken: ct, cancelImmediately: true)` | synchronously, inside `cts.Cancel()` | no — a source cancelled this way is deliberately not returned to the pool | canceller's-stack rule; one source object lost per cancellation `[flag: UniTask 2.5.0+, reliable 2.5.6+]` |

**"Does not cause" is not "cannot be hit".** Every shape — including a token-less `await h.ToUniTask()`, and on
Addressables ≤ 3.x a bare `await h` — rents its source from the same pool: one
`TaskPool<AsyncOperationHandleConfiguredSource<T>>` per result type `T`, and one for all untyped handles. A
single polled-token site anywhere in the process (project code, a plugin, a sample) can leave a stale
subscription on a pooled source, and the *next* await of that `T` — yours, written correctly — is the one
resolved early with the wrong result. So the project is clean only when **no** site passes a token to a
handle await; fixing the call sites you were asked to review is not enough. Tripwire for a codebase that
cannot be cleaned at once: after a handle await, `handle.IsDone` must be true — if it is not, that await was
resolved by another operation; take the result from `handle.Result` after `IsDone`, never from the awaited
value alone.

How to grade a **polled-token** site on UniTask ≤ 2.5.11: **P1** when the code allows "cancel, then another
await of the same `T` *anywhere in the process* while the first operation is still in flight" (fast UI
navigation, list scrolling, spawn churn, timeout-then-retry); **P2** otherwise, with the mechanism stated. It stops being a
finding only when the project's UniTask copy unsubscribes on the cancel path — check the vendored file's
`MoveNext` cancel branch for `Completed -=` (an upstream fix, PR #773, was open and unmerged when this was
last verified, 2026-12). Addressables 4.0's `ToAwaitable(ct)` is a different mechanism with its own
ownership rule ([unitask.md](unitask.md) §7.3), not a fifth shape.

Both synchronous shapes (**owned-preempt**, **immediate-token**) deserve an explicit review note wherever
they appear: cancellation is observed inside `cts.Cancel()`, so your `catch`/`finally` — including
`Addressables.Release` — runs on the canceller's stack and thread. Cancelling from `OnDestroy` runs release
code during destruction; cancelling from a worker thread calls Addressables (main-thread API) off the main
thread — and `cts.CancelAfter(...)` / `new CancellationTokenSource(TimeSpan)` *are* a worker thread (a
threadpool timer), which is one more reason timeouts use `CancelAfterSlim` (§6). **land-then-check** and
**polled-token** observe on the main thread: polled-token at the PlayerLoop `timing`, land-then-check inside
the operation's completion callback.

### 3.3 When a shared in-flight load is cancelled by one of several requesters

The operation is shared; the *wait* is not. A cancelling requester must do exactly three nothings: do not
release the shared handle, do not evict the shared entry, do not complete the shared source. Otherwise
requester B's await resolves against an invalidated handle.

```csharp
// Service owns one handle + one UniTaskCompletionSource<T> per key.
// UniTaskCompletionSource is multi-await safe by construction (token is always 0);
// AutoResetUniTaskCompletionSource is NOT — using it here is a correctness bug, not an optimisation.
public UniTask<T> GetAsync(CancellationToken requesterCt)
    => source.Task.AttachExternalCancellation(requesterCt);   // cancels THIS wait only
```

`AttachExternalCancellation` is normally a leak generator — "Ignore task result when cancel raised first",
the inner task keeps running and its outcome is discarded — which is precisely why it is *wrong* on a load
that returns a handle to its caller and *right* here: the discarded outcome is not an ownership token,
because the service already owns the handle. Never cache a bare `UniTask<T>` (single-await), and never cache
a faulted shared load: `AsyncLazy` stores the exception permanently, so one transient CDN failure poisons
the key for the session. Eviction and lease policy: [asset-ownership.md](asset-ownership.md).

Whether the *last* cancelling requester should release is a policy decision, not a correctness one:
releasing invites asset churn if a new requester arrives a frame later; not releasing costs memory until
the scope ends. Prefer scope-bounded retention with an idle grace period, and state the number.

### 3.4 Cooperative teardown ordering

Order is **cancel → drain → release → dispose**. Releasing before draining leaves continuations observing
invalidated handles; disposing the registry before draining leaves the drain with nowhere to release to.

```csharp
public async UniTask DisposeAsync()   // ../templates/AssetScope.cs
{
    cts.Cancel();                     // 1. stop the waiters. The operations keep running (A1).
                                      //    Do NOT dispose the CTS yet: child scopes are linked to its token.
    // 2. drain: wait for every tracked op to land, so no completion callback races the release.
    //    NOTE: this token must NOT be the one we just cancelled.
    await UniTask.WaitUntil(handles, static hs => AllDone(hs),   // state overload: no closure [UniTask 2.5.7+]
                            cancellationToken: appQuitToken);

    // 3. release: exactly one release per handle, then forget them.
    foreach (var h in handles) if (h.IsValid()) Addressables.Release(h);
    handles.Clear();                  // 4. now the registry can go
    cts.Dispose();                    // 5. last, as in the template
}
static bool AllDone(List<AsyncOperationHandle> hs)
{   // IsDone is `!IsValid() || InternalOp.IsDone` — a released handle reports done, which is what we want here
    foreach (var h in hs) if (!h.IsDone) return false;
    return true;
}
```

Caveats to state in the review rather than hide:

- The drain polls the PlayerLoop. On **editor play-mode exit** UniTask drains once and then *clears* its
  runners, so a pending await is neither completed nor cancelled and its `finally` never runs. Give the
  drain a frame budget and accept an editor-only leak rather than hanging teardown.
- Cancelling N awaits with one `Cancel()` produces N continuations, N releases and potentially N bundle
  unloads in one frame. Budgeting releases across frames trades teardown latency for frame time — measure
  on the transition frame, not in steady state.
- DI-container scope tokens (e.g. VContainer's `IAsyncStartable` token, third-party doc) are cancelled *when
  the scope is destroyed*, i.e. concurrently with teardown. The drain must be owned by your code, not by the
  container.
- **`finally` is necessary and not sufficient.** It does not run when the await is dropped (play-mode exit),
  when the operation never completes and no token was passed, or when the process dies. Pair it with
  registration at creation time (A2) so ownership never depends on a continuation.

---

## 4. Fire-and-forget policy

Legitimate only when: nothing later depends on the result, the work is bounded by a lifetime token, and the
review can name **where the exception is observed**. Decorative preloads and telemetry qualify. Anything a
later frame reads does not.

| Shape | Where exceptions go | Where cancellation goes | Verdict |
|---|---|---|---|
| `async void` | Unity's `SynchronizationContext` — **bypasses `UniTaskScheduler`**, so a project-wide handler never sees it; also un-awaitable and un-cancellable by the caller | nowhere | only where a Unity callback signature forces it, and then the body must delegate immediately |
| `async UniTaskVoid` + `.Forget()` | the builder calls `UniTaskScheduler.PublishUnobservedTaskException` immediately and unconditionally on `SetException`. **`UniTaskVoid.Forget()` is an empty method body** — it silences the compiler warning and handles nothing | filtered out by default | acceptable for genuinely optional work with a global sink installed |
| `UniTask` + `.Forget()` | `Forget()` observes: `GetResult()` in try/catch, publishing to `UniTaskScheduler` | filtered out by default | preferred over `UniTaskVoid` in code that might grow a caller |
| `UniTask` + `.Forget(ex => …)` | your handler (`handleExceptionOnMainThread: true` switches to the main thread first); an exception thrown *by your handler* is published as unobserved | **also to your handler — not filtered.** `ForgetCoreWithCatch` catches bare `Exception` with no OCE filter, so unlike every other row here the handler sees each cancellation. Filter with `if (ex is OperationCanceledException) return;` or a crash reporter counts every closed screen | the defensible default at a call site, *with* that filter |
| tracked list on the owning service | the service awaits/joins and decides | explicit | the right shape for anything the pipeline must join at teardown |

`UniTaskScheduler` defaults that decide what a project actually sees:
`UnobservedTaskException` (null), `PropagateOperationCanceledException = false`,
`UnobservedExceptionWriteLogType = LogType.Exception`, `DispatchUnityMainThread = true` `[UniTask 2.x]`.
So **cancellation of fire-and-forget work is invisible by default** — a cancelled-and-leaked load produces
zero log output. Setting `PropagateOperationCanceledException = true` in development builds is a cheap
detection lever for "loads that never finish".

Reviewing a `.Forget()`: (1) is there a `UniTaskScheduler.UnobservedTaskException +=` anywhere in the
project? If not, the answer to "where are exceptions observed" is "in the console, maybe". (2) Does the
forgotten body own any handle, and does it release on every path? (3) Is a lifetime token passed, or will it
touch destroyed objects? (4) For delegate/event shapes, prefer `UniTask.Action` / `UniTask.UnityAction`
(both are `() => asyncAction().Forget()` over an `async UniTaskVoid` lambda) with the `CancellationToken`
overloads, which also avoid closure allocation. `async UniTaskVoid Start()` is officially supported and is
the correct replacement for `async void Start()`.

---

## 5. Lifecycle-bound operations

| Event mid-load | What breaks | Guard | Test that proves it |
|---|---|---|---|
| MonoBehaviour destroyed | post-await `this` / component access → `MissingReferenceException`; handle unowned | `destroyCancellationToken` `[Unity 2022.2+]` (cache before destroy) or `this.GetCancellationTokenOnDestroy()`; **plus** a cancel-path release owner (§3.2) | PlayMode test: start the load, `Object.Destroy` one frame later, pump N frames; assert no exception logged **and** loads == releases for that key (or `handle.ReferenceCount == 0` `[Addressables 4.0.0+]`) |
| GameObject disabled and re-enabled | `destroyCancellationToken` is destroy-scoped, so the previous cycle's load is never cancelled; N loads, 1 release | a CTS created and cancelled per enable/disable cycle | toggle enable/disable 20× with a load in `OnEnable`; assert the release count equals the load count |
| Scene unloaded | `UnloadUnusedAssets` runs on `LoadSceneMode.Single`; holding *asset references* (even with `DontDestroyOnLoad` or `HideFlags`) does not retain them — only held handles do; tracked instance operations are cleaned up on scene unload only when the instance's GameObject was already destroyed with that scene (`ResourceManager.CleanupSceneInstances`, flag-independent — [asset-ownership.md](asset-ownership.md) §3), and loaded assets get no such cleanup at all | SceneScope token + registry; hold handles, not assets; note the ≤2.3.0 leak when a scene load was cancelled mid-flight (fixed **2.3.1**) | load → unload → return to the same baseline; Memory Profiler **Compare Snapshots** on Unity Objects with *Show Unchanged* off must show a zero delta on `AssetBundle`/`Texture2D`/`Mesh` |
| UI screen closed (open/close spam) | fastest path to a cancel-path leak; also the pooled-awaiter cross-talk window (§3.2) | one CTS per open; register the handle before the first await; `ThrowIfCancellationRequested` before creating it | automated spam test: open/close 100× at 2-frame intervals; assert a dev-build `loads − releases` counter per key returns to 0 |
| Application quit | in-flight loads with no shutdown path; `finally` may not run | one root scope disposed from an explicit quit hook, `Application.exitCancellationToken` as the root token | quit while a download is in flight; assert the shutdown hook ran and no "invalid operation handle" errors appear |
| Editor play-mode exit | UniTask sets `IsEditorApplicationQuitting`, runs and **clears** every runner/continuation queue — pending awaits are neither resumed nor cancelled, so `finally` never runs | do not rely on `finally` for editor correctness; explicit reset hook. `[Addressables 4.0.0+]` force-fails in-flight remote bundles on play-mode transitions (`CancelForPlayModeTransition`, editor-only, internal); `[Addressables 3.0.0+]` adds `Addressables.WarnOnAddressablesUsageOutsidePlaymode` | stop play mid-load twice in a row; the second entry must not log invalid-handle or stale-state errors |
| Domain reload disabled (Enter Play Mode Options) | static caches / handle dictionaries survive while `ResourceManager` state resets; UniTask re-initialises its loops, your statics do not | `[RuntimeInitializeOnLoadMethod]` reset for every static cache | enter play mode twice with Reload Domain off; assert the static registry is empty at the start of run 2 |

The reusable invariant: **cancel the awaiter, then release the handle, from the owner** — because
cancellation cannot stop the operation (A1) and release invalidates the handle. Getting cancellation right
and leaking are orthogonal problems; a review must resolve both.

---

## 6. Retry, timeout and failure policy

**Classify the failure before choosing a policy.**

| Class | Examples | Retryable? | Policy |
|---|---|---|---|
| Transport | timeout, 5xx, dropped connection | yes, idempotently — a retry re-requests at bundle granularity and already-cached bundles are not re-fetched (`GetDownloadSizeAsync` returns 0 for fully cached content, WebGL excepted) | bounded attempts + backoff + a user-visible "retry" state |
| Content addressing | `InvalidKeyException`, key resolves to nothing | no — build/programmer error | fail fast and loud; retrying forever hides a broken build |
| Partial multi-asset | `LoadAssetsAsync` with `releaseDependenciesOnFailure: false` returns a list with **nulls** where assets failed; with `true` the whole operation fails **and successfully loaded assets are released** | depends on whether the set is atomic | choose the flag explicitly and justify it; filter nulls or fail the scope |
| Corrupt cache | checksum/decompression failure | once, after clearing the relevant dependency cache (`ClearDependencyCacheAsync` clears only bundles related to the given key) | one clear-and-retry, then surface |

**What Addressables retries by itself.** The group's *Content Packing & Loading* Advanced Options include
**Retry Count** — "The number of times to retry failed downloads" — and **Request Timeout** — "The timeout
interval for downloading remote bundles" (also `Http Redirect Limit`)
`[Addressables 2.5 doc: ContentPackingAndLoadingSchema]`. Read the group's actual values before adding an
app-level retry loop: your attempts compose multiplicatively with the per-request retries, so a 3× app loop
over a group with Retry Count 2 is up to 9 requests per bundle. `Request Timeout` also matters for a second
reason: the timeout path is the **only** place Addressables calls `Abort()` on the download — it is the sole
genuine "stop the transfer" lever `[mirror source, 4.0.1]`.

**Timeouts are a policy over cancellation, not a mechanism.**

- Use `cts.CancelAfterSlim(TimeSpan, DelayType.Realtime)` — PlayerLoop-based. The **default
  `DelayType.DeltaTime` is scaled time**, so a download timeout never fires while `Time.timeScale == 0`
  (pause menu, cutscene freeze) `[UniTask 2.x]`. In the Editor while not playing, these timers silently
  switch to `Realtime`, so edit-mode behaviour is not evidence.
- Do **not** use `UniTask.Timeout` / `TimeoutWithoutException` on a load *method*: it races the task
  from outside (`WhenAny` with a delay) and cannot stop the inner work, leaving an orphaned load *and* an
  orphaned handle. Cysharp's own guidance is to pass a `CancellationToken` instead — thread it into the
  method, and let the method decide the await shape (§3.2) once the handle has an owner.
- A timeout that is followed by a retry is the textbook interleaving for the pooled-source cross-talk
  (§3.2): the timed-out transfer is still running when the retry's await starts. Timeout-guarded handle
  awaits use the **owned-preempt** shape, never **polled-token**.
- `TimeoutController` holds a single timer, so one instance supports one in-flight operation; sharing it
  across concurrent loads makes timeouts land on the wrong request. Source-verified, not inferred:
  `TimeoutController.cs` declares exactly one `timeoutSource`, one optional `linkedSource` and one
  `PlayerLoopTimer`, and a second `Timeout(TimeSpan)` call while the first is pending takes the
  `timer.Restart(timeout)` branch and returns the same token `[UniTask 2.5.11 source; Cysharp does not
  document the constraint]`. `IsTimeout()` is the correct way to distinguish timeout from user-cancel —
  but only with one operation per instance, since both operations would share that one flag.
- A `CancellationTokenSource` that has been cancelled stays cancelled — after a timeout, replace it, or
  every subsequent load "cancels" instantly (and leaks per §3.2).

**Backoff:** `await UniTask.Delay(TimeSpan.FromSeconds(pow), DelayType.Realtime, cancellationToken: ct)`.
Jitter it if many clients retry the same CDN path at once.

```csharp
// Retry is legitimate here because the unit of work is idempotent (bytes land in the cache).
async UniTask DownloadWithRetryAsync(object key, int maxAttempts, IProgress<float> p, CancellationToken ct)
{
    for (var attempt = 1; ; attempt++)
    {
        ct.ThrowIfCancellationRequested();                                  // never enter with a dead token
        var h = Addressables.DownloadDependenciesAsync(key, autoReleaseHandle: false);
        try { await h.ToUniTask(progress: p).AttachExternalCancellation(ct); return; }   // owned-preempt
        catch (Exception ex) when (!(ex is OperationCanceledException) && attempt < maxAttempts)
        { log.Warn($"download attempt {attempt} failed: {key}", ex); }      // typed exception preserved
        finally { if (h.IsValid()) Addressables.Release(h); }               // one owner, every path
        await UniTask.Delay(TimeSpan.FromSeconds(1 << attempt), DelayType.Realtime, cancellationToken: ct);
    }
}
```

**Why a blanket `try/catch` around a load hides ownership bugs.** `catch (Exception)` swallows
`OperationCanceledException`, converting "the screen closed" into "load succeeded with null" — and the
ownership bookkeeping then either never releases or releases twice. Use the exception filter
`catch (Exception ex) when (!(ex is OperationCanceledException))`, and put release in `finally`. Two more
reasons not to swallow: UniTask rethrows `handle.OperationException` with the original type and stack
preserved, so a `catch (Exception) { log(e.Message); }` discards a perfectly typed failure; and
Addressables logs failures independently through `ResourceManager.ExceptionHandler` (installed as
`LogException` during initialization), so "Addressables already logged it" is not a reason to drop the
exception — those are two channels, and your `catch` hides only one of them.

**User-facing states** must distinguish at least: *sizing*, *awaiting consent*, *downloading (bytes/total)*,
*installing/loading*, *retryable failure*, *permanent failure*. "Spinner" collapses all six, and a
`WhenAll` batch makes it worse: sibling exceptions are dropped, so "we saw one error in the log" does not
mean only one thing failed.

---

## 7. Composition anti-pattern quick table

Full entries — symptom, why wrong, detection, fix — are in [pitfalls.md](pitfalls.md).

| Smell | Why it is a finding here | First question to ask |
|---|---|---|
| `await LoadA(); await LoadB(); await LoadC();` over independent content | serialised latency for no reason *if* nothing downstream binds — but it may be the correct peak-memory choice | which limiter binds (§2.2), and what is the memory budget? |
| unbounded `WhenAll` over a data-driven key list | beyond the concurrency limiter breadth buys queueing; peak memory scales with breadth × fan-out; one fault abandons the siblings unowned | is the cardinality bounded, and does each child register its handle before awaiting (A2)? |
| `WhenAny` used to race loads | losers are never cancelled, their handles land unowned, and a *failing* loser can win the race | who releases the losers' handles? |
| `async void` | exceptions bypass `UniTaskScheduler`; un-awaitable, un-cancellable, no join point at teardown | is a Unity callback signature genuinely forcing it? |
| `.Forget()` with no handler and no global sink | logs at best; cancellation is silent by default | where is the exception observed? |
| awaiting or starting loads in `Update` | duplicate loads every frame until the first completes — each one refcounts, so it leaks per frame | can the call be hoisted to a preload stage with a `TryGet` fast path for gameplay? |
| `WaitForCompletion()` in an async pipeline | completes **all** active load operations, not just yours; forbidden for remote content; unsupported on WebGL; documented deadlocks | is the content provably local and already `Active`? |
| stored/cached `UniTask<T>` re-awaited | single-await; throws, or (worse) silently resolves against a recycled source | should this be `AsyncLazy` (+ fault eviction), `UniTaskCompletionSource<T>`, `Preserve()`, or the handle? |
| per-frame allocation in the loading loop | `params` arrays at `WhenAll(a,b,c)` call sites, a fresh `IProgress` per item, closures in worker lambdas, `Progress.Create` per load | measured in a Release-code-optimised player build, or from an Editor screenshot? |
| `AttachExternalCancellation` / `.Timeout()` wrapped around a load *method* that creates the handle and returns the asset | the inner result is discarded by design → guaranteed unowned handle | can a real `CancellationToken` be threaded into the method, so the handle is owned before the await (§3.2 **owned-preempt**)? |
| `handle.ToUniTask(cancellationToken: ct)` / `WithCancellation(ct)` on UniTask ≤ 2.5.11 | **polled-token**: a cancelled await can resolve a later await of the same type with the wrong result (§3.2) | can a cancel here be followed by another load of the same `T` while this one is in flight? |
| `catch (Exception)` around a load | swallows OCE, corrupts ownership state, discards the typed Addressables exception | is the filter `when (!(ex is OperationCanceledException))` present, and is release in `finally`? |

---

## 8. Review questions and detection recipes

### Questions to ask about the codebase

**Pipeline.** Are download, load, instantiate and warm-up distinguishable stages in the code, or one method?
Where do the progress weights come from, and were they measured on the slowest target device? Does the bar
ever reach 100% before activation? Is there a size/consent gate at all for remote groups?

**Concurrency.** For every `WhenAll`: is the cardinality bounded and known? What is the configured
`MaxConcurrentWebRequests`, and is the content local or remote (local loads bypass that limit entirely)?
What is `Application.backgroundLoadingPriority` during this flow? Was peak memory measured both ways? Which
item is on the critical path, and is it first?

**Cancellation.** Which token bounds each load, what cancels it, and which await shape observes it (§3.2)?
Can that token already be cancelled at the call site? Who releases on the cancel path — and is it exactly
one owner? Is the handle registered with an owner on the line after creation? Does any code assume cancellation stops a download or saves
bandwidth (it does not — the bytes are still fetched)? Is `cancelImmediately: true` used, and if so, who
calls `Cancel()`, from which callback, on which thread?

**Teardown.** Is the order cancel → drain → release → dispose? Is there a drain at all, or does disposal
race in-flight continuations? Is the drain's own token distinct from the one just cancelled?

**Fire-and-forget.** Is `UniTaskScheduler.UnobservedTaskException` wired to telemetry anywhere? Is
`PropagateOperationCanceledException` enabled in development builds? Does any forgotten body own a handle?

**Failure.** Is there a typed failure policy (retryable vs permanent)? What are the group's *Retry Count*
and *Request Timeout*? Do timeouts use `DelayType.Realtime`? Is `releaseDependenciesOnFailure` passed
explicitly on `LoadAssetsAsync`?

### Detection greps

Run from the repo root over `Assets/` and `Packages/` (`rg`, Windows-safe):

```bash
rg -n "async void" --glob "*.cs"                       # T: async void — triage Unity message signatures
rg -n "\.Forget\(\s*\)" --glob "*.cs"                  # unhandled fire-and-forget
rg -n "UnobservedTaskException|PropagateOperationCanceledException" --glob "*.cs"   # zero hits = systemic
rg -n "WhenAll|WhenAny|WhenEach" --glob "*.cs"         # every hit: cardinality? ownership? failure path?
rg -n "await Addressables\.(Load|Instantiate)" --glob "*.cs"   # handle never named (A2 violated)
rg -n "WithCancellation\(|ToUniTask\(" --glob "*.cs"    # who releases on the cancel path?
rg -n "autoReleaseWhenCanceled|autoReleaseWhenCancelled|autoReleaseHandle" --glob "*.cs"
rg -n "cancelImmediately" --glob "*.cs"                # then find the Cancel() call sites
rg -n "AttachExternalCancellation|\.Timeout\(|TimeoutWithoutException" --glob "*.cs"
rg -n "CreateLinkedTokenSource" --glob "*.cs"          # each must be disposed
rg -n "CancelAfterSlim|CancelAfter\(" --glob "*.cs"     # DelayType? scaled time?
rg -n "CancellationToken\.None|default\(CancellationToken\)" --glob "*.cs"   # unbound awaits
rg -n "GetCancellationTokenOnDestroy|destroyCancellationToken|exitCancellationToken" --glob "*.cs"
rg -n "WaitForCompletion" --glob "*.cs"                # sync-over-async
rg -n "GetDownloadSizeAsync|DownloadDependenciesAsync|GetDownloadStatus" --glob "*.cs"  # zero + remote groups = finding
rg -n "LoadAssetsAsync" --glob "*.cs"                  # releaseDependenciesOnFailure explicit?
rg -n "activateOnLoad" --glob "*.cs"                   # held open for UI?
rg -n "Dictionary<[^>]*UniTask" --glob "*.cs"          # cached UniTask = single-await bug
rg -n -B30 "Addressables\." --glob "*.cs" | rg -n "void Update|void FixedUpdate|void LateUpdate"
```

Editor / settings to open, and reports to read:

| Question | Where to look |
|---|---|
| concurrency ceiling for remote | `AddressableAssetSettings` → **Max Concurrent Web Requests** (default 3 since Addressables 1.20.0; Unity recommends 2–4) |
| per-group retry/timeout | Group inspector → *Content Packing & Loading* → **Advanced Options** → Retry Count, Request Timeout, Http Redirect Limit, Use UnityWebRequest for Local Asset Bundles |
| achieved (not requested) concurrency | Profiler → **File Access** module → **Reads in Flight**, read bandwidth, per-file access time (press *Analyze Markers*) |
| main-thread integration headroom | Profiler CPU **Timeline** → `Application.Integrate Assets in Background` vs the `backgroundLoadingPriority` cap |
| are bundles queued rather than parallel | Addressables **Profiler module** → bundle `Status` (`Queued`/`Downloading`/`Loading`/`Active`/`Released`) and `Source`; needs Unity 2022.2+, *Debug Build Layout*, Play Mode Script = **Use Existing Build** |
| does a cancel/retry cycle leak | Memory Profiler → **Compare Snapshots** at the same baseline before/after N cycles, *Show Unchanged* off |
| awaits that never complete | **Window > UniTask Tracker** (tracking = low impact, stack traces = high impact; disable before timing anything) |
| refcount at teardown | `handle.ReferenceCount` `[Addressables 4.0.0+]`, else the Profiler module's handle count, else a dev-build `loads − releases` counter per key |

Measurement hygiene that invalidates most casual claims: Editor Play mode shares the process with the
Editor; `backgroundLoadingPriority` has **no effect in the Editor**; UniTask's async state machine is a
class in debug builds and a struct in release builds, so allocation numbers from a development build with
Code Optimization = Debug are not evidence. Full playbook: [profiling.md](profiling.md). Checklists and the
review output template: [review-checklist.md](review-checklist.md).
