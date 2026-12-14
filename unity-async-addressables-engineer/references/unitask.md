# UniTask primitives: mechanics

**Read this when** you need to know what an async primitive *does* — which frame/phase a continuation runs in, what allocates, what a token actually cancels, why a stored `UniTask` throws on second await, or which exact UniTask↔Addressables members exist in the project's version. This file is the mechanics layer only.

- Composing operations (orchestration, fan-out policy, cancellation *propagation design*, lifecycle binding) → [async-patterns.md](async-patterns.md)
- Who releases an `AsyncOperationHandle` → [asset-ownership.md](asset-ownership.md)
- Handle/load/release/scene/download API behaviour → [addressables-runtime.md](addressables-runtime.md)
- Symptom-first anti-pattern catalog → [pitfalls.md](pitfalls.md)
- How to pin versions before trusting any `[scope]` tag below → version-probe procedure in [sources.md](sources.md)

Baseline for source-exact claims: UniTask `master` == `package.json` version **2.5.11** (published 2026-05-19). Nothing here is a measured byte count; UniTask's "zero allocation" is a design claim about pooling, and Unity's `Task`/`Awaitable` comparison is qualitative.

## Contents

1. [Primitive comparison matrix](#1-primitive-comparison-matrix)
2. [PlayerLoop model](#2-playerloop-model)
3. [Threading](#3-threading)
4. [Task-likes and lifecycle](#4-task-likes-and-lifecycle)
5. [Exceptions and fire-and-forget](#5-exceptions-and-fire-and-forget)
6. [Cancellation mechanics](#6-cancellation-mechanics)
7. [Addressables integration surface](#7-addressables-integration-surface)
8. [Review questions and detection](#8-review-questions-and-detection)

---

## 1. Primitive comparison matrix

### 1.1 Scheduling, allocation, threading

| | `Task`/`Task<T>` | `ValueTask<T>` | Unity `Awaitable` | UniTask | Coroutine | `AsyncOperationHandle<T>` |
|---|---|---|---|---|---|---|
| Allocation profile | Unity: "Many. Allocates on every call to a Task-returning method, increasing memory use and garbage collector workload." | Unity: "As-needed. Can be optimized with pooling." — struct; avoids a `Task` alloc when the result is available synchronously, but is multi-field so it enlarges the awaiting state machine | Unity: "Minimal as-needed … since Awaitable instances are pooled by default" | struct (`IUniTaskSource source` + `short token`); nothing allocates until first suspension, then the state machine is copied into a **pooled** `AsyncUniTask<TStateMachine>` runner whose `MoveNext` delegate is cached | one iterator object per `StartCoroutine` | the handle is a struct; the internal op object is pooled/recycled by ResourceManager |
| Continuation driver | `SynchronizationContext` / `TaskScheduler`; Unity: "Using the synchronization context by default, otherwise using the ThreadPool. This increases latency when completing on the main thread in Unity because code must wait until the next frame Update to resume." | same machinery as `Task` unless backed by an `IValueTaskSource` | Unity engine loop; Unity: "Continuation runs synchronously when completion is triggered, meaning code resumes immediately in the same frame in which completion is triggered." | UniTask's own `PlayerLoopSystem` entries injected into 14–16 named phases | fixed coroutine phases | `handle.Completed`, driven by ResourceManager's hidden `MonoBehaviourCallbackHooks` (`Update`/`LateUpdate`) |
| Main-thread guarantee | none | none | resumes on the main thread **if called from the main thread**, otherwise on a ThreadPool thread; `MainThreadAsync`/`BackgroundThreadAsync` override per-method | yes for everything except after an explicit `SwitchToThreadPool`/`SwitchToTaskPool`/`RunOnThreadPool`; UniTask captures neither `SynchronizationContext` nor `ExecutionContext` | yes | ResourceManager/Addressables is main-thread API |
| `AsyncLocal` / ambient context flow | yes | yes | not documented on the pages read | **no** — all internal registrations use `RegisterWithoutCaptureExecutionContext` | n/a | n/a |
| Thread-pool availability | full | full | `BackgroundThreadAsync` | `SwitchToThreadPool`/`RunOnThreadPool` only, and "it won't work with WebGL and so on" | none | `handle.Task` is **not available on WebGL** |

### 1.2 Consumption, failure, lifecycle

| | `Task` | `ValueTask<T>` | `Awaitable` | UniTask | Coroutine | `AsyncOperationHandle<T>` |
|---|---|---|---|---|---|---|
| Multi-await | safe | **never**: awaiting twice, `AsTask` twice, `.Result`/`GetAwaiter().GetResult()` before completion or twice, or mixing techniques → "the results are undefined". `Preserve()` yields a reusable instance | **unsafe** — "pooled and therefore not safe to `await` multiple times" | **unsafe** (token version guard throws) unless `Preserve()` / `UniTask.Lazy` / `UniTaskCompletionSource` | n/a | **safe while the handle is valid** — `ToUniTask` on a done handle returns `UniTask.FromResult(handle.Result)` |
| Cancellation model | `CancellationToken`; cooperative | same | `Cancel()` + `CancellationToken`; the awaiter receives `OperationCanceledException` | `CancellationToken` everywhere; opt-in `cancelImmediately` | `StopCoroutine` / destroy | **none** — no `Cancel`/`Abort` member in 1.x–4.x |
| Exception surfacing | at `await` (unwrapped) or `AggregateException`; dropped faults → `TaskScheduler.UnobservedTaskException` | at `await` | at `await` | at `await`; dropped faults → `UniTaskScheduler.UnobservedTaskException` at pool-recycle or GC time (see §5) | **swallowed** — no try/catch across a `yield` | `handle.OperationException`, plus an independent `Debug.LogError` from `ResourceManager.ExceptionHandler` |
| Unity lifecycle integration | none | none | `destroyCancellationToken`, engine-owned | `destroyCancellationToken`, `GetCancellationTokenOnDestroy`, Tracker window | native | Addressables refcount; `ReleaseHandleOnCompletion()` |
| Choose it when | crossing into non-Unity libraries (HTTP, SQLite, gRPC, analytics SDKs) — convert at the boundary with `AsUniTask`/`AsTask`, do not make it gameplay's currency | a hot leaf API that usually completes synchronously **and** performance analysis proved it worthwhile; MS's own default remains `Task` | package/library code that must not take a UniTask dependency, on Unity 2023.1+ | application/gameplay code: combinators, frame-precise timings, token plumbing, tracker | you need real `WaitForEndOfFrame` semantics (`Texture2D.ReadPixels`, `ScreenCapture.CaptureScreenshotAsTexture`, `CommandBuffer`) | it is not an alternative — it is a **resource ownership token** you await; see [asset-ownership.md](asset-ownership.md) |

Sources: UniTask source (`UniTask.cs`, `CompilerServices/*`, `UniTaskCompletionSource.cs`, README); Unity manual `async-awaitable-introduction` / `async-awaitable-continuations` (both pages exist only in the Unity 6 manual — there is no equivalent table under `/2023.1/` or `/2023.2/`, so quote them as Unity 6 documentation); `Awaitable` ScriptReference; Microsoft `ValueTask<TResult>` remarks; Addressables `AsyncOperationHandle` docs. Coroutine cells other than phase behaviour are functional gaps, not measurements.

### 1.3 Refuting "UniTask is always faster than Task"

The real mechanism, in order of impact:

1. **No scheduler hop.** `Task` continuations in Unity are posted through a `SynchronizationContext`; Unity documents the effect as continuing "next frame". UniTask's awaiters enqueue directly into a `PlayerLoopSystem` UniTask injected, so the continuation runs in the phase you chose, in the same frame when the phase is still ahead of you.
2. **Struct + late allocation.** `AsyncUniTaskMethodBuilder` is a struct whose promise field stays `null` until the first real suspension; an `async UniTask` method that never suspends returns `UniTask.CompletedTask` and allocates nothing.
3. **Pooled continuations.** On first suspension the state machine is copied into a pooled runner that caches its own `MoveNext` action. Steady-state cost is ~0 bytes *per call after warm-up*, not 0 bytes *ever*: the first call for each distinct closed state-machine type allocates its runner.
4. **No context capture.** No `ExecutionContext`/`SynchronizationContext` capture — cheaper, and the reason `AsyncLocal<T>` and anything built on ambient async context (scoped logging, DI request scopes, trace correlation) silently stops flowing across an await.

What UniTask does **not** make free — check these before accepting an allocation claim:

| Cost | Where it comes from | Mitigation |
|---|---|---|
| `params` array per call | `WhenAll(a, b, c)` / `WhenAny(...)` allocate one `UniTask[]`/`UniTask<T>[]` | the `IEnumerable`/`ICollection` overloads rent from `ArrayPool<T>.Shared`; a plain `T[]` input is used with no copy |
| result array per `WhenAll<T>` | `new T[tasksLength]`, never pooled | unavoidable; reduce fan-out width |
| combinator promise objects | `WhenAllPromise`/`WhenAnyPromise` are plain `sealed class`, not pool nodes | fewer, wider combinator calls |
| closure + display class | `async` lambdas capturing `this`/locals in `UniTask.Action`/`Void` | the `TState` overloads (`Void<T>(Func<T,UniTaskVoid>, T)`, `Action<T>(T, …)`, `Defer<TState>`) exist precisely to avoid this |
| `CancellationTokenRegistration` per await | `cancelImmediately: true` | default polling |
| `IProgress<float>` wrapper | `Progress.Create<T>` allocates per call | cache one instance per progress bar, not per load |
| permanently retained pool | `TaskPool.MaxPoolSize` (an **`internal`** field, not readable from your code) defaults to `int.MaxValue`; the pool is per closed source type, so a burst of 5 000 concurrent loads of one kind retains 5 000 promise objects of that kind | `TaskPool.SetMaxPoolSize(int)`, or the **environment variable** `UNITASK_MAX_POOLSIZE` read in `TaskPool`'s static constructor — it is *not* a scripting define, so adding it to Player Settings does nothing; inspect with `TaskPool.GetCacheSizeInfo()` |
| permanently sized frame queues | `ContinuationQueue`'s `Action[]` and `PlayerLoopRunner`'s `IPlayerLoopItem[]` double and never shrink; peak concurrency sets the size | bound concurrency |
| **the entire Addressables pipeline** | catalog parse, bundle download, decompression, `AssetBundle.LoadAsset`, instantiation, shader warm-up | none of it is affected by which await primitive you used; see [profiling.md](profiling.md) |

**Measurement rules.** Cysharp states the debug/release difference explicitly: "In UnityEditor the profiler shows allocation of compiler generated AsyncStateMachine but it only occurs in debug(development) build. C# Compiler generates AsyncStateMachine as class on Debug build and as struct on Release build." Unity's **Code Optimization** switch [Unity 2020.1+] flips this. Therefore: an allocation measurement taken in the Editor, or in a development build with Code Optimization = Debug, is **not evidence**. Report GC Alloc per operation from a Release-code-optimised player build on target hardware, and state the configuration in the finding. Editor-mode timing measurements are equally invalid (§2.4).

---

## 2. PlayerLoop model

### 2.1 Frame order is not enum order

`PlayerLoopTiming` values [UniTask 2.x; `TimeUpdate`/`LastTimeUpdate` require UniTask 2.1.0+ **and** Unity 2020.2+, guarded by `#if UNITY_2020_2_OR_NEWER`]:

| Frame order (Unity's documented top-level order) | UniTask timings (enum value) |
|---|---|
| 1. `TimeUpdate` — "waits for the OS to flip the back buffer … at the transition between two different frames" | `TimeUpdate` (14), `LastTimeUpdate` (15) |
| 2. `Initialization` | `Initialization` (0), `LastInitialization` (1) |
| 3. `EarlyUpdate` | `EarlyUpdate` (2), `LastEarlyUpdate` (3) |
| 4. `FixedUpdate` | `FixedUpdate` (4), `LastFixedUpdate` (5) |
| 5. `PreUpdate` | `PreUpdate` (6), `LastPreUpdate` (7) |
| 6. `Update` | `Update` (8), `LastUpdate` (9) |
| 7. `PreLateUpdate` | `PreLateUpdate` (10), `LastPreLateUpdate` (11) |
| 8. `PostLateUpdate` | `PostLateUpdate` (12), `LastPostLateUpdate` (13) |

`TimeUpdate = 14` runs **first** in the frame. Never derive ordering from the numeric value; reason from Unity's documented phase order or from `PlayerLoopHelper.DumpCurrentPlayerLoop()`.

### 2.2 Injection shape and what it implies

Per timing UniTask injects **two** systems in order: a *yielder* (`UniTaskLoopRunnerYield<Phase>` → `ContinuationQueue.Run`) and a *runner* (`UniTaskLoopRunner<Phase>` → `PlayerLoopRunner.Run`). Non-`Last` timings are inserted at the **front** of the phase's `subSystemList`; `Last*` timings at the **end**. Consequences:

- `PlayerLoopTiming.Update` fires **before** `ScriptRunBehaviourUpdate` (i.e. before `MonoBehaviour.Update`) and before `ScriptRunDelayedTasks`. State written from an `Update`-timing continuation is visible to that same frame's `Update`.
- Both queues are **double-buffered**: enqueueing from inside a timing's own pass appends to the waiting list, so work scheduled there runs at that timing's **next** pass. This is the mechanical reason `await UniTask.Yield()` inside an `Update`-timing continuation resumes next frame instead of spinning inside one frame.
- `PlayerLoopRunner.RunCore` wraps each `MoveNext()` in try/catch and, on exception, `Debug.LogException`s and **sets the slot to `null`** — the promise is dropped from the loop and its awaiter hangs forever. A single logged exception plus a load that never completes is this.
- Init hook is `[RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterAssembliesLoaded)]` [Unity 2020.1+]; `BeforeSceneLoad` below that. The README still documents the old value — trust the source.
- `PlayerLoopHelper.Initialize(ref PlayerLoopSystem, InjectPlayerLoopTimings = All)` [UniTask 2.2.1+] injects only the requested timings and **removes** the rest; presets are `All`, `Standard`, `Minimum` (`Update | FixedUpdate | LastPostLateUpdate`). Awaiting an uninjected timing throws `InvalidOperationException("Target playerLoopTiming is not injected. Please check PlayerLoopHelper.Initialize. PlayerLoopTiming:" + timing)` — a hard failure that often shows up only on the one platform where the optimised init path runs.
- Anything that calls `PlayerLoop.SetPlayerLoop` after UniTask initialises silently un-injects it (the README names Unity's `Entities` package doing this at `BeforeSceneLoad`; remedy: re-run `PlayerLoopHelper.Initialize(ref ScriptBehaviourUpdateOrder.CurrentPlayerLoop)`). **First check when "awaits never resume":** log `PlayerLoopHelper.IsInjectedUniTaskPlayerLoop()` and `DumpCurrentPlayerLoop()` [UniTask 2.0.27+].
- `UniTaskSynchronizationContext` is **not** installed by default; UniTask only injects a drain point for it. README: adopting it "is an optional choice and is not always recommended … It also does not guarantee full behavioral compatibility with the `UnitySynchronizationContext`."

### 2.3 Choosing a timing

| Want | Timing | Why / cost |
|---|---|---|
| Gameplay-visible state before this frame's `Update` | `Update` (default) | runs ahead of `ScriptRunBehaviourUpdate` |
| Physics-coupled logic | `FixedUpdate` / `LastFixedUpdate` | note the 2.3.2 change below |
| End-of-frame **bookkeeping** (release, pooling, stats) | `LastPostLateUpdate` | not end-of-frame *rendering* — see `WaitForEndOfFrame` in §2.4 |
| Pre-input / pre-preloading work | `Initialization` / `EarlyUpdate` | earliest useful phases |
| Fewer per-frame loop entries | a narrower `InjectPlayerLoopTimings` | trades a small per-frame cost for a hard runtime failure if any code uses an uninjected timing. Evidence that it is worth doing: the `UniTaskLoopRunner*` entries under each phase in the Profiler hierarchy. Enforce the allowed set at compile time with `BannedApiAnalyzers` (README shows a `BannedSymbols.txt` listing the non-injected `PlayerLoopTiming` fields with `RS0030` as error) |

### 2.4 Yield vs NextFrame vs DelayFrame vs Delay vs WaitForEndOfFrame

| API | Suspends? | Resumes | Notes |
|---|---|---|---|
| `UniTask.Yield()` / `Yield(timing)` → `YieldAwaitable` | **always** (`IsCompleted => false`) | next pass of that timing's yielder | "`yield return null` always returns next frame but `UniTask.Yield` returns next called. That is, call `UniTask.Yield(PlayerLoopTiming.Update)` on `PreUpdate`, it returns same frame." The no-token overload is "the most lightweight and fastest" |
| `UniTask.NextFrame()` | always | guarantees `Time.frameCount` advanced (promise waits while `frameCount == Time.frameCount`) | "exactly the same as `yield return null`". Use for spin-guards and per-frame budgeting; `Yield` for "get off this call stack at phase X". Token overloads since 2.2.2 |
| `UniTask.DelayFrame(n, …)` | always | `DelayFrame(0)` completes on first `MoveNext` ("same as Yield"); `n >= 1` skips the creation frame then counts | negative `n` → `ArgumentOutOfRangeException`. The creation-frame skip is bypassed in Edit mode |
| `UniTask.Delay(int/TimeSpan, …)`; `DelayType { DeltaTime, UnscaledDeltaTime, Realtime }` | always | accumulates `Time.deltaTime` / `Time.unscaledDeltaTime` / `Stopwatch` ticks at `delayTiming` | `ignoreTimeScale: true` == `UnscaledDeltaTime`. In the Editor **while not playing**, `Delay` force-overrides to `Realtime`. A `DeltaTime` timeout never fires at `Time.timeScale = 0` |
| `UniTask.WaitForFixedUpdate()` | always | `Yield(PlayerLoopTiming.LastFixedUpdate)` | **breaking change in 2.3.2** (was `FixedUpdate`); code written for ≤2.3.1 changes phase on upgrade |
| `UniTask.WaitForEndOfFrame(...)` | always | `WaitForEndOfFrame(MonoBehaviour coroutineRunner)` (and its `ct` overload) runs a real coroutine and exists on **every** version. The parameterless form is version-switched inside one `#if`: on Unity 2023.1+ it is `async UniTask WaitForEndOfFrame(CancellationToken = default)` → `await Awaitable.EndOfFrameAsync(ct)`; below that it is the `[Obsolete]`-since-2.3.1 `YieldAwaitable` form returning `Yield(PlayerLoopTiming.LastPostLateUpdate)` | `LastPostLateUpdate` is **not** coroutine `WaitForEndOfFrame`: "Some methods that require coroutine's end of frame (`Texture2D.ReadPixels`, `ScreenCapture.CaptureScreenshotAsTexture`, `CommandBuffer`, etc) do not work correctly when replaced with async/await" |

**Same-frame reentrancy — the ordering bug class.** Awaiting an already-completed UniTask continues **synchronously on the current stack** (`Awaiter.IsCompleted => task.Status.IsCompleted()`, and `if (task.source == null) continuation();` inline), and `UniTaskCompletionSourceCore.TrySetResult/TrySetException/TrySetCanceled` invoke the registered continuation **inline on the completing thread**. Therefore:

- an `async UniTask` method whose awaits all complete synchronously runs to completion *before* returning to its caller — "the caller's next line runs before my continuation" is false;
- `TrySetResult` from inside a `lock`, inside `OnDestroy`, or inside iteration over a collection can synchronously run arbitrary user continuations that re-enter the lock or mutate the collection;
- a cache-hit fast path (`if (cache.TryGetValue(key, out var t)) return t;` with `t` completed) makes an "async" API sometimes synchronous, so tests written against the miss path stop being representative.

Fix: complete promises outside locks, or force a frame boundary with `UniTask.Post(...)` / `await UniTask.Yield()` before publishing.

**Native timing vs configured timing.** README: "In UniTask, await directly uses native timing, while `WithCancellation` and `ToUniTask` use specified timing. This is usually not a particular problem, but with `LoadSceneAsync`, it causes a different order of Start and continuation after await. So it is recommended not to use `LoadSceneAsync.ToUniTask`." Documented native points: `SceneManager.LoadSceneAsync` returns from `EarlyUpdate.UpdatePreloading` and the loaded scene's `Start` runs in `EarlyUpdate.ScriptRunDelayedStartupFrame`; `UnityWebRequest` returns from `EarlyUpdate.ExecuteMainThreadJobs`.

> Unverified: the frame/phase at which a specific *Addressables* operation completes. UniTask hooks `handle.Completed`; ResourceManager decides when that fires (and defers to `LateUpdate` for already-complete handles). Verify by instrumenting the completion callback in the project rather than asserting a phase.

**Editor caveats.** `[InitializeOnLoadMethod]` drains every yielder/runner from `EditorApplication.update`, so in Edit mode "All PlayerLoopTiming run on the timing `EditorApplication.update`" — all 16 timings collapse to one and any timing-order conclusion validated in Edit mode is meaningless. With Enter Play Mode + Reload Domain **off**, UniTask re-initialises its own loops ("otherwise, pending tasks will leak between play mode sessions") [`#if UNITY_EDITOR && UNITY_2019_3_OR_NEWER`], but *project* statics — handle dictionaries, `AsyncLazy` fields, asset registries — are **not** reset, which is why stale-handle bugs appear only in the Editor.

---

## 3. Threading

| API | Behaviour |
|---|---|
| `SwitchToMainThread(CancellationToken)` / `SwitchToMainThread(PlayerLoopTiming, CancellationToken)` | `IsCompleted => PlayerLoopHelper.MainThreadId == Thread.CurrentThread.ManagedThreadId` — "If running on mainthread, do nothing. Otherwise, same as UniTask.Yield(timing)". **Called from the main thread it is a no-op**, so `SwitchToMainThread(PlayerLoopTiming.PostLateUpdate)` does *not* move you to `PostLateUpdate`. `GetResult()` calls `ThrowIfCancellationRequested()` — the token is checked on resume, it does not abort the switch |
| `UniTask.Yield(timing)` | use this when you want the phase change unconditionally |
| `SwitchToThreadPool()` | `ThreadPool.QueueUserWorkItem`; `IsCompleted => false`, so it always suspends even when already on a pool thread |
| `SwitchToTaskPool()` | `Task.Factory.StartNew(..., DenyChildAttach, TaskScheduler.Default)`; in-source comment: "Note: use SwitchToThreadPool is recommended" |
| `UniTask.Run(...)` | `[Obsolete]` in all overloads [since 2.3.1] → use `RunOnThreadPool`, or `UniTask.Void`/`UniTask.Create` when no thread is actually wanted |
| `RunOnThreadPool(…, bool configureAwait = true, CancellationToken = default)` [2.0.32+] | `ThrowIfCancellationRequested` → `SwitchToThreadPool` → `ThrowIfCancellationRequested` → invoke → `finally { await UniTask.Yield(); }` when `configureAwait: true` → `ThrowIfCancellationRequested`. The return hop is `Yield()` at **`PlayerLoopTiming.Update`**, not the caller's original timing. `configureAwait: false` leaves you on the pool thread |
| `UniTask.Post(Action, PlayerLoopTiming = Update)` | thread-safe marshal-to-main-thread with no task object — the right primitive for pushing work from a worker thread |
| `PlayerLoopHelper.IsMainThread` / `MainThreadId` / `UnitySynchronizationContext` | public, captured during `Init()`; use them in guards instead of re-deriving the main thread |

**Concurrency vs parallelism.** README: "Most UniTask methods run on a single thread (PlayerLoop), with only `UniTask.Run` (`Task.Run` equivalent) and `UniTask.SwitchToThreadPool` running on a thread pool. If you use a thread pool, it won't work with WebGL and so on." Many in-flight awaits on one thread (concurrency) is the default and is what overlapping asset loads actually use; parallelism requires an explicit switch and is unavailable on WebGL.

**Main-thread-only surfaces to guard.** Addressables/`ResourceManager` (Addressables 4.0's own awaitable documents "Expected to be canceled on the main thread"), and Unity object APIs generally. Also WebGL-hostile: `handle.Task` ("isn't available on the WebGL platform, which doesn't support multitasking"), `WaitForCompletion`, and any thread-pool switch.

**Review rule (state it as a defect, not a style note):** awaiting something that resumes on a worker thread and then touching a `UnityEngine` object — including `Addressables.Release` — is a bug. Two ways it happens: `RunOnThreadPool(..., configureAwait: false)` / `SwitchToThreadPool` with no return hop, and `cancelImmediately: true` awaits cancelled from a background thread (§6.4), whose continuation runs on the canceller's thread. Fix: `await UniTask.SwitchToMainThread()` (or `await using (UniTask.ReturnToMainThread())`) before any Unity call, plus `Debug.Assert(PlayerLoopHelper.IsMainThread)` at library entry points.

---

## 4. Task-likes and lifecycle

### 4.1 Why a UniTask is single-consume

`UniTask` is a `readonly partial struct` carrying exactly `IUniTaskSource source` and `short token`. The `token` is a version stamp validated on every `GetStatus`/`GetResult`/`OnCompleted`; mismatch throws `InvalidOperationException("Token version is not matched, can not await twice or get Status after await.")` (and, from `UniTaskCompletionSourceCore.OnCompleted`, `"Already continuation registered, can not await twice or get Status after await."`). `default(UniTask)` (`source == null`) is a *successfully completed* task.

This is a **pool-reuse guard, not a logical immutability guarantee**. It can silently pass if the pooled source was recycled back to the same version — in which case a second await returns *someone else's* result with no exception. That is why a `Dictionary<string, UniTask<T>>` cache is a correctness bug, not a performance choice, and why `.Status` reads after an await throw.

### 4.2 What each reuse primitive caches — and what it never owns

| Primitive | Multi-await | What it caches | What it does **not** own | Use when |
|---|---|---|---|---|
| `Preserve()` | yes, on the **returned** task | `MemoizeSource` memoises status and, on failure, an `ExceptionDispatchInfo`, then nulls the inner source | nothing resource-shaped; awaiting the *original* task after `Preserve()` is still undefined | function-scope fan-out ("multiple calls in a function scope") |
| `UniTask.Lazy(Func<UniTask>)` / `Lazy<T>` → `AsyncLazy`/`AsyncLazy<T>`; `task.ToAsyncLazy()` | yes | factory invoked at most once (`Interlocked.Exchange` under a lock), outcome funnelled into an internal `UniTaskCompletionSource` | the loaded asset, the handle, the refcount — and **failures are cached too**, so one transient CDN error poisons the key for the process lifetime unless you evict | field-cached "load once, many consumers"; README: "Store to the class field, you can use `UniTask.Lazy` that supports calling multiple times" |
| `UniTaskCompletionSource` / `<T>` | yes, by construction (token is always `0`; keeps a `singleContinuation` plus a `secondaryContinuationList`) | whatever you set | anything you do not release yourself | a promise many callers await, or one you must probe |
| `AutoResetUniTaskCompletionSource` / `<T>` | **no** — pooled, version-stamped | same | same | one awaiter only. Picking it for a shared/cached promise is a correctness bug, not an optimisation |
| `UniTask.Defer(factory)` (+ `Defer<T>`, `Defer<TState>`) | no | nothing until the first `GetStatus`; then the produced task is single-await like any other | anything | "don't start until awaited" — **not** a sharing primitive |
| `UniTask.Create(factory)` | no | nothing — it is literally `factory()`, eager | anything | giving an `async` lambda a UniTask-typed home |
| `UniTask.CompletedTask` / `FromResult` / `FromException` / `FromCanceled` | n/a | interned/cheap constants | anything | cache-hit fast paths |
| **`AsyncOperationHandle<T>`** | **yes while valid** | the operation, its result, and **the Addressables reference count** | — it is the only one of these that *is* the ownership token | cache **this**, not a UniTask; see [asset-ownership.md](asset-ownership.md) |

The single most load-bearing line: **none of the UniTask primitives own an Addressables reference.** `AsyncLazy<GameObject>` memoises "the load succeeded and here is the asset"; it will never call `Addressables.Release`. Every shared-load design therefore needs a separate owner recorded at handle-creation time — that is [asset-ownership.md](asset-ownership.md)'s subject, and the reason `ToUniTask` on a done handle returning `UniTask.FromResult(handle.Result)` is a feature: the handle is the reusable token.

---

## 5. Exceptions and fire-and-forget

| Shape | Awaitable by caller | Where the exception surfaces |
|---|---|---|
| `async UniTask` / `async UniTask<T>`, awaited | yes | at the `await`, on the awaiting stack |
| `async UniTask` dropped (never awaited) | — | `UniTaskCompletionSourceCore.Reset()` → `ReportUnhandledError()` → `UniTaskScheduler.PublishUnobservedTaskException` at **pool-recycle** time, and `ExceptionHolder`'s **finalizer** publishes at GC time if `GetException()` was never called. The log timestamp and stack are therefore unrelated to the failing frame |
| `async UniTaskVoid` | **no** | `AsyncUniTaskVoidMethodBuilder.SetException` publishes to `UniTaskScheduler.PublishUnobservedTaskException` immediately and unconditionally. Nothing can `catch` it at the call site. `UniTaskVoid.Forget()` is **an empty method body** — it only silences the unawaited-value warning |
| `UniTask.Forget()` | no | takes the awaiter and calls `GetResult()` in try/catch (immediately if already complete, else from a continuation), publishing via `PublishUnobservedTaskException` |
| `UniTask.Forget(Action<Exception> handler, bool handleExceptionOnMainThread = true)` | no | your handler — **including for `OperationCanceledException`**, which is *not* filtered here (see the note below §5) — optionally after `await UniTask.SwitchToMainThread()`; an exception thrown *by your handler* is itself published as unobserved |
| `async void` | no | Unity's `SynchronizationContext` — it **bypasses `UniTaskScheduler` entirely**, so a project-wide crash reporter hooked there misses it. README: "`async void` is a standard C# task system so it does not run on UniTask systems. It is better not to use it." |

`UniTaskScheduler` surface: `event Action<Exception> UnobservedTaskException`, `bool PropagateOperationCanceledException = false`, `LogType UnobservedExceptionWriteLogType = LogType.Exception`, `bool DispatchUnityMainThread = true`. `PublishUnobservedTaskException` returns early for `OperationCanceledException` unless `PropagateOperationCanceledException` is true; otherwise it invokes the handler (posted to Unity's context when off the main thread) or logs per `UnobservedExceptionWriteLogType`.

**Consequences to review for:**

- **Cancellation of fire-and-forget work is invisible by default.** A cancelled-and-leaked load pipeline produces *zero* log output. Setting `UniTaskScheduler.PropagateOperationCanceledException = true` in development builds is a cheap detection lever for "loads that never finish".
- **Standing rule: every `Forget()` in reviewed code must have a named place where exceptions are observed.** Acceptable answers: `Forget(handler)` with a real handler; a `try/catch/finally` inside the method that also releases handles; a project-level `UniTaskScheduler.UnobservedTaskException` subscription wired to the crash reporter. "It logs to the console" is an answer only if someone reads console logs from devices.
- **`catch (Exception)` in async load code is a defect**: it swallows `OperationCanceledException`, converting "the screen closed" into "load succeeded with null" and corrupting ownership bookkeeping. Use the README idiom `catch (Exception ex) when (!(ex is OperationCanceledException))`.
- Addressables logs failures independently via `ResourceManager.ExceptionHandler` → `Debug.LogError`. "We swallow it because Addressables already logged it" is wrong: the thrown exception and the logged error are two channels, and `catch { }` hides only one.
- `WhenAll` propagates the **first** exception only and silently drops the siblings' (they are not even routed to `UnobservedTaskException`); `WhenAny`'s first *completion of any kind* wins, so a failing loser can surface as the winner. Mechanics are here; the composition policy is [async-patterns.md](async-patterns.md)'s.

**Replacing `async void`.** For forced Unity signatures use `async UniTaskVoid` (`async UniTaskVoid Start()` is officially supported) or the delegate factories `UniTask.Action(...)` / `UniTask.UnityAction(...)`, both of which are `() => asyncAction().Forget()` over an `async UniTaskVoid` lambda. Version scope: the **generic** `UnityAction<T0..T3>` overloads arrived in **2.5.8** (PR #621); the **non-generic** `CancellationToken` overloads — `Void(Func<CancellationToken, UniTaskVoid>, ct)`, `Action(Func<CancellationToken, UniTaskVoid>, ct)`, `UnityAction(Func<CancellationToken, UniTaskVoid>, ct)` — predate it and are already present in 2.5.7. Prefer the `CancellationToken`/`TState` overloads in per-frame or per-spawn code to avoid a closure per registration.

```csharp
// Forced void signature at a Unity boundary. Ownership: OpenAsync owns everything it loads and
// releases in its own finally; this class owns only the observation point.
sealed class ScreenButton : MonoBehaviour
{
    [SerializeField] Button button;

    void Awake() => button.onClick.AddListener(OnClick);

    // destroyCancellationToken: Unity 2022.2+. Below that: this.GetCancellationTokenOnDestroy().
    void OnClick() => OpenAsync(destroyCancellationToken).Forget(OnOpenFailed);

    async UniTask OpenAsync(CancellationToken ct)
    {
        try   { await screens.PushAsync(ScreenId.Inventory, ct); }   // owns/releases its own handles
        catch (Exception ex) when (!(ex is OperationCanceledException))
        {
            toast.Show("Could not open inventory");                  // user-visible failure path
            throw;                                                   // then let the handler record it
        }
    }

    // THE named observation point for this call site.
    void OnOpenFailed(Exception ex)
    {
        if (ex is OperationCanceledException) return;   // expected on destroy/navigation
        CrashReporter.Report(ex);
    }
}
```

**`Forget(Action<Exception>)` does NOT filter `OperationCanceledException`.** `UniTaskExtensions.ForgetCoreWithCatch` is a bare `try { await task; } catch (Exception ex) { … exceptionHandler(ex); }` with no OCE filter, so your handler is invoked for every cancellation — the opposite of parameterless `Forget()`, which routes through `PublishUnobservedTaskException` and *does* drop OCE unless `PropagateOperationCanceledException` is set. A handler wired straight to a crash reporter therefore reports every closed screen as a crash. Filter inside the handler, as `OnOpenFailed` above does. [verified in `UniTaskExtensions.cs` on `master` == 2.5.11; confirm in the project's copy with the version probe in [sources.md](sources.md)]

---

## 6. Cancellation mechanics

### 6.1 The distinction, stated crisply

Cancelling an await and cancelling the operation are different acts, and for Addressables only the first is possible.

- **Addressables exposes no cancellation API.** No `Cancel`/`Abort` member on `AsyncOperationHandle`/`AsyncOperationHandle<T>` in any shipped version, 1.x through 5.0. Unity's own substitute, documented for 1.x/2.0–2.6: "You can't cancel `Addressables.LoadAssetsAsync` once started. However, releasing the handle before it has finished decrements the handle reference count and automatically releases it when the load is complete." (That sentence is absent from the restructured page at @2.11/@4.0; the mechanism is still source-verifiable.)
- Plain Unity `AsyncOperation` is the same: UniTask's cancel branch only calls `core.TrySetCanceled(...)`. So `SceneManager.LoadSceneAsync`, `AssetBundle.LoadFromFileAsync`, `Resources.LoadAsync` never stop.
- **`UnityWebRequest` is the exception that creates the false generalisation:** `UnityWebRequestAsyncOperationConfiguredSource` calls `asyncOperation.webRequest.Abort()` in both its `MoveNext()` cancel branch and its `cancelImmediately` registration. The same `WithCancellation(ct)` idiom therefore means *different things* at a web-request call site and at an Addressables call site.
- Unity 6 `Awaitable.Cancel()` is also waiter-level: "Cancels the awaitable. If the awaitable is being awaited, the awaiter receives a `System.OperationCanceledException`."

Handle consequences — refcount, release-while-in-flight, `IsValid()`/`IsDone` lying — are [addressables-runtime.md](addressables-runtime.md)'s; who releases is [asset-ownership.md](asset-ownership.md)'s. The mechanics you need here: after a cancelled await the operation keeps running, its `Completed` fires later, and the reference exists whether or not anyone is left to release it.

### 6.2 What each cancellation tool actually does

| Tool | Await stops? | Underlying work stops? | Mechanics to remember |
|---|---|---|---|
| `handle.ToUniTask(..., ct)` / `WithCancellation(ct)`, defaults (the **polled-token** shape) | yes, at the next `timing` tick (≤1 frame late) | no | `WithCancellation` is a thin forwarder to `ToUniTask`; no behavioural difference beyond defaults. Exposed to the pooled-source cross-talk of §7.2 |
| `..., autoReleaseWhenCanceled: true` [UniTask 2.5.2+, spelled `autoReleaseWhenCancelled` in 2.5.2 only, renamed 2.5.3] | yes | no | releases *your* reference at the moment cancellation is **observed**, in all three cancel paths, each guarded by `handle.IsValid()`. This is an ownership transfer to UniTask — a caller-side `finally { Release }` then double-releases |
| `..., cancelImmediately: true` [UniTask 2.5.0+] | yes, **synchronously inside `cts.Cancel()`** | no | see §6.4 |
| `ct` already cancelled at call time | yes, immediately (`UniTask.FromCanceled`) | no | **release logic is bypassed** — `ToUniTask` early-returns before it. Pre-check the token *before* creating the handle |
| `task.AttachExternalCancellation(ct)` [renamed from `UniTask.WithCancellation` in 2.2.1] | yes | no | summary is "Ignore task result when cancel raised first": the inner task runs via `RunTask(task).Forget()` and its result **and later exceptions are discarded**, and cancellation is observed **synchronously inside `cts.Cancel()`** (it registers a callback, like `cancelImmediately`). Legitimate for waits with no resource result, and for a handle that already has an owner (the **owned-preempt** shape, [async-patterns.md](async-patterns.md) §3.2) |
| `task.Timeout(ts)` / `TimeoutWithoutException(ts)` | yes (`TimeoutException` / `IsTimeout`) | no | README: "if possible, do not use these, please pass `CancellationToken`. Because `.Timeout` work from external of task, can not stop timeoutted task." It only cancels anything if you pass `taskCancellationTokenSource` — which it then `Cancel()`s **and `Dispose()`s** |
| `task.SuppressCancellationThrow()` | yes, as a value | no | `UniTask` → `UniTask<bool>`; `UniTask<T>` → `UniTask<(bool IsCanceled, T Result)>`; faults still throw. `finally` still runs, but any `catch (OperationCanceledException)` cleanup no longer does — move it to an explicit `if (isCanceled)` branch. README: "Only suppress throws if you call directly into the most source method. Otherwise, the return value will be converted, but the entire pipeline will not suppress throws" |
| Editor play-mode exit while polling (`cancelImmediately: false`) | **no — the await is dropped**, neither resumed nor cancelled | no | `playModeStateChanged` → runners run then `Clear()`, nulling pending items. **`finally` never runs.** This is why "release in `finally`" is necessary but not sufficient |

`OperationCanceledException` is a first-class control-flow signal here: README's plumbing rule is "all async method recommend to accept `CancellationToken cancellationToken` at last argument, and pass `CancellationToken` from root to end", and "all methods throw `OperationCanceledException` and propagate upstream". Propagation *design* (which token roots which pipeline) is [async-patterns.md](async-patterns.md)'s.

### 6.3 Token sources: creation, linking, disposal

| Source | Scope | Mechanics |
|---|---|---|
| `MonoBehaviour.destroyCancellationToken` [Unity 2022.2+] | destroy | "Cancellation token raised when the MonoBehaviour is destroyed (Read Only)"; documented constraint: "You must cache the `destroyCancellationToken` before you destroy the MonoBehaviour object." **Destroy-scoped, not disable-scoped** — an object that loads in `OnEnable` and is disabled/re-enabled does not get its previous load cancelled |
| `Application.exitCancellationToken` [Unity 2022.2+] | play-mode exit / app quit | cheapest root covering both; does **not** rescue the dropped-PlayerLoop-item case above if cancellation is observed by polling |
| `GetCancellationTokenOnDestroy()` (UniTask) | destroy | on `MonoBehaviour` with Unity 2022.2+ it simply forwards to `destroyCancellationToken`. On `GameObject` (and non-MonoBehaviour `Component`s) it **adds a hidden `AsyncDestroyTrigger` MonoBehaviour** (`[DisallowMultipleComponent]`) that lazily creates a CTS and, in `OnDestroy`, `Cancel()`s **then `Dispose()`s** it — registrations added after destroy throw `ObjectDisposedException` |
| `cts.RegisterRaiseCancelOnDestroy(GameObject/Component)` | destroy of that object | wires a view's destruction to cancel a CTS owned by a service/scope |
| `CancellationTokenSource.CreateLinkedTokenSource(...)` | composed | documented `ObjectDisposedException` when "A CancellationTokenSource associated with one of the source tokens has been disposed"; the canonical MS example wraps the linked source in `using`. Each undisposed per-request linked source leaves a registration **on the long-lived parent** for the parent's lifetime |
| `disposable.AddTo(ct)` | that token | registers `Dispose()` on cancellation — a legitimate lease-release hook, subject to §6.4 (the callback runs inside `Cancel()`) |
| `CancellationToken.ToUniTask()` | — | returns `(UniTask, CancellationTokenRegistration)`; **you must dispose the registration** or the callback stays on the token |

Two more mechanical facts that cause real bugs: a `CancellationTokenSource` **cannot be reused after cancellation** (UniTask's own comment: "CancellationTokenSource itself can not reuse but `CancelAfter(Timeout.InfiniteTimeSpan)` allows reuse if did not reach timeout") — a `_cts` field cancelled on page close must be *replaced* and the old one disposed; and when a linked source is involved you cannot identify *why* something was cancelled from the exception, because "the token that is passed to the exception is the linked token, not either of the predecessor tokens … check the status of the predecessor tokens directly". UniTask builds its OCE from the token you passed (`core.TrySetCanceled(cancellationToken)`), so the same rule applies.

**Timeouts are a cancellation policy, not a mechanism.** `cts.CancelAfterSlim(int|TimeSpan, DelayType = DeltaTime, PlayerLoopTiming = Update)` [returns `IDisposable` since 2.2.4] is PlayerLoop-driven — README: "`CancellationTokenSouce.CancelAfter` is a standard api. However in Unity you should not use it because it depends threading timer." But its default `DelayType.DeltaTime` is **scaled time**: at `Time.timeScale = 0` (pause menu, cutscene freeze) a download timeout never fires. Pass `DelayType.Realtime` for network/asset timeouts. `TimeoutController` [2.2.1+] holds **one** `timeoutSource`, one optional linked source and **one** `PlayerLoopTimer`, and `IsTimeout()` is the correct way to distinguish timeout from user-cancel.

**One `TimeoutController` instance supports one in-flight operation at a time — verified in source, not inferred.** `TimeoutController.cs` declares exactly one `CancellationTokenSource timeoutSource`, one optional `CancellationTokenSource linkedSource` and one `PlayerLoopTimer timer`, and `Timeout(TimeSpan)` ends in `if (timer == null) timer = PlayerLoopTimer.StartNew(...) else timer.Restart(timeout);` while returning the *same* token to every caller. So a second concurrent `Timeout()` call **restarts the one shared timer** and both operations observe one token: whichever finishes second gets the other's deadline, and `IsTimeout()` cannot tell them apart. Use one instance per concurrent operation. [verified in `TimeoutController.cs` on `master` == 2.5.11; Cysharp does not document this constraint, so re-check the file if the project pins an older version]

The only lever that actually stops an Addressables transfer is the group-level `Timeout`/`BundleTimeout` option, which is the sole path calling `webRequest.Abort()` — see [remote-content.md](remote-content.md). "We cancel the download when the player leaves the screen so we don't pay for the bytes" is false; prove it either way with a network trace, not with logs.

### 6.4 `cancelImmediately` — semantics and cost

Default (`false`): the promise polls `cancellationToken.IsCancellationRequested` inside `MoveNext()` on the PlayerLoop, so cancellation lands at the next pass of the configured timing, on the main thread, at a known phase.

`true`: the promise takes a `CancellationTokenRegistration` via `RegisterWithoutCaptureExecutionContext` and faults **synchronously on the canceller's thread**, and `TrySetCanceled` runs the stored continuation inline. Costs:

1. README: "Setting `cancelImmediately` to true and detecting an immediate cancellation is more costly than the default behavior. This is because it uses `CancellationToken.Register`; it is heavier than checking CancellationToken on the player loop."
2. One `CancellationTokenRegistration` per await.
3. The pooled promise is deliberately **not** returned to the pool on the cancel path — `if (!(cancelImmediately && cancellationToken.IsCancellationRequested)) TryReturn(); else TaskTracker.RemoveTracking(this);` — so each immediately-cancelled await permanently keeps one source object [shape introduced 2.5.4/2.5.6].
4. Your continuation, including `catch`/`finally`, executes on the stack of whoever called `Cancel()`. Cancelling from `OnDestroy`/`OnDisable` runs asset-release code *during* destruction; cancelling from a worker thread runs `Addressables.Release` off the main thread (§3).

Choose `true` when cancellation latency is user-visible (input-driven abort, ordering guarantees against an immediately following load of the same key, single-frame determinism in tests). Choose the default for high-frequency loads and whenever you want all cancellation observation on the PlayerLoop. **Measurement that decides it:** timestamp at `cts.Cancel()` vs the first line after the `catch` (cancellation-to-unwind latency), and GC Alloc per cancelled operation in a Release-optimised build.

```csharp
// Ownership: this method owns `handle` end-to-end and releases it in exactly ONE place.
// Cancellation stops the await only — the download keeps running and completes later.
async UniTask PreloadAsync(object key, IProgress<float> progress, CancellationToken ct)
{
    ct.ThrowIfCancellationRequested();   // a pre-cancelled token bypasses UniTask's release logic
    var handle = Addressables.DownloadDependenciesAsync(key, autoReleaseHandle: false);
    try
    {
        // progress reports handle.GetDownloadStatus().Percent [UniTask 2.5.6+], polled at `timing`.
        // owned-preempt: the handle await itself is never cancelled (§7.2); the finally below owns the
        // release, so abandoning the wait strands nothing. Runs on the canceller's stack when ct trips.
        await handle.ToUniTask(progress, PlayerLoopTiming.Update).AttachExternalCancellation(ct);
    }
    catch (Exception ex) when (!(ex is OperationCanceledException))
    {
        // Addressables also logged this via ResourceManager.ExceptionHandler; that is a second channel.
        Debug.LogError($"preload failed for {key}: {ex}");
        throw;
    }
    finally
    {
        // Safe while the op is in flight: the operation holds its own reference until it completes,
        // then self-destroys. Guarded because autoReleaseHandle/auto-release paths may already have run.
        if (handle.IsValid()) Addressables.Release(handle);
    }
}
```

Full service/lease/scope implementations that make this pattern the only way to load: `../templates/` (see [asset-ownership.md](asset-ownership.md) for which template fits which ownership model).

---

## 7. Addressables integration surface

### 7.1 Enablement

The extensions live in `Runtime/External/Addressables/AddressablesAsyncExtensions.cs`, wrapped in `#if UNITASK_ADDRESSABLE_SUPPORT`. That define comes from **asmdef `versionDefines`**, not from a scripting define you set: `UniTask.Addressables.asmdef` references `UniTask`, `Unity.ResourceManager`, `Unity.Addressables` and maps both `com.unity.addressables` and `com.unity.addressables.cn` (any version) to `UNITASK_ADDRESSABLE_SUPPORT` [`.cn` mapping added 2.3.2]. README: "TextMeshPro and Addressables support are automatically enabled when importing their packages from package manager."

**On Addressables 4.0+ the extension `GetAwaiter` is never chosen for a handle.** 4.0.0 gave `AsyncOperationHandle` / `AsyncOperationHandle<T>` an instance `GetAwaiter()` returning `Awaitable(.Awaiter)`, and C# prefers an instance member over an extension. `await handle;` therefore compiles on both sides of the upgrade and means two different things: UniTask's awaiter on 1.x–3.x, Unity's `Awaitable` on 4.0–5.0 [compile-checked: assigning `handle.GetAwaiter()` to `UniTask<T>.Awaiter` is CS0029 against Addressables 5.0.0 and compiles against 2.11.2, UniTask 2.5.11 in both]. `ToUniTask(...)` and `WithCancellation(...)` are extension methods with no instance namesake, so they still reach UniTask. Rule for a UniTask codebase: every handle await is an explicit `.ToUniTask()` — never a bare `await handle` ([pitfalls.md](pitfalls.md) AS9).

When "the extension methods don't exist", the cause is almost always (a) UniTask installed as a source copy whose asmdefs were dropped, or (b) the calling assembly not referencing `UniTask.Addressables`. Check `Packages/manifest.json` and the `.asmdef` references before anything else.

### 7.2 Exact members [UniTask 2.5.3 – 2.5.11]

```csharp
public static UniTask.Awaiter GetAwaiter(this AsyncOperationHandle handle);
public static UniTask WithCancellation(this AsyncOperationHandle handle,
    CancellationToken cancellationToken, bool cancelImmediately = false, bool autoReleaseWhenCanceled = false);
public static UniTask ToUniTask(this AsyncOperationHandle handle,
    IProgress<float> progress = null, PlayerLoopTiming timing = PlayerLoopTiming.Update,
    CancellationToken cancellationToken = default(CancellationToken),
    bool cancelImmediately = false, bool autoReleaseWhenCanceled = false);

public static UniTask<T>.Awaiter GetAwaiter<T>(this AsyncOperationHandle<T> handle);
public static UniTask<T> WithCancellation<T>(this AsyncOperationHandle<T> handle,
    CancellationToken cancellationToken, bool cancelImmediately = false, bool autoReleaseWhenCanceled = false);
public static UniTask<T> ToUniTask<T>(this AsyncOperationHandle<T> handle,
    IProgress<float> progress = null, PlayerLoopTiming timing = PlayerLoopTiming.Update,
    CancellationToken cancellationToken = default(CancellationToken),
    bool cancelImmediately = false, bool autoReleaseWhenCanceled = false);
```

Behaviour a reviewer must hold in mind:

| Fact | Consequence |
|---|---|
| `GetAwaiter()` routes through `ToUniTask(handle)` with **all defaults** | `await handle;` has `PlayerLoopTiming.Update`, **no** token, `cancelImmediately: false`, `autoReleaseWhenCanceled: false` — no cancellation and no release behaviour whatsoever |
| Completion is detected by `handle.Completed += completedCallback`, not by polling `IsDone` | `timing` controls **only** the cancel check and progress reporting, not where a successful continuation resumes. Setting `timing: LastPostLateUpdate` to order resumption does nothing here. (The equivalent switch for plain `AsyncOperation` was a documented **breaking change in 2.5.0**: "may result in slightly different timing for await completion") |
| Progress source | `progress.Report(handle.GetDownloadStatus().Percent)` [2.5.6+]; `handle.PercentComplete` [≤2.5.5]. A bar that sits at 0 then jumps to 1 on locally cached content is this, not a project bug. Polled once per pass of `timing` |
| Failure | `core.TrySetException(handle.OperationException)`, independent of Addressables' own `ExceptionHandler` logging |
| `autoReleaseWhenCanceled: true` releases in all three cancel paths | ownership transfer; pairing it with a caller-side release is a double release, which **throws** `Exception("Attempting to use an invalid operation handle")` — often from inside `finally`, replacing the OCE |
| `autoReleaseWhenCanceled` is bypassed when the token is already cancelled at call time | `ToUniTask` opens with `if (cancellationToken.IsCancellationRequested) return UniTask.FromCanceled(cancellationToken);` — before any release logic (and `AsyncOperationHandleConfiguredSource.Create` repeats the check, returning `AutoResetUniTaskCompletionSource.CreateFromCanceled`). Rapid cancel/re-open UI leaks whenever the token trips between `LoadAssetAsync` and `await`. UniTask issue #684 (opened 2025-10-19, closed as *not planned* 2026-05-18), unchanged 2.5.2 → 2.5.11. The issue itself describes the trigger as cancellation "the same frame"; the precise condition — token already cancelled when `ToUniTask` is called — is what the source shows, so cite the source line, not the issue, for it |
| Validity asymmetry | **untyped** `ToUniTask` on an invalid handle returns `UniTask.CompletedTask` ("autoReleaseHandle:true handle is invalid … so return completed") [2.0.34+, previously threw] — so `await Addressables.DownloadDependenciesAsync(key, autoReleaseHandle: true)` can await as **success after a failed download**. **Typed** `ToUniTask<T>` throws a bare `System.Exception("Attempting to use an invalid operation handle")` synchronously from UniTask itself. Never `catch (InvalidOperationException)` for this |

**The pooled-source cross-talk hazard.** On the cancel path the source is returned to the pool **without** `handle.Completed -= completedCallback` — `TryReturn()` resets the core, nulls handle/progress/token and disposes the registration, but does not unsubscribe. The plain-`AsyncOperation` source in the same library *does* unsubscribe (`asyncOperation.completed -= continuationAction`). When the abandoned Addressables operation finally completes, it invokes `HandleCompleted` on a pooled instance that may already be serving a different load. Traced through `HandleCompleted`: the stale callback first runs `handle.Completed -= completedCallback` against the *new* handle (unsubscribing the await that is actually in progress), then `TrySetResult(argHandle.Result)` with the *old* operation's result. Symptoms to look for: `await` returning the previous screen's asset; `handle.IsDone == false` immediately after `await` returned. ("A load that never resumes" is sometimes attributed to this; it does not follow from this code path.) The victim need not be a cancellable await: `ToUniTask()` with no token, and `GetAwaiter` (which forwards to it), rent from the same `TaskPool<AsyncOperationHandleConfiguredSource<T>>` whenever the handle is not already done, so one polled-token site in the process can corrupt a correctly written await of the same `T` elsewhere.

> The source asymmetry is verified in `master`: `AddressablesAsyncExtensions.cs`'s last commit is 2024-09-24, the day 2.5.6 shipped, so the file is byte-identical across 2.5.6 – 2.5.11. The end-to-end wrong-asset outcome comes from UniTask issue #649 ("Inconsistency when using UniTask to wait Addressables LoadAsync", opened 2025-01-24, **closed as *not planned***), not from a Cysharp-confirmed defect or a test. Present it as "mechanism present in source + community report" and require a project repro before recommending a fork. What this skill recommends instead of cancelling the handle await — the **land-then-check** and **owned-preempt** shapes, their costs, and how to grade an existing **polled-token** site — is [async-patterns.md](async-patterns.md) §3.2. The remaining options: `cancelImmediately: true` (skips the pool-return path, §6.4); vendor the file with the one-line unsubscribe (an upstream fix PR, #773, was open and unmerged as of 2026-12); or move the call site to Addressables 4.0's `ToAwaitable(ct)` (§7.3).

### 7.3 When UniTask is absent (or you want the first-party path)

| Option | Availability | Differences that matter |
|---|---|---|
| `await handle;` / `handle.ToAwaitable()` / `ToAwaitable(CancellationToken)` / `ToAwaitable(MonoBehaviour owner)` | **Addressables 4.0.0+** (Unity 6) — all four are absent from the published API at @1.21, @2.11 and @3.1 | first-party; `GetAwaiter()` is documented as "Enables directly awaiting this handle". `ToAwaitable(owner)` is documented as equivalent to `ToAwaitable(owner.destroyCancellationToken)` and "only cancels on destruction", not on disable. Failure throws `AsyncOperationHandleException<TObject>`, and "Its `Handle` carries a reference you must release (via `e.Handle.Release()`) if you still need to inspect `Status` or a partial result". The `CancellationToken` overload "also releases the handle on cancellation, so it assumes sole ownership of the reference" — incompatible with a cache that also holds the handle (docs: for multiple consumers "hold the handle and use `Completed` instead"). No `IProgress<float>`, no `PlayerLoopTiming` control; "The returned `UnityEngine.Awaitable<T>` can only be awaited once"; "Expected to be canceled on the main thread". The release rules are spelled out below the table |
| `handle.Task` + `Task`-based composition | 1.x–5.0, **not on WebGL** | "The `AsyncOperationHandle.Task` property isn't available on the WebGL platform, which doesn't support multitasking." It resolves to a default/partial `Result` on failure rather than throwing (precisely why 4.0.0 added a throwing `await handle`), and cancelling a `Task.WhenAny` race leaves the handle unowned |
| `handle.Completed +=` callback | all versions | the only path on WebGL if you also avoid UniTask; no `await`, so no try/finally around the wait — ownership must be recorded at creation time |
| `handle.WaitForCompletion()` | 1.x–5.0, not on WebGL | blocking; can throw `"Reentering the Update method is not allowed. …"` when called from inside a callback. Never on a cancellation path |

**What `ToAwaitable` releases, and when** — read from `AwaitableOperationDriver.cs` at Addressables **5.0.0** (package source), which serves `await handle`, `ToAwaitable()`, `ToAwaitable(ct)` and `ToAwaitable(owner)` alike:

| Event | What the driver does to *your* reference | Consequence |
|---|---|---|
| token already cancelled at the call | releases it, then cancels the awaitable | unlike UniTask's `ToUniTask` (issue #684), a pre-cancelled token is honoured — no leak |
| operation **fails** (with or without a token, so this includes a bare `await handle`) | releases it; the thrown `AsyncOperationHandleException` carries a *separately acquired* reference in `e.Handle` | a `catch` that releases the original handle is now releasing something it does not own; release `e.Handle` instead, or the failed operation stays referenced |
| token cancelled while the operation is pending | cancels the awaitable and releases it | the "sole ownership" rule: a registry that also holds this handle has just lost its reference |
| token cancelled **after the operation succeeded** | **still releases it** — "Cancellation registrations are never disposed early, so a long-lived token can still release the handle after a successful completion" | intended for lifetime tokens (`destroyCancellationToken` replaces a manual release). With a short-lived per-request token it is a trap: cancel the request's CTS later and the asset you are using is released |
| handle was created with a release-on-completion (`autoReleaseHandle: true`) | nothing — `HasReleaseOnCompletionRegistered` hands that job to the existing listener | no double release with auto-released operations |

The release is guarded to happen at most once across failure and cancellation (`Interlocked.Exchange` on a `callerReleased` flag). That guard is what the **4.2.0** changelog entry "Fixed `AsyncOperationHandleException.Handle` becoming invalid when the `ToAwaitable` cancellation token is cancelled after the operation failed" refers to: on 4.0.x–4.1.x a failure followed by a cancellation releases twice, invalidating `e.Handle`. Each `ToAwaitable(ct)` call also leaves one registration on the token for the token's lifetime, so awaiting thousands of handles against one application-lifetime token accumulates registrations.

In a UniTask codebase on Addressables 4.0+, converting **per call site** (`await handle.ToAwaitable(ct)` inside a `UniTask` method) is legal where that call site is the handle's only owner and `ct` is a lifetime token, while `WhenAll`/`Lazy`/`Preserve` stay UniTask's. It does not combine with a handle registry — for registry-owned handles use the await shapes of [async-patterns.md](async-patterns.md) §3.2. Which line the project is on decides everything in this table — run the version probe in [sources.md](sources.md) before recommending any of it.

---

## 8. Review questions and detection

### 8.1 Ask about the codebase

1. Which UniTask version, pinned where? UniTask is frequently vendored into `Assets/`, so `Assets/Plugins/UniTask/package.json` or the git tag in `Packages/manifest.json` is the only reliable pin — and named arguments (`autoReleaseWhenCancelled` → `autoReleaseWhenCanceled`), `cancelImmediately`'s existence, `WaitForFixedUpdate`'s phase and the progress metric all move across 2.5.x.
2. Is a custom `PlayerLoopHelper.Initialize(..., InjectPlayerLoopTimings.Minimum|Standard)` present anywhere, and does any code use a timing outside that set?
3. Does anything install a custom player loop (DOTS/`Entities`, a bespoke `PlayerLoop.SetPlayerLoop`) after startup?
4. Is `UniTaskScheduler.UnobservedTaskException` subscribed anywhere? If not, "where are exceptions observed?" answers to "the console, maybe".
5. Is `PropagateOperationCanceledException` enabled in development builds? If not, cancelled-and-leaked pipelines are silent.
6. For every `Forget()`: which named handler or `try/catch` observes failure?
7. For every await on a handle: which await shape is it ([async-patterns.md](async-patterns.md) §3.2), can the token be *already cancelled* at the call site, and who releases on the cancel path — an owner registry/`finally`, `autoReleaseWhenCanceled`, or Addressables 4.0's `ToAwaitable(ct)`? Exactly one of the three?
8. Is any `UniTask`/`UniTask<T>` stored in a field, property, dictionary or list?
9. Does any code read `.Status` / `GetAwaiter().IsCompleted` on a task it already awaited?
10. Do timeouts use `DelayType.Realtime` (or at least `UnscaledDeltaTime`), and is there a group-level `Timeout`/`BundleTimeout` so the transfer itself can fail?
11. Is `Time.timeScale` ever 0 while a download is in flight?
12. Does any continuation touch Unity objects after `SwitchToThreadPool` / `RunOnThreadPool(configureAwait: false)`, or after a `cancelImmediately: true` cancellation raised off the main thread?
13. Is the project's async measurement evidence from a Release-code-optimised player build, or from the Editor?

### 8.2 Detection recipes

| Grep (ripgrep) | Looking for |
|---|---|
| `rg -n "async void" --glob '!*/Tests/*'` | `async void` outside forced Unity signatures — exceptions bypass `UniTaskScheduler` |
| `rg -n "\+=\s*async|AddListener\(async" ` | async lambdas compiled as `async void`; replace with `UniTask.Action`/`UniTask.UnityAction` |
| `rg -n "\.Forget\(\s*\)"` | fire-and-forget with **no** handler; each hit needs a named observation point |
| `rg -n "(private|public|internal|protected|readonly|static).*UniTask(<[^>]+>)?\s+\w+\s*[;=]"` and `rg -n "Dictionary<[^,]+,\s*UniTask"` | a `UniTask` stored in a field/collection → single-consume violation (§4.1) |
| `rg -n "\.Status\b" --glob '*.cs'` | `.Status` reads after an await → token-mismatch throw |
| `rg -n "catch\s*\(\s*Exception\s*\w*\s*\)\s*\{" -A2` | `catch (Exception)` swallowing `OperationCanceledException` in load code |
| `rg -n "autoReleaseWhenCanceled|autoReleaseWhenCancelled"` then cross-check each hit for a nearby `Addressables.Release`/`ReleaseInstance` | double release |
| `rg -n "cancelImmediately\s*:\s*true"` | continuation runs on the canceller's stack/thread — check who calls `Cancel()` and from which Unity callback |
| `rg -n "ToUniTask|WithCancellation" --glob '*.cs'` | every handle await; audit token + release policy per site |
| `rg -n "LoadSceneAsync[^;]*\.(ToUniTask|WithCancellation)"` | README advises against it (Start/continuation ordering) |
| `rg -n "AttachExternalCancellation|\.Timeout\(|TimeoutWithoutException"` | "cancel the wait" applied to something that produces a handle → guaranteed leak |
| `rg -n "CancelAfterSlim\(" -A1` | missing `DelayType.Realtime` on network/asset timeouts |
| `rg -n "CancelAfter\(|CancellationTokenSource\(\)" ` | threading-timer `CancelAfter`; reused CTS fields |
| `rg -n "CreateLinkedTokenSource"` | per-request linked sources without `using`/`Dispose` |
| `rg -n "UniTask\.Run\("` | `[Obsolete]`; ThreadPool-based; broken on WebGL |
| `rg -n "SwitchToThreadPool|RunOnThreadPool|configureAwait\s*:\s*false"` | missing return hop before Unity API calls |
| `rg -n "SwitchToMainThread\(PlayerLoopTiming\."` | no-op when already on the main thread; use `Yield(timing)` |
| `rg -n "PlayerLoopTiming\.(TimeUpdate|LastTimeUpdate)"` | requires UniTask 2.1.0+ **and** Unity 2020.2+ |
| `rg -n "InjectPlayerLoopTimings"` | narrowed injection set → cross-check every timing in use |
| `rg -n "handle\.Task|WaitForCompletion\("` | WebGL-unsupported paths; blocking completion |
| `rg -n "autoReleaseHandle\s*:\s*true"` | untyped-await-as-success hazard (§7.2) and double-release risk |
| `rg -n "UniTaskScheduler|PropagateOperationCanceledException"` | is the error channel wired at all? |
| `rg -n "AsyncLocal<|BeginScope\("` | ambient context does not flow across a UniTask await |

Editor and tooling checks: **Window → UniTask Tracker** (backed by `TaskTracker.TrackActiveTask`, `[Conditional("UNITY_EDITOR")]`, stack-trace capture documented as "Performance impact: high") for awaits that never complete — note it will **not** find a leak whose task *did* complete; `PlayerLoopHelper.IsInjectedUniTaskPlayerLoop()` / `DumpCurrentPlayerLoop()` logged from `Start` for "awaits never resume"; `TaskPool.GetCacheSizeInfo()` after a worst-case burst for retained pool size. Refcount and memory evidence live in [profiling.md](profiling.md); the assembled review output template is in [review-checklist.md](review-checklist.md).
