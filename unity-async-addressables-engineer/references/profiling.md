# Profiling and measurement: what proves a performance claim

**Read this when** any statement in the review is about speed, memory, stalls, download bytes or "is X faster" —
either to pick the capture that would settle it, or to read a capture someone already sent. This file owns
**evidence**: which tool answers which question, what each tool cannot answer, which memory facts a reviewer must
know before interpreting numbers, and which measurement separates a network-bound load from a main-thread-bound
one. It does **not** own composition — how to structure concurrency, cancellation and pipelines is
[async-patterns.md](async-patterns.md); which report field proves a packing claim is
[bundle-packing.md](bundle-packing.md) §6; who owns a handle is [asset-ownership.md](asset-ownership.md).

**Version notation.** `[A<x.y>]` = Addressables package version scope; `[U<x.y>]` = Unity Editor; `[MP1.1]` =
`com.unity.memoryprofiler` 1.1.x; `[UT2.x]` = UniTask. `[MIRROR]` = verified in `needle-mirror/com.unity.*`, an
**unofficial mirror** of Unity-authored package source — say "mirror" whenever you quote it. If the answer depends
on the project's versions, run the version probe in [sources.md](sources.md) §3 **before** naming a tool: half the
tools below do not exist in half the shipped Addressables lines.

---

## Contents

1. [The discipline](#1-the-discipline)
2. [Tool inventory](#2-tool-inventory)
3. [Memory model facts a reviewer needs](#3-memory-model-facts-a-reviewer-needs)
4. [Main-thread stalls in an Addressables pipeline](#4-main-thread-stalls-in-an-addressables-pipeline)
5. [The concurrency measurement kit](#5-the-concurrency-measurement-kit)
6. [Symptom playbook](#6-symptom-playbook)
7. [Editor vs device, and the minimum evidence bar](#7-editor-vs-device-and-the-minimum-evidence-bar)
8. [Review questions when no measurement exists](#8-review-questions-when-no-measurement-exists)
9. [Detection recipes](#9-detection-recipes)
10. [Unverified in this file](#10-unverified-in-this-file)

---

## 1. The discipline

Three labels, used explicitly in the review text, on every performance sentence:

| Label | What earns it | How to write it |
|---|---|---|
| **Mechanism** | Documented or source-verified behaviour: refcounting is per-bundle, `WaitForCompletion` completes all active load operations, `MaxConcurrentWebRequests` default is 3 in `[A1.20+]` | State it flatly, with the version scope and the source tier |
| **Hypothesis** | A causal claim about *this* project that the mechanism makes plausible | "Hypothesis: the 400 ms spike is bundle integration, not instantiate. Falsified if `Application.Integrate Assets in Background` is under the `backgroundLoadingPriority` cap on that frame." |
| **Measurement** | A named capture, on a named device, in a named play mode/build type, with the field read | "Measured: development iOS build, `File Access` module, Reads in Flight = 1 across the whole load, read bandwidth 40 MBps." |
| **Conclusion** | Hypothesis + measurement that could have refuted it and did not | Only here may you say "the fix is X, worth Y" |

**Standing rule: an unmeasured hypothesis is never reported as an optimization.** A recommendation whose evidence
artifact does not exist yet is a *request for the artifact*, not a finding. State the hypothesis so a counter can
falsify it — if no counter can, it is not yet a hypothesis, it is a preference.

**Phrasing to use when you lack data** (copy these shapes; do not soften them into confident advice):

> Mechanism-level, unmeasured: loading one asset from `Characters_All` makes the whole bundle resident, and it
> cannot be partially unloaded `[A1.x–5.0]`. Whether that is your peak-memory problem is unmeasured. Send a
> Memory Profiler snapshot taken at the worst-case scene with one character in play; if the AssetBundle native
> size is close to the whole-bundle size, the hypothesis holds. If it is not, do not repack.

> I cannot rank these two candidates without a build. The deciding numbers are total build size, bundle count,
> catalog size, bundles resident per match, and patch bytes for a one-character change — five numbers, two
> builds. Until then everything below is labelled hypothesis.

> This is a version question before it is a performance question. On `[A≤2.6]` a hitch on the download-confirm
> screen is plausibly `GetDownloadSizeAsync` doing its calculation synchronously (changed to a real async
> operation in `[A2.7]`, mirror CHANGELOG). Tell me the resolved Addressables version and I will tell you which
> of the two things we are looking at.

**A/B rebuild rule.** Any claim about a build-time setting (packing mode, compression, TypeTree option, naming
mode, catalog option) requires two builds and the same measurement on both. "We changed it and it feels better"
is not a measurement; neither is one build plus a mechanism.

**Do not stack conclusions on one capture.** One frame-time capture supports one claim about that frame. Peak
memory, download bytes and patch size each need their own artifact.

### 1.1 The performance surface (walk all of it before narrowing)

Before narrowing to the symptom the team reported, walk these eighteen items and say which ones this review
examined and which it did not. Every one of them is owned somewhere in this skill, but scattered — the unglamorous
ones (bundle metadata overhead, catalog size, cache growth, network concurrency, audio/texture decompression) are
exactly the ones a review skips silently. [review-checklist.md](review-checklist.md) §3.8 makes the sweep a
checklist item.

| # | Budget item | Where this skill owns it | The counter or artifact that reads it |
|---|---|---|---|
| 1 | **CPU** (main-thread and worker time) | §2.1 CPU-module rows; the whole of §4 | CPU **Timeline** on device — Hierarchy shows one thread at a time, so worker decompression/IO is invisible there |
| 2 | **GC allocation** | §4.2 | `GC.Alloc` samples read as **bytes** with Call Stacks on, cross-checked against the Memory module's `GC allocated in frame` |
| 3 | **Main-thread stalls** | §4.1 fingerprint table | the marker that matches the fingerprint on the hitch frame — `AssetBundle.asset/allAssets`, `Application.Integrate Assets in Background`, `AsyncUploadManager.*`, `UnloadUnusedAssets`, `GC.Collect` |
| 4 | **Bundle count** | [bundle-packing.md](bundle-packing.md) §7 (the trade-off) and §6 (the fields) | Build Layout Report Summary bundle count; `buildlayout.json` diffed build-over-build in CI (§4.3) |
| 5 | **Bundle metadata overhead** | fact 7; [bundle-packing.md](bundle-packing.md) §7 | Memory Profiler native delta across **two builds with different bundle counts**; never a per-bundle KB figure (§10) |
| 6 | **Peak memory** | §5.2; facts 1–4 and 19 | Memory Profiler snapshot taken where the marker set says residency is widest, plus Memory-module totals sampled continuously; quote **Resident** on mobile |
| 7 | **Download size** | §6.5 | `GetDownloadSizeAsync` per key + Build Report Summary; CDN logs for what clients actually fetched |
| 8 | **Disk cache** (on-device growth) | §2.1 *Device storage measurement* row; policy in [remote-content.md](remote-content.md) | the platform's own storage tooling. **No runtime-API owner here** — which `UnityEngine.Caching` members report cache size is still open (§10) |
| 9 | **Dependency duplication** | §6.7; [bundle-packing.md](bundle-packing.md) §4–§5 | Build Report **Duplicated Assets** *and* Memory Profiler Unity Objects (the same asset name twice) — build-time and runtime evidence, both |
| 10 | **Catalog size** | fact 10 | the catalog file size in the build + time to `InitializeAsync` on the slowest target device |
| 11 | **Load concurrency** (achieved, not requested) | §5.1 | File Access **Reads in Flight** |
| 12 | **Instantiate spikes** | §4.1 instantiate row; [addressables-runtime.md](addressables-runtime.md) §4 | instantiate/`Awake` markers on the completion frame with **no** loading markers inside the spike; frame-time worst 1% |
| 13 | **Shader warm-up** | facts 16–17 | first-encounter frame time before/after **and** graphics memory (§6.3) — prewarm moves cost, so both numbers or neither |
| 14 | **Texture decompression / upload** | **no owner in this skill**: the nearest rows are §2.1 *Asset Loading* and the upload-buffer row of §4.1 | Asset Loading module Texture read bytes + `AsyncUploadManager.AsyncBufferResized` on the Timeline. Import settings decide it, so the finding routes to import, not to Addressables |
| 15 | **Audio decompression** | fact 15; §4.1 audio row | Memory Profiler AudioClip entries against the Load Type in use; an audio load sample stalling the main thread ⇒ `Load In Background` off |
| 16 | **Scene activation** | §4.1 scene row; §6.2 | Addressables module: other rows sitting at `Queued`/`Loading` while the scene sits at 90% |
| 17 | **Network concurrency** | §5.1 network row; §5.3 | CDN log concurrent-connection count + `GetDownloadStatus()` sampled on a fixed cadence; the knob is `MaxConcurrentWebRequests` |
| 18 | **Disk IO** | §5.1 disk-IO row | File Access read bandwidth (MBps), per-file access time, Reads in Flight; `AsyncReadManagerMetrics` for the same numbers on device or in CI (§4.3) |

An item you did not examine is reported as not examined, with the artifact that would cover it. Silence reads as
"checked and clean", which is the one thing it never means.

---

## 2. Tool inventory

### 2.1 The map

| Tool | Answers | Cannot answer | Availability / gate |
|---|---|---|---|
| **Profiler CPU module — Timeline** | Where main-thread time went that frame; what worker threads were doing during a load; whether a single long block contains loading markers | Byte-level memory; anything about bundles as *content* | `[U2021+]`. Hierarchy views "display profiling data one thread at a time, defaulting to the main thread" — **worker-thread decompression/IO is invisible in Hierarchy**; use Timeline for loading work |
| **CPU module — Call Stacks mode** | Which code allocated: "Call stacks give you precise details of where the garbage collector made the allocation without needing to use Deep Profiling mode"; available for `GC.Alloc`, `UnsafeUtility.Malloc`, `JobHandle.Complete` | Cost of the allocation in ms (see below) | `[U2021.2+]` toolbar toggle |
| **Deep Profile** | Nothing you should trust for loading work: "injects profiler instrumentation into all your script methods", "runs significantly slower", "might make Unity run out of memory" | Relative cost — it distorts what it measures | Prefer `ProfilerMarker` instrumentation (§4.3) |
| **Profiler Memory module (Simple view)** | Process-level totals (`System Used Memory`, `Total Used Memory`, `GC Used Memory` — the availability table marks these **Yes** for release players), plus `Total Committed Memory` / `Total Memory Breakdown` / `Objects stats` (Textures, Meshes, Materials, Animation Clips, Assets, GameObjects, Scene Objects) and `GC allocated in frame` | Per-object ownership; the per-type breakdown in a release player — **Objects stats: "These statistics aren't available in release players"** (the process-level totals above still are) | `[U2022.x–6.x]`. **Detailed view is deprecated** — "This view is deprecated. Use the Memory Profiler package to get a detailed memory analysis." The Simple-view counter *names* were reworked across the 2022→6.x line, so read them off the Memory Profiler module reference page for the project's Editor version before telling anyone which field to look at |
| **Memory Profiler package — snapshots + Compare Snapshots** | Did memory return to baseline after this flow; which Unity object types/counts changed; Allocated vs Resident | Whether graphics memory is resident ("lists it as Untracked in all table modes except for Allocated Memory"); the *source* of Untracked memory | `[MP1.1]`, min `[U2022.3]`. Resident metrics `[U2022.2+]`, detail `[U2023.1+]` |
| **Asset Loading module** | "The number of bytes requested from `AsyncReadManager`" split into Texture / Mesh / Audio / Virtual Texture / Scripting / Entities / Other Reads | Which *bundle* or Addressables key those bytes belong to | `[U2021.2+]`; not on by default (Profiler Modules dropdown → **Asset Loading**); details pane needs **Analyze Markers** then a frame selection |
| **File Access module** | Files Opened, Files Closed, File Seeks, **Reads in Flight** ("The total number of read operations that were in progress during this frame"), File Handles open; per-file bytes, access time (ms), **Read/Write Bandwidth (MBps)** | Unsuccessful file operations — "This module doesn't collect information about unsuccessful file operations. If a file operation attempt is unsuccessful, Unity displays an error" | `[U2021.2+]`; "This module doesn't populate the details pane automatically. Select the Analyze Markers button to populate the details pane with data." **Reads in Flight is the achieved concurrency**, which is the number that settles concurrency arguments |
| **`AsyncReadManagerMetrics`** (`Unity.IO.LowLevel.Unsafe`) | The same IO data, scriptable, on device, in CI: "records data for all file read operations managed by the `AsyncReadManager`" including "AssetBundles, Addressables, and Resources" | Anything in a release build — "only available in development builds" (the ScriptReference page adds "and the Editor") | `[U2020.2+]`; guard `#if ENABLE_PROFILER && UNITY_2020_2_OR_NEWER` — the guard shape is Unity's own, from the `AsyncReadManagerMetrics` manual page |
| **Addressables Profiler module** | Per-frame counts and per-bundle/per-asset rows: active handle count, status, load source, refs-to/refs-by, and **assets present in a loaded bundle that nobody requested** | Sub-frame ordering (counters are pushed once per frame from a LateUpdate callback, mirror `ProfilerRuntime.cs`); **Content Directory groups** — "doesn't include data about groups that use the Content Directory schema" | `[A1.21.8+]`; Unity gate is **two-tier**: "Basic Profiler usage supported from Unity 2021 or newer. To view detailed Profiler information 2022.2 or newer is required." Four hard prerequisites in §2.2 |
| **Addressables Event Viewer** + `Send Profiler Events` | Load/release event trace with refcount over time, on 1.x | — | `[A1.x` through `1.21.x]`. See §2.3 before recommending it |
| **Build Layout Report / Addressables Report window** | Build-time truth: bundle count and sizes, dependency lists, implicit ("Data from Other Assets") sets, Duplicated Assets | Anything about runtime residency or ordering | `[A1.21.8+]`/`[U2022.2+]` for the window; needs **Debug Build Layout**. Field-by-field routing lives in [bundle-packing.md](bundle-packing.md) §6 — do not re-derive it here |
| **Analyze rules** (`Check Duplicate Bundle Dependencies` et al.) | Rule-based duplication evidence, at full-build cost | Runtime cost of that duplication | Availability differs by line — §2.3 and [bundle-packing.md](bundle-packing.md) §5 |
| **Network trace / CDN logs** | Request count, status codes, cache-hit ratio, bytes per session, concurrent connections actually opened | What the client did with those bytes | Server-side; pair with runtime `GetDownloadSizeAsync` / `GetDownloadStatus()`. Delivery design: [remote-content.md](remote-content.md) |
| **Runtime download calls** | `Addressables.GetDownloadSizeAsync(key)` → bytes remaining; `handle.GetDownloadStatus()` → `DownloadedBytes` / `TotalBytes` / `Percent` `[A1.14.2+]` | Wall-clock attribution (queueing vs transfer) on its own — sample it over time (§5.3) | `GetDownloadSizeAsync` became a real async operation in `[A2.7]`; before that its calculation ran synchronously (mirror CHANGELOG) |
| **Device storage measurement** | Whether the on-device bundle cache is the real install-size problem | — | Measure with the platform's own storage tooling. > Unverified: which `UnityEngine.Caching` members report cache size per version. Verify on the `Caching` ScriptReference page for the project's Editor version before quoting an API. Cache *policy* is [remote-content.md](remote-content.md) |
| **UniTask Tracker** | Awaits that never completed (`Window > UniTask Tracker`) | Leaked *handles* whose await completed normally | `[UT2.x]`. "Enable Tracking … Performance impact: low"; "Enable StackTrace … Performance impact: high" — turn StackTrace off before timing anything |
| **`ResourceManager.ExceptionHandler`** | Every failed operation, with its handle: `public static Action<AsyncOperationHandle, Exception> ExceptionHandler { get; set; }`, called "whenever an `IAsyncOperation.OperationException` is set to a non-null value" | Successful-but-slow operations | `[A1.x–4.x]`. Set it **after** `InitializeAsync` on `[A<1.15.1]` (init could overwrite a non-null handler before that). `Log Runtime Exceptions` in Diagnostics also records to `AsyncOperationHandle.OperationException` |
| **`AsyncOperationHandle.ReferenceCount`** | A leak counter you can assert on device, without the Profiler window: public read-only, "Returns 0 when the handle is not valid" | Bundle-level residency (it is the *operation's* count) | `[A4.0.0+]` — CHANGELOG 4.0.0: "Exposed `ReferenceCount` as a public read-only property on `AsyncOperationHandle` and `AsyncOperationHandle<TObject>` so memory/leak tracking tools can read the handle's reference count without using reflection. Returns 0 when the handle is not valid." Mirror source confirms it is absent from the `AsyncOperationHandle` API at 2.7 and 3.1. On `AsyncOperationBase` the count is `protected internal`, not public, so pre-4.0 leak counting needs the Profiler module, a custom operation subclass, or reflection |
| **`TaskPool.GetCacheSizeInfo()` / `SetMaxPoolSize`** | UniTask promise-pool occupancy per type | Addressables memory | `[UT2.x]` |

### 2.2 Addressables Profiler module: the four prerequisites, and the columns

All four must hold, or the module shows nothing and the team concludes profiling is broken:

0. **The Unity Profiling Core API package installed** — "The Unity Profiling Core API package is required for the
   Profiler to run." Easy to miss because nothing in the Profiler window says so.
1. **Build reports enabled** — "Build Reports must be enabled and the runtime being profiled requires a build
   report." To turn them on: "go to the Editor preferences, select the Addressables preferences, then enable
   **Debug Build Layout**." Reports land in
   `<Project Directory>/Library/com.unity.addressables/buildReports` — "Each build you make creates a new build
   report file in this directory."
2. **A report matching the runtime being profiled.** "If the build report doesn't exist, such as if the project was
   built using a different machine, then the Profiler doesn't display the information." The escape hatch: "Select
   **Find in file system** to opens a file select window, which can you can use to locate a build report file on
   disk elsewhere" (Unity's typo, quoted as written). *CI built the content, the dev machine is profiling it* is
   the single most common cause of an empty module. Ask where `buildReports` came from and whether CI archives it.
3. **A non-AssetDatabase Play Mode Script** — "The Profiler module doesn't support the Play Mode Scripts **Use
   Asset Database (Fastest)**. The content must be built and using **Use Existing Build** based Play Mode
   Scripts." What each play mode hides: [addressables-runtime.md](addressables-runtime.md) §8.

Plus: the runtime side is `#if ENABLE_PROFILER`-gated (mirror `ProfilerRuntime.cs`) → **development builds only**;
`[A2.7.0]` fixed "an issue where Profiler runtime data was not stripped for non-development builds", so on
`[A<2.7]` assume release players may still carry it.

Chart = four per-frame counters under `ProfilerCategory.Loading`: `Catalogs`, `Asset Bundles`, `Assets`, `Scenes`
(mirror source). Per-frame granularity only — never argue intra-frame ordering from this module.

Detail pane semantics worth quoting verbatim in a review `[A1.21.8+]`:

| Column / view | Statement | Reviewer use |
|---|---|---|
| `Handles` | "Number of Addressables handles that actively hold onto the content. This is often referred to as Reference Count. **During loading there's an additional handle to the content.**" | A count of 1 during load may be the loader's own transient handle — do not read it as ownership |
| `Status` | `Queued` / `Downloading` / `Loading` / `Active` / `Released`, where "**Released**: The content has been released and there are no more active handles to the content, **but might still be in memory**." | `Released` is *not* freed. Trace to the bundle row |
| `Source` | `Local` \| `Cache` \| `Download` | Settles "is this actually downloading?" without a network trace |
| `Refs By` / `Refs To` | counts of referencing / referenced elements | Bundle-level dependency fan-out, at runtime |
| View → **`Assets not loaded`** | "assets that are within a loaded AssetBundle, but not actively loaded" | The fastest evidence of over-coarse bundles: you are resident in things nobody requested |
| Search filters | `h:` handles, `assetType:`/`t:`, `s:` status, `rt:`/`r:`, `rb:`/`p:`, `bundlesource:`/`bs:`/`b:`, `type:explicit`/`type:implicit`; numeric compares like `Handles:>2` | `s:Released` + a live bundle row is the churn/leak query |

The line to quote when someone says "we released it, so it can't be us": "When content is released from
Addressables it might still be in memory until all content from the AssetBundle is released, **and any other
AssetBundle that has a dependency on any asset within the AssetBundle is also released**."

### 2.3 Which diagnostic tool exists in which version (get this wrong and the rest is noise)

| Observation | Source tier | Scope |
|---|---|---|
| Event Viewer at `Window > Asset Management > Addressables > Event Viewer` requires enabling **Send Profiler Events** in `AddressableAssetSettings` → Diagnostics **and a new content build** | Unity doc `[A1.19]` | `[A1.x` through `1.21.x]` |
| Mirror CHANGELOG entry at **2.0.3** (2023-08-27): "Removed the Event Viewer API and corresponding tool" — and, in the same release, "Removed the Analyze Rule API and corresponding tool" | mirror CHANGELOG `[MIRROR]` | changelog-sourced |
| `ProjectConfigData.PostProfilerEvents` is present in mirror source at `1.21.21` **and `1.29.0`** (so it survives the whole 1.x line) and absent at `2.0.8` / `2.7.6` / `4.0.1` | mirror source, grep-verified per tag | **This is the strong signal** that the *setting* is gone from `[A2.x+]` |
| The Diagnostics table in `AddressableAssetSettings.md` lists **Send Profiler Events** at `[A1.19]` ("Enables profiler events. You must enable this setting to use the Addressables Event Viewer window") but **not** at `[A1.21]` or `[A2.7]`, where only **Log Runtime Exceptions** appears | Unity docs | **Weak signal — do not stack it.** The setting still exists in source at 1.21.21/1.29.0, so its absence from the 1.21 doc table is a documentation gap, not a removal. Treat doc-table absence alone as evidence of nothing |
| Mirror CHANGELOG at **2.3.1** (2024-09-24): "Added back Analyze Rule toolset" | mirror CHANGELOG `[MIRROR]` | `[A2.3.1+]` |
| The Analyze tool is still documented at `[A2.5]` (`manual/editor/tools/AnalyzeTool.html`) | Unity doc | contradicts a reading of 2.0.3 as permanent removal |

**How to handle this in a review.** The version question is **resolved**, and [bundle-packing.md](bundle-packing.md)
§5 owns the two changelog citations: the **Analyze** Rule API/tool was removed at `[A2.0.3]` (2023-08-27) and added
back at `[A2.3.1]` (2024-09-24), so it is absent **only on `[A2.0–2.2]`** — on those versions do not send a
reviewer to a window that does not exist; use the Report window (§2.1) instead. Do not restate it as removed or
deprecated without that scope. Narrow residual caution: the `[A2.5]` doc page still documents Analyze, which
post-dates the restore, so that page settles nothing about `[A2.0–2.2]` either way — scope the claim to the
project's resolved package version rather than to a doc page. For the **Event Viewer** the 2.0.3 removal was
**never** followed by a restore, and that reading rests on **one** good observation,
not two: `ProjectConfigData.PostProfilerEvents` is in the 1.x source (1.21.21, 1.29.0) and gone from every 2.x+ tag
checked (2.0.8, 2.7.6, 4.0.1), matching the 2.0.3 changelog. Do **not** also cite the doc table as corroboration —
the 1.21 Diagnostics table already omits Send Profiler Events while the setting still exists, so that table proves
nothing either way. On the source evidence alone, **telling a 2.x/3.x/4.x team to "enable Send Profiler Events" is
stale advice** regardless of how the removal is worded. The correct 2.x+ gate is **Debug Build Layout + a development build + Use Existing Build +
the Addressables Profiler module**.

---

## 3. Memory model facts a reviewer needs

Interpretation rules. Without these, every number above is misread.

| # | Fact | Scope | The measurement that shows it |
|---|---|---|---|
| 1 | Refcounting is at **two** levels: per loaded item, and per AssetBundle — "AssetBundles have their own reference count, and the system treats them like Addressables with the assets they contain as dependencies… When an AssetBundle's reference count returns to zero … Unity then unloads the AssetBundle and all the assets contained in it from memory" | `[A1.x–4.x]`, AssetBundle content builds | Profiler module: asset row `Handles` vs the owning bundle row's `Handles` |
| 2 | **Release ≠ free.** "Unity doesn't unload released assets from memory immediately, because the memory that an asset uses isn't freed until the AssetBundle it belongs to is also unloaded", and "you can't unload part of an AssetBundle" | `[A1.x–4.x]` | Profiler module `Released` rows under a still-`Active` bundle; Memory Profiler native object still present |
| 3 | Unload uses `UnloadAsync(true)` — mirror source verified at 1.19.19, 1.21.21, 2.3.16, 2.8.1, master; XML doc "Releases the asset bundle via `AssetBundle.Unload(true)`"; 1.19/1.21 have a synchronous `Unload(true)` fallback branch | `[A1.19+ → 4.x]` `[MIRROR]` | Consequence, not a measurement: a cached `GameObject`/`Material`/`Texture` from a released bundle is a **destroyed native object**, not a stale-but-usable reference. Symptom is `MissingReferenceException` / pink materials after teardown |
| 4 | **Dependency granularity is per bundle**: "If one asset references an object in another AssetBundle, then the entire AssetBundle has a dependency on that AssetBundle… even if you load an asset in the first AssetBundle that has no dependencies of its own, the second AssetBundle is still loaded into memory" | `[A1.x–4.x]` | Profiler module `Refs To` on the bundle row; Build Report *Expanded Bundle Dependencies* |
| 5 | **Asset churn** is a named failure mode: "if you release an object that's the last item in an AssetBundle, and then immediately reload either that asset or another asset in the AssetBundle". Docs: "You should keep assets for as long as possible before unloading them", and "You can use the Addressables Profiler module to help detect asset churn" | `[A1.x–4.x]` | A bundle going `Active → Released → Loading` within a few frames; File Access module showing the same file re-read |
| 6 | **Compression does not change resident memory**: "Compression does not affect in-memory size of your loaded content" (Addressables FAQ, `[A1.16–1.19]` pages). LZ4 = "a chunk-based compression which provides the ability to load parts of the file without needing to load it in its entirety" (FAQ), "Unity individually compresses each 128 KB chunk of the content before saving it" (Unity Manual). LZMA "compresses the entire content section of the AssetBundle file as a single stream" and "you must decompress the entire file into RAM to read an asset from archives compressed with LZMA"; the FAQ adds "It provides the smallest bundle size, but is slow to load." Cache format: the `[A2.x]` schema reference says "For downloaded bundles, LZMA avoids the slow load time by recompressing the downloaded bundle when storing it in the AssetBundle cache", and `Caching.compressionEnabled` (`public static bool`, default `true`, "fast LZ4 algorithm", "affects only further downloads") makes LZ4 the cache format | FAQ text `[A1.16–1.19]`; compression-format wording `[U6.x` Manual`]`; cache-recompression wording `[A2.0–2.3+]`. **Version conflict to respect:** the `[A1.19]` FAQ says "By default, bundles will be stored in the cache **Uncompressed**", the `[A2.x]` schema page says LZ4. Quote the page that matches the project's package version, never both | Any recommendation citing compression *for memory* is refuted on sight. Compression claims must cite disk/download/load-time numbers instead |
| 7 | **Per-bundle fixed overhead is real and enumerable, and has no published byte figure**: loading cache (`AssetBundle.memoryBudgetKB`), TypeTrees ("When Unity loads an AssetBundle, it loads all TypeTrees and keeps them in memory for the AssetBundle's lifetime"), table of contents, preload table where "each preload entry costs 64 bits of memory"; `PersistentManager` page cache "default size is 1MB". Temporary duplicate copies arise for LZMA from file/memory/stream, uncached downloads and Web downloads | `[U6.3` page; structures long-standing`]` | Memory Profiler native memory across two builds with different bundle counts. **Never quote a per-bundle KB number** |
| 8 | `Asset Load Mode = All Packed Assets and Dependencies` calls `LoadAllAssetsAsync()` on the bundle (mirror source) → whole-bundle residency on the first request | `[A1.x–5.0]` | Profiler module `Assets not loaded` is empty for that bundle although one address was requested |
| 9 | TypeTree **Extract** "reduces the build size" but "changes all AssetBundles in already deployed projects, so only use it in new projects"; **Disable** "removes the ability to load AssetBundles across different Unity versions"; for remote content "the memory savings from disabling TypeTrees might not be worth this extra trouble" | **Extract `[A2.9.1+]`** — "Added support for extracting type tree data from asset bundles.  This requires **Unity 6.5+**"; **Disable `[A2.10.1+]`** — "Added option to disable typetree data from bundles" (both mirror CHANGELOG). On `[A<2.9.1]` neither option exists in the package, so this whole row is moot | Build Report size delta + Memory Profiler native delta + a cross-Player-version compatibility test |
| 10 | Catalog memory levers: `Compress Local Catalog` "reduces the storage size of the catalog, but **increases the time to build and to load the catalog**"; `Internal Asset Naming Mode = Dynamic` is "Recommended for release because it can reduce the amount of data in the AssetBundle and catalog, and **lower runtime memory overhead**"; "Improved memory usage when using binary catalogs" `[A2.7]`; `Include Folder Keys in Catalog` / `Exclude Individual Addresses for Folder Assets` `[A4.0.0+]` | as marked | Time to `InitializeAsync` completion on the slowest target device + catalog file size |
| 11 | **Content Directories change the unload granularity**: "Content directories can unload individual assets when their reference count reaches zero, so releasing one asset doesn't depend on the others being released." But "Addressables doesn't keep a reference count for the content directory itself. It registers a content directory the first time you load an asset from it and keeps it registered for the lifetime of the Addressables system" | `[A3.x/4.x]`, `ENABLE_CONTENT_DIRECTORIES` gated at Unity `6000.6.0b1`+ per mirror asmdef | **Facts 2, 4 and 5 do not transfer.** Ask which content build system the project uses before repeating bundle-memory advice; and note the Profiler module has no data for these groups (§2.1) |
| 12 | `Resources.UnloadUnusedAssets()`: "An asset is deemed to be unused if it isn't reached after walking the whole game object hierarchy, including script components. Static variables are also examined." But "The script execution stack, however, is **not** examined so an asset referenced only from within the script stack will be unloaded". Addressables docs call it "a slow operation which can cause frame rate hitches" and say to use it on loading screens. `LoadSceneMode.Single` unloads the current scene **and calls it for you** | ScriptReference (unpinned) + Addressables docs `[A1.21]`/`[A2.3]` | CPU Timeline: an `UnloadUnusedAssets` sample correlated with the hitch |
| 13 | **Textures**: `Texture.isReadable` = "whether Unity stores an additional copy of this texture's pixel data in CPU-addressable memory"; default **`false` for imported texture assets**, `true` for script-created. Not needed for `Graphics.CopyTexture`/`Blit`. Runtime opt-out `Apply(…, makeNoLongerReadable)` | `[U2020+–6.x]` | Memory Profiler Unity Objects: Texture size ≈2× the expected GPU footprint |
| 14 | **Meshes**: read/write enabled keeps a full CPU copy in addition to the GPU one; required for script mesh edits, runtime `StaticBatchingUtility.Combine()`, `CanvasRenderer.SetMesh`, runtime NavMesh baking, convex MeshCollider with negative scaling, skewed/sheared MeshCollider transforms, non-default MeshCollider Cooking Options, Particle System Shape/Renderer without GPU instancing. Runtime opt-out `Mesh.UploadMeshData(markNoLongerReadable: true)` | `[U2020+–6.x]` | Mesh sizes ≈2× expected. (Texture defaults are non-readable on import, so meshes are the usual offender) |
| 15 | **Audio** Load Type is a memory/CPU dial with published multipliers: `Decompress On Load` → Vorbis ≈**10×** compressed size in memory, ADPCM ≈**3.5×**; `Compressed In Memory` costs **DSP CPU**; `Streaming` costs **Streaming CPU**, and "Streaming clips have an overhead of approximately **200KB**, even without loaded audio data". `Preload Audio Data` on by default; **`Load In Background` off by default** and enabling it "prevents stalls on the main thread" | `[U2022+–6.x]` | Memory Profiler AudioClip entries with near-identical ~200 KB baselines ⇒ hundreds of Streaming clips. Audio load stall in the CPU Timeline ⇒ `Load In Background` off — **a main-thread stall Addressables cannot fix** |
| 16 | **Shader residency and warm-up**: "When Unity loads a scene or a runtime resource, it loads all the compiled shader variants for the scene or resource into CPU memory" and "By default, Unity decompresses all the shader variants into another area of CPU memory". The stall is later and elsewhere: "the first time Unity needs to render geometry using a shader variant… there might be a visible stall when the graphics driver creates a GPU-specific shader variant for the first time", cached per variant afterwards | `[U2021.2+–6.x]` | Spike on the **first draw** of a new material that does not repeat on the second occurrence; GPU/driver time, not load time |
| 17 | **Prewarm is platform-dependent and never free.** DX11/OpenGL/GLES/WebGL: `Experimental.Rendering.ShaderWarmup`, `Shader.WarmupAllShaders()`, `ShaderVariantCollection.WarmUp()`, Preloaded shaders. DX12/Metal/Vulkan: "use the experimental `GraphicsStateCollection` API" (`BeginTrace`/`EndTrace`/`SendToEditor` → `.graphicsstate`, then `WarmUp`/`WarmUpProgressively`). `WarmupAllShaders`: "Prewarming a large number of shader variants can result in long load times and high memory usage"; on DX12/Vulkan/Metal it "can result in wasted work and GPU memory, and still leave visible stalls in your application". The manual is blunter about the whole first group: they "aren't recommended on Vulkan, DirectX 12, and Metal because they can create the wrong PSOs due to missing graphics states". **Documented contradiction to name rather than resolve:** the `Experimental.Rendering.ShaderWarmup` ScriptReference says it "Prewarms shaders in a way that is supported by all graphics APIs", which reads as the opposite of the manual's grouping — if a project's plan hinges on `ShaderWarmup` under Vulkan/Metal, treat it as an experiment to measure, not a documented guarantee | `[U6.x]` for `GraphicsStateCollection` (experimental) | Before/after: first-encounter frame time, load time, **and** graphics memory. Prewarming moves cost; it does not delete it. Never promise a Vulkan/Metal mobile title that `ShaderVariantCollection.WarmUp()` after `DownloadDependenciesAsync` removes first-use hitches — Unity's own docs say it may not |
| 18 | Mipmap streaming exists to "limit the size of textures in GPU memory", loading only the mip levels the current camera needs — a CPU-for-GPU trade | `[U2018.3+–6.x]` | GPU/texture memory before vs after. > Unverified: the list of unsupported renderers/texture types. Verify on the mipmap-streaming sub-pages for the project's Editor version before telling a team what is excluded |
| 19 | **Allocated vs Resident**: "Allocated Memory… might be in physical memory (in that case, it is called Resident) or swapped out"; Resident "indicates how much memory demand there is on the target device". "all Allocated Memory on the PS4, PS5, Nintendo Switch, and WebGL platforms is Resident Memory On Device". Android: ART may pre-allocate, so "allocated memory doesn't add to the application memory footprint and only the resident part of it needs to be considered" | `[U2022.2+]`, detail `[U2023.1+]` | On mobile OOM work, quote **Resident**. Quoting Allocated on Android overstates the problem |
| 20 | Graphics memory in a snapshot is an **estimate**: the Memory Profiler "can't determine if graphics memory is resident or not and instead lists it as Untracked in all table modes except for Allocated Memory". Untracked = "memory… which lacks reliable information on the source of the allocation… native plug-ins, OS libraries, or thread stacks" | `[MP1.1]` | Never claim "we saved X MB of GPU memory" from a snapshot alone |

**Scene activation is a memory-adjacent trap, not only a stall** — see §4, row *scene activation*.

### 3.1 The leak protocol (the only defensible "does it free?" test)

1. Reach a **known-quiet baseline** (main menu, target content released) in a **development player on the device**.
2. Memory Profiler → capture snapshot **A**.
3. Run the suspect flow **N times** (N ≥ 3; once is indistinguishable from caching).
4. Return to the *same* baseline, let a frame or two pass, capture snapshot **B**.
5. **Compare Snapshots** → **Unity Objects**, `Show Unchanged` **off** — off is the state that hides identical
   rows: "To display matching data in the displays, enable the **Show Unchanged** checkbox in the Unity Objects or
   All Of Memory tabs." Read the sign convention from the diff column: it shows "positive numbers if the value is
   bigger in (B) and negative ones if it is bigger in (A)".
6. Read the deltas: non-zero `AssetBundle` / `Texture2D` / `Mesh` / `Shader` counts after returning to baseline is
   a **retained-handle leak**, not noise. A delta only in Managed Heap / Untracked points at C# retention (static
   caches, closures, event subscriptions), not at handles.

Caveats to state alongside the result: "Taking snapshots in different sessions might not provide completely
accurate comparisons. For example, other executables running on your machine can indirectly change the total
memory use that this tab displays" (so capture A and B in one session), and Editor snapshots "always contain more
memory and have a different memory usage behavior than a Player does" `[MP1.1]`.
> Unverified: that both snapshots are held in memory simultaneously while comparing — the *Compare two snapshots*
> page makes no such statement. Do not cite it as a cost of the workflow; if it matters for a memory-tight
> machine, read the package's snapshot-capture page for the installed version.

Pair it with the two tools that see different leaks: **UniTask Tracker** finds *awaits that never completed*; the
**Addressables Profiler module** (or `ReferenceCount` on `[A4.0.0+]`) finds *handles that were never released*.
Neither is a substitute for the other. Ownership design: [asset-ownership.md](asset-ownership.md).

---

## 4. Main-thread stalls in an Addressables pipeline

### 4.1 Causes and their fingerprints

| Cause | What you see in a capture | Scope | Direction of fix |
|---|---|---|---|
| `WaitForCompletion()` | One enormous main-thread block containing loading markers. Do not send anyone to `AsyncOperationHandle.IsWaitingForCompletion` — it does not exist on Unity 2021.1+ builds or on 4.0+ ([addressables-runtime.md](addressables-runtime.md) §1). Documented: "**All active asset load operations are completed when `WaitForCompletion` is called on any asset load operation**" — one sync call pays for every in-flight load | `[A1.17+–4.x]`; **"WebGL doesn't support `WaitForCompletion`"**; documented deadlock with two successive scene loads "due to `SceneManager` attempting `UnloadUnusedAssets` synchronously"; "Don't call `WaitForCompletion` on an operation that's going to fetch and download a remote `AssetBundle`" | Remove from any path that can coincide with other loads; pre-warm and only ever sync on already-`Active` local content. Version bugs to check: Editor freeze `[A1.19.17]`, NRE at max-concurrent-requests = 1 `[A2.0.8]`, premature timeout `[A2.2.2]` |
| Sync access to an incomplete bundle load | Marker **`AssetBundle.asset/allAssets`** — "Unity called the `AssetBundleRequest.assets/allAssets` API while the AssetBundle loading was not complete… **This causes a stall on the main thread and waits for the loading operation to complete**" | `[U6.2` marker docs; long-standing`]` | This is the fingerprint of sync-over-async. Find the caller with Call Stacks |
| Main-thread **integration budget** | The Profiler marker `Application.Integrate Assets in Background` (named as such on the `backgroundLoadingPriority` page) pegged at the cap every frame | `Application.backgroundLoadingPriority` maps to a max main-thread integration time per frame: `Low` = 2 ms, `BelowNormal` = 4 ms, `Normal` = 10 ms, `High` = 50 ms. Default is `ThreadPriority.BelowNormal`, **but platforms override it — Universal Windows Platform defaults to `High`, consoles to `Normal`**, so "the cap is 4 ms" is a PC/mobile statement, not a universal one. And **"This setting has no effect in the Editor; it only applies in a built Player"** `[U6000.0` ScriptReference; behaviour long-standing`]` | Two readings: (a) a "long load" may be *throttled by design* — check this before touching bundle layout; (b) `High` converts a long load into visible hitches, so it is only correct behind a loading screen. Measure the **frame-time distribution** during the load, not average load time |
| GPU upload buffer resize | `AsyncUploadManager.AsyncBufferResized` / `AsyncBufferDelete` — "the internal buffer for uploading data to the GPU is resized because it's not big enough" | `QualitySettings.asyncUploadBufferSize` 2–2047 MB, auto-grows; `asyncUploadTimeSlice` 1–33 ms; keep `asyncUploadPersistentBuffer` enabled (disabling "might lead to memory fragmentation and further complications") `[U2019+–6.x]` | Size the buffer to the largest asset; tune the time slice differently for loading-screen vs in-gameplay streaming |
| Instantiate / activation spike | Instantiate + `Awake`/`Start` markers on the frame the load completed, **no** loading markers inside the spike | engine-wide | Stage instantiation across frames or pool; see [addressables-runtime.md](addressables-runtime.md) §4 and [async-patterns.md](async-patterns.md) |
| **Scene activation** blocking the queue | Other loads sit at `Queued`/`Loading` in the Addressables module while a scene sits at 90% | Addressables: `activateOnLoad = false` "**blocks the `AsyncOperation` queue, including the loading of any other Addressable assets**, until you activate the scene". Engine: with `allowSceneActivation = false`, "Unity stops `AsyncOperation.progress` at 0.9, and `AsyncOperation.isDone` remains false" and "**While `AsyncOperation.isDone` is false, the AsyncOperation queue is stalled**". Addressables passes `priority = 100` by default (mirror source); engine default is 0 | Activate promptly; gate gameplay with your own state machine instead of holding the activation flag for a "Press any key" prompt |
| Audio clip load | Stall inside audio load during an otherwise-async flow | `Load In Background` is **off by default** (fact 15) | Enable it; accept deferred play semantics |
| `Resources.UnloadUnusedAssets` | An `UnloadUnusedAssets` sample on the hitch frame | fact 12 | Loading screens only; otherwise fix refcount ownership |
| Shader first use | Spike on the first draw of a new material, gone on the second | fact 16 | Prewarm as a **measured experiment** (fact 17) |
| `GetDownloadSizeAsync` on `[A≤2.6]` | Hitch on the download-confirm screen, before any bytes move | "Changed `GetDownloadSizeAsync` to actually use an AsyncOperation and run the calculation as part of a coroutine" `[A2.7.0]`, mirror CHANGELOG | Upgrade, or move the call behind a screen where a hitch is invisible |
| GC | `GC.Collect` sample on the spike frame | — | If there is no `GC.Collect` on that frame, GC did not cause it. Say so |

### 4.2 Reading allocations honestly

- **Read `GC.Alloc` as bytes, not milliseconds.** What the manual states is what the sample *is*: in the Timeline
  view "`GC.Alloc` samples appear colored in red-magenta, and represent the size of the allocation". An argument
  that cites ms on `GC.Alloc` is arguing from a field that does not mean what the arguer thinks.
  > Unverified: the widely repeated claim that Unity "assigns a small, artificial sample duration to GC.Alloc
  > markers solely to ensure they are visible in the Profiler views". No Unity manual page carrying that sentence
  > was read in this pass; it circulates as a Unity blog quote. Do not attribute it to Unity documentation —
  > the bytes-not-ms rule above stands on its own.
- Why the Memory module's `GC allocated in frame` can exceed what you add up in the CPU module's Hierarchy: "The
  `GC.Alloc` statistic includes allocations made across all threads and also within Editor only samples, or as
  part of the `EditorLoop`. The Hierarchy view only displays one thread at a time and hides the allocations made
  in Editor only samples by default." Cross-check both, on device, before claiming zero allocations.
- Attribute allocations with **Call Stacks**, not Deep Profile.
- **"UniTask allocates" from an Editor capture is not evidence.** "C# Compiler generates AsyncStateMachine as
  class on Debug build and as struct on Release build" (UniTask README) `[UT2.x]`. Re-measure with **Code
  Optimization = Release** (`[U2020.1+]`, editor footer / `Compilation.CodeOptimization`) or on a release player.
- Turn **UniTask Tracker StackTrace off** before any timing capture ("Performance impact: high").

### 4.3 Instrumenting the pipeline instead of deep-profiling it

Name the stages so the capture attributes cost to a stage rather than to a method. Stage definitions (download /
load bundle / load asset / instantiate / warm-up) are in [addressables-runtime.md](addressables-runtime.md) §7.

```csharp
// Full harness: ../templates/LoadStageProbe.cs
using System.Threading;
using Cysharp.Threading.Tasks;
using Stopwatch = System.Diagnostics.Stopwatch;   // alias: `using System.Diagnostics` would make `Debug` ambiguous
using Unity.Profiling;                        // ProfilerMarker
using UnityEngine;
using UnityEngine.AddressableAssets;

static readonly ProfilerMarker k_Instantiate = new ProfilerMarker("Boot/Instantiate");

// Ownership: the download handle is owned and released here. The prefab handle is handed to
// `scope` BEFORE the first await on it, so the scope releases it however this method exits and it
// outlives every instance (asset-ownership.md §6). The caller owns the returned GameObject.
// Measurement: a stage that contains an await is timed with a wall clock; ProfilerMarker is used
// only for the segment with no await inside it.
async UniTask<GameObject> SpawnMeasuredAsync(string key, IAssetScope scope, StageTimes times,
                                             CancellationToken ct)
{
    ct.ThrowIfCancellationRequested();
    var dl = Addressables.DownloadDependenciesAsync(key, autoReleaseHandle: false);
    long t0 = Stopwatch.GetTimestamp();
    try     { await dl.ToUniTask().AttachExternalCancellation(ct); }   // owned-preempt: stops the wait,
    finally                                                            // not the transfer
    {
        times.Add("Boot/DownloadDeps", Stopwatch.GetTimestamp() - t0);
        if (dl.IsValid()) Addressables.Release(dl);                    // success, failure and cancel
    }

    var h = Addressables.LoadAssetAsync<GameObject>(key);
    scope.Track(h);                                                    // owner assigned before any await
    t0 = Stopwatch.GetTimestamp();
    GameObject prefab;
    try     { prefab = await h.ToUniTask(); }                          // land-then-check
    catch   { scope.Release(h); throw; }
    finally { times.Add("Boot/LoadAsset", Stopwatch.GetTimestamp() - t0); }
    ct.ThrowIfCancellationRequested();

    using (k_Instantiate.Auto())                                       // synchronous: Begin and End in one frame
        return Object.Instantiate(prefab);                             // the instantiate spike gets its own marker
}
```

**Do not wrap an awaited span in a `ProfilerMarker`** — `using (marker.Auto()) await …;` is the obvious way to
write the above and it is unsupported: "Any async `await` and any `yield` calls within an area marked up with
`ProfilerMarker`'s aren't supported and log an error message in the Console, even if you use `Auto`"
(Unity Manual, *Adding profiler markers to your code*). The sample would have to stay open across frames, and
`Begin`/`End` must pair inside one. So the split is: wall-clock timing (`Stopwatch`, accumulated per stage —
`StageTimes` above is any `name → ticks` accumulator; the template's `LoadStageProbe.Stage`) for the stages you
await, and markers for the synchronous work you own (`Object.Instantiate`, a warm-up chunk — the template's
`LoadStageProbe.Sync`).

What this buys: stage attribution without Deep Profile. The awaited stages need no marker of your own in the
capture, because in the CPU **Timeline** the engine's own work (`Application.Integrate Assets in Background`,
`AsyncUploadManager.*`, worker-thread decompression) is already there by name; the stage times tell you which
frames to read. So "the load took 6 s" becomes "download 4.1 s, asset load 1.2 s of which integration was capped
every frame, instantiate 0.7 s". Time the loading screen as one outer wall-clock stage too, so the stage times
are checkable against a total.

CI gate, no window and no human (development builds only):

```csharp
// Guard is mandatory: AsyncReadManagerMetrics "is only available in development builds".
#if ENABLE_PROFILER && UNITY_2020_2_OR_NEWER
using Unity.IO.LowLevel.Unsafe;                  // namespace verified on the ScriptReference page
AsyncReadManagerMetrics.StartCollectingMetrics();
await RunScriptedFlowAsync(ct);                                  // the flow whose IO you are gating
var summary = AsyncReadManagerMetrics.GetCurrentSummaryMetrics(AsyncReadManagerMetrics.Flags.None); // Flags.ClearOnRead to reset counters after reading; then assert bytes read / read count
AsyncReadManagerMetrics.StopCollectingMetrics();
#endif
```

Other automatable gates: the Addressables `ProfilerCategory.Loading` counters (`Asset Bundles`, `Assets`,
`Scenes`, `Catalogs`) sampled at defined checkpoints — a checkpoint where `Asset Bundles` should be 0 and is not
is a leak, detectable without opening a window `[A1.21.8+]`; `handle.ReferenceCount == 0` asserted at scope
teardown `[A4.0.0+]`; and `buildlayout.json` diffed build-over-build for bundle count / size / duplicated-asset
count ([bundle-packing.md](bundle-packing.md) §6).

---

## 5. The concurrency measurement kit

### 5.1 Which bound is binding

Classify **before** recommending any concurrency change. Composition (bounded fan-out, ordering, cancellation) is
[async-patterns.md](async-patterns.md) §2 — this table only decides which knob is even relevant.

| Bound | Confirming evidence | Refuting evidence | Knob it implies |
|---|---|---|---|
| **Network / download** | Addressables module: bundles in `Queued`/`Downloading` with `Source = Download`; `GetDownloadStatus()` bytes/sec well below measured link speed with ~3 requests in flight; CDN log shows few concurrent connections | All bundles `Source = Local` or `Cache` | `MaxConcurrentWebRequests` — "The maximum number of concurrent web requests. This value will be clamped from 1 to 1024" (API page); **default set to 3 at `[A1.20.0]`** (2022-04-20), mirror CHANGELOG "Set default max concurrent Web requests value to 3."; Unity's settings reference: "**2 to 4 concurrent downloads are recommended to reach the best download speeds.**" Before that boundary the default was `m_maxConcurrentWebRequests = 500`, source-verified at mirror tags 1.18.19 and 1.19.19 ([bundle-packing.md](bundle-packing.md) §7 owns both values). Read the field in the project's `AddressableAssetSettings` asset rather than assuming either default. Plus download ordering |
| **Disk IO** | File Access module: read bandwidth (MBps) plateaued, per-file access time rising, **Reads in Flight > 1** | Read bandwidth far below device capability with Reads in Flight = 1 and idle gaps ⇒ you are latency-bound, not IO-bound | Fan-out degree; bundle layout; compression choice. Note **local loads bypass the web-request queue entirely** (`AssetBundle.LoadFromFileAsync` unless *Use UnityWebRequest for Local Asset Bundles* is on, mirror source) — `MaxConcurrentWebRequests` gives **zero** protection against a `WhenAll` of 200 local loads |
| **CPU decompression** | CPU **Timeline**: worker threads busy through the load while the main thread idles. Hierarchy view will not show this | Worker threads idle | Compression format, bundle sizes. `UniTask.WhenAll` adds **no** parallelism here: "Most UniTask methods run on a single thread (PlayerLoop), with only `UniTask.Run` … and `UniTask.SwitchToThreadPool` running on a thread pool" `[UT2.x]` |
| **Main-thread integration** | `Application.Integrate Assets in Background` pegged at the `backgroundLoadingPriority` cap every frame while read bandwidth is well under device capability | Integration time comfortably under the cap | `backgroundLoadingPriority` (behind a loading screen only), `asyncUploadTimeSlice`. **Extra concurrency adds nothing here** — `WhenAll` cannot make the integration budget bigger |
| **Peak memory** | Memory Profiler peak ≫ steady state for the same flow | Peak ≈ steady state | Reduce breadth, or fix bundle granularity. Peak scales with breadth × bundle-level dependency fan-out (facts 1–4) |
| **Platform (Web)** | Web/WebGL: no thread pool, `WaitForCompletion` unsupported, GC "only runs at the end of each program frame" so per-frame transient allocations pile up; heap is "a contiguous block of allocated memory" (resizable up to **4 GB** per `[U6.x]` docs; older docs state 2 GB) and "can cause your application to crash if the browser fails to allocate a contiguous memory block" | non-Web platform | Lower breadth, smaller bundles, avoid LZMA. AssetBundles help: they "are downloaded directly into the Unity heap, so these don't result in extra allocation by the browser" |
| **Version hazard, not a bound** | Quote the changelog lines, not a paraphrase. `[A2.10.0]` (2026-03-05): "Fixed an issue where Errors are thrown and Editor Crashes when downloading an Asset Bundle from `LoadAssetAsync` and from `DownloadDependenciesAsync` at the same time" — so on `[A≤2.9.x]` that overlap is a known defect, and note the reported symptom is *Editor* crashes. `[A2.3.1]` (2024-09-24): "Fixed a memory leak where asset bundles would not get unloaded when a scene was unloaded before completing load" — i.e. the trigger is *unload-before-load-completes*, which cancellation-shaped teardown reaches, but the changelog does not say "cancel". `[A2.7.6]`: "Fixed a leak when releasing an `InstanceOperation` if it was pooled" | resolved version above those lines | Ask for the version **before** diagnosing the code |

**Reads in Flight is the load-bearing counter** in every concurrency argument, because it is the *achieved*
concurrency, not the requested one. Wall-clock growing while Reads in Flight stays flat is proof that breadth is
buying queueing, not throughput.

### 5.2 Peak memory, parallel vs sequential

The measurement that decides the composition question. Run both arms in one session, on device, development
player, **Use Existing Build**, same content build, clean install:

1. Instrument the flow with one `ProfilerMarker` per stage (§4.3) so both arms are comparable.
2. Arm A: sequential. Arm B: bounded fan-out at the degree under discussion ([async-patterns.md](async-patterns.md) §2.3).
3. For each arm record four numbers: **time-to-first-playable** (not time-to-all-loaded), **peak** resident memory
   during the flow, **steady-state** resident memory after it settles, and the frame-time distribution (worst 1%).
4. Peak evidence: Memory Profiler snapshot captured at the moment the marker set says residency is widest, plus
   the Memory module's Total Used / Texture / Mesh counters sampled continuously as a cheap continuous proxy.
5. Report **per quantity**, not overall. Unity states the underlying asymmetry itself: "Fewer, larger AssetBundles
   can minimize the total memory usage of AssetBundles. However, using many small AssetBundles can minimize the
   peak memory usage." Sequential legitimately wins on peak while losing on wall clock — that is a project
   decision, not a defect.

If the two arms differ by less than the run-to-run variance of three repeats, report **no measurable difference**
and keep the simpler code.

### 5.3 Sampling download throughput

`GetDownloadStatus()` returns `DownloadedBytes` / `TotalBytes` / `Percent` for "the operation and all of its
dependencies" `[A1.14.2+]`. Sampling it on a fixed cadence turns it into bytes/sec, which is what separates "slow
link" from "queued behind two other bundles".

```csharp
// Ownership: the caller passes a handle it owns; this probe only observes and never releases. The
// owner must not release while the loop runs — touching a released handle throws. Diagnostic only:
// the per-second Debug.Log allocates, so strip it before any GC measurement.
async UniTask LogThroughputAsync(AsyncOperationHandle h, CancellationToken ct)
{
    var lastBytes = 0L;
    while (!h.IsDone)
    {
        await UniTask.Delay(1000, DelayType.UnscaledDeltaTime, cancellationToken: ct);
        var s = h.GetDownloadStatus();                        // struct: DownloadedBytes/TotalBytes/Percent
        Debug.Log($"{(s.DownloadedBytes - lastBytes) / 1024} KiB/s  {s.Percent:P0} of {s.TotalBytes}B");
        lastBytes = s.DownloadedBytes;
    }
}
```

> Unverified: whether already-cached bundles are excluded from these counts. The `[A1.14.2]` changelog says
> "Cached AssetBundles will not be included in the count and if everything is cached, the values in the struct
> will be zero", but the current `DownloadStatus` API page does not repeat it. Verify against the API page for the
> project's version before driving a progress bar or a throughput calculation from it.

---

## 6. Symptom playbook

Routing table first; the blocks below carry the confirm/refute logic.

| Symptom | First measurement | Detail |
|---|---|---|
| Slow first launch / slow level load | CPU Timeline + File Access + Addressables module, on device | §6.1 |
| Slow scene enter specifically | Addressables module status timeline + scene activation flags | §6.2 |
| Mid-game hitches | CPU Timeline with Call Stacks, frame-time capture | §6.3 |
| OOM / background kill | Memory Profiler snapshot + Compare Snapshots (Resident) | §6.4 |
| Huge initial download | `GetDownloadSizeAsync` per key + Build Report Summary | §6.5 |
| Huge patch | Two Build Layout Reports across the change | §6.6 |
| Duplicated memory | Build Report Duplicated Assets + Memory Profiler Unity Objects | §6.7 |
| Asset loads that never free | The leak protocol (§3.1) | §6.8 |

### 6.1 Slow first launch / slow level load

**Candidates**: download-bound; IO-bound; decompression-bound; integration-bound (possibly throttled by design); catalog load; whole-bundle preload (`All Packed Assets and Dependencies`); asset *content* (texture sizes, Decompress-On-Load audio).
**Measure**: `Application.Integrate Assets in Background` per frame vs the `backgroundLoadingPriority` cap; File Access bandwidth / access time / Reads in Flight; Asset Loading bytes by Texture/Mesh/Audio; Addressables module `Status` timeline and `Source`; `AsyncReadManagerMetrics` for the device number.
**Confirms**: integration-bound = pegged at the cap every frame while read bandwidth is well below device capability. IO-bound = bandwidth saturated, Reads in Flight > 1, integration under the cap. Download-bound = `Queued`/`Downloading` with `Source = Download` and throughput below link speed.
**Refutes "bundle layout is the problem"**: all bundles `Source = Local` and read bandwidth saturated ⇒ repacking will not help; asset content will.
**Fix order the evidence licenses**: content (compression/import settings) → integration budget behind the loading screen → fan-out degree → bundle layout ([bundle-packing.md](bundle-packing.md)).

### 6.2 Slow scene enter

**Candidates**: `activateOnLoad = false` held open (queue stalled, §4); `LoadSceneMode.Single` triggering `UnloadUnusedAssets`; asset churn on the transition (fact 5); `WaitForCompletion` on the second successive scene (documented deadlock); the scene bundle dragging its whole implicit set.
**Measure**: Addressables module — are other bundles stuck at `Queued` while the scene sits at 90%? CPU Timeline for `UnloadUnusedAssets` and sync blocks; module status transitions across the transition frames.
**Confirms churn**: a bundle going `Active → Released → Loading` within a few frames, plus the same file re-read in File Access. **Refutes churn**: shared bundles stay `Active` across the transition.
**Fix to try**: overlap scope lifetimes so shared-dependency refcounts never reach zero, or pin shared bundles at a longer-lived scope ([asset-ownership.md](asset-ownership.md)); activate scenes promptly.

### 6.3 Mid-game hitches

**Candidates**: sync-over-async; instantiate/activation spike; shader first use; upload buffer resize; `UnloadUnusedAssets`; GC; `backgroundLoadingPriority = High` during gameplay; audio `Load In Background` off.
**Measure**: CPU **Timeline** with **Call Stacks** on, on device, plus a frame-time capture and the Addressables module for the same frame range.
**Confirms**: sync-over-async = `AssetBundle.asset/allAssets` marker or one long block containing loading markers. Shader first use = spike on the first draw of a new material/variant that does not repeat; a prewarm experiment changes it — and on DX12/Metal/Vulkan it *may not*, which is information, not failure. Instantiate/activation = the spike sits inside instantiate/`Awake` markers with **no** loading markers.
**Refutes GC**: no `GC.Collect` sample on that frame.
**Fix to try**: match the fix to the confirmed cause only — these causes have different fixes, and guessing between them is how a "fix" ships with no effect.

### 6.4 OOM / background kill

**Candidates**: handle leak; over-coarse bundles (resident assets nobody requested); bundle-level dependency fan-out; duplicated dependencies; CPU-side duplicate copies (`isReadable`); audio load types; concurrency breadth raising peak; managed-side retention.
**Measure**: the leak protocol (§3.1); Memory Profiler All Of Memory **Allocated vs Resident**; Unity Objects by type; Addressables module `Handles`, `Released`-but-resident rows, `Assets not loaded`; Build Report Duplicated Assets; Memory module counters sampled continuously.
**Confirms**: handle leak = same-baseline diff shows non-zero `AssetBundle`/asset deltas with `Show Unchanged` off, module shows `Handles > 0` for content nothing uses, or `ReferenceCount` non-zero at teardown `[A4.0.0+]`. Bundle granularity = resident bundles with a long `Assets not loaded` list. CPU-side duplicates = Mesh/Texture ≈2× the expected GPU footprint → check `isReadable`.
**Refutes "Addressables is leaking"**: the delta is in Managed Heap / Untracked rather than native Unity objects ⇒ static caches, closures, event subscriptions. Graphics memory is estimated and Untracked (fact 20).
**Fix to try**: ownership first ([asset-ownership.md](asset-ownership.md)), granularity second ([bundle-packing.md](bundle-packing.md)), import settings third.

### 6.5 Huge initial download

**Candidates**: duplication; over-coarse packing; on-demand content shipped as must-have-first; uncompressed remote groups.
**Measure**: `GetDownloadSizeAsync` per key to find which keys dominate; Build Report Summary (bundle count, total size); Duplicated Assets; bundle-level dependency fan-out.
**Confirms**: duplication = the duplicated-asset list accounts for a material share of the size. Over-coarse packing = a small requested key resolves to a large bundle (Explore tab shows the bundle's full contents).
**Refutes "compression is the memory problem"** (fact 6) — but compression *is* the download lever: LZMA remote.
**Fix to try**: extract shared dependencies, then split by download priority; delivery split in [remote-content.md](remote-content.md).

### 6.6 Huge patch

**Candidates**: volatility mixing (immutable content in the same bundle as live-event content); a shared bundle re-hashing and re-hashing its dependents; `Unique Bundle IDs`; naming-mode churn.
**Measure**: Build Layout Report of build **N** vs **N+1** across a representative content change — which bundle hashes moved; CDN logs for what clients actually fetched.
**Confirms volatility mixing**: a bundle whose content mostly did not change shows a new hash.
**Fix to try**: volatility split and the restriction audit in [content-update.md](content-update.md). This is the archetypal A/B rebuild comparison: change packing → rebuild → diff the two reports → *only then* claim an improvement.

### 6.7 Duplicated memory

**Candidates**: a non-Addressable asset copied into several bundles; sprite-atlas duplication; sub-object references pulling whole parents.
**Measure**: Build Report Duplicated Assets **and** Memory Profiler Unity Objects (the same asset name twice). One artifact alone is weaker — the report proves build-time duplication, the snapshot proves you paid for it at runtime.
**Fix to try**: [bundle-packing.md](bundle-packing.md) §4. Duplication is sometimes correct (mutually exclusive cohorts); say which case this is.

### 6.8 Asset loads that never free

**Candidates**: handle dropped and asset cached (fact 3 — a dangling-reference bug, not only a leak); static handle dictionary with no eviction; cancellation paths with no release owner; `Released` misread as freed; version leaks (`[A≤2.3.0]` bundles not unloaded when a scene is unloaded before its load completes, `[A≤2.7.5]` pooled `InstanceOperation` leak); on `[A3.x/4.x]` content directories the directory itself stays registered "for the lifetime of the Addressables system" (fact 11).
**Measure**: leak protocol (§3.1); Addressables module `Handles` / `s:Released` queries; `ReferenceCount` asserted at teardown `[A4.0.0+]`; UniTask Tracker for awaits that never completed.
**Refutes "leak"**: the bundle row's `Handles` reaches 0 and the objects disappear on the next unload — then the finding is churn risk, not a leak.
**Fix to try**: ownership model ([asset-ownership.md](asset-ownership.md)); version upgrade where the leak is a known fixed bug.

---

## 7. Editor vs device, and the minimum evidence bar

**Why Editor numbers mislead** — quote these, do not paraphrase them into a vibe:

- "Play mode runs in the same process as the Editor, so you can't fully isolate your application's CPU, GPU, and memory usage from the Unity Editor's usage, which skews the resulting profiling data"; the recommendation is to "always profile your application on a target device, and only profile in the Editor to quickly iterate over issues you have already identified on a device." `[U2021+–6.x]`
- Memory module Objects Stats "aren't available in release players" `[U2022.x–6.x]` — a large part of "the Editor said 900 MB, the device said 400 MB".
- Editor snapshots "always contain more memory and have a different memory usage behavior than a Player does, even if it runs on the same platform as the Editor"; Editor capture is "only recommended for faster iteration flows while optimizing, whereas the final result of optimization work should always be checked by analyzing the usage of a Player build" `[MP1.1]`.
- `Application.backgroundLoadingPriority` "has no effect in the Editor; it only applies in a built Player" — so integration throttling, one of the top load-time factors, is *invisible* in Editor captures.
- Async state machines are classes in Debug and structs in Release `[UT2.x]`, so Editor/development `GC.Alloc` captures overstate await allocation.

**Play Mode Script.** Any memory, refcount or bundle conclusion requires **Use Existing Build** with a *fresh*
content build. "Use Asset Database (Fastest)" creates no bundles, so bundle overhead, dependency bloat, TypeTrees
and unload-destroys-assets are all structurally unreproducible — and the Addressables Profiler module refuses to
work there at all. How many modes exist is version-scoped: **three on `[A1.x]`, two on `[A2.x+]`** — Simulate
Groups (`BuildScriptVirtualMode`) is 1.x-only, so on 2.x+ there is no middle tier and the conclusion has to be
drawn under **Use Existing Build**. Details per mode: [addressables-runtime.md](addressables-runtime.md) §8.

**Development vs release build.** A development build is the *only* place `ENABLE_PROFILER`-gated data exists
(Addressables Profiler runtime, `AsyncReadManagerMetrics`), and it differs from release in code optimization,
stripping and profiler overhead. So: locate and quantify in a development build on device; **sanity-check the
final absolute number in the release build** with whatever coarse signal you have (OS-level memory, frame-time
telemetry). Do not report a development-build absolute as the shipped number.

**Minimum evidence bar for a performance claim in a review:**

| Claim | Minimum evidence |
|---|---|
| "This is faster / cheaper" | Two captures (before/after) on the **same device**, same build type, same play mode, same content build, ≥3 repeats, with the run-to-run spread reported |
| "This is a leak" | The §3.1 protocol: same-session A/B snapshots around a return to the *same* baseline, N ≥ 3 cycles, `Show Unchanged` off |
| "Peak memory improves" | Peak **and** steady-state resident, on device, both arms, plus what happened to time-to-first-playable |
| "The stall is X" | A device CPU Timeline capture with the marker/sample named, and the refuting check that did not fire |
| "Download/patch shrinks" | Build Report(s) on both sides + the runtime download-size call or CDN logs |
| "Allocation-free" | Release-code-optimization or release-player capture, bytes not ms, both the CPU `GC.Alloc` and the Memory module's GC-allocated-in-frame |
| Any absolute MB/ms figure | The device, OS, build type, play mode, and content-build identity next to the number. A number without those five is not a measurement |

---

## 8. Review questions when no measurement exists

Ask for the smallest artifact that can change your answer, and say what each possible result would mean — that is
what makes the request worth the user's time.

1. **Versions**: Unity, Addressables (resolved from `packages-lock.json`), UniTask, target platform(s)? Half the
   tool inventory is version-gated ([sources.md](sources.md) §3).
2. **Which capture, on which device?** Editor Play mode, development player on device, or release build? On which
   device model and OS version — the slowest supported one, or a dev machine?
3. **Which Play Mode Script produced it?** If "Use Asset Database (Fastest)", every memory and refcount
   conclusion drawn from it is void.
4. **Clean install or warm cache?** A remote-content measurement on a warm bundle cache measures nothing about
   first-run. Say which one you need: first-launch numbers require a clean install (and, for cache questions, a
   cleared bundle cache).
5. **Is `Debug Build Layout` enabled on the machine that builds release content**, and does
   `Library/com.unity.addressables/buildReports` survive CI as an archived artifact? Without it there is no
   Addressables Profiler data and no build-layout evidence.
6. **Which frame(s)?** For a hitch: the frame index and whether Call Stacks was on. For a load: the frame range
   covering the whole load, not a screenshot of one frame.
7. **What is the budget?** A peak-memory finding needs the device's memory budget to be a finding at all; a
   frame-time finding needs the target frame rate and whether the worst 1% or the average is the KPI.
8. **What changed?** For a regression: the last known-good build/commit, so a two-sided comparison exists.
9. **Which content build system** — AssetBundles, or Content Directories `[A3.x/4.x]`, Unity `6000.6.0b1`+? Facts
   2, 4 and 5 and the whole Profiler-module path differ (fact 11).
10. **Was `Send Profiler Events` the instruction someone followed?** If yes, and the project is `[A2.x+]`, they
    were chasing a setting their package does not have (§2.3) — re-run the capture with the correct gate before
    concluding anything about the data they collected.

If none of it exists yet, the deliverable is: *the mechanism-level statement, labelled as such* + *the single
capture to take next* + *what each outcome would mean*. Not a recommendation.

---

## 9. Detection recipes

**Editor locations.** Profiler modules dropdown → **Asset Loading**, **File Access**, **Addressable Assets**.
`Edit > Preferences > Addressables` → **Debug Build Layout** (macOS: `Unity > Settings`).
`Window > Asset Management > Addressables > Addressables Report` (renamed **Report** in Addressables 4.2.0). `Window > UniTask Tracker`. Code Optimization
toggle: Editor footer `[U2020.1+]`. Memory Profiler: install `com.unity.memoryprofiler` `[MP1.1`, min `U2022.3]`
— > Unverified: its exact menu path; read the package manual's index page for the installed version.
`AddressableAssetSettings` → Diagnostics: `[A1.x]` has Send Profiler Events (source-verified present at 1.21.21 and
1.29.0, absent from 2.0.8 onward); on `[A2.x+]` only **Log Runtime Exceptions** exists. Note the `[A1.21]` doc table
omits Send Profiler Events even though the setting is still there — trust the source, not that table.

**Greps that surface measurement-relevant code** (ripgrep; `Select-String` in PowerShell):

```bash
# Sync-over-async and the stall causes from §4
rg -n 'WaitForCompletion\(' --glob '*.cs' Assets
rg -n 'IsWaitingForCompletion' --glob '*.cs' Assets   # hits = stale code: not a member on [U2021.1+] / [A4.0+]
rg -n 'Resources\.UnloadUnusedAssets|UnloadSceneAsync|LoadSceneMode\.Single' --glob '*.cs' Assets
rg -n 'activateOnLoad|allowSceneActivation' --glob '*.cs' Assets
rg -n 'backgroundLoadingPriority|asyncUploadTimeSlice|asyncUploadBufferSize|asyncUploadPersistentBuffer' \
   --glob '*.cs' Assets                       # who set these, where, and is it reverted after the load screen?
rg -n 'WarmupAllShaders|ShaderVariantCollection|GraphicsStateCollection|ShaderWarmup' --glob '*.cs' Assets

# Diagnostics that should exist and often do not
rg -n 'ResourceManager\.ExceptionHandler' --glob '*.cs' Assets      # zero hits = failures are only in the log
rg -n 'ReferenceCount' --glob '*.cs' Assets                         # [A4.0.0+] leak asserts; compile-fails below
rg -n 'GetDownloadStatus|GetDownloadSizeAsync' --glob '*.cs' Assets  # progress/throughput evidence at runtime
rg -n 'ProfilerMarker|ProfilerCounterValue|AsyncReadManagerMetrics' --glob '*.cs' Assets

# Profiler-only code that must be guarded out of release builds
rg -n -B2 'AsyncReadManagerMetrics|Profiler\.' --glob '*.cs' Assets | rg -n 'ENABLE_PROFILER|DEVELOPMENT_BUILD'

# Stale 1.x profiling advice living in the repo's own docs/scripts
rg -n -i 'send profiler events|event viewer' --glob '!Library/**' .
```

**Artifact existence checks** (run before asking the team anything):

```bash
ls Library/com.unity.addressables/                      # buildlayout / buildlayout.json present?
ls Library/com.unity.addressables/buildReports/         # one file per build; empty => no Profiler-module data
```

`[Addressables 4.2.0+]` the Profiler module's data is a separate `buildlayout_<timestamp>.profiler` file next to
each layout in that folder — "Keep both files together, unrenamed, to use them with the Addressables Profiler"
(4.2.0 changelog). A CI step that archives only the `.json` silently loses Profiler-module attribution.

---

## 10. Unverified in this file

- **Per-bundle overhead in bytes.** Unity enumerates the structures (fact 7) but publishes **no total per-bundle
  byte figure**. > Unverified: any "each bundle costs ~X KB" number. Measure across two builds with different
  bundle counts; never quote a figure.
- **`AssetBundle.memoryBudgetKB` default and its measured effect.** > Unverified: read the ScriptReference page
  for the project's Editor version before recommending a change.
- **`ModelImporter.isReadable` default for imported models.** The ScriptReference page does not state it.
  > Unverified: check the importer settings in the project rather than asserting a default.
- **Mipmap streaming exclusions** (which renderers/texture types are unsupported). > Unverified: read the
  mipmap-streaming sub-pages for the project's Editor version; do not list exclusions from memory.
- ~~`AsyncReadManagerMetrics` namespace~~ — **resolved**: `Unity.IO.LowLevel.Unsafe`, per the ScriptReference page,
  which also states the class "is only available in development builds and the Editor".
- **The artificial-duration wording for `GC.Alloc` samples** (§4.2). > Unverified against any Unity manual page;
  read as a blog-sourced claim. The citable statement is only that Timeline `GC.Alloc` samples "represent the size
  of the allocation".
- **Whether both snapshots are resident simultaneously during Compare Snapshots** (§3.1). > Unverified.
- **`UnityEngine.Caching` members that report on-device cache size.** > Unverified: verify on the `Caching`
  ScriptReference page before promising a runtime storage measurement. Only `Caching.compressionEnabled`
  (`public static bool`, default `true`, LZ4, "affects only further downloads") was verified.
- **Whether cached bundles are excluded from `DownloadStatus` counts** — changelog-sourced only (§5.3).
- **Profiler overhead percentages** for the Addressables module, Call Stacks mode, or `AsyncReadManagerMetrics`.
  Unity gives qualitative statements only ("low", "high", "resource-intensive"). > Unverified: do not quantify.
- **Deep Profiling scripting-backend limits** (Mono vs IL2CPP). Documented overhead and memory risk only.
  > Unverified.
- **Decompression worker-thread counts** used for LZ4/LZMA bundle loads. > Unverified: observe them in the CPU
  Timeline rather than asserting a number.
- **`Shader.maximumChunksOverride` / compressed shader-variant chunk behaviour.** > Unverified: no page
  documenting its semantics was read; do not assert.
- **Community claim that the WebGL IndexedDB bundle cache is fully resident in the Unity heap from startup.**
  Unity's caching page documents the Cache-API/IndexedDB mechanism and platform-dependent limits but makes no
  residency claim. > Unverified `[community, lower confidence]`: do not present as official.

Cross-references: evidence-artifact routing and version probe [sources.md](sources.md) · async primitive mechanics
[unitask.md](unitask.md) · concurrency composition [async-patterns.md](async-patterns.md) · handle/refcount
semantics [addressables-runtime.md](addressables-runtime.md) · ownership and leases
[asset-ownership.md](asset-ownership.md) · build-time topology and report fields
[bundle-packing.md](bundle-packing.md) · CDN, cache and profiles [remote-content.md](remote-content.md) · patch
engineering [content-update.md](content-update.md) · symptom-first triage [pitfalls.md](pitfalls.md) · review
output template [review-checklist.md](review-checklist.md).
