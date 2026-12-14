# sources.md — where truth comes from, and how to check it

**Read this when** you are about to assert anything version-sensitive (an API signature, a default value, a
setting name, a behavioural claim), when you need to construct a documentation URL for the project's *actual*
package version, when you must decide whether a source is authoritative enough to base a recommendation on,
or when you need to say "I don't know" in a form the team can act on. Run the **version probe** (§3) before the
first version-scoped sentence you write about a project. Everything else in this skill assumes the probe ran.

This file owns *epistemics only*: source ranking, URL construction, version detection, verification protocol,
evidence-artifact routing. Behaviour lives in the sibling files.

## Contents
- [1. Source priority ladder](#1-source-priority-ladder)
- [2. Canonical URLs and URL patterns](#2-canonical-urls-and-url-patterns)
- [3. Version probe procedure (run before version-sensitive claims)](#3-version-probe-procedure-run-before-version-sensitive-claims)
- [4. Claim-verification protocol](#4-claim-verification-protocol)
- [5. Evidence artifacts: which artifact answers which question](#5-evidence-artifacts-which-artifact-answers-which-question)
- [6. Known version fault lines](#6-known-version-fault-lines)
- [7. Review questions: source and version hygiene](#7-review-questions-source-and-version-hygiene)

---

## 1. Source priority ladder

| Tier | Source | Use it for | Confidence rules |
|---|---|---|---|
| 1 | Unity official docs — Addressables **package** docs (`docs.unity3d.com/Packages/com.unity.addressables@<M.m>/…`), pinned to the project's minor line | Documented API surface, documented behaviour, setting names, workflow steps, changelog entries | Highest. Cite the **version-pinned** URL, never `@latest`. |
| 2 | `Unity-Technologies/Addressables-Sample` | Officially sanctioned usage patterns (AssetReference, ComponentReference/`ReleaseInstance`, scene bootstrap, PAD/ODR, custom analyze rule) | Official but *illustrative*, not normative. Only quote files you actually fetched — the repo has no content-update/remote-catalog/CDN sample, so it cannot support claims in those areas. |
| 3 | `Cysharp/UniTask` — repo source, README, releases, CHANGELOG, issues | All UniTask behaviour, including the Addressables integration file | Source and README are authoritative for UniTask. **Issues are evidence of a report, not of behaviour**, unless a maintainer statement is quoted. |
| 4 | Unity official **Manual** / ScriptReference (AssetBundle, memory, build pipeline, profiling, caching, Web) | Engine-level mechanism under Addressables: bundle format, compression, TypeTrees/preload table, cache, `Resources.UnloadUnusedAssets`, profiler modules | Authoritative for the engine, but Manual pages are Editor-version-scoped — pin the Editor version in the URL when the claim could have changed. |
| 5 | Unity official blogs / how-to / Unite talks, Unity-staff forum answers | Framing, practice, sometimes the only source for a technique | Label as Unity-authored-but-not-Manual. A staff forum answer is stronger than an anonymous one and weaker than a doc page. |
| 6 | Community (blogs, Unity Discussions without staff answers, StackOverflow, Reddit) | Symptom prevalence, hazard classes, hypotheses to test | **Label `[community, lower confidence]` inline every time.** Never the sole basis for a recommendation. Check the date and the package version — a 2018 Addressables post describes 0.x. |

**Mirror rule.** `needle-mirror/com.unity.addressables` (and the equivalent mirrors for other packages) hosts
Unity-authored source but is **not** an official Unity repository. It is legitimate for *reading implementation*
(defaults, field initialisers, gating `#if`s, changelog text) where the published docs are silent. Whenever you
use it: say "mirror" in the same sentence, and prefer the same file from `Library/PackageCache/` in the project
if it exists, because that is the code the project actually compiles. A mirror never outranks a doc page for
*contractual* behaviour, and `master` on a mirror is whatever version the mirror last synced (observed as
Addressables `4.0.1`), not the project's version.

**Registry tarball (official, exact version).** Unity's package registry serves every published version as
a tarball: `https://download.packages.unity.com/com.unity.addressables/-/com.unity.addressables-<version>.tgz`
(unpacks to `package/`, with `Runtime/`, `Editor/`, `CHANGELOG.md`, `package.json`). It is Unity-published,
so it outranks a mirror for "what does version X contain", and it is the only way to read a version the
mirror has no tag for. The project's own `Library/PackageCache/` copy still wins when it exists.

**Precedence conflicts.** When tiers disagree, say so explicitly instead of silently picking one:

| Conflict | Resolution |
|---|---|
| Doc page vs package source (installed or mirrored) | Source wins for "what this build does"; doc wins for "what is supported/contractual". Report both and recommend a test. Real example: `DownloadStatus.Percent` is documented at `@2.7` as "If TotalBytes == 0, 1 is returned", but the source is `(TotalBytes > 0) ? DownloadedBytes / TotalBytes : (IsDone ? 1f : 0f)` — identical at mirror tags 1.21.21, 2.8.1 and 4.0.1, so the `IsDone` gate is real and the doc sentence is incomplete. |
| Two doc pages at the **same** version disagree | Say which one the workflow depends on and test. Real example: at `@2.5`, `manual/UpdateRestrictionSchema.html` says Prevent Updates ON means "The tool doesn't move any assets", while `manual/content-update-build-settings.html` says ON means the tool "moves any changed assets to a new group" and OFF means "a content update rebuilds the entire bundle". The settings/workflow page is the correct one; the schema page 404s by `@2.10`/`@2.11`/`@4.0`. See [content-update.md](content-update.md). |
| Two doc versions disagree | Neither is wrong; each is scoped. Attribute per version line. |
| Doc page vs changelog | Changelog is stronger for *when* something changed; doc is stronger for *what it means*. |
| Community consensus vs docs | Docs win; the community claim becomes a hypothesis with a named test. |

---

## 2. Canonical URLs and URL patterns

Memorise the **patterns**, not the page list — the pattern lets you construct a lookup for any version.

| What | URL |
|---|---|
| UniTask repo | `https://github.com/Cysharp/UniTask` |
| UniTask README (raw) | `https://raw.githubusercontent.com/Cysharp/UniTask/master/README.md` |
| UniTask version pin | `https://raw.githubusercontent.com/Cysharp/UniTask/master/src/UniTask/Assets/Plugins/UniTask/package.json` |
| Addressables-Sample | `https://github.com/Unity-Technologies/Addressables-Sample` |
| Addressables package docs (unpinned landing — do not cite) | `https://docs.unity3d.com/Packages/com.unity.addressables@latest` |
| Unity Manual — Addressables | `https://docs.unity3d.com/Manual/com.unity.addressables.html` |
| UnityDataTools (build-report → SQLite, cross-build diff) | `https://github.com/Unity-Technologies/UnityDataTools/blob/main/Documentation/addressables-build-reports.md` |
| Cloud Content Delivery manual | `https://docs.unity.com/ugs/en-us/manual/ccd/manual/UnityCCD` |
| Package Manager lock file (official) | `https://docs.unity3d.com/Manual/upm-conflicts-auto.html` |
| Package Manager global cache locations (official) | `https://docs.unity3d.com/Manual/upm-cache.html` |

### Patterns

```text
# Addressables package docs, pinned to a MINOR line (this is the form the docs site serves)
https://docs.unity3d.com/Packages/com.unity.addressables@<M.m>/manual/<Page>.html
https://docs.unity3d.com/Packages/com.unity.addressables@<M.m>/api/<Fully.Qualified.TypeName>.html
https://docs.unity3d.com/Packages/com.unity.addressables@<M.m>/api/<Fully.Qualified.TypeName>.<Member>.html
https://docs.unity3d.com/Packages/com.unity.addressables@<M.m>/changelog/CHANGELOG.html
https://docs.unity3d.com/Packages/com.unity.addressables@<M.m>/index.html
#   e.g. .../@2.7/manual/SynchronousAddressables.html
#        .../@2.7/api/UnityEngine.ResourceManagement.AsyncOperations.AsyncOperationHandle-1.html   (generics: -1)
#        .../@1.20/manual/MemoryManagement.html
# Other packages, same shape:
https://docs.unity3d.com/Packages/com.unity.memoryprofiler@1.1/manual/snapshots-comparison.html

# Unity Manual / ScriptReference — current vs Editor-version-pinned
https://docs.unity3d.com/Manual/<page>.html
https://docs.unity3d.com/ScriptReference/<Type>-<property>.html          # MonoBehaviour-destroyCancellationToken.html
https://docs.unity3d.com/ScriptReference/<Type>.<Method>.html            # Resources.UnloadUnusedAssets.html
https://docs.unity3d.com/<EditorVer>/Documentation/Manual/<page>.html    # 6000.3/, 2022.3/
https://docs.unity3d.com/<EditorVer>/Documentation/ScriptReference/<page>.html

# UniTask source, pinned to a tag (tags are bare versions: 2.4.1, 2.5.3, 2.5.11)
https://raw.githubusercontent.com/Cysharp/UniTask/<tag|master>/src/UniTask/Assets/Plugins/UniTask/Runtime/<File>.cs
#   Addressables integration: Runtime/External/Addressables/AddressablesAsyncExtensions.cs
#   Core: Runtime/UniTask.cs, UniTask.WhenAll.cs, UniTaskCompletionSource.cs, UnityAsyncExtensions.cs,
#         CancellationTokenExtensions.cs, PlayerLoopHelper.cs, TaskPool.cs, AsyncLazy.cs,
#         CompilerServices/AsyncUniTaskMethodBuilder.cs, CompilerServices/StateMachineRunner.cs
# When a change landed (GitHub API, no auth needed for public repos):
https://api.github.com/repos/Cysharp/UniTask/commits?path=<repo-relative-path>
https://api.github.com/repos/Cysharp/UniTask/releases?per_page=40

# Addressables-Sample source (spaces must be %20)
https://raw.githubusercontent.com/Unity-Technologies/Addressables-Sample/master/Basic/Basic%20AssetReference/Assets/Scripts/BasicReference.cs
https://api.github.com/repos/Unity-Technologies/Addressables-Sample/contents/<Basic|Advanced>

# MIRROR (label it) — package source at a specific package version
https://raw.githubusercontent.com/needle-mirror/com.unity.addressables/<tag|master>/<path-inside-package>
#   tags observed usable: 1.19.19, 1.21.21, 2.3.16, 2.8.1, 2.11.1, 3.1.0, 4.0.0, 4.0.1

# OFFICIAL registry tarball — package source at an exact published version (1.21.21, 2.11.2, 5.0.0 read this way)
https://download.packages.unity.com/com.unity.addressables/-/com.unity.addressables-<version>.tgz
```

**Pinning rules.**
- Replace `@latest` with `@<major>.<minor>` taken from the probe. `@latest` moves and makes your citation
  unreproducible; it is also how you end up answering a 1.x question with 5.x behaviour.
- The docs site serves **minor** lines, not patch lines. For a project on `2.7.6`, read `@2.7` for prose and the
  `@2.7`/`@2.9` **changelog** for the patch-level entries.
- Doc lines that resolved when last checked (2026-12): `1.x` up to **1.28**, `2.x` up to **2.9**/**2.11**, plus **3.1**,
  **4.0** and **5.0**. If the project's exact minor has no page, step to the nearest minor *in the same major*, and say which
  version you actually read.
- Pages move between versions and 404 (`manual/AnalyzeTool.html` in 1.18–1.25 → `manual/editor/tools/AnalyzeTool.html`
  in 2.5+; `manual/upgrade-guide.html`, `manual/PlayModeScripts.html`, `manual/UpdatingContent.html` 404 on some
  2.x lines). On a 404: try the adjacent minor, then the changelog, then the mirror's `Documentation~/*.md`
  (Unity-authored markdown, mirror-hosted). Do not invent a page name.
- A 403 is not a read. The Unity blog "Tales from the optimization trenches: Saving memory with Addressables"
  returned 403 when fetched; its contents must not be cited.

---

## 3. Version probe procedure (run before version-sensitive claims)

Five facts, from the repo alone, in this order. Commands are POSIX/`rg`; in PowerShell use `Get-Content` and
`Select-String`. Prefer the Read/Grep tools over shell where available.

### 3.1 Unity Editor version

```bash
cat ProjectSettings/ProjectVersion.txt
```
Two-line YAML file; take the editor version string from it.
> Unverified: the exact key names (`m_EditorVersion`, `m_EditorVersionWithRevision`) are not stated on any official
> page fetched for this skill. Verify by reading the file — it is self-evident on read; do not quote a key name you
> have not seen in the file.

The Editor version gates `UNITY_2020_2_OR_NEWER`, `UNITY_2022_2_OR_NEWER`, `UNITY_2022_3_OR_NEWER`,
`UNITY_2023_1_OR_NEWER` switches inside UniTask, and it gates Editor features (Report window needs 2022.2+).

### 3.2 Addressables: installed at all, requested version, resolved version

```bash
rg -n '"com\.unity\.addressables"' Packages/manifest.json                  # requested (may be a range)
rg -n -A4 '"com\.unity\.addressables"' Packages/packages-lock.json         # resolved "version" — authoritative
ls Assets/AddressableAssetsData 2>/dev/null || echo "NO Addressables settings in this project"
rg -l 'UnityEngine\.AddressableAssets|AsyncOperationHandle' --glob '*.cs' Assets | head -20
```
`Packages/packages-lock.json` "contains the results of the Package Manager's dependency resolution for a
project" and lives "inside the project's `Packages` folder"
(https://docs.unity3d.com/Manual/upm-conflicts-auto.html) — when `manifest.json` and the lock file disagree,
**the lock file is what the Editor resolved**. Report both if they differ.

Three distinct states to distinguish, because the advice differs completely:
1. package absent → the project is not using Addressables; do not review it as if it were.
2. package present, `Assets/AddressableAssetsData` absent → installed but never initialised; no groups, no
   catalog, no build. Loads will fail at runtime.
3. package present + settings present → probe the settings (§3.4).

### 3.3 UniTask version (assume vendored until proven otherwise)

```bash
rg -n -i 'unitask' Packages/manifest.json Packages/packages-lock.json     # UPM/OpenUPM/git entry
cat Assets/Plugins/UniTask/package.json 2>/dev/null                       # asset-package / vendored install
rg -l 'namespace Cysharp\.Threading\.Tasks' Assets | head
```
UPM installs appear as `com.cysharp.unitask`, frequently a git URL of the shape
`https://github.com/Cysharp/UniTask.git?path=src/UniTask/Assets/Plugins/UniTask#<tag>`; the `#tag` is the only
reliable pin. UniTask is very often copied into `Assets/`, in which case `package.json` may be stale or absent
and **file-level verification is required before applying any version-scoped UniTask claim**. Two cheap
file-level discriminators, both grounded in the version table in [unitask.md](unitask.md) and
[async-patterns.md](async-patterns.md):

```bash
UT=Assets/Plugins/UniTask/Runtime/External/Addressables/AddressablesAsyncExtensions.cs
rg -n 'cancelImmediately'            "$UT"   # absent  → UniTask <= 2.4.1 integration (cancel = no release, ever)
rg -n 'autoReleaseWhenCanc(el|ell)ed' "$UT"  # 'Cancelled' (double L) → exactly 2.5.2; 'Canceled' → 2.5.3+
rg -n 'PercentComplete|GetDownloadStatus\(\)\.Percent' "$UT"  # PercentComplete → <= 2.5.5; GetDownloadStatus → 2.5.6+
```
If the vendored file matches no released tag, diff it against the nearest tag's raw URL (§2) and treat it as a
fork: every UniTask claim must then be re-verified against the file in front of you.

### 3.4 Where the Addressables configuration lives

```bash
ls Assets/AddressableAssetsData                                     # settings root
rg -l 'BundledAssetGroupSchema|ContentUpdateGroupSchema' Assets/AddressableAssetsData   # group + schema assets
rg -n 'BuildPath|LoadPath|RemoteBuildPath|RemoteLoadPath|profileSettings' \
   Assets/AddressableAssetsData/AddressableAssetSettings.asset      # profiles live inside the settings asset
find Assets/AddressableAssetsData -name 'addressables_content_state.bin'
```

| Thing | Location | Notes |
|---|---|---|
| Settings asset | `Assets/AddressableAssetsData/AddressableAssetSettings.asset` | Also carries the **profile definitions** (`settings.profileSettings`) and the active profile id. Do not trust the checked-in active profile as "what CI builds with" — see [remote-content.md](remote-content.md). |
| Group assets + schemas | under `Assets/AddressableAssetsData/` (discover by grep, layout varies) | `BundledAssetGroupSchema` = packing/compression/paths; `ContentUpdateGroupSchema` = `StaticContent` / Prevent Updates. |
| Content state file | `Assets/AddressableAssetsData/<AddressablesPlatform>/addressables_content_state.bin` (default; the path is configurable via **Content State Build Path**) | Presence in the repo is not the same as *archived per release*. See [content-update.md](content-update.md). |
| Build artifacts (not in the repo) | `Library/com.unity.addressables/aa/<Platform>/` → StreamingAssets; `ServerData/<Platform>/` (default remote build path) | `settings.json`, `catalog.json` (2.x: binary unless `EnableJsonCatalog`), `AddressablesLink/link.xml`, `catalog_<version>.json` + `.hash` remotely. |

If a `.asset` file is binary rather than YAML, the repo is not on force-text serialisation; fall back to the
Editor windows (Groups, Profiles, Settings inspector) and say that you read the UI, not the file.

### 3.5 Record and use the probe

State the four numbers once, then scope everything to them:
`Unity <editor> / Addressables <resolved> / UniTask <resolved or "vendored, file-verified as ~X"> / settings present`.
When a question's answer depends on a version you could not determine, say which fact is missing and which of
the §3 commands would supply it — do not pick the version that makes the answer convenient.

---

## 4. Claim-verification protocol

### 4.0 Step 0, before any of the routes below: fetch before asserting

**Fetch before asserting.** When the claim is version-sensitive and the project's version is known, construct the
pinned URL from §2 and retrieve it with your web-fetch tool **in this turn**; quote what you read and name the version
line you read. If no web tool is available, say so and label the claim with the version range this skill verified it
against. This skill's own quotes are cached at authoring time — they are a starting point for the lookup, not a
substitute for it.

### 4.1 An API signature, default value, or setting name

In order, stopping at the first that answers:

1. **The project's own compiler.** If you can build (or the Editor is open, e.g. through the `unity-mcp-skill`
   tooling), the definitive answer to "does this overload exist in this project" is a compile. A red compile
   error is stronger evidence than any doc page.
   > Unverified: which specific Unity-MCP reflection/compile calls are available in this environment. Check the
   > tool listing before promising the team an Editor-side probe.
2. **Installed package source.** `ls Library/PackageCache | rg addressables` → read
   `Library/PackageCache/com.unity.addressables@*/Runtime/...`. This is the exact code the project compiles.
   > Unverified: that a project's packages are always extracted into `Library/PackageCache`. Unity documents only
   > the **global** cache roots (`%LOCALAPPDATA%\Unity\cache\upm`, `~/Library/Caches/Unity/upm`,
   > `~/.cache/Unity/upm`, `C:\ProgramData\Unity\cache\upm` — https://docs.unity3d.com/Manual/upm-cache.html).
   > Probe the directory; if it is absent, check `Packages/` for an embedded copy, then fall back to step 3.
3. **Version-pinned API doc page** (§2 pattern). Best for *contractual* signatures and for `<summary>` text you
   can quote.
4. **Mirror**, labelled, at the tag matching the resolved version — not `master`.

Rules that keep this honest: quote the doc's example rather than inventing a signature when the API member page
does not list the member (e.g. `AsyncOperationHandle.Convert<T>()` is demonstrated in the manual but was absent
from the 2.7 member listing). Never generalise a default value read at one tag to all versions —
`MaxConcurrentWebRequests` defaulted to `500` at 1.19.19 and `3` from 1.20.0. Never claim thread-safety of an
Addressables API from reading a `TryAdd`.

### 4.2 A UniTask behaviour

Read the source file at the tag, then corroborate *when* with commits/releases, then check issues for known
breakage:

1. `raw.githubusercontent.com/Cysharp/UniTask/<tag>/…/Runtime/<File>.cs` — the behaviour.
2. `api.github.com/repos/Cysharp/UniTask/commits?path=<file>` + `/releases` — the version boundary. A file that
   has not changed since an older tag means the claim holds for every tag in between; say so with the commit date.
3. Issues — for "is this a known bug". An open issue with a source-verified mechanism is reportable as
   *"present in <versions>, unfixed as of <tag>"*; an issue without source corroboration is a hypothesis.
4. README — for author-stated intent and cost notes (e.g. the `cancelImmediately` cost note, allocation-on-profiler
   caveat).

For anything at the UniTask↔Addressables seam, verify **both** halves: the awaiter file at the UniTask tag *and*
the handle/refcount behaviour at the Addressables version. Most real bugs live in the seam, not in either half.

### 4.3 Standing rule

If it cannot be verified, label it. Use exactly this shape so downstream readers can act:

```text
> Unverified: <claim>. Verify via <exact doc URL pattern | source file + tag | editor window/menu path | measurement>
> before relying on it.
```

Three failure modes to avoid by name: (a) inventing a mechanism the docs do not state — but do not under-quote
them either. Unity's actual sentence is "All active asset load operations are completed when
`WaitForCompletion` is called on any asset load operation, because of how Unity handles asynchronous
operations" (`@2.7/manual/SynchronousAddressables.html`, identical at `@1.21`). That outcome is documented
**definitely, not hedged** — state it; what you may not do is explain the internals behind "because of how
Unity handles asynchronous operations"; (b) turning a search-result snippet into a fetched page; (c) restating
a community number (bundle-size thresholds, per-bundle byte overhead, HTTP request overhead) as engine
behaviour. Official numbers do exist and should be quoted rather than re-derived or hedged away:
`MaxConcurrentWebRequests` — "To reach the best download speeds, set this value between 2 and 4", value
"clamped from 1 to 1024" (`@2.7/manual/AddressableAssetSettings.html`); and
`Application.backgroundLoadingPriority`'s per-frame integration caps — `Low` 2 ms, `BelowNormal` 4 ms
(default), `Normal` 10 ms, `High` 50 ms, with "no effect in the Editor"
(https://docs.unity3d.com/ScriptReference/Application-backgroundLoadingPriority.html). Numbers with no such
source — anything about *this* project's bundle sizes, counts or timings — are measurement requests.

---

## 5. Evidence artifacts: which artifact answers which question

Route the question to the artifact *before* forming a conclusion. Cite the field, not the vibe.
Mechanics of reading these live in [profiling.md](profiling.md), [bundle-packing.md](bundle-packing.md) and
[content-update.md](content-update.md).

| Question class | Artifact | Where | Field / view to read | Scope |
|---|---|---|---|---|
| Bundle sizes, dependency graph, implicit (non-Addressable) assets pulled in, MonoScript size | **Build Layout Report** | `Library/com.unity.addressables/buildlayout` (`.txt` in older 1.x) / `buildlayout.json` (2.x docs) | Per-bundle: *Bundle Dependencies*, *Expanded Bundle Dependencies*, *Explicit Assets*, *Files*; per-asset: *Total Size*, *Size from Objects*, *Size from Streamed Data*, *External/Internal References*; per-serialized-file: **"Data from Other Assets"** = the implicit set; Summary: bundle count, *Total Build Size*, *Total MonoScript Size* | Requires **Edit > Preferences > Addressables > Debug Build Layout**; "Producing the report increases build time". json/txt option added 1.20.0 |
| Duplicated dependencies (cheapest evidence) | **Addressables Report window** | Window > Asset Management > Addressables > **Addressables Report**; reports in `Library/com.unity.addressables/buildReports` (one per build) | *Potential Issues → Duplicated Assets* ("non-Addressable assets that are duplicated between multiple bundles"); *Explore → View By* AssetBundles/Assets/Labels/Groups; *Summary* (catalog locations, build profile, duration, versions) | Addressables **1.21.8+** and Unity Editor **2022.2+**; needs Debug Build Layout at build time |
| Duplication, deeper / rule-based | **Analyze rules** — `Check Duplicate Bundle Dependencies` | Analyze window | Rule output; then decide fix vs manual restructuring | "Essentially requires triggering a full build", "time-consuming and performance-intensive". Known false positive on multi-object assets (FBX). Availability differs 1.x vs 2.x — see §6 |
| Runtime residency, handle counts, load source | **Addressables Profiler module** | Profiler window, Addressables module; matches frames against `buildReports` | Per-asset active-handle count; status *Queued/Downloading/Loading/Active/Released*; source *Local/Cache/Download* | Addressables 1.21.8+/Unity 2022.2+; needs Debug Build Layout + the matching build report; **unusable with "Use Asset Database (Fastest)" play mode**. Greyed-out ≠ freed |
| Load/release event trace on 1.x | **Event Viewer** + `Send Profiler Events` | Addressables diagnostics | Refcount over time | Addressables 1.x up to 1.21.x; **removed in 2.0.3** |
| "Does memory return to baseline after this flow?" | **Memory Profiler snapshot diff** | `com.unity.memoryprofiler` (1.1.x, min Unity 2022.3) | *Compare Snapshots*; bundle/texture/mesh objects and resident metrics before vs after a load→release→GC cycle | Resident-memory metrics: Unity 2022.2+, detailed 2023.1+ |
| Main-thread stalls, GC allocation, IO | **Unity Profiler** | CPU module (+ *Call Stacks* for `GC.Alloc`), Asset Loading module, File Access module, `AsyncReadManagerMetrics` | Frame spike at the call site; alloc call stacks; read sizes/counts | Asset Loading + File Access modules: Unity 2021.2+. `AsyncReadManagerMetrics`: Unity 2020.2+, development builds only. Measure on device, not in the Editor |
| Awaits that never complete / leaked async ops | **UniTask Tracker** | Window > UniTask Tracker | Active tasks with stack traces | UniTask 2.x. Will *not* show a leaked handle whose task completed — that needs handle/refcount evidence |
| "What will this patch actually change?" / bundle identity baseline | **`addressables_content_state.bin`** + Content Update Preview | `Assets/AddressableAssetsData/<Platform>/` (configurable) | `playerVersion`; the preview's list of modified entries (`ContentUpdateScript.GatherModifiedEntries`, public since 1.21.2) | An update build does **not** advance the file; reuse the released build's file |
| "Will the shipped player see this update?" | **Catalog + hash pair** | `ServerData/<Platform>/catalog_<timestamp\|PlayerVersionOverride>.json` + `.hash` | Filename must match what the released player was built to fetch; hash difference is what triggers the download | Remote catalog exists only if **Build Remote Catalog** was on |
| Real bytes/latency users pay | **CDN logs / network trace** + runtime `GetDownloadSizeAsync`, `GetDownloadStatus()` | Server-side logs; in-game telemetry | Request count, 4xx/5xx, cache-hit ratio, bytes per session vs the size you predicted | Cached bundles may be excluded from `DownloadStatus` counts (changelog-sourced — re-verify for the version) |
| Cross-build regression (sizes, dup counts) | **UnityDataTools** | Ingests build-report JSON into SQLite (`addressables_*` tables) | Bundle size per build, implicit vs explicit asset counts, dependency queries | No documented compare-two-builds feature in the Report window as of the 2.6 docs |
| Which versions produced all of the above | `Packages/packages-lock.json`, `ProjectSettings/ProjectVersion.txt` | repo | resolved `version`, editor version | §3 |

Discipline: **hypothesis → named artifact → measurement → conclusion.** Write which one you are stating. A
recommendation whose evidence artifact does not exist yet is a *request for the artifact*, not a conclusion.

---

## 6. Known version fault lines

Each row is a place where an unscoped claim will be wrong for some real project. Confirm before asserting.

| Fault line | Version scope | Confirm in-project |
|---|---|---|
| Major API surface split 1.x vs 2.x vs 4.x+ | `SceneReleaseMode` on `LoadSceneAsync`: **2.0+** (absent 1.21/1.22/1.28). `AsyncOperationHandle.ReferenceCount` public: **4.0.0+** (internal 1.x–3.x). Direct `await handle`, `GetAwaiter()`, `ToAwaitable(CancellationToken)`, `ToAwaitable(MonoBehaviour)`, `AsyncOperationHandleException`: **4.0.0+**. `Release()` on handles that previously could not: **2.2.2+**. Generic `ResourceManager.Acquire<T>(handle)` that *returns* a handle: **1.22.2+ / 2.2.2+** (before that only `void Acquire(AsyncOperationHandle)`). **5.0.0 changes no public API relative to 4.2.0** (its changelog is four Editor fixes), so "4.0+" in this skill reads "4.0 through 5.0" | resolved version in `packages-lock.json`, then the version-pinned API page; or compile the call |
| No cancellation API on `AsyncOperationHandle` in any line | verified 1.21.21, 1.29.0, 2.11.x, 3.1.0, 4.0.1, 5.0.0 | member listing of the pinned API page — there is no `Cancel`/`Abort`. See [addressables-runtime.md](addressables-runtime.md) |
| Binary catalogs | **2.x–5.x**: `EnableJsonCatalog` exists, default `m_EnableJsonCatalog = false` → **binary by default**; present by 2.0.3. At 5.0.0 the flag is a shim over `CatalogProviderType`, whose default is `BinaryCatalogProvider` (package source) — on 4.x/5.x read that setting, not only the bool. **1.x**: no binary catalog, only `Compress Local Catalog` (1.8.3+). Fixes: ARMv7 crash 2.0.3; profiler data 2.0.8; memory 2.6.0/2.7.0; cross-.NET-runtime type resolution 4.0.0. Safeguard against `Compress Local Catalog` + binary: 2.0.3+ | `EnableJsonCatalog` in the settings asset/inspector, or the Build Report Summary tab. The binary catalog's extension is `.bin` (package source 2.11.2 and 5.0.0) although docs still describe `catalog_*.json`; list `ServerData/<Platform>/` for the exact filename |
| `WaitForCompletion` | exists **1.17.4-preview+**; uses sync load APIs **1.18.2+**; additionally waits for *all* pending operations on **Unity 2020.1 or earlier**; `AsyncOperationHandle.IsWaitingForCompletion` made public at **`[1.20.0] - 2022-04-20`** ("Made the following API public: … AsyncOperationHandle.IsWaitingForCompletion", 1.21 CHANGELOG — the cumulative 2.x changelog carries the same 1.20.0 entry, so do not read it as a 2.x addition) and it is a `static` flag removed at 4.0.x, not a per-handle property — [addressables-runtime.md](addressables-runtime.md) §1 owns that member; unsupported on WebGL; Editor-freeze/NRE/timeout bugs fixed 1.19.17 / 2.0.8 / 2.2.2 | grep the codebase for `WaitForCompletion(`; then check resolved version against those boundaries. See [pitfalls.md](pitfalls.md) |
| `MonoBehaviour.destroyCancellationToken`, `Application.exitCancellationToken` | Unity **2022.2+**. UniTask's `GetCancellationTokenOnDestroy(MonoBehaviour)` forwards to it under `#if UNITY_2022_2_OR_NEWER`, otherwise adds a trigger component | `ProjectSettings/ProjectVersion.txt`; grep for both token sources. See [async-patterns.md](async-patterns.md) |
| Report window + Profiler module exist | Addressables **1.21.8+** **and** Unity Editor **2022.2+**; reports in `buildReports`; Profiler runtime data could ship in non-development builds **before 2.7.0** | menu Window > Asset Management > Addressables; presence of `Library/com.unity.addressables/buildReports` |
| Build layout file name | `buildlayout`(+`.txt`) in 1.18–1.21 docs; `buildlayout.json` in 2.6/2.7 docs | `ls Library/com.unity.addressables/` before telling a team where to look |
| Event Viewer / Analyze tool availability in 2.x | Analyze Rule API/tool removed `[2.0.3]`, restored `[2.3.1] - 2024-09-24` ("Added back Analyze Rule toolset"); absent only on **2.0–2.2** ([bundle-packing.md](bundle-packing.md) §5). Event Viewer removed `[2.0.3]` and **not** restored (`ProjectConfigData.PostProfilerEvents` present at 1.21.21 / 1.29.0, absent 2.0.8+ — [profiling.md](profiling.md) §2.3). Residual caution: the `@2.5` page (`manual/editor/tools/AnalyzeTool.html`) describes Analyze without a version scope, so it cannot tell you what a 2.0–2.2 project has; and do not claim Analyze is deprecated | resolved version first — the two changelog boundaries answer it; open the Addressables window's Tools/Analyze menu only to confirm |
| UniTask Addressables awaiter semantics | `cancelImmediately` param **2.5.0+**; "release handle on cancellation" work **2.5.1**; `autoReleaseWhenCanceled` **2.5.2+** but spelled `autoReleaseWhenCancelled` (double L) **in 2.5.2 only**, renamed 2.5.3 (named-argument call sites break across that line); pool-return rule for `cancelImmediately` **2.5.4/2.5.6**; progress source `PercentComplete` (≤2.5.5) → `GetDownloadStatus().Percent` (2.5.6+); pooled-source cross-talk after a cancelled await (issue #649) present **2.5.2 → 2.5.11/master**, unfixed; `autoReleaseWhenCanceled` ignored when the token is already cancelled (issue #684) present **2.5.2 → 2.5.11/master** | the file-level greps in §3.3 — the vendored file, not the manifest. See [unitask.md](unitask.md) |
| `MaxConcurrentWebRequests` | setting exists **1.14.2+**; applied during runtime init **1.16.1+**; default **500** ≤1.19.x, **3** from **1.20.0**; clamped 1–1024 | settings inspector value *and* resolved version (an untouched project inherits the era default). > Unverified: runtime mutability — documented as a build-time `AddressableAssetSettings` value |
| Editor version required by the package | observed `package.json` `"unity"` values, per tag only: **1.21.21 → `"2019.4"`**, **1.29.0 → `"2021.3"`** (the 2021.3 floor starts at **1.27.0**), **2.0.8 → `"2023.1"`**, **2.11.x / 3.0.0 / 4.0.x / 5.0.0 → `"6000.0"`** (the 6000.0 floor starts at **2.10.0**). The floor moves *inside* a major line — twice in 1.x, at least once in 2.x — so do **not** generalise one figure to a whole major; never say "2.x requires Unity 2023.1+" | the installed package's own `package.json` (`Library/PackageCache/com.unity.addressables@<ver>/package.json`) |
| Content state file serialisation | **2.10.0** replaced `BinaryFormatter` with a marker-prefixed format (`ACS` + v1) plus a converter for legacy files; carrying a pre-2.10 `.bin` across the upgrade goes through conversion and can fail with "Failed to convert legacy content state file…" | try an update build against the archived file in CI before the release depends on it. See [content-update.md](content-update.md) |
| Play-mode / editor-only guards | `Addressables.WarnOnAddressablesUsageOutsidePlaymode` **3.0.0+**; `CancelForPlayModeTransition()` force-failing in-flight remote bundles and the fix for handles stuck at `AsyncOperationStatus.None` **4.0.0+** | resolved version; do not attribute editor-only behaviour to a player build |
| 4.1.0 → 5.0.0: changes that alter an answer (all quoted from the package `CHANGELOG.md` shipped in 5.0.0) | **4.1.0** — "Fixed unsubscribing from the non-generic `AsyncOperationHandle.Completed` event not removing the callback" (on 4.0.x a `Completed -=` on a non-generic handle does nothing); "Fixed `UpdateCatalogs()`/`CheckForCatalogUpdates()` not clearing `DisableCatalogUpdateOnStart` on all registered content catalog providers, which could cause remote catalog updates to be silently skipped when binary catalogs were used"; three `GetDownloadSizeAsync` fixes (returned 0 for already-resolved AssetBundle locations; ignored non-AssetBundle `ILocationSizeData` locations; ignored the remaining keys when a catalog location was in the request); new group setting *Cache Probe Mode*, default **Cached Versions** (`Caching.GetCachedVersions`), with *Version Marker File* restoring the old `Caching.IsVersionCached` check; `AddressableAssetSettings.ArchiveContentDirectories` obsolete → `ContentDirectoryArchiveMode` (`None` / `Uncompressed` / `LZ4`). **4.1.1** — remote catalogs from Unity CCD URLs with the filename in a query parameter failed to load; catalogs from one CCD bucket shared a single local cache file. **4.2.0** — `ToAwaitable` double release after failure-then-cancel fixed ([unitask.md](unitask.md) §7.3); "Fixed an issue where handle released in OnApplicationQuit callback or from OnDisable or OnDestroy would fail when exiting play mode"; profiler data moved to `buildlayout_<timestamp>.profiler` beside the layout in `Library/com.unity.addressables/BuildReports/` ("Keep both files together, unrenamed"); content update no longer moves a whole Addressable folder when one asset in a Prevent Updates group changes; menu item "Addressables Report" renamed "Report", Binary Catalog tools moved to Groups window > Tools. **5.0.0** — four Editor fixes, no runtime or API change | resolved version in `packages-lock.json`, then the installed package's `CHANGELOG.md`. A wrong download size, a silently skipped catalog update or a dead `Completed -=` on 4.0.x is a reason to upgrade, not a bug in the project's code |
| Changelog entries that are not installable versions | the cumulative `CHANGELOG.md` lists **`[4.0.2]`** (and `[3.1.1]`) but neither was listed in Unity's package registry when checked (2026-12) | never tell a team to "upgrade to 4.0.2" from a changelog heading; confirm the version exists in Package Manager / the registry first |
| Doc-line availability for citation | 1.x → up to **1.28**; 2.x → up to **2.9**/**2.11**; plus **3.1**, **4.0**, **5.0** (4.1 / 4.2 pages were not fetched — try them before stepping to 4.0 or 5.0) | fetch before citing; on 404 follow the fallback chain in §2 |

---

## 7. Review questions: source and version hygiene

Ask these of the codebase and the team, before the architecture questions:

1. What are the four numbers — Editor, Addressables (resolved), UniTask (resolved *or* file-verified), target
   platform(s)? Do `manifest.json` and `packages-lock.json` agree?
2. Is UniTask vendored under `Assets/`? If yes, has anyone confirmed it matches a released tag, and does
   `AddressablesAsyncExtensions.cs` contain `cancelImmediately` / which spelling of `autoReleaseWhenCanc*`?
3. Is `Packages/packages-lock.json` committed? Without it, two machines can resolve different Addressables
   minors and produce differently-behaving builds from the same commit.
4. Is **Debug Build Layout** enabled on the machine/CI that produces release content? If not, there is no
   build-layout evidence for any packing conversation — that is the first fix, before any packing advice.
5. Does `Library/com.unity.addressables/buildReports` survive CI (archived as an artifact), or is it discarded
   with the workspace? Without it the Profiler module cannot resolve runtime data.
6. Is `addressables_content_state.bin` archived per release, keyed by platform and player version, or does it
   only exist as a mutable file on `main`?
7. Which version line is the team's mental model from? Ask where they read it. A team quoting Addressables
   0.x/1.x blog posts while running 2.x will have stale beliefs about catalogs, `Analyze`, and refcounting.
8. When a claim in the review is version-sensitive, is the version scope written *in the finding*? Findings
   without scope get applied to the wrong branch later.

**Detection recipes for source rot**, cheap to run:

```bash
# Multiple Addressables minors referenced across the repo's own docs/scripts (stale internal wiki in-tree)
rg -n 'com\.unity\.addressables@[0-9]+\.[0-9]+' --glob '!Library/**' .
# '@latest' citations anywhere in the project's docs, comments or tooling — unpinnable, forbid them
rg -n 'com\.unity\.addressables@latest' --glob '!Library/**' .
# Editor-only or version-gated APIs used without a guard
rg -n 'destroyCancellationToken|exitCancellationToken' --glob '*.cs' Assets
rg -n 'WaitForCompletion\(' --glob '*.cs' Assets
rg -n 'ToAwaitable\(|ReferenceCount' --glob '*.cs' Assets     # 4.0.0+ only; compile-fails below that
```

Cross-references: handle mechanics [addressables-runtime.md](addressables-runtime.md) · ownership models
[asset-ownership.md](asset-ownership.md) · packing evidence [bundle-packing.md](bundle-packing.md) ·
profiles/catalogs/CDN [remote-content.md](remote-content.md) · patch pipeline
[content-update.md](content-update.md) · measurement playbook [profiling.md](profiling.md) · symptom catalogue
[pitfalls.md](pitfalls.md) · output template [review-checklist.md](review-checklist.md).
