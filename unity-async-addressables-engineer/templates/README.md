# Templates — reference implementations to adapt

**Read this when** you are about to emit or review asset-loading code and want a worked shape for
ownership, cancellation and teardown rather than a fresh invention. Every file here is a *starting point
to adapt*, not a framework to drop in, and none of it is compiled or tested in this repository.

## What these are, and are not

| | |
|---|---|
| **Are** | worked implementations of the ownership models argued in [../references/asset-ownership.md](../references/asset-ownership.md), with the non-obvious ownership decision commented at the line where it is made |
| **Are** | a source of correct *shapes*: where the token check goes, where the handle is registered, which release path is the only one, what order teardown runs in |
| **Are not** | a package, a framework, or an API contract. There is no versioning, no upgrade path, and no guarantee two files here fit your DI container |
| **Are not** | compiled, unit-tested, or run in this repository. Treat every file as pseudocode that happens to be syntactically C# until *you* have compiled it against your project's packages |
| **Are not** | version-agnostic. Several comments name a package version because the behaviour differs across versions; if your pins differ, the comment may be wrong for you |

Before using any of it: run the version probe in [../references/sources.md](../references/sources.md) and
reconcile the assumptions below with `Packages/packages-lock.json` and
`ProjectSettings/ProjectVersion.txt`.

## Version assumptions (stated, not implied)

| Assumption | Where it bites if false |
|---|---|
| **Addressables 1.19+ / 2.x** API surface (verified against the 2.5 / 2.7 docs and the package source mirror at 1.21.21–4.0.1) | 1.x before 1.16.1 has no public `AssetReference.OperationHandle`; `SceneReleaseMode` exists only on 2.0+; none of these files use either |
| **Addressables 4.0.0+ features are NOT used**: `ToAwaitable`, `GetAwaiter` on handles, public `ReferenceCount` | on 4.0+ you may prefer `await handle.ToAwaitable(ct)` — it takes *sole* ownership of the reference, so it is incompatible with `AssetService`'s registry unless you remove the registry's release |
| **UniTask 2.5.x**, using `ToUniTask(progress, cancellationToken:)`, `AttachExternalCancellation`, `UniTaskCompletionSource<T>`, `Forget(Action<Exception>)`, `UniTask.NextFrame(ct)` (token overloads: 2.2.2+), `UniTask.WhenAll(UniTask[])`, `cts.CancelAfterSlim(TimeSpan, DelayType.Realtime)`. `UniTask.WhenEach` (2.5.8+) is deliberately *not* used | `autoReleaseWhenCanceled` is deliberately never passed, so these files also compile on ≤ 2.5.1 which lacks it; the trade is that release always happens in an explicit `catch`/owner |
| **Unity 2021.1+** for `UnityEngine.Pool.ObjectPool<T>` (`PrefabPool.cs`) | below that, swap the container for a `Stack<GameObject>`; the ordering rules are unchanged |
| **`ProfilerMarker` (`Unity.Profiling`) exists in your Editor version** and marker data is `ENABLE_PROFILER`-gated, i.e. development builds only (`LoadStageProbe.cs`) | the namespace and the members used (`Begin`/`End`, plus `Auto`) are **verified** against https://docs.unity3d.com/ScriptReference/Unity.Profiling.ProfilerMarker.html; what remains open is only how a marker span crossing a frame boundary is attributed. The wall-clock half of the probe uses `System.Diagnostics.Stopwatch` and works everywhere |
| **Unity 2022.2+** for `Application.exitCancellationToken` / `MonoBehaviour.destroyCancellationToken`, suggested as root tokens in comments | below that, `this.GetCancellationTokenOnDestroy()` — note the `GameObject` overload adds a hidden trigger component at runtime |
| **C# 8 language level** (`is T typed` patterns, `using var`, throw expressions) | Unity 2020.3+ / 2021+; older projects need the long forms |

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
| [IAssetService.cs](IAssetService.cs) | the seam gameplay talks to: `LoadAsync`, `AcquireAsync`, `TryGet`, `InstantiateAsync`, `DestroyInstance`, `PreloadAsync`, `GetDownloadSizeAsync`, `DownloadAsync`, `Release`. XML docs state ownership and cancellation semantics per member. Also defines `AssetId<T>` / `AssetId` / `IAssetLease<T>` (project types — Addressables ships none of them) | nothing (interface). Its job is to keep `AsyncOperationHandle` out of the public surface |
| [AssetService.cs](AssetService.cs) | the reference implementation: one handle per key, a game-level claim count kept explicitly separate from the Addressables refcount, cancellation-safe in-flight dedup, faults never cached, diagnostics that enumerate the live set | every keyed `AsyncOperationHandle` in the process, and the only `Addressables.Release` call site for them |
| [AssetLease.cs](AssetLease.cs) | the borrow token `AcquireAsync` returns: double-dispose safe, throws on use after dispose, `using` usage shown; plus an optional async-dispose variant behind a verification note | exactly one claim on one registry entry — not the handle, not the asset, not any instance |
| [AssetScope.cs](AssetScope.cs) | phase-shaped ownership: a linked `CancellationTokenSource`, tracked handles, owned disposables, child scopes, and the teardown order (children → cancel → drain → disposables → handles → CTS) | its CTS, the handles passed to `Track`, the disposables passed to `Own`, and its children |
| [PrefabPool.cs](PrefabPool.cs) | load once, retain one prefab reference, instantiate many: warm-up, get/return, and teardown that destroys instances *before* releasing the prefab reference | one reference to the prefab (a lease, or its own `ResourceManager.Acquire`d handle) and every instance it created |
| [AddressablesUniTaskExtensions.cs](AddressablesUniTaskExtensions.cs) | the thin glue: await-with-token, progress reporting, "load or release on failure/cancel", and a `SafeRelease` that clears the field. Header documents the exact verified UniTask signatures and the two open UniTask issues that shape them | nothing; `LoadRetainedAsync` hands ownership of the returned handle to its caller and releases it itself on every failure path |
| [BoundedLoader.cs](BoundedLoader.cs) | bounded-concurrency fan-out over N keys: `degree` workers over a shared index, results in **input order**, one token, and an explicit `BoundedLoadPolicy` (fail-fast vs collect-all). Fixes what `WhenAll` gets wrong — fail-fast stops *starting* loads and still releases the siblings that land afterwards | every handle it starts, until either the returned `BoundedLoadBatch<T>` receives it (the caller disposes that, usually via `scope.Own`) or the loader releases it. On fail-fast/cancel it releases **everything**, successes included |
| [PreloadGate.cs](PreloadGate.cs) | the download gate as three separable steps: resolve keys (`LoadResourceLocationsAsync` as the only safe existence probe), size (`GetDownloadSizeAsync`), decide against a policy (size threshold, free disk × measured LZ4 multiplier, metered connection, consent), then `DownloadDependenciesAsync` with **byte** progress polled from `GetDownloadStatus()`. Carries the "download does not mean loaded" comment | the three infrastructure handles and nothing else: locations (released after the download that uses it), size (`finally` — no `autoReleaseHandle` overload exists), download (`autoReleaseHandle: false` + `finally`, never both). It owns no asset |
| [LoadingPipeline.cs](LoadingPipeline.cs) | staged flow — initialize / catalog / gate / download / load / warm-up / activate — where stages are **data** (`List<LoadStage>`: name, measured weight, body, `CancelMeaning`, realtime timeout) so a project reorders or drops them. Weighted monotonic progress, per-stage linked CTS, and a `PipelineResult` instead of exceptions reaching the UI | nothing releasable: the stage list, the progress mapping, the result. Assets belong to the `IAssetScope` in the `PipelineContext`, and the **caller** owns that scope's teardown (so a retryable failure can keep what landed) |
| [LoadStageProbe.cs](LoadStageProbe.cs) | per-stage instrumentation for exactly those stages: one cached `ProfilerMarker` per stage name behind `#if ENABLE_PROFILER`, plus a `Stopwatch` table that survives into release builds and produces the pipeline's weights (`CopyWeightsInto`). Header carries the Editor-is-not-device caveats and the cross-frame-span `TODO(verify)` | nothing but its own timing table. `Stage()` returns a struct span, `default` is a valid no-op span, and `LoadStageProbe.Inactive` lets callers instrument unconditionally |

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

## Validation checklist before you rely on these

1. **Compile them.** They have never been compiled here. Expect to fix `using`s, asmdef references
   (`UniTask`, `UniTask.Addressables`, `Unity.Addressables`, `Unity.ResourceManager`), and the
   `UNITASK_ADDRESSABLE_SUPPORT` define gating UniTask's Addressables awaiter.
2. **Re-check every version-scoped comment** against your pins. Where a comment says "UniTask 2.5.6+" or
   "[Addressables 1.20]", the claim was verified for that version, not for yours.
3. **Resolve the `TODO(verify)` / `UNVERIFIED` markers.** Each is a real open question, not hedging:
   whether `LoadAssetAsync<UnityEngine.Object>` resolves subclass-typed addresses in your catalog
   (`AssetService.PreloadAsync`); whether `await using` binds to a `UniTask DisposeAsync()` under your API
   Compatibility Level (`AssetLease.cs`); whether an `IList<IResourceLocation>` stays usable after its
   handle is released, and how `Cache.spaceFree` relates to real device free space (`PreloadGate.cs`, which
   is written so as not to depend on the first answer); and how a `ProfilerMarker` span that crosses a frame
   boundary is attributed in the CPU Timeline (`LoadStageProbe.cs` — the member names themselves are now
   verified, see the table above).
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
