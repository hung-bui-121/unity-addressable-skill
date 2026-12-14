# Templates — reference implementations to adapt

**Read this when** you are about to emit or review asset-loading code and want a worked shape for
ownership, cancellation and teardown rather than a fresh invention. Every file here is a *starting point
to adapt*, not a framework to drop in. The files are **type-checked, never run**: they compile without
errors against the package versions listed under [How these were checked](#how-these-were-checked), and
no line of them has executed in a Unity player or Editor.

## What these are, and are not

| | |
|---|---|
| **Are** | worked implementations of the ownership models argued in [../references/asset-ownership.md](../references/asset-ownership.md), with the non-obvious ownership decision commented at the line where it is made |
| **Are** | a source of correct *shapes*: where the token check goes, where the handle is registered, which release path is the only one, what order teardown runs in |
| **Are not** | a package, a framework, or an API contract. There is no versioning, no upgrade path, and no guarantee two files here fit your DI container |
| **Are not** | unit-tested or run. Compiling proves the calls bind, not that the ownership logic is right: treat every file as an unproven design until *you* have compiled it against your project's packages and run it against a real content build |
| **Are not** | version-agnostic. Several comments name a package version because the behaviour differs across versions; if your pins differ, the comment may be wrong for you |

Before using any of it: run the version probe in [../references/sources.md](../references/sources.md) and
reconcile the assumptions below with `Packages/packages-lock.json` and
`ProjectSettings/ProjectVersion.txt`.

## Version assumptions (stated, not implied)

| Assumption | Where it bites if false |
|---|---|
| **Addressables 1.19+ through 5.0** API surface (compile-checked against package source at 1.21.21, 2.11.2 and 5.0.0; written against the 2.5 / 2.7 docs) | 1.x before 1.16.1 has no public `AssetReference.OperationHandle`; `SceneReleaseMode` exists only on 2.0+; none of these files use either. `PrefabPool` takes its extra reference with the non-generic `ResourceManager.Acquire(AsyncOperationHandle)` because the generic `Acquire<T>` that returns a handle exists only on 1.22.2+ / 2.2.2+ |
| **Addressables 4.0.0+ features are NOT used**: `ToAwaitable`, `GetAwaiter` on handles, public `ReferenceCount` | on 4.0+ you may prefer `await handle.ToAwaitable(ct)` — it takes *sole* ownership of the reference, so it is incompatible with `AssetService`'s registry unless you remove the registry's release. On 4.0+ a bare `await handle` binds to the handle's own `GetAwaiter()` (Unity's `Awaitable`), not to UniTask — every handle await in these files is an explicit `.ToUniTask()` for that reason; keep it that way when you adapt them |
| **UniTask 2.5.x**, using `ToUniTask()` / `ToUniTask(progress)` **without a token** (the await shapes of [../references/async-patterns.md](../references/async-patterns.md) §3.2), `AttachExternalCancellation`, `UniTaskCompletionSource<T>`, `Forget(Action<Exception>)`, `UniTask.NextFrame(ct)` (token overloads: 2.2.2+), `UniTask.WhenAll(UniTask[])`, `cts.CancelAfterSlim(TimeSpan, DelayType.Realtime)`. `UniTask.WhenEach` (2.5.8+) is deliberately *not* used | `autoReleaseWhenCanceled` is deliberately never passed, so these files also compile on ≤ 2.5.1 which lacks it; the trade is that release always happens in an explicit `catch`/owner |
| **Unity 2021.1+** for `UnityEngine.Pool.ObjectPool<T>` (`PrefabPool.cs`) | below that, swap the container for a `Stack<GameObject>`; the ordering rules are unchanged |
| **`ProfilerMarker` (`Unity.Profiling`) exists in your Editor version** and marker data is `ENABLE_PROFILER`-gated, i.e. development builds only (`LoadStageProbe.cs`) | a marker may only wrap code with **no `await` inside it** — Unity documents an awaited span inside a marker as unsupported, with a Console error. `LoadStageProbe.Sync` is therefore the only marker path and is for synchronous segments; awaited stages are timed with `System.Diagnostics.Stopwatch`, which works in every build |
| **Unity 2022.2+** for `Application.exitCancellationToken` / `MonoBehaviour.destroyCancellationToken`, suggested as root tokens in comments | below that, `this.GetCancellationTokenOnDestroy()` — note the `GameObject` overload adds a hidden trigger component at runtime |
| **C# 8 language level** (`is T typed` patterns, `using var`, `await using`, throw expressions) | Unity 2020.3+ / 2021+; older projects need the long forms |

Behaviour that is *not* version-scoped and holds throughout: Addressables has no cancel API in any
shipped line, so cancelling an await never stops the work; and release does not free memory at release
time — memory returns when the containing AssetBundle's refcount reaches zero, and then the bundle
unloads with `unloadAllLoadedObjects: true`.

## Files

Eleven files: this one, six about **ownership** (who releases, when, in what order), three about
**orchestration** (what runs concurrently, what is gated, what the progress bar means), and one about
**measurement** — how you find out whether any of the other ten is true on a device.

| File | Purpose | What it owns |
|---|---|---|
| [README.md](README.md) | this file: what these templates are and are not, the version assumptions they were written against, the file table below, and the validation checklist you owe yourself before relying on any of it | nothing at runtime. It owns the *claims* — every version-scoped statement in the `.cs` files is meant to be reconciled against the assumptions listed above |
| [IAssetService.cs](IAssetService.cs) | the seam gameplay talks to: `LoadAsync<T>`, `AcquireAsync<T>`, `TryGet<T>`, `InstantiateAsync`, `DestroyInstance`, `PreloadAsync<T>`, `GetDownloadSizeAsync`, `DownloadAsync`, `Release<T>`. Every asset member is typed: the same address requested as two types is two entries, and a release must name the type it loaded. `PreloadAsync<T>` is all-or-nothing: on cancel or failure it drops every claim it took before the exception escapes. XML docs state ownership and cancellation semantics per member. Also defines `AssetId<T>` / `AssetId` / `IAssetLease<T>` (project types — Addressables ships none of them) | nothing (interface). Its job is to keep `AsyncOperationHandle` out of the public surface |
| [AssetService.cs](AssetService.cs) | the reference implementation: one handle per **(address, type)** pair, a game-level claim count kept explicitly separate from the Addressables refcount, cancellation-safe in-flight dedup, faults never cached, diagnostics that enumerate the live set | every keyed `AsyncOperationHandle` in the process, and the only `Addressables.Release` call site for them |
| [AssetLease.cs](AssetLease.cs) | the borrow token `AcquireAsync` returns: double-dispose safe, throws on use after dispose, `using` usage shown; plus an optional async-dispose variant for teardown that must await. The lease is the only release path that is idempotent *per consumer* — `IAssetService.Release` is not | exactly one claim on one registry entry — not the handle, not the asset, not any instance |
| [AssetScope.cs](AssetScope.cs) | phase-shaped ownership: a linked `CancellationTokenSource`, tracked handles, owned disposables, child scopes, and the teardown order (children → cancel → drain → disposables → handles → CTS). `IAssetScope` extends `IUniTaskAsyncDisposable`, so `await using var scope = …` works; a throwing cancellation callback, child or handle release is logged and does not abort the rest of the teardown, and a second `DisposeAsync` awaits the first one's teardown instead of returning early | its CTS, the handles passed to `Track`, the disposables passed to `Own`, and its children |
| [PrefabPool.cs](PrefabPool.cs) | load once, retain one prefab reference, instantiate many: warm-up, get/return, and teardown that destroys instances *before* releasing the prefab reference. A warm-up that throws tears the pool down again rather than leaking it | one reference to the prefab (a lease, or its own `ResourceManager.Acquire`d handle) and every instance it created |
| [AddressablesUniTaskExtensions.cs](AddressablesUniTaskExtensions.cs) | the thin glue: one helper per legal await shape — `AwaitLandThenCheckAsync` (handle already owned; await uncancelled, then check the token) and `AwaitOwnedPreemptAsync` (handle already owned; stop the wait now, with a progress variant that stops reporting once the wait ends) — plus `LoadRetainedAsync` ("load, or release on failure/cancel") and a `SafeRelease` that clears the field. Header documents the verified UniTask signatures and the two unfixed UniTask issues (#649, #684) that are the reason no template passes a token to a handle await | nothing; `LoadRetainedAsync` hands ownership of the returned handle to its caller and releases it itself on every failure path |
| [BoundedLoader.cs](BoundedLoader.cs) | bounded-concurrency fan-out over N keys: `degree` workers over a shared index, results in **input order**, one token, and an explicit `BoundedLoadPolicy` (fail-fast vs collect-all). Fixes what `WhenAll` gets wrong — fail-fast stops *starting* loads and still releases the siblings that land afterwards | every handle it starts, until either the returned `BoundedLoadBatch<T>` receives it (the caller disposes that, usually via `scope.Own`) or the loader releases it. On fail-fast/cancel it releases **everything**, successes included |
| [PreloadGate.cs](PreloadGate.cs) | the download gate as three separable steps: resolve keys (`LoadResourceLocationsAsync` as the only safe existence probe), size (`GetDownloadSizeAsync`), decide against a policy (size threshold, free disk × measured LZ4 multiplier, metered connection, consent), then `DownloadDependenciesAsync` with **byte** progress polled from `GetDownloadStatus()`. Carries the "download does not mean loaded" comment | the three infrastructure handles and nothing else: locations (released after the download that uses it), size (`finally` — no `autoReleaseHandle` overload exists), download (`autoReleaseHandle: false` + `finally`, never both). It owns no asset |
| [LoadingPipeline.cs](LoadingPipeline.cs) | staged flow — initialize / catalog / gate / download / load / warm-up / activate — where stages are **data** (`List<LoadStage>`: name, measured weight, body, `CancelMeaning`, realtime timeout) so a project reorders or drops them. "Nothing to download" (`PipelineContext.NothingToDownload`) skips the download stage only — the load stages still run. The catalog *check* can be skipped on timeout; a catalog *update* that has started is awaited to completion. The initialize and catalog stages show the two Addressables handles that are **shared**, not per-call (`InitializeAsync` adds no reference for a second caller; Addressables releases the previous catalog check itself) — see [../references/pitfalls.md](../references/pitfalls.md) OW12 before changing how they release. Weighted monotonic progress, per-stage linked CTS, and a `PipelineResult` instead of exceptions reaching the UI | nothing releasable: the stage list, the progress mapping, the result. Assets belong to the `IAssetScope` in the `PipelineContext`, and the **caller** owns that scope's teardown (so a retryable failure can keep what landed) |
| [LoadStageProbe.cs](LoadStageProbe.cs) | per-stage instrumentation for exactly those stages, in two halves that must not be mixed: `Stage(name)` / `MeasureAsync` time an awaited stage with a `Stopwatch` table that survives into release builds and produces the pipeline's weights (`CopyWeightsInto`); `Sync(name)` wraps a segment with **no await inside it** in a cached `ProfilerMarker` (`#if ENABLE_PROFILER`). Header carries the Editor-is-not-device caveats | nothing but its own timing table. `Stage()` and `Sync()` return struct spans, `default` is a valid no-op span, and `LoadStageProbe.Inactive` lets callers instrument unconditionally |

The last four (`BoundedLoader`, `PreloadGate`, `LoadingPipeline`, `LoadStageProbe`) are the same shapes the
reference files argue for in prose — [../references/async-patterns.md](../references/async-patterns.md)
§1–§2, [../references/addressables-runtime.md](../references/addressables-runtime.md) §6,
[../references/remote-content.md](../references/remote-content.md) §4.6 and
[../references/profiling.md](../references/profiling.md) §4.3 — with the ownership comment attached to the
line that makes each decision. Read those for *why*; read these for *where the release goes*.

## Pick an ownership model before you copy anything

`AssetService.cs` implements **model (A)**: one Addressables handle per key; consumers hold *claims* and
never see a handle. `PrefabPool.cs` also ships a **model (B)** constructor: each consumer takes its own
reference via `ResourceManager.Acquire`, so the Addressables refcount *is* the consumer count.
`BoundedLoader.cs` is model (B) as written — its batch holds real handles. In a model (A) project, change
its worker to call `IAssetService.LoadAsync` and let the batch hold *leases* instead; do not run both.

Both are defensible; using both for the same asset is not. Two counters means one of them is lying, and
the one Unity's tooling shows you (the Addressables Profiler module's **Handles** column) is not yours.
The trade-offs are laid out in [../references/asset-ownership.md](../references/asset-ownership.md) §4.

## Cancellation behaviour to know before you adapt these

No template passes a `CancellationToken` to a handle await, because on UniTask ≤ 2.5.11 a cancelled handle
await can make a *later* await of the same type return the wrong asset
([../references/async-patterns.md](../references/async-patterns.md) §3.2). Two consequences are visible to
callers and are deliberate:

- **Loads that own their handle observe cancellation when the load lands, not next frame**
  (`AssetService.InstantiateAsync`, `LoadRetainedAsync`, `BoundedLoader`). The method still
  throws `OperationCanceledException`, and the reference is released exactly once. A stage timeout therefore
  cannot pre-empt a body that is waiting on such a load; a hung transfer is bounded by the group's *Request
  Timeout*, not by your token.
- **Waits on a handle that something else owns stop immediately, inside `cts.Cancel()`**
  (`AssetService.LoadAsync` / `AcquireAsync` — the registry owns the shared load, each requester only
  abandons its own wait — and the size query, download, catalog check and initialize waits). The `finally` that releases the handle — and the
  caller's continuation — run on the canceller's stack and thread. Cancel from the main thread:
  `cts.CancelAfter(...)` fires on a threadpool timer, `cts.CancelAfterSlim(..., DelayType.Realtime)` does not.

These shapes do not *cause* the cross-talk, but they do not shield you from it either: while any other code
in the project (or a plugin) still awaits a handle with a token, a correctly written await here can be the
one that is resolved early. Sweep the project for `WithCancellation(` / `ToUniTask(…cancellationToken…)` on
handles before relying on this.

## Validation checklist before you rely on these

1. **Compile them in your project.** The check described below used three specific package versions and
   one Editor's reference assemblies; yours differ. Expect to fix `using`s, asmdef references
   (`UniTask`, `UniTask.Addressables`, `Unity.Addressables`, `Unity.ResourceManager`), and the
   `UNITASK_ADDRESSABLE_SUPPORT` define gating UniTask's Addressables awaiter.
2. **Re-check every version-scoped comment** against your pins. Where a comment says "UniTask 2.5.6+" or
   "[Addressables 1.20]", the claim was verified for that version, not for yours.
3. **Resolve the `TODO(verify)` / `UNVERIFIED` markers.** Each is a real open question, not hedging:
   whether an `IList<IResourceLocation>` stays usable after its handle is released, and how
   `Cache.spaceFree` relates to real device free space (`PreloadGate.cs`, which is written so as not to
   depend on the first answer); and the `ProfilerCounter` / `ProfilerRecorder` API for your Editor version
   if you extend `LoadStageProbe.cs` with counters.
4. **Test in Use Existing Build play mode**, not Use Asset Database. Use Asset Database creates no
   AssetBundles at all, so refcount, unload and download behaviour are structurally unreproducible there
   — everything these templates exist to get right is invisible in that mode.
5. **Assert the invariant after teardown**: `AssetService.LiveEntryCount == 0` and
   `AssetScope.TrackedHandleCount == 0` at a known-idle point, plus the Addressables Profiler module's
   **Handles** column at 0 for phase content (needs Debug Build Layout enabled). A dev-only
   loads-vs-releases counter per key is the cheapest continuous signal, and the only one that can see a
   *game-level* counting bug at all.
6. **State a memory budget per scope, in bytes, measured at bundle granularity** on the lowest-spec
   target. Retention without a budget cannot be wrong, which is itself the finding
   ([../references/asset-ownership.md](../references/asset-ownership.md) §7).
7. **Prove the orchestration files on their failure paths, not their happy paths.** Induce one failure in a
   `BoundedLoader` batch and assert `loads − releases == 0` for every key in it (fail-fast must release the
   siblings that landed *after* the failure); cancel a `PreloadGate` download mid-transfer and check with a
   network trace, not a log, what actually stopped; run a `LoadingPipeline` with a declined consent, a
   timed-out catalog stage and an `InvalidKeyException` and confirm the UI gets three *different* states.
   Then replace the placeholder stage weights with `LoadStageProbe` numbers measured on the slowest device,
   cold cache and warm, three runs each with the spread reported.

## How these were checked

Type-checked outside the Editor with [`tools/compile_templates.py`](../../tools/compile_templates.py)
(repository root): it compiles UniTask, `Unity.ResourceManager`, `Unity.Addressables` and UniTask's
Addressables extension from source with the Roslyn compiler bundled in a Unity Editor, then compiles
these files against the result.

| Checked against | Result |
|---|---|
| UniTask 2.5.11 + Addressables **5.0.0**, **2.11.2** and **1.21.21**; Unity 6000.3 reference assemblies; C# 9; with `ENABLE_PROFILER` + `DEVELOPMENT_BUILD` | 0 errors, 0 warnings on all three |
| the same at 5.0.0 without `ENABLE_PROFILER` (release-shaped) | 0 errors, 0 warnings |

What that does and does not establish: every call in these files binds to a real member on those three
Addressables lines. It says nothing about behaviour — refcount balance, teardown order, what happens on
a failed or cancelled load — because nothing was executed. Items 4–7 above are still owed.

To re-run it for your pins, unpack the two packages (your project's `Library/PackageCache` copies are
the best source) and pass their paths; the script's docstring has the exact folders it expects.
