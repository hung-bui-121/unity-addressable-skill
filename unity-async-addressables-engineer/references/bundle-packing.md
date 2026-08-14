# Bundle packing and build-time topology

**Read this when** you must judge how a project's Addressables *groups* map to *AssetBundles*: a group schema setting looks wrong, someone proposes Pack Together / Pack Separately / Pack Together By Label, an asset appears twice in a build, download or patch size is bigger than the change that caused it, or someone wants a bundle-size number. Everything here is **build-time topology**. Runtime load/release/refcount mechanics: [addressables-runtime.md](addressables-runtime.md). Who owns a handle: [asset-ownership.md](asset-ownership.md). Patch pipeline and content state: [content-update.md](content-update.md). Profiles/CDN/cache: [remote-content.md](remote-content.md). Tool mechanics and memory measurement: [profiling.md](profiling.md). Symptom-first lookup of a smell you already saw: [pitfalls.md](pitfalls.md).

**Hard rule for this file:** no strong packing conclusion without a Build Layout Report from a build of the actual target platform. Section 6 says what to ask for when it is missing.

**Version notation.** `[A1.x]` = Addressables 1.x (cited doc version, e.g. `[A1.21]`), `[A2.x]` = Addressables 2.x / Unity 6 era, `[Manual 6000.x]` = versioned Unity Manual page. `[MIRROR]` = verified in `needle-mirror/com.unity.addressables`, an **unofficial mirror of the package source**; label it as a mirror whenever you quote it. **The mirror's `master` branch is the newest Addressables, not 2.x** — at the time of writing its `package.json` reads `"version": "4.0.1"`, `"unity": "6000.0"` — so a default or field name read from `master` is a 4.x fact until you also check a 2.x/1.x tag (tags are named by version, e.g. `2.3.16`, `1.19.19`). Where this file cites `master` and a tag together, the claim was identical in both. If the answer depends on the project's package version, run the version probe in [sources.md](sources.md) before answering.

---

## Contents

1. [Group is not a bundle](#1-group-is-not-a-bundle)
2. [Content Packing & Loading schema reference](#2-content-packing--loading-schema-reference)
3. [Packing-mode decision procedure](#3-packing-mode-decision-procedure-driven-by-runtime-usage)
4. [Shared and implicit dependencies](#4-shared-and-implicit-dependencies)
5. [Analyze rules: evidence, not auto-remediation](#5-analyze-rules-evidence-not-auto-remediation)
6. [Build Layout Report as primary evidence](#6-build-layout-report-as-primary-evidence)
7. [Bundle size vs bundle count](#7-bundle-size-vs-bundle-count)
8. [Determinism and hash churn](#8-determinism-and-hash-churn)
9. [Review questions](#9-review-questions)
10. [Detection recipes](#10-detection-recipes)
11. [Unverified in this file](#11-unverified-in-this-file)

---

## 1. Group is not a bundle

The bundle count a group produces is a function of Bundle Mode + whether the group contains scenes + whether entries are folders.

| Rule | Statement | Consequence |
|---|---|---|
| `PackTogether` | "Creates a bundle for all non-scene entries and another for all scenes entries." (`BundledAssetGroupSchema.cs`, identical at mirror tag `2.3.16` and `master` `[MIRROR]`) | A mixed group produces **≥2** bundles, never 1 |
| Scenes | "Scene assets are always packed separately from other Addressable assets in the group. Therefore, a group containing a mix of scene and non-scene assets always produces at least two bundles when built: one for scenes and one for everything else." ([A2.7 PackingGroupsAsBundles](https://docs.unity3d.com/Packages/com.unity.addressables@2.7/manual/PackingGroupsAsBundles.html); the [A1.20 page](https://docs.unity3d.com/Packages/com.unity.addressables@1.20/manual/PackingGroupsAsBundles.html) says the same in 1.x wording). The engine states the harder constraint: "You can't combine scenes and assets into one AssetBundle." ([Manual, AssetBundles-Preparing](https://docs.unity3d.com/Manual/AssetBundles-Preparing.html)) | Scene + prefab group = at least two bundles with different lifetimes |
| `PackSeparately` | "Creates a bundle per entry. This is useful if each entry is a folder as all sub entries will go to the same bundle." (`BundledAssetGroupSchema.cs`, mirror `2.3.16` + `master` `[MIRROR]`); manual: "Create a bundle for each primary asset in the group. Subassets, such as sprites in a sprite sheet are packed together. Assets within a folder added to the group are also packed together." [A2.3] | A folder entry gives **folder granularity, not per-asset granularity** |
| Folders / atlases | "Unity packs all the assets in a folder marked as Addressable together in the same folder (except for assets in the folder that are individually marked as Addressable themselves)" — the page says "folder" where it means *bundle*; "Sprites in an Addressable Sprite Atlas are included in the same bundle." [A2.7] | Marking a folder is a packing decision, not a convenience. The exception matters: an individually-marked asset inside an Addressable folder is *not* pulled into the folder's bundle |
| `PackTogetherByLabel` | "Creates a bundle per unique set of labels" (`BundledAssetGroupSchema.cs` `[MIRROR]`); manual: "You can pack all Addressables sharing the same set of labels into their own bundles." [A2.7] | Per unique **set**: `{ui}` and `{ui,event}` are different bundles. N freely combined labels trend toward 2^N bundles |
| Dependency pull-in | "When an Addressable asset is loaded, all its AssetBundle dependencies are loaded." [A2.7] | Splitting into more bundles does not reduce what loads if the graph still fans out |
| Dependency granularity | Dependencies are computed **per bundle**, not per asset: "Addressables calculates dependencies between AssetBundles at the AssetBundle level. If one asset references an object in another AssetBundle, then the entire AssetBundle has a dependency on that AssetBundle. This means that even if you load an asset in the first AssetBundle that has no dependencies of its own, the second AssetBundle is still loaded into memory." (`Documentation~/memory-assetbundles.md` `[MIRROR]`, mirror `master` = package version `4.0.1`). Same rule stated in the manual: "The dependent bundle must be loaded when you load any asset in the current bundle, not just the asset containing the reference." ([A2.2 AssetDependencies](https://docs.unity3d.com/Packages/com.unity.addressables@2.2/manual/AssetDependencies.html)) | The single biggest peak-memory multiplier; topology matters more than count |

**Schemas.** Two built-in schemas: **Content Packing & Loading** ("The main Addressables schema used by the default build script") and **Content Update Restrictions**. The *Packed Assets* template attaches both; the *Blank* template attaches none, and a group with no `BundledAssetGroupSchema` does not participate in the standard build ([A2.3 GroupSchemas](https://docs.unity3d.com/Packages/com.unity.addressables@2.3/manual/GroupSchemas.html)). A group that "mysteriously produces nothing" is usually schema-less — check that before theorizing.

---

## 2. Content Packing & Loading schema reference

Defaults are the serialized field initializers from `BundledAssetGroupSchema.cs`, read at mirror tag `2.3.16` **and** at mirror `master` (whose `package.json` says `"version": "4.0.1"`, `"unity": "6000.0"`) — identical in both, so `[MIRROR, A2.3–A4.0]`. Do **not** assume these initializers for 1.x without checking the project's own package: the mirror's `master` branch is the newest Addressables, not 2.x. Behavior text is from the schema manual pages ([A2.3](https://docs.unity3d.com/Packages/com.unity.addressables@2.3/manual/ContentPackingAndLoadingSchema.html), [A1.21](https://docs.unity3d.com/Packages/com.unity.addressables@1.21/manual/ContentPackingAndLoadingSchema.html)); quotes taken from the source's XML doc comments instead are tagged `[MIRROR]` inline.

| Setting | What it does | Default | Runtime / patch consequence |
|---|---|---|---|
| **Bundle Mode** (`BundleMode`) | `PackTogether` / `PackSeparately` / `PackTogetherByLabel` — see §1 | `PackTogether` | Sets unload granularity (a bundle cannot be partially unloaded), download granularity and patch granularity in one setting |
| **Bundle Naming Mode** (`BundleNaming`) | `AppendHash` / `NoHash` / `OnlyHash` / `FileNameHash`; UI labels are *Append Hash to Filename* / *Filename* / *Use Hash of AssetBundle* / *Use Hash of Filename* [A1.21] | `AppendHash` — `m_BundleNaming` has **no field initializer** and `AppendHash` is declaration index 0 `[MIRROR, A2.3–A4.0]`. Honors `UseDefaultSchemaSettings`, so read the effective value, not the field | Hash-in-name = new immutable URL per changed bundle (CDN-cache-forever safe, more objects); hash-free = stable URLs and CDN invalidation becomes your problem. Deployment decision — ask how the CDN is configured first ([remote-content.md](remote-content.md)) |
| **Internal Asset Naming Mode** (`InternalIdNamingMode`) | enum `AssetNamingMode` = `FullPath` / `Filename` / `GUID` / `Dynamic`. Source comments `[MIRROR]`: `Filename` — "There is a risk of collisions when assets in different folders have the same filename"; `GUID` — "will save space over using the full path and will be stable if assets move in the project"; `Dynamic` — "attempts to use the smallest identifier for internal asset ids" | `FullPath` | Manual: Full Path "Recommended during development", GUID "A deterministic value for the asset", Dynamic "The shortest ID that can be constructed based on the assets in the group. Recommended for release because it can reduce the amount of data in the AssetBundle and catalog, and lower runtime memory overhead" [A2.3]. **But** Dynamic ids derive from the group's asset set, so entry churn renumbers ids → bundle bytes → hash → re-download; the manual states this directly: "Changing this setting affects a bundles CRC and Hash value." Verbatim warning: "Don't modify this setting for Content update builds because the data stored in the content state file becomes invalid." [A2.3] |
| **Internal Bundle Id Mode** (`InternalBundleIdMode`) | enum `BundleInternalIdMode` = `GroupGuid` / `GroupGuidProjectIdHash` / `GroupGuidProjectIdEntriesHash`; source enum comment: "used for both caching and for inter-bundle dependencies" `[MIRROR]` | `GroupGuidProjectIdHash` | `…EntriesHash`, verbatim: "Using this mode can cause bundle cache version issues. Adding or removing entries results in a different hash." [A2.3] → cache misses after content-only updates. The A2.3 manual recommends **two** modes for different reasons, not one: Group Guid "is recommended because it doesn't change", and Group Guid Project Id Hash "is recommended when sharing assets between multiple projects because the ID constructed is deterministic and unique between projects" — with the trap that it "changes if the Project is bound to a different Cloud Project ID". The source enum comment likewise prefers `GroupGuidProjectIdHash` `[MIRROR]`. So: not a docs-vs-source contradiction, a conditional recommendation — pick `GroupGuid` for a single-project title that must never re-hash, `GroupGuidProjectIdHash` for shared-asset multi-project setups whose Cloud Project ID is stable. Verbatim warning, same as the naming mode: "Don't modify this setting for Content update builds because the data stored in the content state file becomes invalid." [A2.3] |
| **Asset Load Mode** (`AssetLoadMode`) | `RequestedAssetAndDependencies = 0` ("Only load the requested Asset and Dependencies") vs `AllPackedAssetsAndDependencies` ("Load all assets inside the AssetBundle"; the bundle provider calls `m_AssetBundle.LoadAllAssetsAsync()` when this mode is set) ([A2.3 API](https://docs.unity3d.com/Packages/com.unity.addressables@2.3/api/UnityEngine.ResourceManagement.ResourceProviders.AssetLoadMode.html); `Runtime/ResourceManager/ResourceProviders/AssetBundleProvider.cs` `[MIRROR]`) | `RequestedAssetAndDependencies` — `m_AssetLoadMode` has no field initializer and `RequestedAssetAndDependencies` is explicitly `= 0` `[MIRROR]` | With All Packed, **quote the parenthetical or you misstate the refcount rule**: "the reference count of an individual asset isn't incremented unless you explicitly load it **(or it is a dependency of an asset that you load explicitly)**. If you later call `Resources.UnloadUnusedAssets`, or you load a new scene using `LoadSceneMode.Single`, then any unused assets (those with a reference count of zero) are unloaded." [A1.21, verbatim at A2.3] → it is a **whole-bundle preload switch** whose residency is not reclaimed by `Release` on the assets you never explicitly loaded. It is *not only* a memory trade: the docs do claim load-time wins for specific content — "large counts of serialized data such as prefabs or ScriptableObjects with direct references to other serialized data load faster using All Packed Assets and Dependencies", and it "typically performs better than loading assets individually on the Nintendo Switch" — while "It is recommended to use Requested Asset and Dependencies for most cases" [A2.3]. Treat it as a per-bundle, per-platform measurement, never a blanket speed flag; peak memory is the whole bundle |
| **Compression** (`Compression`) | enum `BundleCompressionMode` = `Uncompressed` / `LZ4` / `LZMA` | `LZ4` | Uncompressed "is largest on disk, and fastest to load"; LZ4 "is a chunk-based compression which provides the ability to load parts of the file without needing to load it in its entirety" — "Unity individually compresses each 128 KB chunk" ([Manual 6000.1](https://docs.unity3d.com/6000.1/Documentation/Manual/assetbundles-compression-format.html)); LZMA "provides the smallest bundle size, but is slow to load" — "Use LZMA for all remote content, but not for any local content" [A2.3]. "you must decompress the entire file into RAM to read an asset from archives compressed with LZMA" and "The Web platform doesn't support LZMA compression" [Manual 6000.1]. Cached remote LZMA is recompressed on write: "For downloaded bundles, LZMA avoids the slow load time by recompressing the downloaded bundle when storing it in the AssetBundle cache. By default, bundles are stored in the cache with LZ4 compression." [A2.3] (same mechanism at [Manual 6000.3](https://docs.unity3d.com/6000.3/Documentation/Manual/assetbundles-optimizing.html): "When `Caching.compressionEnabled` is true (the default), downloaded AssetBundles are recompressed to LZ4 and stored in the cache") → slow first run + a second device-side copy. "Compression doesn't affect in-memory size of your loaded content." [A2.2] Do **not** read "Uncompressed = fastest" as universal — A2.3 qualifies it: "On most platforms, loading LZ4-compressed bundles is CPU bound, and loading uncompressed bundles is faster. On platforms that have low IO speeds and high CPU speeds, LZ4 loading can be faster." |
| **Include In Build** (`IncludeInBuild`) | Pass-through to the group: `get => Group == null \|\| Group.IncludeInBuild` `[MIRROR]` | `true` | An excluded group whose assets are still referenced is a shipped-content bug, not an optimization |
| **Use Asset Bundle Cache** (`UseAssetBundleCache`) | `m_UseAssetBundleCache` tooltip: "If true, the Hash value of the asset bundle is used to determine if a bundle can be loaded from the local cache instead of downloaded. (Only applies to remote asset bundles)" `[MIRROR, A2.3–A4.0]` (the generated API summary for this property is a copy-paste of the CRC summary — trust the tooltip). Manual: "Enable this property to cache remotely distributed bundles." [A2.3] | `true` | Off ⇒ re-download every session. On ⇒ device storage becomes a budget you must measure ([remote-content.md](remote-content.md)) |
| **Asset Bundle CRC** (`UseAssetBundleCrc`, `UseAssetBundleCrcForCachedBundles`) | UI tri-state: Disabled ("Never check bundle integrity") / "Enabled, Including Cached" ("Always check bundle integrity") / "Enabled, Excluding Cached" ("Check integrity of bundles when downloading") [A2.3]. **The coupling between the two properties is version-scoped — do not assume it.** At mirror `master` (4.0.1) the setters are coupled: `UseAssetBundleCrc`'s setter runs `if (!value) UseAssetBundleCrcForCachedBundles = false;`, and the cached setter forces `UseAssetBundleCrc = true`. At mirror tag **`2.3.16` both setters are plain** — no cross-assignment — so on 2.x a script that sets only the cached flag can leave the stale (CRC off, cached on) combination `[MIRROR]` | both `true` | Per-load CRC reads and hashes the whole bundle — "Checking for a change in the file requires the entire AssetBundle to be decompressed and the check processed on the uncompressed bytes" [A2.3]; Unity recommends CRC **at download time, not per load**: "It's recommended to perform CRC checks only once, at download time, rather than at every AssetBundle load, especially on platforms with weak CPUs" ([Manual 6000.3](https://docs.unity3d.com/6000.3/Documentation/Manual/assetbundles-optimizing.html)). A2.3's own default guidance: "For remote AssetBundles, Enabled, Excluding cache is a good default." |
| **Request Timeout / Redirect Limit / Retry Count** (`Timeout`, `RedirectLimit`, `RetryCount`) | Timeout tooltip: "Attempt to abort after the number of seconds in timeout have passed, where the UnityWebRequest has received no data. (Only applies to remote asset bundles)"; attribute is `[Min(0)]` with "Use 0 for no timeout" — **not** a `[Range]` clamp `[MIRROR, A2.3–A4.0]`. `m_RedirectLimit` `[Range(-1, 128)]`, manual: "Set to -1 for no limit" [A1.21]; `m_RetryCount` `[Range(0, 128)]` | `0` / `-1` / `0` | Timeout is an **idle** timeout, not a wall-clock deadline for a large download — the A2.3 schema page's looser gloss ("The timeout interval for downloading remote bundles") invites exactly that misreading. Do not review it as a download budget. > Unverified: whether 1.x used `[Range(0, short.MaxValue)]` here — check `m_Timeout`'s attribute in `Library/PackageCache/com.unity.addressables@*/Editor/Settings/GroupSchemas/BundledAssetGroupSchema.cs` for the project's version |
| **Build & Load Paths** (`BuildPath`, `LoadPath`, `SelectedPathPairIndex`) | Profile-variable references evaluated at build time (`ProfileValueReference.GetValue(settings)`, `.Id`) | Local pair on the default template | Decides local vs remote, therefore patchability, cache participation, and whether LZMA is defensible. Details in [remote-content.md](remote-content.md) |
| **Cache Clear Behavior** (`AssetBundledCacheClearBehavior`) | enum `BundledAssetGroupSchema.CacheClearBehavior` = `ClearWhenSpaceIsNeededInCache` ("Bundles are only removed from the cache when space is needed") / `ClearWhenWhenNewVersionLoaded` (sic — literal double *When*; "Bundles are removed from the cache when a newer version has been loaded successfully") `[MIRROR]`, same two members on the [A2.3 API page](https://docs.unity3d.com/Packages/com.unity.addressables@2.3/api/UnityEditor.AddressableAssets.Settings.GroupSchemas.BundledAssetGroupSchema.CacheClearBehavior.html). The manual says only "Determines when an installed application clears AssetBundles from the cache." [A2.3] | `ClearWhenSpaceIsNeededInCache` — `m_CacheClearBehavior = CacheClearBehavior.ClearWhenSpaceIsNeededInCache` `[MIRROR, A2.3–A4.0]`. Honors `UseDefaultSchemaSettings` | So the **default is** the space-driven behavior: superseded bundle versions accumulate on device for frequently patched titles. Measure device storage, not only download size |
| **Use UnityWebRequest for Local Asset Bundles** (`UseUnityWebRequestForLocalBundles`) | Forces local bundles through UWR instead of `AssetBundle.LoadFromFileAsync` | `false` | Documented uses: local LZMA recompressed to LZ4 in the cache (**two copies on device**, slow first load), Android bundles "compressed with the default APK compression", and — **only "If you use UnityWebRequest and have caching disabled"** — loading the whole bundle into the memory cache, which "increases your runtime memory usage, but may improve loading performance as it eliminates disk seeking after the initial AssetBundle load" ([A2.3 LoadingAssetBundles](https://docs.unity3d.com/Packages/com.unity.addressables@2.3/manual/LoadingAssetBundles.html)) |
| **Catalog inclusion** (`IncludeAddressInCatalog`, `IncludeGUIDInCatalog`, `IncludeLabelsInCatalog`) | Drop address/GUID/label strings from the catalog | all `true` | The only levers besides bundle count that attack catalog size directly. "You must include GUID strings to access an asset with an AssetReference" [A1.21] |

### Effective value ≠ serialized value

Several getters honor `UseDefaultSchemaSettings` and fall back to `GetDefaultSchemaSettings()` — verified for `Compression`, **`AssetBundledCacheClearBehavior`**, `UseAssetBundleCache`, `UseAssetBundleCrc`, `UseAssetBundleCrcForCachedBundles`, `BundleNaming` `[MIRROR, A2.3–A4.0]` (mirror `master` adds `StripDownloadOptions` to the same list). Note that this set includes the two settings whose group-level value the notes previously called "not captured" — Bundle Naming Mode and Cache Clear Behavior — so for those the serialized field is doubly untrustworthy. When you read a group's serialized `.asset` YAML, **check `m_UseDefaultSchemaSettings` first**; otherwise you will report a compression setting the build never used.

### Commonly set wrong

Symptom → detect → fix entries for these live in [pitfalls.md](pitfalls.md); this table is the settings-side index.

| Setting | Typical wrong value | Why it bites |
|---|---|---|
| Compression | `LZMA` on a local group | Whole-archive decompression before first access; unsupported on Web; "fixing" it with UWR-for-local gives a second on-device copy |
| Asset Load Mode | `AllPackedAssetsAndDependencies` chosen as a "speed" flag on a large group | Whole-bundle residency with un-incremented refcounts, reclaimed only by an unload sweep the app does not control |
| Asset Bundle CRC | "Enabled, Including Cached" on large local bundles | Hashes the whole bundle on every load |
| Internal Asset Naming Mode | Flipped to `Dynamic` after release | Content state data becomes invalid (docs forbid it) and ids churn with entry changes |
| Internal Bundle Id Mode | `GroupGuidProjectIdEntriesHash` on an updateable group | Internal bundle id moves on entry add/remove → cache version issues |
| Use Asset Bundle Cache | Disabled on a remote group | Full re-download every session |
| Bundle Mode | `PackSeparately` on folder entries, expecting per-asset bundles | You get one bundle per folder |
| Include In Build | Disabled to "save space" on a group still referenced | Missing content at runtime |

---

## 3. Packing-mode decision procedure (driven by runtime usage)

Folder taxonomy ("they are all characters") is not an input. These are:

| Input | How to obtain it | What it moves |
|---|---|---|
| Co-load probability | Which keys are requested inside one gameplay transition — instrument the asset service ([asset-ownership.md](asset-ownership.md)) or read the Addressables Profiler module's loaded-bundle set per scenario | Pack Together vs Separately; cohort boundaries |
| Usage frequency | How often a key is requested per session | Whether the bundle should stay resident |
| Lifetime | Scope that owns it (app / lobby / battle / screen) | Bundle boundaries must not straddle scopes: you cannot unload part of a bundle |
| Update cadence | Which assets change per patch; git history per asset folder | Volatility split (see below) |
| Download priority | Must-have-before-first-play vs on-demand | Local vs remote group split, bundle count on the critical path |
| Asset size | Build report per-asset Total Size / Size from Streamed Data | Whether one asset dominates a bundle |
| Shared dependencies | Build report "Data from Other Assets" + Report window → Potential Issues → Duplicated Assets | Whether a shared bundle is needed before splitting |
| Platform | Web (no LZMA, no thread pool), mobile (install size, storage, flaky networks), console/desktop | Compression, remote bundle size cap |
| Memory budget | Memory Profiler peak in the worst scenario ([profiling.md](profiling.md)) | Bundle size ceiling; peak favors smaller bundles |
| CDN / patch constraints | Cache policy, catalog versioning, patch-size target | Naming mode, volatility split, whether hash churn is tolerable |

**Procedure.**
1. Establish the version scope (Addressables 1.x vs 2.x) — [sources.md](sources.md).
2. Get a Build Layout Report for the current layout (§6). Without it, everything below is a hypothesis, and you must label it as one.
3. List the runtime scenarios (boot, lobby, match start, event screen). For each, write the set of keys actually requested.
4. Cluster keys by **co-load set ∩ same lifetime ∩ same update cadence**. Those clusters are candidate bundles, regardless of folders.
5. Extract the intersection of dependencies across clusters into explicit shared groups (§4) — before splitting, not after.
6. Apply volatility: the one directional rule the docs give — "Organize content that you don't expect to update often in groups set to groups with **Prevent Updates.** enabled. You can safely set up these groups to produce fewer, larger bundles because your users usually won't need to download these bundles more than once" and "Organize content you expect to change often into groups with **Prevent Updates** disabled… you should set up these groups to produce smaller bundles containing fewer assets." ([A2.0 content-update-build-settings](https://docs.unity3d.com/Packages/com.unity.addressables@2.0/manual/content-update-build-settings.html)). The exact semantics of the Prevent Updates checkbox and a documentation contradiction around it are in [content-update.md](content-update.md) — read it before quoting the checkbox.
7. Rebuild, re-report, compare the nine quantities in §7. Keep or revert on evidence.

### Worked example A — "Character Group: 500 characters, Pack Together"

Not wrong because it is one bundle; wrong because the setting was chosen from taxonomy and it fuses three independent axes.

What actually breaks:
- **Unload granularity.** "You can load an AssetBundle, or its partial contents, but you can't unload part of an AssetBundle" (`memory-assets.md` `[MIRROR]`). Loading character #7 keeps all 500 resident until the last handle is released.
- **Patch granularity.** One changed character republishes the whole bundle (docs' dynamic-content rule, step 6).
- **Download granularity.** A remote bundle that large restarts from zero on connection loss: "UnityWebRequest, which Unity uses to download assets doesn't resume failed downloads." [A2.7]
- **Load cost per request.** Everything in the bundle's dependency set loads with it (§1, dependency granularity).

Alternatives and what decides between them:

| Option | Wins when | Costs | Deciding evidence |
|---|---|---|---|
| Keep Pack Together | All 500 are genuinely loaded and unloaded as a unit (e.g. a full roster preloaded on a local platform), cadence uniform and slow | Peak memory = whole bundle; patch = whole bundle | Memory Profiler peak with one character in use ≈ peak with all in use; patch diff for a one-character change |
| Shared-dependency bundle + per-character bundles | Characters are requested independently and few at a time; the shared set (shaders, common materials, skeletons, shared animations) is large relative to per-character bytes | ~500 bundles: per-bundle fixed overhead ×N, catalog growth, download queueing at `MaxConcurrentWebRequests`, one more bundle in every dependency chain | Duplicated bytes before the split (Duplicated Assets view); after the split: total build size, catalog size, bundles loaded per match (Profiler module), peak memory |
| Cohort bundles (chapter / event / roster tier) + shared bundle | Characters arrive and retire in groups the player unlocks together; cadence differs per cohort | Coarser than per-character; a cohort change republishes the cohort | Co-load sets per scenario; per-cohort patch history; download completion rate per cohort size |
| Pack Together By Label on a single orthogonal label axis | Labels already encode exactly one real dimension (chapter, tier) and the label sets are few and disjoint | Bundle count follows unique label **sets** — free-form tagging explodes it | Distinct label-set count vs resulting bundle count in the report |

Deciding evidence, ordered: (1) duplicated bytes in the current report — if the shared set is large, extract it first and re-measure before touching Bundle Mode at all; (2) bundles loaded per representative scenario; (3) Memory Profiler peak for the worst scenario; (4) patch bytes for a realistic one-character change; (5) download completion rate on your worst supported network. If a proposal cannot name which of these it improves and which it worsens, it is not a proposal.

### Worked example B — the mirror-image error: "Pack Separately on the same 500"

Symptoms: total build size grows while asset count does not (every shared non-Addressable material/texture duplicated per bundle, [A2.7]), catalog grows ("Bundle information can bloat the catalog… Thousands of bundles of data can increase the size of the catalog"), downloads queue at `MaxConcurrentWebRequests` (default **3** in Addressables 1.20.0+; **500** in ≤1.19.x; UI text: "2 to 4 concurrent downloads are recommended to reach the best download speeds" [A2.3]), and per-bundle fixed overhead multiplies (§7). Fix order: extract shared dependencies into their own group, then re-measure total size + catalog size before deciding the final granularity.

### Worked example C — live event mixed with core content

A group holding core UI plus this month's event skins: any event change re-publishes the shared bundle, so the patch is dominated by bytes that did not change. Evidence: two Build Layout Reports across the change; a bundle whose content mostly did not change shows a new hash. Fix: split by volatility per step 6, and check that the split did not create duplication (the event content probably shares the core atlas — §4). Patch-size engineering lives in [content-update.md](content-update.md).

---

## 4. Shared and implicit dependencies

**Definitions** (use these words precisely; source: [A2.2 AssetDependencies](https://docs.unity3d.com/Packages/com.unity.addressables@2.2/manual/AssetDependencies.html)):
- **Explicit** asset: added to a group, packed into that group's bundle.
- **Asset dependency**: "If an asset references other assets, then the referenced assets are dependencies of the original asset."
- **Implicit** asset: a non-Addressable dependency — "The referenced asset is implicitly included in the bundle, which is called an implicit asset."
- **AssetBundle dependency**: the dependency is itself Addressable elsewhere, so "bundle B is a dependency of bundle A."

**Duplication mechanism.** "If more than one Addressable references the same implicit asset, then copies of the implicit asset are included in each bundle containing a referencing Addressable… When an implicit asset is included in more than one bundle, multiple instances of that asset can be instantiated at runtime rather than the single instance that your game logic expects." [A2.2] The legacy manual is blunter: "the dependency Object will be copied into both AssetBundles. The duplicated dependency will also be instanced, meaning that the two copies of the dependency Object will be considered different Objects." ([Manual 2021.1](https://docs.unity3d.com/2021.1/Documentation/Manual/AssetBundles-Troubleshooting.html))

| Symptom | What you observe | Where to see it |
|---|---|---|
| Download / build size | Total build size rises with no new assets | Build report Summary: Total Build Size vs explicit asset count, across two builds |
| Duplicate runtime objects | Material/texture identity comparisons fail; static batching or GPU instancing splits; two "same" shaders active | Memory Profiler Unity Objects: same asset name twice; Report window → Potential Issues → Duplicated Assets |
| Memory | Resident bytes for one logical asset counted N times | Memory Profiler snapshot; Addressables Profiler module bundle rows |
| Patch size | A change to the shared asset re-publishes every bundle that copied it | Two Build Layout Reports diffed (UnityDataTools, §6) |

**Fixes** [A2.2]: "To stop this duplication, you can make the implicit asset an Addressable asset and include it in one of the existing bundles or add it to a different bundle." The legacy manual's equivalent set: co-locate the interdependent assets in one bundle; arrange loading so shared deps are never simultaneously active; or make every shared dependency its own bundle and manage load order. Accepting duplication is legitimate when the duplicating cohorts are mutually exclusive at runtime (region/locale/platform-exclusive content) or the duplicated asset is tiny relative to per-bundle overhead.

### Trap list

| Trap | Mechanism | Detect |
|---|---|---|
| **Built-in shaders / built-in assets bundle** | **The name of this bundle and of the setting that names it changed between 1.x and 2.x — get the version right before telling anyone what to look for.** [A1.x]: "Unity generates `unitybuiltinshaders` if any built-in shaders are used by assets included in the build"; the prefix is controlled by **Shader Bundle Naming Prefix**; enum `ShaderBundleNaming` = `Custom` / `DefaultGroupGuid` / `ProjectName` — **there is no `Disabled`**: the bundle is produced when needed, you only name it ([A1.21 build-shared-assetbundles](https://docs.unity3d.com/Packages/com.unity.addressables@1.21/manual/build-shared-assetbundles.html), [A1.20 API](https://docs.unity3d.com/Packages/com.unity.addressables@1.20/api/UnityEditor.AddressableAssets.Build.ShaderBundleNaming.html)). [A2.x+]: the bundle is `unitybuiltinassets` and "contains assets required by the player and any built-in shaders used by assets included in the build"; the UI setting is **Built In Bundle Naming Prefix** ("Choose how to name the bundle produced for Unity built in resources") and the property is `BuiltInBundleNaming` — serialized `m_BuiltInBundleNaming`, `[FormerlySerializedAs("m_ShaderBundleNaming")]`, default `ProjectName` (verified at mirror tags 2.0.8 / 2.2.2 / 2.3.1 / 2.3.16 and `master`) `[MIRROR]`; ([A2.3 build-shared-assetbundles](https://docs.unity3d.com/Packages/com.unity.addressables@2.3/manual/build-shared-assetbundles.html), [A2.3 settings reference](https://docs.unity3d.com/Packages/com.unity.addressables@2.3/manual/AddressableAssetSettings.html)) | Build report "Built-in bundles" section |
| **MonoScript bundle** | "Choose how to name the bundle that contains all MonoScripts. The bundle ensures that Unity loads all Monoscripts before any MonoBehaviours can reference them. It also decreases the number of duplicated or complex Monoscript dependencies and so, reduces runtime memory overhead." [A2.3] UI setting: **MonoScript Bundle Naming Prefix**. Added [1.18.2] to improve "multi bundle dependencies to the same MonoScript". **`Disabled` is version-scoped**: in 1.x the option doubles as an on/off switch — "To enable or disable the MonoScript AssetBundle change the MonoScript Bundle Naming Prefix option" [A1.21] — but the changelog for **[2.0.3] (2023-08-27)** says "Added shared bundle settings to AddressableAssetSettings. Monoscript bundle is always enabled", and the [A2.3 `MonoScriptBundleNaming` API](https://docs.unity3d.com/Packages/com.unity.addressables@2.3/api/UnityEditor.AddressableAssets.Build.MonoScriptBundleNaming.html) lists only `Custom` / `DefaultGroupGuid` / `ProjectName`. Source default is `ProjectName` (`m_MonoScriptBundleNaming = MonoScriptBundleNaming.ProjectName`, mirror 2.3.16 and `master`) `[MIRROR]` — so on 2.x do not tell a team to disable it | Build report Summary: Total MonoScript Size; per-serialized-file MonoScript count |
| **Shared-bundle inheritance (both of the above)** | They derive build options from a group, and *which* group is version-scoped. [A1.21]: "Shared AssetBundles derive their build options from the default `AddressableAssetGroup`. By default this group is named Default Local Group (Default) and uses local build and load paths. In this case the shared bundles cannot be updated as part of a Content Update, and can only be changed in a new player build." And: "The Check for Content Update Restrictions tool fails to detect the changes to the bundle because it is only generated during the content build. Therefore, if you plan on making content changes to the shared bundles in the future, set the default group to use remote build and load paths and set its Update Restriction to **Can Change Post Release**." [A2.x+] adds an override: **Shared Bundle Settings** — "Determines the group whose settings used for shared bundles (Monoscript and UnityBuiltInAssets). By default this is the default group" — plus **Shared Bundle Settings Group**, so on 2.x check that pair before assuming the default group ([A2.3 settings reference](https://docs.unity3d.com/Packages/com.unity.addressables@2.3/manual/AddressableAssetSettings.html)) | The shared-bundle source group's build/load paths + update restriction; shader changes that never reach live clients → see [content-update.md](content-update.md) |
| **Sprite atlases** | **Two different behaviors, and the doc's numbers belong to different scenarios — do not merge them** ([A2.0 AddressablesAndSpriteAtlases](https://docs.unity3d.com/Packages/com.unity.addressables@2.0/manual/AddressablesAndSpriteAtlases.html)). (a) *Addressable sprites/textures* in three groups: no atlas → three ≈500 KB bundles; **non-Addressable atlas → the texture is NOT duplicated** — "Unity still generates three AssetBundles, but they're not the same size. One of the AssetBundles contains the atlas texture and uses about 1500KB. The other two AssetBundles only contain sprite metadata and list the atlas AssetBundle as a dependency", and "the sprites are dependent on the SpriteAtlas texture to load, and yet that texture is not built into all three AssetBundles, but is instead built only into one"; Addressable atlas → four bundles, and "The three AssetBundles with the sprites are each only a few KB" plus one ≈1500 KB atlas bundle. (b) *Addressable prefabs each depending on its own sprite*: non-Addressable atlas → **the texture IS duplicated**, "All three AssetBundles are approximately 1500KB"; Addressable atlas → "three AssetBundles of about 500KB and one of approximately 1500KB". In case (a) placement is unmanaged but stable: "Although you can't control which AssetBundle contains the texture, the process is deterministic, so the same AssetBundle contains the texture through different rebuilds." Legacy rule that still explains observed behavior: an auto-generated atlas "will be assigned to the AssetBundle containing the Sprite Objects from which the sprite atlas was generated" ([Manual 2021.1]) | Duplicated Assets view lists the atlas texture; the same texture size appears in several bundles. Ask which of (a)/(b) the project is before predicting duplication |
| **Scenes** | "An AssetBundle containing a scene automatically includes all assets referenced in that scene unless they are explicitly assigned to a separate AssetBundle" ([Manual, AssetBundles-Preparing](https://docs.unity3d.com/Manual/AssetBundles-Preparing.html)). Two scene bundles sharing a non-Addressable environment set duplicate it wholesale; scenes are also always in their own bundle (§1) | Large implicit-asset lists inside scene bundles in the report |
| **Sub-object references** | A direct `AssetReference` to a sub-object pulls the whole parent asset in; an Addressable object referencing a sub-object includes only that sub-object as an implicit dependency [A2.2]. This is why "one mesh from a 40-mesh FBX" drags the FBX in | Per-asset Total Size vs the size you expected; External/Internal References fields |
| **ScriptableObject graphs** | *Derived*, not from a dedicated doc page: an SO referencing other SOs, prefabs, sprites and audio drags each non-Addressable node into the bundle of every SO bundle that reaches it (mechanical consequence of the explicit/implicit rules above). Config-driven games commonly ship the whole balance database into several bundles this way | "Data from Other Assets" per serialized file; Duplicated Assets view. Present the mechanism as a derivation and ask for the report rather than asserting a rule of thumb |
| **Shader variants** | Verified: built-in shaders are extracted to the shared built-in bundle (`unitybuiltinshaders` on 1.x, `unitybuiltinassets` on 2.x+ — see the first row); custom shaders/materials follow the ordinary implicit-asset rule. > Unverified: how ShaderVariantCollections, SRP shader stripping, or per-bundle variant sets interact with Addressables packing, and whether identical variants are deduplicated across bundles. Verify against the SRP/shader-stripping manual for the project's Unity version and a shader-variant report before asserting anything variant-level | Ask for a build report **and** a shader variant report; do not reason from bundle names |

---

## 5. Analyze rules: evidence, not auto-remediation

| Rule (exact name) | Fixable | Detects |
|---|---|---|
| **Check Duplicate Bundle Dependencies** | yes | Implicit assets pulled into more than one bundle: "Duplicated assets result from assets in different groups sharing dependencies, for example two Prefabs that share a material existing in different Addressable groups." [A1.21] |
| **Check Resources to Addressable Duplicate Dependencies** | no (informational) | Overlap between `Resources` content and Addressables content |
| **Check Scene to Addressable Duplicate Dependencies** | no (informational) | Assets in build scenes also pulled into bundles |
| **Bundle Layout Preview** | no (informational) | Projected bundle layout per group |

Open it at `Window > Asset Management > Addressables > Analyze`, or from the Groups window at `Tools > Window > Analyze`. Window operations, named on the [A2.5 page](https://docs.unity3d.com/Packages/com.unity.addressables@2.5/manual/editor/tools/AnalyzeTool.html) (the [A1.21 page](https://docs.unity3d.com/Packages/com.unity.addressables@1.21/manual/AnalyzeTool.html) describes the same buttons as unlabeled A–F callouts): *Analyze Selected Rules*, *Fix Selected Rules*, *Clear*, *Options (gear icon)* for import/export of results — plus the two grouping items *Fixable Rules* / *Unfixable Rules*. Note the 2.x doc moved to `manual/editor/tools/`.

**Cost.** Verbatim, identical on the A1.21 and A2.5 pages: "This rule checks for potentially duplicated assets, by scanning all groups with `BundledAssetGroupSchema`s and projecting the asset group layout. This essentially requires triggering a full build, so this check is time-consuming and performance-intensive." It is a build-cost operation, not a cheap CI lint. For routine duplication monitoring use the normal build's Report window (§6).

**Version scope.** The Analyze Rule API/tool was **removed in Addressables 2.0.3 – 2.2.x and restored in 2.3.1+** (package `CHANGELOG.md`: "[2.0.3] - 2023-08-27 … Removed the Analyze Rule API and corresponding tool"; "[2.3.1] - 2024-09-24 … Added back Analyze Rule toolset"). On a 2.0–2.2 project, do not send the reviewer to a window that does not exist — use the Report window instead. (There is no official statement that Analyze is deprecated in favor of the Report window; it is still documented at A2.5. Do not claim deprecation.)

**What the Fix actually does** (verified in `Editor/Build/AnalyzeRules/CheckBundleDupeDependencies.cs` at mirror `master` `[MIRROR]` — re-check the literals for the project's package version): `CanFix => true`; rule name literal `"Check Duplicate Bundle Dependencies"`; the fix calls `settings.CreateGroup("Duplicate Asset Isolation", false, false, false, null, typeof(BundledAssetGroupSchema), typeof(ContentUpdateGroupSchema))`, i.e. a group named **`"Duplicate Asset Isolation"`** carrying both of those schemas; the duplication predicate is `implicitGuids` (`Dictionary<GUID, List<string>>`, implicit-asset GUID → bundle files) filtered `where dupeGuid.Value.Distinct().Count() > 1`. Docs: "run the fix operation on this rule to create a new Addressable group to which to move all dependent assets." [A1.21]

**Why running Fix blindly can be wrong:**

| Reason | Statement |
|---|---|
| Multi-object false positives | "If one mesh is in 'GroupA' and another is in 'GroupB', this rule will think that the FBX is shared, and extract it into its own group if you run the fix operation. In this edge case, running the fix operation is actually harmful, as neither group would have the full FBX asset." [A1.21, repeated at A2.5] |
| Duplication is sometimes correct | "If assets will never be requested by the same set of users (for example, region-specific assets), then you might want duplicate dependencies, or they might be inconsequential." [A1.21] |
| It rewrites your topology as a side effect | *Derived* from the source behavior above plus §1 and step 6: everything moves into one new group whose bundles become a dependency of many previously independent bundles → higher bundle count, more cross-bundle fan-out (more bundles resident per load), and previously-static content lands in a fresh group whose update restriction, build/load paths and compression may not match the release. On a live title this can turn a small patch into a large one |

Unity itself treats the built-in fix as a starting point: the A1.21 Analyze page points at a "Custom analyze rule project" in the samples repo, and that path resolves — [`Addressables-Sample/Advanced/CustomAnalyzeRule`](https://github.com/Unity-Technologies/Addressables-Sample/tree/master/Advanced/CustomAnalyzeRule). The package also exposes base classes for this: `AnalyzeRule`, `BundleRuleBase`, `CheckBundleDupeDependencies`, `CheckResourcesDupeDependencies`, `CheckSceneDupeDependencies`, registered via `AnalyzeSystem.RegisterNewRule<RuleType>()` [A1.21].

**Stance.** Treat the rule's *report* as the deliverable. For anything shipped, move shared dependencies by hand into purpose-built groups whose compression, locality and update restriction match their volatility, then re-measure. Community write-ups recommending a specific Bundle Mode for the "Duplicate Asset Isolation" group are unverified — do not repeat them as official guidance.

---

## 6. Build Layout Report as primary evidence

**Enable:** Edit > Preferences > Addressables > **Debug Build Layout** (macOS: Unity > Settings). "Producing the report increases build time." ([A2.7](https://docs.unity3d.com/Packages/com.unity.addressables@2.7/manual/BuildLayoutReport.html), A2.6, [A1.21](https://docs.unity3d.com/Packages/com.unity.addressables@1.21/manual/BuildLayoutReport.html); [A1.18 → A2.7])

| Artifact | Path | Version scope |
|---|---|---|
| Build layout report (text) | `Library/com.unity.addressables/buildlayout.txt` on the [A1.18 page](https://docs.unity3d.com/Packages/com.unity.addressables@1.18/manual/BuildLayoutReport.html); the A1.21 page writes it without an extension (`…/buildlayout`) | A1.18–A1.21 |
| Build layout report (JSON) | `Library/com.unity.addressables/buildlayout.json` — the A2.7 page names JSON only | A2.x (json/txt Preferences option added [1.20.0], 2022-04-20) |
| Per-build reports for the Report window / Profiler module | `<Project Directory>/Library/com.unity.addressables/buildReports` — "Each build you make creates a new build report file in this directory" ([A2.6 ProfilerModule](https://docs.unity3d.com/Packages/com.unity.addressables@2.6/manual/ProfilerModule.html)) | A1.21.8+, A2.x |
| Report window | Window > Asset Management > Addressables > **Addressables Report**; "You must use Unity Editor version 2022.2 or newer" ([A2.6 report window reference](https://docs.unity3d.com/Packages/com.unity.addressables@2.6/manual/addressables-report-window.html)). Added at **[1.21.8] - 2023-02-09** — the changelog calls it "Addressables Build Report window added. Compatible with Unity Editor 2022.2+", the docs call it *Addressables Report*; both names refer to the same window | A1.21.8+, A2.x |
| Auto-open | **Open Addressables Report** preference — "If you enable the Open Addressables Report setting, then the Addressables Report window automatically opens with the report after the build completes" [A2.7] | A2.x |

**Which field answers which question** (enumeration from the A1.21 page, the most explicit; A2.6/A2.7 summarize the same content):

| Question | Field / location |
|---|---|
| How many bundles did this layout actually produce? | Summary → **Total Bundle**: "The number of AssetBundles created by the build, including how many contain Scene data" [A1.21] — so the field gives you the total *and* the scene-bundle sub-count; per-group bundle count |
| Is this bundle too coarse for the request pattern? | Per-bundle **Explicit Assets** list + per-asset **Total Size**; Report window → Explore → AssetBundles |
| What implicit assets did I ship, and where? | Per-serialized-file **"Data from Other Assets"**; Report window → Potential Issues → **Duplicated Assets** ("all of the non-Addressable assets that are duplicated between multiple bundles in your build") |
| Which bundles load together whether I want it or not? | Per-bundle **Bundle Dependencies** and **Expanded Bundle Dependencies** |
| Why is this asset so big? | Per-asset **Size from Objects** vs **Size from Streamed Data**; per-serialized-file sections (`.resS`, `.resource`, `.sharedAssets`) |
| Are scripts/shaders a shared hub? | Summary → **Total MonoScript Size**; **Built-in bundles** section |
| Did the group's effective settings match intent? | Per-group **schemas and settings** |
| What changed between two builds? | Diff two reports; [UnityDataTools](https://github.com/Unity-Technologies/UnityDataTools/blob/main/Documentation/addressables-build-reports.md) is run "on a directory containing Addressables build reports" (i.e. the `buildReports` files, not only `buildlayout.json`) and stores the data "across multiple related tables in the SQLite database prefixed with `addressables_`" — `addressables_builds`, `addressables_build_groups`, `addressables_build_group_schemas`, `addressables_build_schemas`, `addressables_build_bundles`, `addressables_build_bundle_dependent_bundles`, … — where "Each build report is assigned a unique id … This allows you to compare builds against each other" |
| Did the layout hold at runtime? | Addressables **Profiler module** — requires Debug Build Layout, a matching report in `buildReports`, and a non-AssetDatabase Play Mode Script; see [profiling.md](profiling.md) |

**Mandatory reasoning loop.** Observation → Build Layout evidence → hypothesis → packing change → rebuild → compare. Name which report field or profiler counter moves at each step, and label statements as *hypothesis* until the second report exists. "Pack Separately is faster" with no report on both sides is not a finding.

**When the report is missing**, do not guess. Ask for, in this order:
1. Addressables package version and Unity version (version-probe procedure: [sources.md](sources.md)).
2. A build of the **target platform** (not Editor/AssetDatabase play mode) with Debug Build Layout enabled, and the resulting `buildlayout.json` / `buildlayout` plus the `buildReports` file.
3. `AddressableAssetSettings.asset` and the group + schema assets (or the audit output from §10).
4. Which Play Mode Script and which profile were used.
5. For patch questions: two reports — before and after a representative content change.
Until (2) exists, every packing statement you make must be marked as a hypothesis with the measurement that would confirm it.

---

## 7. Bundle size vs bundle count

Both directions have real, documented mechanisms. There is no universal winner and no defensible universal number.

| Many small bundles cost | Mechanism |
|---|---|
| Per-bundle fixed memory | Four enumerated per-AssetBundle structures: the **loading cache** ("Stores recently accessed pages of an AssetBundle file. Use `AssetBundle.memoryBudgetKB` to control its size"), **TypeTrees** ("Each serialized file in an AssetBundle contains a TypeTree for each object type in that file"; "When Unity loads an AssetBundle, it loads all TypeTrees and keeps them in memory for the AssetBundle's lifetime… Unity shares identical TypeTrees between AssetBundles"), the **table of contents** ("The size of the table of contents data increases with the number of assets explicitly included in the AssetBundle, and the length of the string names used to map them"), and the **preload table** where "Each preload entry uses 64 bits of memory and can reference objects in other AssetBundles" ([Manual 6000.3](https://docs.unity3d.com/6000.3/Documentation/Manual/assetbundles-optimizing.html)). Do **not** count the 1 MB PersistentManager figure as per-bundle overhead: the same page describes it as *shared* — "The PersistentManager uses a shared cache (`PooledFileCacherManager`) for pages of data read from SerializedFiles within AssetBundles. Its default size is 1MB." Addressables docs: "Each bundle has memory overhead. Hundreds of bundles loaded in memory at once, can use a noticeable amount of memory." [A2.7] |
| Download concurrency | "There are concurrency limits for downloading bundles. If you have thousands of bundles you need all at once, they can't all be downloaded at the same time." [A2.7] Bounded by `MaxConcurrentWebRequests` — `Mathf.Clamp(value, 1, 1024)`; `m_maxConcurrentWebRequests = 3` from **[1.20.0] - 2022-04-20** ("Set default max concurrent Web requests value to 3"), `= 500` at mirror tags 1.18.19 and 1.19.19 `[MIRROR]` — plus the CDN/HTTP layer |
| Catalog growth | "Bundle information can bloat the catalog… Thousands of bundles of data can increase the size of the catalog." [A2.7] |
| Duplication | Separate bundles referencing the same non-Addressable asset each get a copy [A2.7] — §4 |
| Dependency fan-out | Each extra shared bundle is one more bundle loaded per request (§1) |
| Cache bookkeeping | More cache entries; with the default Cache Clear Behavior superseded versions persist until space pressure (§2) |

| Few large bundles cost | Mechanism |
|---|---|
| No download resume | "UnityWebRequest, which Unity uses to download assets doesn't resume failed downloads. If a large AssetBundle is downloading and your user loses connection, the download is started over." [A2.7] |
| Unload granularity | "Items can be loaded individually from AssetBundles, but can't be unloaded individually." [A2.7] A bundle keeps its own refcount and only unloads (with everything inside it) at zero [A1.20 MemoryManagement] |
| Peak memory | Loading one asset makes the whole bundle resident, plus every bundle it depends on (§1) |
| Patch granularity | Any change republishes the whole bundle for dynamic-content groups (§3 step 6) |
| Decompression | Only for LZMA: whole content stream must be decompressed before first access. LZ4's 128 KB chunking means a large LZ4 bundle does **not** force whole-file decompression — so "large bundles are slow to load" is false for LZ4/uncompressed and often true for LZMA. Ask which compression first |
| Platform ceiling | Keep a bundle's content under the documented limit, verbatim [A2.7]: "Historically Unity hasn't supported files larger than 4 GB. Later versions of Unity support larger files, but there can still be issues. Aim to keep the content of a given AssetBundle under this limit for best compatibility across all platforms." Note it is a *compatibility* ceiling, not a performance target |

**The asymmetry to state out loud:** "Fewer, larger AssetBundles can minimize the total memory usage of AssetBundles. However, using many small AssetBundles can minimize the peak memory usage because Unity can quickly unload assets and AssetBundles." (`Documentation~/memory-assetbundles.md`, mirror `master` = package `4.0.1` `[MIRROR]`; the [A1.20 Memory management page](https://docs.unity3d.com/Packages/com.unity.addressables@1.20/manual/MemoryManagement.html) states the same trade-off in 1.x wording: "fewer, larger bundles can minimize the total memory usage of your AssetBundles… using a larger number of small bundles can minimize the peak memory usage") *Total* overhead favors fewer/larger; *peak* favors many/smaller. Which one you optimize is a project decision, not a best practice.

**Refuse universal numbers.** No official source gives a target bundle size. Do not write "aim for 5–10 MB" or "~X KB overhead per bundle". The only official numbers available, each with its source: LZ4's 128 KB chunks and uncompressed 16-byte alignment ([Manual 6000.1 compression-format](https://docs.unity3d.com/6000.1/Documentation/Manual/assetbundles-compression-format.html)); the 4 GB per-bundle compatibility ceiling [A2.7]; the 1 MB default *shared* PersistentManager page cache and 64 bits per preload-table entry ([Manual 6000.3](https://docs.unity3d.com/6000.3/Documentation/Manual/assetbundles-optimizing.html)); `MaxConcurrentWebRequests` clamp `Mathf.Clamp(value, 1, 1024)` `[MIRROR]` with "2 to 4 concurrent downloads are recommended to reach the best download speeds" [A2.3]; and Contiguous Bundles' figures, which come from the package **changelog `[1.13.1] - 2020-07-28`**, not a manual page: "In testing, performance improvements varied from 10% improvement over all, with improvements up to 50% for large complex assets such as extensive UI prefabs." Everything else is measured, per project.

**Do not** argue bundle count from iOS file-handle limits: the 255-handle problem is pre-Unity 5.3.2p2 history (documented historically in [Manual 2021.1]). Argue from per-bundle memory overhead, catalog size and concurrency instead.

**Measurement procedure that produces a project-specific answer.** Pick 2–3 candidate layouts (e.g. current, cohort-split, per-asset + shared). For each, build for the target platform with Debug Build Layout on and record:

| # | Quantity | Source |
|---|---|---|
| a | Total build size | Report Summary |
| b | Bundle count (incl. scene bundles) | Report Summary |
| c | Catalog size | Unity's own instruction: "Check the size of the catalog in the Streaming assets folder for a variety of bundle sizes to decide on the best balance of size and number of bundles for your mobile app." [A1.21+] |
| d | Bundles loaded per representative scenario | Addressables Profiler module ([profiling.md](profiling.md)) |
| e | Peak memory in that scenario | Memory Profiler snapshot, on device, non-Editor |
| f | Duplicated bytes | Duplicated Assets view / implicit-asset listings |
| g | Patch bytes for a representative content change | Two reports diffed ([content-update.md](content-update.md)) |
| h | Download completion time/rate on the worst supported network | CDN logs / analytics; download-size call at runtime ([addressables-runtime.md](addressables-runtime.md)) |
| i | Build time | CI |

Report the winner per quantity, not overall. Unity's directional guidance is explicitly conditional: for mobile "a larger number of smaller bundles can ensure that each bundle loads faster" but "Using too many small AssetBundles can create a large catalog that has a greater performance impact than using fewer large AssetBundles"; desktop — "download times are usually less important than runtime performance and loading times"; XR — minimize runtime loading, prefer preloading for frame-rate stability [A1.21+].

---

## 8. Determinism and hash churn

Patch size is a function of *how many bundle hashes moved*, not of how much content changed. Sources of movement:

| Cause | Mechanism | Fix / control |
|---|---|---|
| Output-based hashing + dependent names | "Because SBP calculates the content-based hash from the build outputs, it's more sensitive to changes compared to AssetBundle hashing, which Unity computes from the build inputs." And: "The SBP hash calculation isn't limited to the binary content of the AssetBundle. It also includes the names of all dependent AssetBundles referenced by the target AssetBundle." ([Manual 6000.0, determinism](https://docs.unity3d.com/6000.0/Documentation/Manual/build-deterministic-assetbundles-addressables.html)) | **Re-hashing a shared bundle re-hashes every bundle that depends on it.** A shared "common" bundle is both a duplication fix and a patch-amplification hub — freeze its content, or split its volatile parts out |
| `Unique Bundle IDs` | "Enable this property to make a unique name for a bundle in every build." [A2.3] Content-update docs: it lets you load a changed bundle while the original is still in memory, but "when enabled, any AssetBundles containing assets that reference a changed asset must also be rebuilt" [A2.0] | Disable unless you specifically need to swap a bundle already in memory after initialization; otherwise it is a standing patch-size tax |
| Editor version in headers | "the current version of the Unity Editor is recorded in the AssetBundle, specifically in the archive file header and header of each SerializedFile inside the archive"; `BuildAssetBundleOptions.AssetBundleStripUnityVersion` "Prevents the Unity Editor version from being recorded in the AssetBundle" by "using a placeholder version of \"0.0.0\"", and "The version information is purely informational and does not affect the ability to load the AssetBundle across different Unity versions" ([ScriptReference AssetBundleStripUnityVersion](https://docs.unity3d.com/ScriptReference/BuildAssetBundleOptions.AssetBundleStripUnityVersion.html)) | Addressables switch: **Strip Unity Version From AssetBundles** ("Enable this property to remove the Unity version from the bundle header", [A2.3]; added at **[1.18.9] - 2021-06-04**, "Added option on AddressableAssetSettings to strip the Unity version from the AssetBundle hash during build"). It changes bundle bytes once → do it in a full build |
| Internal naming churn | `Dynamic` asset naming renumbers ids when group entries change; `GroupGuidProjectIdEntriesHash` changes the internal bundle id on entry add/remove (§2) | Choose before first release; `GUID` when patch stability matters more than catalog bytes; never change either for an update build |
| Nondeterministic authoring/CI | Determinism page: "Avoid timestamps or build-date suffixes in AssetBundle names and use static identifiers or semantic versions"; ensure "The order of assigned Addressables and Addressable groups are deterministic" in editor automation and that "Each build environment has identical Addressable Asset Settings." | Deterministic group population, static identifiers, identical settings across build machines. Two builds of the same commit must produce identical hashes — test this in CI |
| Layout-changing build settings | `ContiguousBundles` (added **[1.13.1] - 2020-07-28**; the changelog, not a manual page, is where the "10% … up to 50% for large complex assets such as extensive UI prefabs" figures come from; the A2.3 UI text is only "Enable this property to produce a more efficient bundle layout. If you have bundles produced by Addressables 1.12.1 or earlier, disable this property to minimize bundle changes"), `NonRecursiveBuilding` (added **[1.18.2] - 2021-04-20**; A2.3: "Disabling this option invalidates previously built bundles because the rebuilt bundles have a different build layout"), **TypeTree Option** = `Include` / `Extract` / `Disable` (Extract: "Places TypeTree data in a separate file, which reduces the build size of Addressables. **Important**: This changes all AssetBundles in already deployed projects, so only use it in new projects" — added **[2.9.1] - 2026-02-16**, which states "This requires Unity 6.5+"; Disable: "Disables TypeTree data from AssetBundles, which removes the ability to load AssetBundles across different Unity versions" — added **[2.10.1] - 2026-04-07**) (`Documentation~/AddressableAssetSettings.md` `[MIRROR]` + package `CHANGELOG.md`) | All change bundle bytes → **full-build-only** decisions, never a mid-live-service flip |

Verify determinism with the build layout report and UnityDataTools, which is also what the determinism manual points at. How this feeds patch engineering, the content state file and update builds: [content-update.md](content-update.md).

---

## 9. Review questions

Ask these about the codebase and project settings before proposing any packing change. The full operational checklist and the review output template are in [review-checklist.md](review-checklist.md).

**Version and evidence**
- Addressables and Unity versions? (1.x vs 2.x changes tool availability: Analyze removed 2.0.3–2.2.x, restored 2.3.1+; Report window needs 1.21.8+ / Unity 2022.2+.)
- Is Debug Build Layout enabled in CI? Where is the last `buildlayout.json` / `buildReports` file from a target-platform build?
- Which Play Mode Script produced any profiling evidence? (AssetDatabase play mode has no bundles — memory and refcount conclusions from it are void.)
- Is this an AssetBundle content build, or **Content Directories**? Content directories are documented in the [Unity 6.6 Beta (6000.6) manual](https://docs.unity3d.com/6000.6/Documentation/Manual/content-directories-introduction.html) — "They're a replacement for the AssetBundle system… Content directories are compatible with the Addressables package" — and appear in the Addressables changelog from the 3.x/4.x entries, gated in source behind `ENABLE_CONTENT_DIRECTORIES`. The behavioral consequence is confirmed: "Content directories can unload individual assets when their reference count reaches zero, so releasing one asset doesn't depend on the others being released" (`Documentation~/memory-assets.md` `[MIRROR]`), so the "cannot unload part of a bundle" reasoning does not transfer. > Unverified: the exact minimum Editor build (a prior note said `6000.6.0b1`); the Addressables 3.0.0 and 4.0.1 `package.json` both declare only `"unity": "6000.0"`, so read the project's Editor version and whether `ENABLE_CONTENT_DIRECTORIES` is defined rather than quoting a beta build number.

**Group topology**
- For each group: entry count, Bundle Mode, and how many bundles it actually produced in the report? Do those three numbers agree with the team's mental model?
- Any group mixing scenes with non-scene assets (always ≥2 bundles)?
- Any folder entries under `PackSeparately` (folder granularity, not per-asset)?
- Any group using `PackTogetherByLabel`? How many **distinct label sets** exist in it?
- Any group with no `BundledAssetGroupSchema` (not built by the default script)?
- Does any group's `UseDefaultSchemaSettings` make its visible settings misleading?

**Runtime alignment**
- For the biggest bundles: which keys does gameplay actually request, and how many of the bundle's assets are never requested in that scenario?
- Which bundles are resident during the worst-case scenario, and which of them arrived only through bundle-level dependency fan-out?
- Where are shared dependencies (shaders, materials, atlases, skeletons, SO graphs) — one Addressable bundle, or duplicated?

**Volatility and delivery**
- Does any single group span both immutable core content and frequently changed live-event content?
- Which groups are local, which remote? Is the group that supplies **shared-bundle settings** local (which freezes the built-in bundle — `unitybuiltinshaders` on 1.x, `unitybuiltinassets` on 2.x+ — and the MonoScript bundle until the next player build)? On 1.x that group is always the default group; on 2.x+ check **Shared Bundle Settings** / **Shared Bundle Settings Group** first, because it can point elsewhere.
- Bundle Naming Mode vs the CDN's cache policy — hash-in-name or stable URLs?
- Is `Unique Bundle IDs` on, and does the team know it inflates every patch?
- Do two builds of the same commit produce identical bundle hashes?

---

## 10. Detection recipes

**Editor windows.** Groups: Window > Asset Management > Addressables > **Groups**; *Inspect Group Settings* "Selects the group asset in the Unity Project window and in the Inspector window" [A2.3]. Report: Window > Asset Management > Addressables > **Addressables Report**. Layout report toggle: Edit > Preferences > Addressables > **Debug Build Layout**.

**Grep the serialized data.** Field names below are verified in `BundledAssetGroupSchema.cs` / `ContentUpdateGroupSchema.cs` `[MIRROR, A2.x]`. Enum ints follow declaration order; confirm the mapping once by toggling the setting in the Inspector and diffing the `.asset` file — do not assume UI order equals declaration order (Bundle Naming Mode is the known example where they differ).

| Grep pattern | Reads |
|---|---|
| `m_BundleMode:` | `0` PackTogether, `1` PackSeparately, `2` PackTogetherByLabel |
| `m_Compression:` | `0` Uncompressed, `1` LZ4, `2` LZMA |
| `m_InternalIdNamingMode:` | `0` FullPath, `1` Filename, `2` GUID, `3` Dynamic |
| `m_InternalBundleIdMode:` | `0` GroupGuid, `1` GroupGuidProjectIdHash, `2` GroupGuidProjectIdEntriesHash |
| `m_UseAssetBundleCache:` / `m_UseAssetBundleCrc:` / `m_UseAssetBundleCrcForCachedBundles:` | remote cache + CRC policy |
| `m_UseUWRForLocalBundles:` | `1` ⇒ local bundles routed through UnityWebRequest (second on-device copy) |
| `m_Timeout:` / `m_RedirectLimit:` / `m_RetryCount:` | remote request policy (timeout is idle-only) |
| `m_IncludeInBuild:` / `m_ForceUniqueProvider:` | build participation |
| `m_IncludeAddressInCatalog:` / `m_IncludeGUIDInCatalog:` / `m_IncludeLabelsInCatalog:` | catalog-size levers |
| `m_StaticContent:` (in `ContentUpdateGroupSchema`) | the Prevent Updates flag — semantics and a doc contradiction in [content-update.md](content-update.md) |
| `m_BundleNaming:` | `0` AppendHash, `1` NoHash, `2` OnlyHash, `3` FileNameHash — **declaration order, and it is not the Inspector's order** (UI lists Filename / Append Hash to Filename / Use Hash of AssetBundle / Use Hash of Filename) |
| `m_AssetLoadMode:` | `0` RequestedAssetAndDependencies (explicit `= 0` in source), `1` AllPackedAssetsAndDependencies |
| `m_CacheClearBehavior:` | `0` ClearWhenSpaceIsNeededInCache, `1` ClearWhenWhenNewVersionLoaded |
| `m_UseDefaultSchemaSettings:` | `1` ⇒ **the group's own `m_Compression` / `m_CacheClearBehavior` / `m_UseAssetBundleCache` / `m_UseAssetBundleCrc*` / `m_BundleNaming` values are ignored** in favor of the default schema settings — read this before quoting any of them |

`AddressableAssetSettings.asset` is where the build-wide switches live: `UniqueBundleIds`, `ContiguousBundles`, `NonRecursiveBuilding`, `DisableVisibleSubAssetRepresentations`, `MonoScriptBundleNaming`, `MaxConcurrentWebRequests`, `buildSettings`, `groups`, `DefaultGroup`. **Two of these names moved and a grep for the old one silently returns nothing** `[MIRROR]`:

| Concept | Older name | Newer name | Where the boundary was observed |
|---|---|---|---|
| Built-in (shader) bundle naming | `m_ShaderBundleNaming` / `ShaderBundleNaming` | `m_BuiltInBundleNaming` / `BuiltInBundleNaming`, `[FormerlySerializedAs("m_ShaderBundleNaming")]` | old name in the A1.20/A1.21 docs; new name already present at mirror tag **2.0.8** and every later tag checked |
| Strip Unity version | `m_StripUnityVersionFromBundleBuild` | `mStripUnityVersion` / property `StripUnityVersion`, `[FormerlySerializedAs("m_StripUnityVersionFromBundleBuild")]` | old name still in force at mirror tag **2.3.16**; new name at mirror `master` (4.0.1). > Unverified: the exact release that renamed it — read the field for the project's version |

2.x+ also adds `m_SharedBundleSettings` / `m_SharedBundleSettingsCustomGroupIndex` (properties `SharedBundleSettings` / `SharedBundleSettingsCustomGroupIndex`, resolved by `GetSharedBundleGroup()`; verified at mirror tag 2.3.16) — see §4. The settings asset's on-disk folder differs between doc versions and can be moved by the project, so locate it by asset name rather than by a hard-coded path.

**Group topology audit (editor-only; no runtime handles are created, so there is nothing to release).** Prints the numbers §3 and §9 need, including the distinct-label-set count that predicts `PackTogetherByLabel` bundle explosion and the folder entries that defeat `PackSeparately`.

```csharp
#if UNITY_EDITOR
using System.Linq;
using System.Text;
using UnityEditor;
using UnityEditor.AddressableAssets;
using UnityEditor.AddressableAssets.Settings;
using UnityEditor.AddressableAssets.Settings.GroupSchemas;
using UnityEngine;

public static class GroupTopologyAudit
{
    [MenuItem("Tools/Addressables/Audit Group Topology")]
    private static void Dump()
    {
        var settings = AddressableAssetSettingsDefaultObject.Settings; // null while compiling/updating
        if (settings == null) { Debug.LogError("No AddressableAssetSettings found."); return; }

        var sb = new StringBuilder();
        sb.AppendLine($"UniqueBundleIds={settings.UniqueBundleIds} ContiguousBundles={settings.ContiguousBundles} " +
                      $"NonRecursiveBuilding={settings.NonRecursiveBuilding} " +
                      $"MaxConcurrentWebRequests={settings.MaxConcurrentWebRequests} " +
                      $"DefaultGroup={settings.DefaultGroup?.Name}");

        foreach (var group in settings.groups.Where(g => g != null))
        {
            var packing = group.GetSchema<BundledAssetGroupSchema>();
            if (packing == null) { sb.AppendLine($"{group.Name}: no BundledAssetGroupSchema -> not built by the default script"); continue; }

            var update = group.GetSchema<ContentUpdateGroupSchema>();
            var entries = group.entries.ToList();
            int labelSets = entries.Select(e => string.Join("+", e.labels.OrderBy(l => l))).Distinct().Count();
            int folders = entries.Count(e => e.IsFolder);

            sb.AppendLine($"{group.Name}: entries={entries.Count} folders={folders} mode={packing.BundleMode} " +
                          $"distinctLabelSets={labelSets} compression={packing.Compression} " +
                          $"idNaming={packing.InternalIdNamingMode} bundleIdMode={packing.InternalBundleIdMode} " +
                          $"loadMode={packing.AssetLoadMode} usesDefaultSchemaSettings={packing.UseDefaultSchemaSettings} " +
                          $"cache={packing.UseAssetBundleCache} crc={packing.UseAssetBundleCrc}/{packing.UseAssetBundleCrcForCachedBundles} " +
                          $"preventUpdates={(update == null ? "n/a" : update.StaticContent.ToString())} " +
                          $"load={packing.LoadPath.GetValue(settings)}");
        }
        Debug.Log(sb.ToString());
    }
}
#endif
```

**Reading the audit output.**

| Pattern in the output | Finding to raise |
|---|---|
| `mode=PackTogetherByLabel` with `distinctLabelSets` ≫ the number of real content dimensions | Label-driven packing explosion; labels are being used as free-form tags. Confirm against bundle count in the report |
| `mode=PackSeparately` with `folders>0` | Folder entries yield folder-granularity bundles, not per-asset |
| `entries` in the hundreds with `mode=PackTogether` | Coarse unload/patch/download granularity — run the §3 decision procedure |
| `mode=PackSeparately` with high `entries` and duplicated bytes in the report | Shared dependencies not extracted; extract before finalizing granularity |
| `compression=LZMA` with a local `load=` path | §2 commonly-wrong list |
| `usesDefaultSchemaSettings=True` | The printed compression/CRC/naming values may not be what the build used — re-read the default schema settings |
| `preventUpdates` differs across groups holding the same content family, or one group mixes volatile and immutable content | Volatility split needed; take semantics from [content-update.md](content-update.md) |
| `loadMode=AllPackedAssetsAndDependencies` on a large group | Whole-bundle residency; verify with the Profiler module's not-loaded-assets view ([profiling.md](profiling.md)) |
| `DefaultGroup` on local paths | The built-in bundle (`unitybuiltinshaders` on 1.x, `unitybuiltinassets` on 2.x+) and the MonoScript bundle inherit it and cannot change post-release — on 2.x+ confirm via `m_SharedBundleSettings`, which can redirect that inheritance to another group |

**Spotting a group whose contents span update cadences without a report:** cross-reference `git log --since=<last release> --name-only` against each group's entry paths. A group containing both files changed every sprint and files untouched for a year is a volatility-mixing candidate; confirm with two Build Layout Reports (which bundle hashes moved) before recommending a split.

---

## 11. Unverified in this file

- ~~Default value of `CacheClearBehavior`, and the serialized field names for Bundle Naming Mode, Asset Load Mode, Cache Clear Behavior and the default-schema-settings flag.~~ **Resolved** against `BundledAssetGroupSchema.cs` at mirror tags `2.3.16` and `master`: `m_CacheClearBehavior = ClearWhenSpaceIsNeededInCache`, `m_BundleNaming` (no initializer ⇒ `AppendHash`), `m_AssetLoadMode` (no initializer ⇒ `RequestedAssetAndDependencies = 0`), `m_UseDefaultSchemaSettings`. Still confirm against the project's own package version, since the mirror `master` is 4.0.1.
- ~~Whether `MonoScriptBundleNaming.Disabled` is the shipped default.~~ **Resolved**: it is not, and on 2.x it does not exist. Source default is `MonoScriptBundleNaming.ProjectName` (mirror `2.3.16` and `master`), the A2.3 API enum lists only `Custom` / `DefaultGroupGuid` / `ProjectName`, and changelog `[2.0.3]` states "Monoscript bundle is always enabled". `Disabled` applies to 1.x only (§4).
- Which Addressables version renamed `ShaderBundleNaming` → `BuiltInBundleNaming` and `unitybuiltinshaders` → `unitybuiltinassets`. > Unverified: the rename is already present at mirror tag `2.0.8`, and the 1.21 docs still use the old names, so the boundary lies in `2.0.x`. Pin it by reading `Editor/Settings/AddressableAssetSettings.cs` under `Library/PackageCache/com.unity.addressables@*/` for the project's exact version rather than assuming.
- Which release introduced the coupled `UseAssetBundleCrc` / `UseAssetBundleCrcForCachedBundles` setters (§2). > Unverified: absent at mirror tag `2.3.16`, present at mirror `master` (4.0.1). If a review recommendation depends on setting one flag and getting the other for free, read both setters in `Library/PackageCache/com.unity.addressables@*/Editor/Settings/GroupSchemas/BundledAssetGroupSchema.cs` for the project's version.
- Whether 1.x clamped `m_Timeout` with `[Range(0, short.MaxValue)]` rather than `[Min(0)]` (§2). > Unverified: `[Min(0)]` at mirror tags `2.3.16` and `master`; read the attribute in the same file for a 1.x project.
- Shader-variant-level packing behavior (ShaderVariantCollections, SRP stripping, cross-bundle variant dedup). > Unverified: check the SRP/shader-stripping manual page for the project's Unity version and require a shader variant report; do not infer from bundle names.
- ScriptableObject-graph packing has no dedicated official page — §4's entry is a derivation from the explicit/implicit rules. Present it as a derivation and ask for the build report's implicit-asset listing.
- Per-bundle overhead in bytes, per-request HTTP/CDN overhead, on-device cache-entry metadata size, and any numeric bundle-size target. > Unverified/undocumented: measure per project with the §7 procedure; never quote a figure.
- Whether **Check Duplicate Bundle Dependencies** also flags sprite-atlas-driven duplication (the documented false-positive example is multi-object FBX assets). > Unverified as to the current rule's behavior — but note the relevant history: a dedicated atlas rule existed and was deleted, package changelog `[1.16.1] - 2020-09-15`: "Removed Analyze Rule \"Check Sprite Atlas To...\". This check was not actually valid. See \"SpriteAtlas dependencies\" section of \"Memory Management\" page in Addressables documentation for more information." Do not tell a team an Analyze rule covers atlases; use the Report window's Duplicated Assets view for atlas evidence.
