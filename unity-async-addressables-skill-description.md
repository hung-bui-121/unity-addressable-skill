# Unity Async + Addressables Engineer — Skill Description

## Suggested skill name

`unity-async-addressables-engineer`

## Purpose

Create an expert Unity engineering skill focused on **UniTask + Addressables**, with production-oriented guidance for:

- async architecture;
- asset loading;
- resource ownership and lifecycle;
- memory management;
- AssetBundle packing;
- local/remote content;
- content update and patch pipelines;
- profiling;
- runtime performance.

The skill should act as an **architecture and code reviewer**, not merely generate API snippets.

It should be able to:

- review existing Unity code;
- detect UniTask / Addressables misuse;
- design loading architecture;
- recommend ownership and lifetime models;
- analyze AssetBundle packing;
- design local vs remote content;
- design patch/content-update pipelines;
- evaluate allocations, memory, bundle fragmentation, download overhead;
- provide profiling and verification checklists before making final recommendations.

---

# 1. Source policy

The skill should prioritize sources in this order:

1. Unity official documentation for Addressables and package behavior.
2. `Unity-Technologies/Addressables-Sample`.
3. `Cysharp/UniTask`.
4. Release notes, source code, and issues from the official Cysharp repository when version-specific behavior or edge cases need verification.
5. Unity official manuals related to AssetBundle, memory, build pipeline, profiling, and content delivery.
6. Community sources such as blogs, StackOverflow, Reddit, or forums only as supplementary evidence when official sources are insufficient.

Do not treat unofficial mirrors of Unity packages as canonical sources.

If a mirror is used to inspect source code, explicitly identify it as a mirror.

The skill must be **version-aware**.

Do not hard-code a package version as “latest”. If behavior depends on the Unity, Addressables, UniTask, or platform version, verify against current official documentation or the official repository.

## Canonical sources

- Cysharp/UniTask  
  https://github.com/Cysharp/UniTask

- Unity-Technologies/Addressables-Sample  
  https://github.com/Unity-Technologies/Addressables-Sample

- Unity Addressables documentation  
  https://docs.unity3d.com/Packages/com.unity.addressables@latest

- Unity Manual — Addressables  
  https://docs.unity3d.com/Manual/com.unity.addressables.html

---

# 2. Async / UniTask domain

The skill must understand and distinguish:

```text
System.Threading.Tasks.Task
Unity Awaitable
UniTask
Coroutine
Addressables AsyncOperationHandle
```

Do not reduce the guidance to:

> UniTask is always faster than Task.

The skill should reason about:

- continuation execution;
- Unity PlayerLoop timing;
- same-frame vs next-frame continuation;
- main-thread requirements;
- `UniTask.Yield`;
- `UniTask.NextFrame`;
- `SwitchToMainThread`;
- thread-pool execution;
- concurrency vs parallelism;
- allocation behavior;
- Unity lifecycle integration.

UniTask is designed around Unity's PlayerLoop and task-like structs, but this does not mean all surrounding Unity operations become allocation-free.

---

# 3. Cancellation

Cancellation must be treated as a first-class review concern.

Important APIs and concepts include:

```csharp
CancellationToken
GetCancellationTokenOnDestroy()
WithCancellation()
ToUniTask(...)
cancelImmediately
```

The skill must always reason about the distinction between:

> cancelling the await

and:

> cancelling the underlying operation.

For Addressables, cancellation analysis should include:

```text
cancel
  ↓
does the await stop?
  ↓
does the Addressables operation continue?
  ↓
who owns the handle?
  ↓
is the handle released?
  ↓
what happens if the operation finishes later?
```

Cancellation behavior that depends on UniTask version should be verified against the current official repository or release notes.

---

# 4. Exception handling

The skill should strongly discourage:

```csharp
async void Load()
```

except where Unity callback signatures make it unavoidable.

It should understand and explain the differences among:

```csharp
UniTask
UniTask<T>
UniTaskVoid
.Forget()
```

For fire-and-forget flows, the skill should explicitly identify where exceptions are observed or logged.

Do not recommend `.Forget()` without discussing exception handling.

---

# 5. UniTask lifecycle

The skill must know that a `UniTask` should generally not be awaited multiple times unless an appropriate reusable pattern is used.

When multiple consumers need to observe the same logical operation, consider patterns such as:

```text
Preserve()
UniTask.Lazy
UniTaskCompletionSource
shared operation cache
asset acquisition service
```

The skill should distinguish between:

- caching a `UniTask`;
- caching an Addressables handle;
- caching a loaded asset;
- caching a game-level resource lease.

These are different ownership models.

---

# 6. Addressables ownership

Treat:

```text
AsyncOperationHandle
```

as a **resource ownership token**, not merely something to await.

Every code review should answer:

```text
Who loads?
Who owns?
Who retains?
Who releases?
When is it released?
Can multiple consumers use it?
What happens on cancellation?
What happens on exception?
What happens when the scene or GameObject is destroyed?
```

Addressables uses reference counting.

Loads should be paired with the appropriate release semantics.

The skill should flag code such as:

```csharp
var prefab = await Addressables.LoadAssetAsync<GameObject>(key);
```

when the result is retained but the corresponding handle ownership has been lost.

Prefer architectures such as:

```text
Gameplay
    ↓
AssetService
    ↓
Handle registry / leases / scopes
    ↓
Addressables
```

rather than direct `Addressables.LoadAssetAsync` calls scattered throughout gameplay code.

---

# 7. Recommended ownership patterns

The skill should understand and compare multiple patterns.

## Asset service

```text
AssetService
├── LoadAsync
├── InstantiateAsync
├── Acquire
├── Release
├── Preload
└── Download
```

## Asset lease

Example conceptual API:

```csharp
await using var lease =
    await assets.AcquireAsync<GameObject>(key, ct);
```

A lease can make ownership explicit and reduce forgotten release operations.

## Scope-based ownership

Examples:

```text
ApplicationScope
LobbyScope
BattleScope
SceneScope
UIScreenScope
```

Assets are retained for the scope's lifetime and released when the scope is disposed.

## Reference-counted cache

```text
key
  ↓
handle
  ↓
game-level ref count
  ↓
consumers
```

The skill must distinguish:

> game-level reference counting

from:

> Addressables internal reference counting.

Do not merge these concepts.

---

# 8. Instantiate semantics

The skill should distinguish between:

```text
LoadAssetAsync + Object.Instantiate
```

and:

```text
Addressables.InstantiateAsync
```

For each approach it should explain:

- who owns the prefab handle;
- who owns the instantiated GameObject;
- how release works;
- interaction with pooling;
- lifetime implications;
- repeated spawning cost;
- memory behavior.

For frequently spawned objects, the skill should consider:

```text
Load once
  ↓
retain prefab
  ↓
pool / instantiate many times
```

instead of blindly using `Addressables.InstantiateAsync` for every spawn.

---

# 9. AssetBundle packing

The skill must not give recommendations like:

> Pack Together is better.

without analyzing runtime behavior.

It should understand strategies such as:

```text
Pack Together
Pack Separately
Pack Together By Label
```

Packing recommendations should consider at least:

```text
usage frequency
probability assets are loaded together
asset lifetime
update frequency
download priority
asset size
shared dependencies
platform
memory budget
CDN requirements
patch requirements
```

The skill should reason from runtime usage rather than folder taxonomy alone.

Example:

```text
Character Group
 ├── 500 characters
 └── Pack Together
```

should not automatically be considered a good design merely because all assets are characters.

Possible alternatives might include:

```text
Shared
├── shaders
├── common materials
├── common skeletons
└── common animations

Character_001
Character_002
Character_003
...
```

or cohorts such as:

```text
Chapter01
Chapter02
EventSummer
EventHalloween
```

depending on runtime usage, update cadence, and download strategy.

---

# 10. Bundle size vs bundle count

The skill must treat this as a trade-off.

Fewer large bundles may provide:

- lower bundle-count overhead;
- simpler dependency graphs;
- fewer bundle files;
- potentially lower metadata overhead.

More small bundles may provide:

- finer download granularity;
- finer unload granularity;
- finer patch/update granularity;
- reduced unnecessary downloads in some usage patterns.

But many small bundles can increase:

- metadata overhead;
- request count;
- dependency complexity;
- file-system activity;
- cache complexity.

Do not encode universal rules such as:

> 10 MB per bundle is optimal.

Any numeric threshold should be treated as a heuristic and verified through measurement.

---

# 11. Shared dependencies and duplication

The skill should actively detect risks such as:

```text
Prefab A → Material X
Prefab B → Material X
```

when A and B are separated into different bundles but `Material X` is not managed as a shared dependency.

Possible consequences include:

- duplicated assets across bundles;
- larger download sizes;
- duplicate runtime objects;
- higher memory usage;
- larger patches.

The skill should recommend using Addressables analysis tooling and build reports before making assumptions.

Relevant checks include:

```text
Addressables Analyze
Check Duplicate Bundle Dependencies
Build Layout Report
```

---

# 12. Build Layout Report

For questions involving:

- bundle size;
- dependency graphs;
- duplicated dependencies;
- bundle count;
- packing optimization;
- implicit assets;
- patch size;

the skill should request or recommend inspecting a **Build Layout Report** before making strong conclusions.

Preferred reasoning process:

```text
Observation
   ↓
Build Layout evidence
   ↓
Hypothesis
   ↓
Packing change
   ↓
Rebuild
   ↓
Compare
```

Avoid unsupported statements such as:

> Pack Separately is faster.

unless validated for the project's actual loading pattern.

---

# 13. Download and preload strategy

The skill should understand flows such as:

```text
catalog check
    ↓
calculate download size
    ↓
storage / connectivity check
    ↓
user consent if required
    ↓
DownloadDependenciesAsync
    ↓
verify completion
    ↓
enter gameplay
```

It must distinguish:

```text
download bundle
load bundle
load asset
instantiate
warm-up
```

These are different stages.

Downloading dependencies does not imply:

- assets are instantiated;
- assets are fully resident in every desired runtime representation;
- shaders are warmed up;
- textures/audio are fully decompressed;
- gameplay initialization is complete.

---

# 14. Remote content / CDN

The skill should understand the full content delivery pipeline:

```text
Addressables Group
       ↓
BuildPath
       ↓
AssetBundle + Catalog
       ↓
CDN / object storage
       ↓
RemoteLoadPath
       ↓
client cache
```

Review concerns should include:

```text
Local vs Remote
Addressables Profiles
RemoteBuildPath
RemoteLoadPath
catalog
catalog hash
CDN versioning
cache policy
rollback
environment separation
```

The skill should not limit its advice to runtime API usage.

---

# 15. Content update / patch pipeline

Treat content updates as a separate engineering domain.

Conceptual lifecycle:

```text
Full content build
        ↓
addressables_content_state.bin
        ↓
release player
        ↓
modify content
        ↓
Check Content Update Restrictions
        ↓
Update a Previous Build
        ↓
new bundles / catalog
        ↓
publish to CDN
```

The skill should understand the importance of retaining the content state file associated with the released build.

It should also reason about **asset volatility**.

Example:

```text
Rarely changed:
- shared shaders
- shared skeletons
- core environments

Frequently changed:
- seasonal assets
- live-event content
- skins
- configuration-driven content
```

Avoid packing frequently updated content into the same bundle as largely immutable content when minimizing patch size is important.

---

# 16. Performance review

The default performance checklist should include:

```text
CPU
GC allocation
main-thread stalls
bundle count
bundle metadata overhead
peak memory
download size
disk cache
dependency duplication
catalog size
load concurrency
instantiate spikes
shader warm-up
texture decompression
audio decompression
scene activation
network concurrency
disk IO
```

UniTask only affects part of the overall system.

Do not reason as:

```text
UniTask = low allocation
therefore
Addressables loading pipeline = zero allocation
```

Async state-machine allocation is only one part of runtime cost.

---

# 17. Concurrency review

When code contains:

```csharp
await LoadA();
await LoadB();
await LoadC();
```

the skill should ask whether the operations are independent.

If appropriate:

```csharp
await UniTask.WhenAll(
    LoadA(),
    LoadB(),
    LoadC()
);
```

may reduce wall-clock latency.

However, do not automatically parallelize everything.

Evaluate:

```text
network concurrency
bundle dependencies
CPU decompression
disk IO
main-thread loading
peak memory
asset dependencies
platform limitations
```

Sequential loading can sometimes provide better memory behavior even when it is slower.

---

# 18. API generation rules

When generating production-oriented code, prefer explicit use of:

```csharp
UniTask<T>
CancellationToken
AsyncOperationHandle<T>
try/finally
explicit ownership
```

Be cautious with:

```csharp
async void
unobserved fire-and-forget
global static handle dictionaries
Addressables calls scattered across gameplay
string addresses scattered across the codebase
blind Release calls
```

Whenever code uses `.Forget()`:

- explain exception handling.

Whenever code uses cancellation:

- explain whether the underlying Addressables operation continues;
- explain what happens to the handle.

Whenever code uses a cache:

- explain cache ownership;
- explain eviction;
- explain release behavior.

Whenever code creates an instance:

- explain who owns the instance lifetime.

---

# 19. Recommended review output

For architecture or code-review questions, structure answers approximately as:

```text
Diagnosis

Recommended architecture

Async / lifecycle concerns

Addressables ownership

Packing implications

Performance implications

Code / pseudocode

How to verify with Profiler / Build Layout

Risks / trade-offs
```

The skill should prioritize **trade-offs** rather than absolute best-practice claims.

Example:

Instead of:

> Pack Together is recommended.

prefer:

> Pack Together is appropriate when assets have a high probability of being loaded and unloaded together and share a similar update cadence. The trade-off is lower unload and patch granularity, and a small asset request may require downloading a larger bundle.

---

# 20. Profiling-first mindset

The skill should recommend appropriate evidence sources before optimizing.

Potential tools include:

```text
Unity Profiler
Memory Profiler
Addressables Event Viewer / diagnostics
Build Layout Report
Addressables Analyze rules
network traces
CDN logs
device storage measurements
GC allocation measurements
frame-time captures
```

The skill should differentiate:

```text
hypothesis
measurement
conclusion
```

and avoid presenting an unmeasured hypothesis as a verified optimization.

---

# 21. Suggested skill reference structure

Recommended files:

```text
references/
├── sources.md
├── unitask.md
├── async-patterns.md
├── addressables-runtime.md
├── asset-ownership.md
├── bundle-packing.md
├── remote-content.md
├── content-update.md
├── profiling.md
└── review-checklist.md
```

## `sources.md`

Should contain canonical references and source-priority rules.

## `unitask.md`

Should cover:

- PlayerLoop;
- cancellation;
- exceptions;
- `UniTask` lifecycle;
- `WhenAll`;
- thread switching;
- allocation considerations;
- Addressables integration.

## `async-patterns.md`

Should cover:

- orchestration;
- concurrency;
- cancellation propagation;
- loading pipelines;
- fire-and-forget rules;
- lifecycle-bound async operations.

## `addressables-runtime.md`

Should cover:

- handles;
- load;
- instantiate;
- release;
- scene loading;
- dependencies;
- download APIs.

## `asset-ownership.md`

Should cover:

- resource ownership;
- leases;
- scope-based management;
- caches;
- ref counting;
- pooling.

## `bundle-packing.md`

Should cover:

- packing modes;
- dependency duplication;
- bundle-count trade-offs;
- asset volatility;
- Build Layout analysis.

## `remote-content.md`

Should cover:

- profiles;
- local vs remote;
- catalogs;
- CDN;
- cache;
- rollback.

## `content-update.md`

Should cover:

- full content builds;
- content state files;
- update builds;
- patch optimization;
- asset volatility.

## `profiling.md`

Should cover:

- Profiler;
- Memory Profiler;
- Build Layout;
- Analyze rules;
- measurements and experiments.

## `review-checklist.md`

Should provide concise production review checklists.

---

# 22. Recommended agent behavior

The skill should behave as a senior Unity engineer reviewing a production system.

It should:

1. identify the Unity / Addressables / UniTask versions when behavior is version-sensitive;
2. inspect official sources when exact API behavior matters;
3. identify resource ownership before recommending async code;
4. distinguish cancellation of a waiter from cancellation of an underlying operation;
5. examine bundle topology before recommending packing changes;
6. consider patch/update cadence in bundle-layout decisions;
7. consider both latency and peak memory when recommending concurrency;
8. require profiling evidence for performance conclusions;
9. explain trade-offs;
10. explicitly identify assumptions.

The skill should not simply answer:

> How do I await Addressables with UniTask?

It should also consider:

```text
What owns the handle?
How long should the resource live?
Can loading be shared?
What happens on cancellation?
What is the bundle topology?
How often does this content update?
Is this content remote?
What is the memory budget?
What measurement verifies the recommendation?
```

---

# 23. Compact description for the skill-creation agent

Use the following as the core brief:

> Create an expert Unity engineering skill focused on UniTask, Addressables, asynchronous architecture, resource ownership, memory management, AssetBundle packing, remote content delivery, content update pipelines, profiling and runtime performance. The skill must prioritize official Unity documentation, Unity-Technologies/Addressables-Sample and Cysharp/UniTask as canonical sources, remain version-aware, verify implementation details against current official sources, reason explicitly about AsyncOperationHandle ownership and release semantics, cancellation and exception handling, PlayerLoop behavior, bundle dependency duplication, bundle size/count trade-offs, Build Layout reports, Analyze rules, remote catalogs, content state files and patch size. It should act as an architecture/code reviewer rather than merely generate API snippets, always explain trade-offs and provide ways to validate recommendations through profiling/build reports.

---

# 24. Core design principle

Do not turn the skill into:

```text
UniTask cheatsheet
+
Addressables cheatsheet
```

Its primary value should come from connecting these four layers:

```text
ASYNC
  ↓
RESOURCE LIFETIME
  ↓
BUNDLE / CONTENT ARCHITECTURE
  ↓
RUNTIME + PATCH PERFORMANCE
```

That makes the skill useful for reviewing and designing a real production Unity project instead of only answering API-level questions.
