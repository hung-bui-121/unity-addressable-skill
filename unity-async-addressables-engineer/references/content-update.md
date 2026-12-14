# Content updates and patch engineering

**Read this when** you must ship changed content to players who already installed the app, or explain why a patch is far
larger than the change that caused it: someone is about to run *Check for Content Update Restrictions*, an
`addressables_content_state.bin` is missing or ambiguous, a patch "did nothing" on device, a 400 KB edit produced a
220 MB download, or CI needs to build and verify an update headlessly. This file owns the **build/publish side** of
patching. Hosting, profiles, CDN layout, cache policy and rollback: [remote-content.md](remote-content.md). Group
topology and general hash churn: [bundle-packing.md](bundle-packing.md). Catalog/download API contracts:
[addressables-runtime.md](addressables-runtime.md). Symptom-first triage: [pitfalls.md](pitfalls.md).

**Hard rule for this file:** a content update is **not a byte delta**. Patch size is the sum of the sizes of bundle
*files* whose identity changed, plus the catalog. "The patch is about the size of the assets we edited" is wrong before
you check anything else.

**Version notation.** `[A1.x]`/`[A2.x]`/`[A4.0]` = Addressables package line (doc version cited where it matters),
`[MIRROR]` = verified in `needle-mirror/com.unity.addressables`, an **unofficial mirror of the package source** — say
"mirror" whenever you cite it. Run the version probe in [sources.md](sources.md) before the first version-scoped sentence.

---

## Contents

1. [The lifecycle, step by step](#1-the-lifecycle-step-by-step)
2. [addressables_content_state.bin](#2-addressables_content_statebin)
3. [Update restrictions: mechanism, the doc conflict, and the review surface](#3-update-restrictions-mechanism-the-doc-conflict-and-the-review-surface)
4. [Hard constraints: update vs new player build](#4-hard-constraints-update-vs-new-player-build)
5. [Unique Bundle IDs](#5-unique-bundle-ids)
6. [Patch-size engineering](#6-patch-size-engineering)
7. [CI/CD and pre-publish verification](#7-cicd-and-pre-publish-verification)
8. [Review questions](#8-review-questions)
9. [Detection recipes](#9-detection-recipes)
10. [Unverified in this file](#10-unverified-in-this-file)

---

## 1. The lifecycle, step by step

What a content update actually is: "It rebuilds all of your content, but produces a modified catalog that accesses
unchanged content from their original AssetBundles and changed content from the new AssetBundles."
([A2.3 overview](https://docs.unity3d.com/Packages/com.unity.addressables@2.3/manual/content-update-builds-overview.html);
same wording on the 1.19/1.20/1.21/2.9/4.0 pages). Build-side confirmation: the task
`RevertUnchangedAssetsToPreviousAssetState` rewrites unchanged entries back to their old identity —
`operation.BundleCatalogEntry.InternalId = operation.AssetEntry.BundleFileId = operation.PreviousAssetState.bundleFileId;`
(`[MIRROR]`, mirror master ≈ 4.0.x; the task exists in 1.x/2.x too).

| # | Step | Menu / API | In | Out |
|---|---|---|---|---|
| 0 | **Enable updates before you ship** | `Build Remote Catalog` on in `AddressableAssetSettings`; set `Player Version Override`; set `Content State Build Path` | — | a player that will look for a remote catalog at all |
| 1 | **Full content build** | Groups window → Build → New Build → **Default Build Script**, or `AddressableAssetSettings.BuildPlayerContent(out result)` | groups + profile + active builder | local bundles under `Library/com.unity.addressables/aa/<platform>/` (copied into StreamingAssets); remote bundles + `catalog_*.json` + `catalog_*.hash` under `ServerData/<platform>/`; **`addressables_content_state.bin`** |
| 2 | **Archive the release identity** | CI artifact upload | state file + build layout report + catalog/hash + uploaded bundle list | immutable per-release artifact set keyed `(platform, player version)` — §7 |
| 3 | **Publish + release the player** | upload `ServerData/<platform>/` to the remote load path baked into the player ([remote-content.md](remote-content.md)) | — | live release line |
| 4 | **Modify content** | assets only — not code (§4) | — | a dirty project on a **patch branch** |
| 5 | **Check restrictions** | Groups window → Tools → **Check for Content Update Restrictions** (menu path confirmed at [A1.20](https://docs.unity3d.com/Packages/com.unity.addressables@1.20/manual/ContentUpdateWorkflow.html) and [A2.5](https://docs.unity3d.com/Packages/com.unity.addressables@2.5/manual/content-update-build-create.html); `[1.3.3]` is where the *Update Restriction* vocabulary appears, but the changelog does not date this tool's current name — do not quote a version for the name itself) | archived state file + group settings | changed entries in static groups moved into a new **remote** group (default name `"Content Update"`); your group layout is mutated on disk |
| 6 | **Update build** | Groups window → Build → **Update a Previous Build** (renamed from *Build for Content Update* in 1.3.3), or `ContentUpdateScript.BuildContentUpdate(settings, contentStateDataPath)` | archived state file + current content | rebuilt bundles (only ones with **new filenames** must be uploaded), plus a catalog + hash **with the same name as the previous catalog, overwriting it** |
| 7 | **Publish the patch** | upload changed bundles + catalog + hash to the *same* URL the shipped player queries | build output | one live catalog per player-version string; bundles accumulate |
| 8 | **Client picks it up** | at Addressables init by default; or `CheckForCatalogUpdates` / `UpdateCatalogs` explicitly | remote `catalog_*.hash` | hash differs from the local one ⇒ remote catalog downloaded, cached, and used instead of the built-in one |

Load-bearing details in that flow:

- **Step 0 is irreversible.** "You must enable the Build Remote Catalog option before you publish a player build if you want to have the option to publish incremental updates… Without a remote catalog, an installed application doesn't check for updates." ([A2.0](https://docs.unity3d.com/Packages/com.unity.addressables@2.0/manual/get-started-incremental-update.html), `[A1.x/A2.x/A4.x]`) A shipped player without it can never be patched.
- **Step 6 does not advance the state file.** "Updating a previous build does not change the `addressables_content_state.bin` file." ([A2.4](https://docs.unity3d.com/Packages/com.unity.addressables@2.4/manual/builds-update-build.html), `[A2.x; same in 1.x]`) So patch N+2 is diffed against the **released** build, not against patch N+1: the update group accumulates every asset changed since release, and N+2 re-ships assets already delivered in N+1 unless they land in the same rebuilt bundle. The most misunderstood part of the pipeline.
- **Step 7 uploads a subset.** "Only AssetBundles with new file names must be copied to the location that hosts your content though you can safely upload them all." ([A2.3](https://docs.unity3d.com/Packages/com.unity.addressables@2.3/manual/content-update-build-create.html), `[A1.21+/A2.x/A4.x]`) A static bundle keeps its old filename and its old bytes stay authoritative on CDN and device.
- **Step 8 is triggered by the hash file, not the bundles.** "A hash file contains the hash (a mathematical fingerprint) of the catalog"; a mismatch causes the remote catalog to be downloaded and cached ([A2.0](https://docs.unity3d.com/Packages/com.unity.addressables@2.0/manual/build-content-catalogs.html), `[A1.x/A2.x]`). Bundle bytes follow lazily on load or eagerly via `DownloadDependenciesAsync` ([addressables-runtime.md](addressables-runtime.md) owns those contracts). The init-time check can be disabled with **Only update catalogs manually** ("Disables the automatic check for an updated remote catalog when the Addressables system initializes at runtime.", [A1.20](https://docs.unity3d.com/Packages/com.unity.addressables@1.20/manual/AddressableAssetSettings.html)).

---

## 2. `addressables_content_state.bin`

### What it records

Field names verified in `Editor/Build/ContentUpdateScript.cs` `[MIRROR]` (mirror master ≈ 4.0.x); the type is public per
the official [A1.21 ContentUpdateScript API](https://docs.unity3d.com/Packages/com.unity.addressables@1.21/api/UnityEditor.AddressableAssets.Build.ContentUpdateScript.html).

| Field | Content | Why a reviewer cares |
|---|---|---|
| `playerVersion` | the build's player version string | the only in-file proof that this `.bin` matches the release you are patching |
| `editorVersion` | Unity version that produced it | mismatch is a **warning only** at build time — CI must fail on it itself |
| `cachedInfos: CachedAssetState[]` | per asset: `AssetState{guid,hash}`, `AssetState[] dependencies`, `groupGuid`, `bundleFileId`, `object data` | the table that ties **shipped bytes** (`bundleFileId`) to **asset identity** — the whole diff basis |
| `remoteCatalogLoadPath` | URL the release looks for its catalog at | self-documents which profile/environment the release was built for |
| `cachedBundles: CachedBundleState[]` | `bundleFileId` + `data` (carries `AssetBundleRequestOptions`) | per-bundle options as shipped |
| `typeTreeHashes: Hash128[]` | type-tree hashes, guarded to Unity 6000.5+ `[MIRROR]` | present only on newer lines; do not assume it exists |

**Change detection** is `AssetDatabase.GetAssetDependencyHash(path)` compared to the stored hash plus the stored dependency hashes (`HasAssetOrDependencyChanged` → rebuild the `CachedAssetState` → `return !cachedInfo.Equals(newCachedInfo);`, `ContentUpdateScript.cs` `[MIRROR]`). Consequence: **any importer, `.meta` or dependency change that moves that hash counts as changed**, even when the built bytes are identical. A project-wide reimport or an importer-default change is a patch-size event.

### Where it lives

| Thing | Value | Version scope |
|---|---|---|
| Default location | `Assets/AddressableAssetsData/<AddressablesPlatform>` ([A1.20 BuildArtifacts](https://docs.unity3d.com/Packages/com.unity.addressables@1.20/manual/BuildArtifacts.html), [A2.5](https://docs.unity3d.com/Packages/com.unity.addressables@2.5/manual/build-artifacts-included.html)) | A1.x / A2.x |
| Override | **Content State Build Path** setting — "Set where to build the content state file that the default build script builds." ([A2.5 settings](https://docs.unity3d.com/Packages/com.unity.addressables@2.5/manual/AddressableAssetSettings.html)); property `AddressableAssetSettings.ContentStateBuildPath` | added **[1.17.5-preview] - 2021-02-08**, "Added option to set the build path of addressables_content_state.bin file." ([1.19 CHANGELOG](https://docs.unity3d.com/Packages/com.unity.addressables@1.19/changelog/CHANGELOG.html)) |
| May be a **remote** URL | update build downloads it to `ContentUpdateScript.PreviousContentStateFileCachePath` — "If the previous content state file location is a remote location, this path is where the file is downloaded to as part of a content update build." ([A1.21 API](https://docs.unity3d.com/Packages/com.unity.addressables@1.21/api/UnityEditor.AddressableAssets.Build.ContentUpdateScript.html)). > Unverified: the *default value* of that path. `Library/com.unity.addressables/AddressablesBinFileDownload/` appears in earlier notes but the API page states no default — read the const in `Library/PackageCache/com.unity.addressables@<ver>/Editor/Build/ContentUpdateScript.cs`, or log the property in a `-executeMethod` run | A1.20+ / A2.x / A4.x |
| File format | marker bytes `{ 0x41, 0x43, 0x53, 0x01 }` ("ACS" + v1) then binary-XML `DataContractSerializer`; files lacking the marker are treated as legacy `BinaryFormatter` and need an external converter (`ContentStateSerializer.cs`, `LegacyFormatConverter.cs` `[MIRROR]`) | format changed in **2.10.0** (2026-03-05); the previous `.bin` is auto-selected instead of hand-picked from A1.20.0+ |

### Operational rules

1. **One archived file per released player build, per platform.** "You must save the addressables_content_state.bin file produced by the Default Build Script for each build that you intend to update in the future… This file is updated every time you run the build script." ([A1.19](https://docs.unity3d.com/Packages/com.unity.addressables@1.19/manual/ContentUpdateWorkflow.html)); [A4.0](https://docs.unity3d.com/Packages/com.unity.addressables@4.0/manual/content-update-builds-overview.html) is blunter: "You must save this file for each published full application release on every platform."
2. **Version control strategy is documented, not folklore**: "It is recommended to check this file into version control and create a new branch each time a player build is released." ([A1.20](https://docs.unity3d.com/Packages/com.unity.addressables@1.20/manual/BuildArtifacts.html), repeated at [A2.5](https://docs.unity3d.com/Packages/com.unity.addressables@2.5/manual/build-artifacts-included.html)) In CI terms: an immutable artifact keyed `(platform, playerVersion / Player Version Override)`, not a working file on `main`.
3. **It does not advance across update builds** (§1) — reuse the release's file for every patch on that line.
4. **If it is lost, that release line cannot be patched.** "You must preserve a copy of this file for each published build. Without the file, you can only create a full content build, not an update." ([A2.0](https://docs.unity3d.com/Packages/com.unity.addressables@2.0/manual/get-started-incremental-update.html))

**Options when it is gone**, ranked with their costs:

| Option | What happens | Cost / risk |
|---|---|---|
| Ship a new player build with a fresh full content build | clean release line, new state file archived properly | store review latency; users must update the app |
| Publish a full content build over the live catalog URL | every remote bundle gets a new filename ⇒ every client re-downloads all remote content; local content still cannot change | huge download for all users; correctness depends on the full build being made with the **same Unity + Addressables versions** and with no MonoScript identity change since the release (§4). > Unverified: whether an installed player reliably loads a from-scratch content build published over its catalog URL. Docs only say a full build is your only option, not that it is safe. Verify on a device with the released binary before betting a release on it |
| Reconstruct the file | not supported by any documented API | do not attempt; `SaveContentState` overloads exist but require the build's locations/dependency data, which you no longer have |

### Pre-flight validation the update build performs

Verbatim strings from `IsCacheDataValid` (`ContentUpdateScript.cs` `[MIRROR]`) — promote all to hard CI failures:

| Severity | Message | What it catches |
|---|---|---|
| warning | ``"Building content update with Unity editor version `{0}`, data was created with version `{1}`.  This may result in incompatible data."`` | editor drift — **warning only**, so CI must assert equality itself |
| error | `"Previous build had 'Build Remote Catalog' disabled.  You cannot update a player that has no remote catalog specified"` | the release was never patchable |
| error | `"Current settings have 'Build Remote Catalog' disabled.  You cannot update a player that has no remote catalog to look to."` | someone turned it off after shipping |
| error | `"Current 'Remote Catalog Load Path' does not match load path of original player.  Player will only know to look up catalog at original location. Original: {0}  Current: {1}"` | profile/environment drift between release and patch |
| error | `"Content state file does not exist: {0}."` | wrong or missing archive path |
| error | `"Invalid content state file. This file is usually named addressables_content_state.bin and is saved in the same folder as your source AddressableAssetsSettings.asset file."` | corrupt file, or a pre-2.10 file on a 2.10+ package (see the converter strings in §9) |

---

## 3. Update restrictions: mechanism, the doc conflict, and the review surface

> `[Addressables 4.2.0+]` changed what the restriction check moves for **Addressable folders**: before, modifying one asset inside a folder entry in a Prevent Updates group moved the *whole folder* into the content update group; from 4.2.0 "Only the modified assets, and the folder assets that reference them, now move", and moved assets keep the folder's address, labels and folder key (4.2.0 changelog). Patch-size expectations for folder-based groups therefore differ across that line — measure on the version that will ship.

### One setting, three vocabularies

| Surface | Name | Version scope |
|---|---|---|
| API | `ContentUpdateGroupSchema.StaticContent` — "Is the group static. This property is used in determining which assets need to be moved to a new remote group during the content update process." ([A2.3 API](https://docs.unity3d.com/Packages/com.unity.addressables@2.3/api/UnityEditor.AddressableAssets.Settings.GroupSchemas.ContentUpdateGroupSchema.html)) | A1.x / A2.x / A4.x |
| Serialized field | `m_StaticContent` (`[FormerlySerializedAs("m_staticContent")]`) `[MIRROR]` | all |
| Inspector | `EnumPopup "Update Restriction"` with `CannotChangePostRelease` / `CanChangePostRelease` | **1.19.x** (mirror source at tag 1.19.19) |
| Inspector | `Toggle "Prevent Updates"`, tooltip "Assets in Prevent Update groups will be moved to a new remote group during the content update process" | **1.20.5, 1.21.21 … 4.0.x** (mirror source at tags) |

Treat **Prevent Updates ON == Cannot Change Post Release == `StaticContent == true`** as one thing; the split is
historical (`[1.3.3] - 2019-10-21` "'Static true or false' content is now content with an 'Update Restriction' of
'Cannot Change Post Release' or 'Can Change Post Release'").

### The mechanism, per setting

| | **Prevent Updates ON** (static / Cannot Change Post Release) | **Prevent Updates OFF** (non-static / Can Change Post Release) |
|---|---|---|
| What the check tool does | moves changed assets **and their affected Addressable dependents** into a new group "which is set to build and load from your remote paths" | nothing — "checking for content update restrictions does not modify groups set to Can Change Post Release" |
| What the update build does | "sets up the remote catalog so that the changed assets are accessed from the new bundles, but the unchanged assets are still accessed from the original bundles" | "A content update rebuilds the entire AssetBundle if any assets inside the group have changed"; installed apps "load all assets in the group from the new bundles" |
| Original bundle | keeps its filename and stays live; the superseded copies inside it are **dead bytes forever** ("Any changed local Assets remain unused on the user's device forever.") | superseded whole; the old file is no longer referenced and can be deleted from the CDN |
| Patch cost | ≈ Σ(changed assets + transitive Addressable dependents), repacked | = **the whole bundle**, regardless of how little changed |
| Documented fit | "content that you don't expect to update often"; "Set any groups that you intend to load from the local load path, or any groups that produce large, remote AssetBundles to Prevent Updates"; "All local content should use this setting" — and you can "safely set up these groups to produce fewer, larger AssetBundles" | "content you expect to change often"; "you should set up these groups to produce smaller AssetBundles containing fewer assets" |

Sources: [A1.20](https://docs.unity3d.com/Packages/com.unity.addressables@1.20/manual/ContentUpdateWorkflow.html) / [A1.19](https://docs.unity3d.com/Packages/com.unity.addressables@1.19/manual/ContentUpdateWorkflow.html) workflow, [A2.0](https://docs.unity3d.com/Packages/com.unity.addressables@2.0/manual/content-update-build-settings.html) / [A2.10](https://docs.unity3d.com/Packages/com.unity.addressables@2.10/manual/content-update-build-settings.html) / [A4.0](https://docs.unity3d.com/Packages/com.unity.addressables@4.0/manual/content-update-build-settings.html) settings, [A1.23 examples](https://docs.unity3d.com/Packages/com.unity.addressables@1.23/manual/content-update-examples.html).

**Never flip this setting on a live release line.** "Do NOT change the Update Restriction setting of a group unless you are performing a full build. If you change your group settings before a content update, Addressables cannot generate the correct changes needed for the update build." ([A1.19](https://docs.unity3d.com/Packages/com.unity.addressables@1.19/manual/ContentUpdateWorkflow.html))

### The documentation conflict — resolved

Two official pages state opposite mappings.

| Page | Claim |
|---|---|
| Workflow / settings pages: [A1.20 ContentUpdateWorkflow](https://docs.unity3d.com/Packages/com.unity.addressables@1.20/manual/ContentUpdateWorkflow.html), [A2.0](https://docs.unity3d.com/Packages/com.unity.addressables@2.0/manual/content-update-build-settings.html), [A2.10](https://docs.unity3d.com/Packages/com.unity.addressables@2.10/manual/content-update-build-settings.html), [A4.0](https://docs.unity3d.com/Packages/com.unity.addressables@4.0/manual/content-update-build-settings.html) | **Enabled** ⇒ the tool "moves any changed assets to a new group, which is set to build and load from your remote paths". **Disabled** ⇒ "a content update rebuilds the entire AssetBundle if any assets inside the group have changed" |
| Schema reference: [A1.21 UpdateRestrictionSchema](https://docs.unity3d.com/Packages/com.unity.addressables@1.21/manual/UpdateRestrictionSchema.html), [A2.3 UpdateRestrictionSchema](https://docs.unity3d.com/Packages/com.unity.addressables@2.3/manual/UpdateRestrictionSchema.html) | **Enabled**: "The tool doesn't move any assets. When you make the update build, if any assets in the bundle have changed, then the entire bundle is rebuilt." **Disabled**: "If any assets in the bundle have changed, then the Check for Content Update Restrictions tool moves them to a new group created for the update." — i.e. exactly inverted |

**Resolution: the workflow/settings pages are correct; the schema-reference page is wrong.** Three independent reasons:

1. The shipped source agrees with the workflow pages: `StaticContent` is "used in determining which assets need to be moved to a new remote group", and the toggle tooltip reads "Assets in **Prevent Update** groups will be moved to a new remote group during the content update process" (`ContentUpdateGroupSchema.cs` `[MIRROR]`).
2. `CreateContentUpdateGroup` is contractually "Create a new AddressableAssetGroup with the items and mark it as **remote**" ([A1.21 API](https://docs.unity3d.com/Packages/com.unity.addressables@1.21/api/UnityEditor.AddressableAssets.Build.ContentUpdateScript.html)) — that behaviour exists in one direction only.
3. Unity retired the contradicting page: `UpdateRestrictionSchema.html` returns **HTTP 404 in both the 2.10 and 4.0 doc sets** (re-verified 2026-08-14) while still resolving at [2.3](https://docs.unity3d.com/Packages/com.unity.addressables@2.3/manual/UpdateRestrictionSchema.html) with the inverted text; `content-update-build-settings.html` in the 2.10 and 4.0 sets carries the workflow semantics verbatim ("When you enable **Prevent Updates**, the **Check for Content Update Restrictions** tool moves any changed assets to a new group, which is set to build and load from your remote paths", [A2.10](https://docs.unity3d.com/Packages/com.unity.addressables@2.10/manual/content-update-build-settings.html)).

**Review consequence.** If a project pins ~1.21 or ~2.3 and its engineers configured groups from the schema-reference
page, expect `m_StaticContent` **inverted from intent** project-wide: large immutable remote groups left non-static
(whole-bundle reissue on any edit), volatile groups marked static (fan-out plus dead bytes). Audit every group's flag
against intent (§9) instead of trusting the team's description — and note that correcting a flag is **full-build-only**.

### What the check tool does *not* do

- Nothing to non-static groups: "This command will do nothing if all your changes are confined to `Can Change Post Release` groups." ([A1.16](https://docs.unity3d.com/Packages/com.unity.addressables@1.16/manual/ContentUpdateWorkflow.html))
- It is **not a validator**. Code changes, local non-static changes, version upgrades, build-setting changes and schema flips pass through silently (§4). "The tool was happy" is not "the patch is valid".
- It cannot see the generated shared bundles (`unitybuiltinassets` / MonoScript); those follow the default group's paths (§4).
- `[A4.0.0+]` skips groups whose `BundledAssetGroupSchema` is disabled ("Fixed Prepare for Content Update so groups with a disabled BundledAssetGroupSchema are skipped instead of processed.", CHANGELOG `[MIRROR]`).
- `[< A1.20.3]` under-reports dependents: `[1.20.3] - 2022-06-14` "Fixed issue where content update entries dependent on modified entries and not found as modified by check for content update restrictions". On older packages, dependents can be missing from the patch entirely.

### Reviewing its result before accepting

It **mutates your project**: "Before you run the Check for Content Update Restrictions tool, you should make a branch
with your version control system." ([A1.20](https://docs.unity3d.com/Packages/com.unity.addressables@1.20/manual/ContentUpdateWorkflow.html))
The preview window is the review surface — columns `Include`, `Address`, `Path`, `Modified Group`; per-row `Include`
toggles with child dependency rows inheriting the parent; buttons `Apply Changes` / `Apply and Continue` and
`Cancel` / `Cancel build`; when nothing qualifies: "No Addressable groups with a BundledAssetGroupSchema and
ContentUpdateGroupSchema… appear to have been modified." (`Editor/GUI/ContentUpdatePreviewWindow.cs` `[MIRROR]`).
Read it as a **fan-out report**, not a confirmation dialog:

- Rows you did not edit mean a shared dependency changed and is dragging its dependents in.
- Propagation is transitive and moves *dependents*: with `AssetA → Dependency1 → Dependency2` and `AssetB → Dependency2`, changing `Dependency1` moves **AssetA**; changing `Dependency2` moves **AssetA and AssetB** — "Since the entire chain needs to be rebuilt both AssetA and AssetB will get put into the content_update_group." ([A2.5 examples](https://docs.unity3d.com/Packages/com.unity.addressables@2.5/manual/content-update-examples.html)) A one-line shader or material edit in a shared static group is a fan-out, and fan-out is what blows up patch size.
- Group naming: the tool's default is `"Content Update"` (`m_GroupName = "Content Update"` then `settings.FindUniqueGroupName(groupName)` `[MIRROR]`); the docs' examples say `content_update_group`. Neither is canonical — grep for both. Renaming the new group is allowed; **moving the assets elsewhere is not** ("moving assets elsewhere risks unintended consequences", [A1.21](https://docs.unity3d.com/Packages/com.unity.addressables@1.21/manual/content-update-build-create.html)).
- Decide *before* merging whether the moved entries stay put or return to their home groups at the next full build. Committing the mutation to the release branch silently changes the next full build's bundle topology.
- A changed asset in a **local static** group is deliverable only *because* the tool relocates it to a remote group. An asset in a **non-static** group never appears in the update group at all — its whole bundle is reissued instead ([A2.5 examples](https://docs.unity3d.com/Packages/com.unity.addressables@2.5/manual/content-update-examples.html)).

---

## 4. Hard constraints: update vs new player build

| Change | Ships as a content update? | Mechanism / evidence | Version scope |
|---|---|---|---|
| Asset bytes in a **remote static** group | Yes | changed asset + dependents repacked into the update group; original bundle untouched | A1.19+ / A2.x / A4.x |
| Asset bytes in a **remote non-static** group | Yes, at whole-bundle cost | bundle rebuilt and reissued in full | A1.19+ / A2.x / A4.x |
| Asset bytes in a **local static** group | Yes — but only because the asset is **relocated to a remote group** by the check tool | update build "does include all of your local and remote content" yet only the remote part is publishable; the player's StreamingAssets copy is frozen ([A2.4](https://docs.unity3d.com/Packages/com.unity.addressables@2.4/manual/builds-update-build.html)) | A1.19+ / A2.x |
| Asset bytes in a **local non-static** group | Effectively no | the non-static mechanism is "rebuild the bundle", and that bundle exists only inside the installed player. This is why docs say "All local content should use this setting" (Prevent Updates). > Unverified: docs state the recommendation, not the failure mode. Verify on a device with the released binary before relying on either outcome | inference |
| **Newly added** Addressable entry | Only if it lands in a **remote** group | a new entry has no previous state, so nothing reverts it: it lives in the freshly built bundle for its group (`RevertUnchangedAssetsToPreviousAssetState` `[MIRROR]`). > Unverified: exact fate of new entries in a local group — verify on device | inference |
| **Removed** entry | Yes (catalog drops it) | bytes stay orphaned inside old bundles; the client's cached copies linger until `CleanBundleCache` / `UpdateCatalogs(autoCleanBundleCache: true)` | A1.19+ / A2.x |
| **Moved** entry (asset moved between groups) | Risky | group membership is part of `CachedAssetState.groupGuid`; moving assets out of the tool's new group is explicitly warned against, and moving between shipped groups changes which bundle a shipped asset resolves from. Treat as a full-build change unless measured | A1.21 doc warning |
| **Label** changes | Unclear — measure | labels feed `PackTogetherByLabel` and catalog contents; a label change that alters bundle layout changes bundle identity. > Unverified: no official statement on label-only edits during an update. Reason from mechanism and test with a two-report diff (§6) | — |
| **Scene** asset changes | Yes (a scene is content) | scenes are always packed in their own bundle within a group ([bundle-packing.md](bundle-packing.md)), so scene edits patch at scene-bundle granularity. Historic hazard: post-update scene loading could throw `RemoteProviderException: Invalid path in AssetBundleProvider`; **the fix requires a newly created state file** | broken < **1.19.17**, fixed 1.19.17 (2022-01-06) |
| **Cross-bundle dependency** changes | Yes, with cascade | SBP hashing is output-based and "isn't limited to the binary content of the AssetBundle. It also includes the names of all dependent AssetBundles referenced by the target AssetBundle" ([Manual 6000.0 determinism](https://docs.unity3d.com/6000.0/Documentation/Manual/build-deterministic-assetbundles-addressables.html)) — re-hashing a shared bundle re-hashes its dependents. See [bundle-packing.md](bundle-packing.md) §8 | Unity 6 manual; mechanism applies broadly |
| **Code** changes | **No** | "Addressables can only distribute content, not code. As such, a code change generally requires a fresh player build, and usually a fresh build of content." ([A1.20 workflow](https://docs.unity3d.com/Packages/com.unity.addressables@1.20/manual/ContentUpdateWorkflow.html)); A2.9: "You should only modify assets, not code, because AssetBundles contain only asset data and can't include code changes." | A1.x / A2.x / A4.x |
| **MonoScript identity** changes: moving scripts between asmdefs, renaming an asmdef, adding/changing a namespace, renaming a class | **No** | MonoScript identity = assembly name + namespace + class name; "You must rebuild both the Player content and Addressables content to load the classes correctly." ([A1.20 FAQ](https://docs.unity3d.com/Packages/com.unity.addressables@1.20/manual/AddressablesFAQ.html), [A2.4](https://docs.unity3d.com/Packages/com.unity.addressables@2.4/manual/builds-update-build.html)) | A1.18+ / A2.x |
| **Unity or Addressables version** upgrade | **No** | "Addressables itself is code, so updating Addressables or the Unity version requires that you create a new player build and fresh content builds." ([A1.21 overview](https://docs.unity3d.com/Packages/com.unity.addressables@1.21/manual/content-update-builds-overview.html)); reinforced by the `editorVersion` warning (§2) | A1.x / A2.x / A4.x |
| **Build script / build settings** changes | **No** | "Don't change the build scripts between building a new Player and making content updates, such as Player code or Addressables. This might cause unpredictable behavior." ([A2.9 overview](https://docs.unity3d.com/Packages/com.unity.addressables@2.9/manual/content-update-builds-overview.html)) | A2.9 wording; same guidance in 1.x |
| **Internal Asset Naming Mode** / **Internal Bundle Id Mode** changes | **No** — invalidates the state file | both carry the verbatim warning "Don't modify this setting for Content update builds because the data stored in the content state file becomes invalid"; naming mode "affects a bundle's CRC and Hash value", bundle-id mode affects "the CRC and Hash of this bundle **and all other bundles that reference it**" | A1.17+ / A2.x |
| **Contiguous Bundles**, **Non-Recursive Dependency Calculation**, **Strip Unity Version**, **Extract TypeTree Data** | **No** — full-build-only | each changes bundle bytes/layout. `Extract TypeTree Data`: "This changes all AssetBundles in already deployed projects, so the recommended best practice is to only use it in new projects" ([Unity 6.5 What's New](https://docs.unity3d.com/6000.5/Documentation/Manual/WhatsNewUnity65.html)) | Extract TypeTree: A2.9.1+/Unity 6000.5+; others A1.13.1+/A1.18.2+/A1.18.9+ |
| **Catalog format** flip (binary ↔ JSON, `EnableJsonCatalog`) | Treat as a player-build change | binary catalogs are the 2.x default with `EnableJsonCatalog` to opt out; the installed player's runtime decides what it can parse. > Unverified: whether an installed player can consume a catalog whose format changed post-release. Verify with the released binary + the new catalog on a clean device before shipping | A2.x |
| **Shared bundles** (`unitybuiltinassets`, MonoScript) content changes while the **default group is local** | **No** | shared bundles "derive their build options from the default `AddressableAssetGroup`… the shared bundles cannot be updated as part of a Content Update, and can only be changed in a new player build" when those paths are local ([A1.21](https://docs.unity3d.com/Packages/com.unity.addressables@1.21/manual/build-shared-assetbundles.html), [A2.0](https://docs.unity3d.com/Packages/com.unity.addressables@2.0/manual/build-shared-assetbundles.html)). Fix: default group — or, on **A2.x**, a nominated group via `AddressableAssetSettings.SharedBundleSettings`, "Determines the group whose settings used for shared bundles (Built In and MonoScript bundles)." ([A2.2 API](https://docs.unity3d.com/Packages/com.unity.addressables@2.2/api/UnityEditor.AddressableAssets.Settings.AddressableAssetSettings.SharedBundleSettings.html); the same API path **404s at 1.21**, so on A1.x the default group is the only lever) — on **remote** paths with **Can Change Post Release** | A1.21+ / A2.x |
| Any change, on a platform with its **own patcher** | Do not use this workflow at all | "On platforms that provide their own patching systems (such as Switch or Steam) or that do not support remote content distribution, do not use content update builds" — every build is a full content build ([A1.20 workflow](https://docs.unity3d.com/Packages/com.unity.addressables@1.20/manual/ContentUpdateWorkflow.html), repeated at 2.9 and 4.0) | A1.x / A2.x / A4.x |

**Shared-bundle failure evidence.** `RevertUnchangedAssetsToPreviousAssetState.cs` `[MIRROR]` emits four verbatim
strings for this failure family — §9 lists three; the fourth is `"Default group {name} does not contain an enabled
ContentUpdateGroupSchema, so we're unable to determine if the built in shader bundle and monoscript bundles need to be
reverting to their previous paths."` Known bug, fixed in `[2.10.1] - 2026-04-07`: "Fixed an issue where, during a content
update, making a change in a remote group that required rebuilding the builtinassets bundle would result in missing
textures/errors if the builtinassets bundle was built into a group set to Prevent Updates." (official 2.10 changelog;
also in the mirror CHANGELOG) On `≤ 2.10.0`, "textures went missing after the patch" has exactly this documented cause.

---

## 5. Unique Bundle IDs

`AddressableAssetSettings.UniqueBundleIds` — "Set this to true to ensure unique bundle ids." `[A1.3.8+]`

| Question | Answer |
|---|---|
| Problem it solves | a **runtime identity collision**, not a build problem. "If you want to update content on the fly rather than at application startup, use the **Unique Bundle IDs** setting"; "Enabling this option can make it easier to load updated AssetBundles in the middle of an application session" ([A2.0 settings](https://docs.unity3d.com/Packages/com.unity.addressables@2.0/manual/content-update-build-settings.html)). The 1.x manual is more explicit about the mechanism: it "forces unique AssetBundle IDs" and so avoids "internal ID collisions at load time" ([A1.16 UpdateCatalogs](https://docs.unity3d.com/Packages/com.unity.addressables@1.16/manual/UpdateCatalogs.html)). Catalog API: "If you update a catalog when you have already loaded content from the related AssetBundles, you can encounter conflicts between the loaded AssetBundles and the updated versions." ([A2.5 UpdateCatalogs API](https://docs.unity3d.com/Packages/com.unity.addressables@2.5/api/UnityEngine.AddressableAssets.Addressables.UpdateCatalogs.html)) |
| Cost | "However, when enabled, any AssetBundles containing assets that reference a changed asset must also be rebuilt." ⇒ more bundles change per patch, and it "typically makes builds slower and updates larger" ([A2.0 settings](https://docs.unity3d.com/Packages/com.unity.addressables@2.0/manual/content-update-build-settings.html)). A standing patch-size tax paid on every release |
| When it is actually needed | only if you update catalogs **mid-session** (`Addressables.UpdateCatalogs` while remote bundles are loaded) |
| Documented alternatives | "Update catalog at Addressables initialization (default behavior, prevents mid-session updates)" or "Unload all remote bundles before updating catalog" ([A1.20 workflow](https://docs.unity3d.com/Packages/com.unity.addressables@1.20/manual/ContentUpdateWorkflow.html)). Reason about it together with **Only update catalogs manually**, which disables the automatic init-time check |
| Detection | setting on **and** no `UpdateCatalogs` call outside boot/idle ⇒ it is being paid for nothing. Turn it off and re-measure patch size against the last release's change set |

> Unverified: the engine error text for a bundle-identity collision ("…another AssetBundle with the same files is already
> loaded") is widely reported in community threads, with no official page confirming it. Quote the Addressables
> catalog-update warning ("you can encounter conflicts") instead of the error string.

---

## 6. Patch-size engineering

**The four size laws.**

1. **Granularity is the bundle file.** "Cached bundles are only downloaded again if they are updated or if they are deleted from the cache." ([A2.0 cache](https://docs.unity3d.com/Packages/com.unity.addressables@2.0/manual/remote-content-assetbundle-cache.html)) There is **no byte-delta mechanism inside Addressables**; the FAQ's remark that uncompressed bundles patch best applies to the *platform's* patcher, not to Addressables.
2. **Non-static group ⇒ the whole bundle.** A 2 KB texture tweak in a 50 MB non-static bundle is a 50 MB download.
3. **Static group ⇒ changed assets + transitive Addressable dependents**, repacked fresh, while the superseded bytes stay resident on device forever.
4. **Hash churn cascades.** Bundle hashes include the *names of dependent bundles*, so re-hashing one shared bundle re-hashes everything referencing it. Full catalogue: [bundle-packing.md](bundle-packing.md) §8; update-specific triggers below.

### Volatility classification drives grouping (not folder taxonomy)

The documented axis is the schema axis: static = "content that you expect to update infrequently, if at all"; non-static
= "content expected to change frequently", packed as "smaller AssetBundles containing fewer assets"
([A2.0](https://docs.unity3d.com/Packages/com.unity.addressables@2.0/manual/content-update-build-settings.html), [A4.0](https://docs.unity3d.com/Packages/com.unity.addressables@4.0/manual/content-update-build-settings.html)).

| Content class | Typical cadence | Group configuration | Failure when misfiled |
|---|---|---|---|
| Built-in shader bundle, MonoScript bundle | only on code/engine change | follow the default group (or, on A2.x, a group nominated through `SharedBundleSettings` — §4); remote + Can Change Post Release if they must be patchable | local default group freezes them until the next player build (§4) |
| Shared shaders, skeletons, core atlases, fonts | never, within a release line | static, few large bundles, genuinely frozen | one-line edit fans out to every dependent (§3) |
| Core environments, base characters | per release line | static, `PackSeparately` by cohort | coarse packing turns one asset edit into a large repack |
| Skins / cosmetics | monthly-ish | static or small non-static, per cohort | mixed with core content, a cosmetic drop becomes a core patch |
| Seasonal / live-event packs | weekly | non-static, **one small bundle per dated pack** | a single big non-static "events" group reissues every past event on every patch |
| Config-driven data (SOs, tables) | weekly or hotfix | non-static, tiny bundle, art referenced through Addressable references rather than direct references | direct art references drag art into the config bundle on every hotfix |

Two documented reasons never to mix immutable-shared with volatile content in one bundle: a changed dependency drags
dependents into the patch (§3), and a non-static bundle is reissued whole (law 2).

### Worked example — a bad layout and its fix

Sizes are an illustrative *shape*, not measurements; the deciding measurement is at the end of this section. **As shipped (bad):**

| Group | Prevent Updates | Bundle Mode | Contents |
|---|---|---|---|
| `Core` | ON | PackTogether | shared shaders + materials + UI atlas (~40 MB) **and** 120 character prefabs (~180 MB) |
| `LiveEvents` | OFF | PackTogether | all 12 event packs shipped to date (~220 MB) |
| `Default Local Group` | ON | PackTogether | bootstrap content — and `unitybuiltinassets` + MonoScript inherit its **local** paths |

Week's change: one shared material tint fix, three new event banners (~400 KB), one config SO.

| Mechanism | Result |
|---|---|
| `LiveEvents` is non-static and one bundle | the whole ~220 MB bundle is rebuilt with a new hash ⇒ **every client re-downloads ~220 MB** for 400 KB of new banners (law 2) |
| The material lives in a static group with its dependents | every character prefab referencing it is moved into `Content Update` and repacked — tens of MB of "unchanged" characters in the patch (§3 fan-out) |
| Static group semantics | the superseded material and prefab copies stay inside `Core` forever ⇒ device disk grows with every patch (law 3) |
| The remote-group change forces a built-in bundle rebuild while the default group is local | documented warning path; on Addressables `≤ 2.10.0` with built-ins in a Prevent-Updates group, **missing textures on device** (§4) |
| Total | ≈ 220 MB + fan-out, for < 1 MB of intended change |

**Fixed:**

| Group | Prevent Updates | Bundle Mode | Contents | Why |
|---|---|---|---|---|
| `Shared_Immutable` | ON | PackTogether | shaders, skeletons, UI atlas — frozen for the release line, changed only in a full build | removes the fan-out hub from the patch path |
| `Chars_Static` | ON | PackSeparately (folder per character) | 120 characters | one character edit patches one character's worth of assets, not the cohort |
| `Event_2026_W33` | OFF | PackTogether | **this week's pack only**, dated group name | whole-bundle reissue = the week's pack (~2 MB), not the year |
| `Config_Live` | OFF | PackTogether | config SOs only; art via Addressable references | tiny bundle, weekly cadence, zero art fan-out |
| default / shared-bundle group | OFF (Can Change Post Release) | — | remote paths so `unitybuiltinassets` and MonoScript are patchable | the documented fix for the shared-bundle trap |

Weekly patch ≈ the new event-pack bundle + the config bundle + the catalog. Cost of the fix, stated honestly: more
bundles (bigger catalog, more requests, `MaxConcurrentWebRequests` pressure — [bundle-packing.md](bundle-packing.md) §7),
and `PackSeparately` on `Chars_Static` adds cross-bundle dependencies on `Shared_Immutable`, so one character load pulls
that bundle into memory.

### Update-specific churn triggers

| Trigger | Control |
|---|---|
| Asset/dependency hash movement (`GetAssetDependencyHash`, §2) — importer/`.meta`/dependency edits count even when built bytes are identical | freeze importer settings and shared dependencies within a release line; batch reimports into full builds |
| MonoScript identity churn forcing rebuilds of bundles carrying serialized data (§4) | **MonoScript Bundle Naming Prefix** `[A1.18.11+]` — the MonoScript-bundle option lands at **[1.18.11] - 2021-06-15** "Add option for building MonoScript bundle." ([1.19 CHANGELOG](https://docs.unity3d.com/Packages/com.unity.addressables@1.19/changelog/CHANGELOG.html); the changelog names the option, not the inspector label, so confirm the label in the settings Inspector for your version): "If there are no changes to the serialized class data then only the MonoScript bundle will have changed and other bundles will not need to be updated." ([A1.19 FAQ](https://docs.unity3d.com/Packages/com.unity.addressables@1.19/manual/AddressablesFAQ.html)) — limits churn, still does not ship code |
| Built-in shader bundle rebuild triggered by a remote-group change (warning string in §4) | default/shared group on remote paths with Can Change Post Release |
| Naming/id modes, Contiguous Bundles, TypeTree extraction — change bundle bytes and the CRC/Hash of the bundle *and referencing bundles* | full-build-only decisions (§4) |
| **Bundle Naming Mode** — new filenames are what let old and new bundles coexist on the CDN; with plain `Filename` a reissued bundle overwrites its predecessor | pick per CDN model ([remote-content.md](remote-content.md)); `[1.3.3] - 2019-10-21` "Removed content update hash from final AssetBundle filename" ([1.21 CHANGELOG](https://docs.unity3d.com/Packages/com.unity.addressables@1.21/changelog/CHANGELOG.html)) ⇒ update-build filenames have carried no content-update hash since 1.3.3, so any 1.x/2.x/4.x project reads filenames the same way here |
| No `Player Version Override` ⇒ catalog names embed a UTC timestamp, so every build yields a differently named catalog | set it per release: "If set, the remote catalog is named, `Catalog_<Player Version Override>.json`" ([A1.20](https://docs.unity3d.com/Packages/com.unity.addressables@1.20/manual/AddressableAssetSettings.html)). Read the real filename in `ServerData/<platform>/` rather than trusting the doc's capitalisation |

### Catalog cost and stale bytes

The catalog is downloaded on **every** update, so its size is a per-patch cost. Levers: `Compress Local Catalog`
("Reduces the storage size of the catalog, but increases the time to build and load it"), `Optimize Catalog Size`
("Reduces the size of the catalog by creating a lookup table for internal IDs"), per-group `Include Addresses / GUIDs /
Labels in Catalog`, and `Internal Asset Naming Mode = Dynamic` ("Shortest possible ID (recommended for release)").
`[A2.x]` binary catalogs are the default, `EnableJsonCatalog` opts out, and a safeguard blocks `Compress Local Catalog`
alongside binary catalogs. **All are pre-release decisions** — naming-mode changes invalidate the state file (§4).

When only addresses/labels/entry metadata changed, catalog + hash are reissued and no bundle filename moves, so clients
pull just the catalog. > Unverified: "catalog-only update" is not a documented, named flow. The mechanism follows from
documented pieces; confirm per project by diffing the uploaded file set between two update builds before promising it.

"An updated catalog can exclude bundle entries present in an older version of the catalog. When these entries are cached,
their data is no longer needed on the device." Clean-up: `Caching.ClearCache` (whole cache), `Addressables.CleanBundleCache`
(unreferenced entries; "typically called after initializing Addressables or loading additional catalogs"), or
`UpdateCatalogs(autoCleanBundleCache: true, …)`. Per-group `Cache Clear Behavior` defaults to space-driven eviction, so
without an explicit clean, device storage grows monotonically — orphaned static predecessors *and* superseded non-static
bundles both linger. Cache policy belongs to [remote-content.md](remote-content.md); the patch consequence is that a
patch-size review ignoring disk growth is incomplete.

### How to measure patch size — hypothesis → evidence, in this order

1. **Archive a Build Layout Report per release and per patch** (Preferences → Addressables → **Debug Build Layout**; `Library/com.unity.addressables/buildlayout*`, per-build reports in `…/buildReports`). Fields and windows: [bundle-packing.md](bundle-packing.md) §6.
2. **Diff bundle name → size sets between the two reports.** The delta set — bundles whose filename or hash moved — is the patch. There is **no documented built-in "compare two builds" feature** as of the 2.6 Report-window docs, so build the diff yourself; UnityDataTools parses the report JSON into SQLite tables prefixed `addressables_` and supports bundle-size tracking across builds. > Unverified: any newer built-in diff feature — check the Report-window page for the project's version.
3. **Ground truth**: bundle files referenced by the new catalog that are not byte-identical to what the client already has = new filenames from the update build + reissued non-static bundles.
4. **Confirm on a real client** — only the device knows what is cached. Run the probe below on (a) a device with the released content cached and (b) a fresh install: the first number is the patch, the second is the cold-install download. Report four numbers, because they answer four different questions: *bundle files changed*, *total bytes of changed bundle files*, *measured `GetDownloadSizeAsync` total on a cached device*, *cold-install total*.

```csharp
// Runtime patch-size probe. Ownership: one size handle per cohort, each released in its own finally;
// nothing escapes this method and nothing is downloaded here. Run it at boot, before any content is
// loaded — UpdateCatalogs blocks all other Addressables requests and conflicts with loaded bundles (§5).
// Full gate with storage/connectivity/consent/progress: ../templates/PreloadGate.cs
public static async UniTask<Dictionary<string, long>> MeasurePatchAsync(
    IReadOnlyList<string> cohortLabels, CancellationToken ct)
{
    // Await shapes: async-patterns.md §3.2. Auto-released handles are awaited uncancelled; handles this
    // method owns use owned-preempt, so the token stops the wait and the finally still releases.
    await Addressables.InitializeAsync(autoReleaseHandle: true).ToUniTask();
    ct.ThrowIfCancellationRequested();

    var check = Addressables.CheckForCatalogUpdates(autoReleaseHandle: false);
    try
    {
        List<string> modified = await check.ToUniTask().AttachExternalCancellation(ct);  // catalog ids with an update
        if (modified != null && modified.Count > 0)                             // null-guarded: see remote-content.md §3.4
            await Addressables.UpdateCatalogs(autoCleanBundleCache: true, catalogs: modified,
                                              autoReleaseHandle: true).ToUniTask();   // NOT cancellable: once
                                                // started the swap completes whether or not anyone awaits it
    }
    // Release only a check that has LANDED. Addressables keeps the check in a field and releases the
    // previous one itself when the next check starts — releasing an abandoned one here as well would
    // destroy it while it is still running (pitfalls.md OW12).
    finally { if (check.IsValid() && check.IsDone) Addressables.Release(check); }

    var bytes = new Dictionary<string, long>(cohortLabels.Count);
    foreach (string label in cohortLabels)
    {
        var size = Addressables.GetDownloadSizeAsync(label);                    // no autoRelease overload exists
        try { bytes[label] = await size.ToUniTask().AttachExternalCancellation(ct); }   // 0 ⇒ already on disk
        finally { if (size.IsValid()) Addressables.Release(size); }
    }
    return bytes;   // Σ = bytes this device must fetch for these cohorts under the new catalog
}
```

---

## 7. CI/CD and pre-publish verification

### Scripted builds

Full build: `AddressableAssetSettings.BuildPlayerContent()` / `BuildPlayerContent(out AddressablesPlayerBuildResult result)`
`[out overload: 1.17.6-preview+]`; the documented success test is `bool success = string.IsNullOrEmpty(result.Error);`.
Update build: `ContentUpdateScript.BuildContentUpdate(AddressableAssetSettings settings, string contentStateDataPath)` —
"Builds player content using the player content version from a specified cache file." (signature unchanged 1.x/2.x/4.x).
Profile and builder selection must be explicit, never inherited from whatever a developer last selected:

```csharp
settings = AssetDatabase.LoadAssetAtPath<ScriptableObject>(settingsAsset) as AddressableAssetSettings;
settings.activeProfileId = settings.profileSettings.GetProfileId(profile);            // environment, per release
settings.ActivePlayerDataBuilderIndex = settings.DataBuilders.IndexOf((ScriptableObject)builder); // BuildScriptPackedMode
AddressableAssetSettings.BuildPlayerContent(out AddressablesPlayerBuildResult result);
```

`BuildScriptPackedMode` is the packed/player builder; `BuildScriptFastMode` / `BuildScriptPackedPlayMode` are Play Mode
scripts (they return `AddressablesPlayModeBuildResult`), so the wrong index produces **no shippable content**. Batch
invocation: `-executeMethod` on a static method in an `Editor` folder with `-batchmode -quit -projectPath -buildTarget
-logFile -` — "To return an error, either throw an exception (causing exit code 1) or call `EditorApplication.Exit` with a
non-zero return code" ([Editor command line arguments](https://docs.unity3d.com/Manual/EditorCommandLineArguments.html)).
Drive settings changes that trigger a domain reload (scripting defines, active build target) from the command line, not
interactively. `[A2.9.1+]` a failed Addressables build fails the player build too — on earlier versions a broken content
build could still yield a "successful" player, so assert the content result yourself.

### Headless update build

Drive the API, not the preview window. Usings: `System`, `System.Linq`, `UnityEditor`, `UnityEditor.AddressableAssets`,
`UnityEditor.AddressableAssets.Build`, `UnityEditor.AddressableAssets.Settings`, `UnityEngine`.

```csharp
#if UNITY_EDITOR
// No runtime handles exist here — the outputs are files, so "who releases" becomes "who archives" (§2).
public static void BuildUpdateForRelease()
{
    var settings      = AddressableAssetSettingsDefaultObject.Settings;
    string statePath  = Environment.GetEnvironmentVariable("ADDR_CONTENT_STATE");     // archived per release
    string relVersion = Environment.GetEnvironmentVariable("ADDR_PLAYER_VERSION");
    string relCatalog = Environment.GetEnvironmentVariable("ADDR_REMOTE_CATALOG_URL");

    void Require(bool ok, string msg) { if (!ok) { Debug.LogError($"[patch] {msg}"); EditorApplication.Exit(1); } }

    // Not defensive padding: Settings "will return null during editor startup if isUpdating or isCompiling are true".
    Require(settings != null, "no AddressableAssetSettings");
    var state = ContentUpdateScript.LoadContentState(statePath);   // field names verified in the mirror source
    Require(state.playerVersion  == relVersion, $"state playerVersion {state.playerVersion} != {relVersion}");
    Require(state.editorVersion  == Application.unityVersion, $"editor drift {state.editorVersion}");  // build-time warning only
    Require(settings.BuildRemoteCatalog, "Build Remote Catalog off -> this release can never be patched");
    Require(state.remoteCatalogLoadPath == relCatalog, $"catalog URL drift: {state.remoteCatalogLoadPath}");

    foreach (var kv in ContentUpdateScript.GatherModifiedEntriesWithDependencies(settings, statePath))
        Debug.Log($"[patch] changed {kv.Key.address} drags {kv.Value.Count} dependents");   // the review surface

    var toMove = ContentUpdateScript.GatherModifiedEntries(settings, statePath);  // public since [1.2.2] 2019-09-09; includes dependents
    if (toMove.Count > 0) ContentUpdateScript.CreateContentUpdateGroup(settings, toMove, "Content Update");

    var result = ContentUpdateScript.BuildContentUpdate(settings, statePath);
    if (!string.IsNullOrEmpty(result.Error)) { Debug.LogError(result.Error); EditorApplication.Exit(1); }
}
#endif
```

`GatherModifiedEntries` "includes any Addressable dependencies that are affected by the modified entries";
`GatherModifiedEntriesWithDependencies` returns the modified-entry → dependencies map, which is what you log for review.
`ContentUpdateScript.GroupFilterFunc` excludes a group when the functor returns false. On `< 1.20.3` the gather
under-reports dependents (§3) — do not trust the log on older packages.

### CI assertions (fail the job, do not warn)

| Assertion | Source of truth |
|---|---|
| `state.playerVersion` == the release being patched | archived state file vs release manifest |
| `state.editorVersion` == `Application.unityVersion` | build-time check is only a warning |
| Addressables package version == the release's | `Packages/packages-lock.json` vs release manifest ([sources.md](sources.md) §3) |
| `BuildRemoteCatalog` on, both then and now | settings + state file |
| `state.remoteCatalogLoadPath` == the release's catalog URL | catches profile/environment drift (the update build errors too — assert earlier and louder) |
| `Player Version Override` set and equal to the release's | otherwise catalog names embed timestamps (§6) |
| No MonoScript identity change since the release tag | diff asmdef names/paths, namespaces, class names |
| `AddressableAssetSettings.asset` + group schema assets unchanged vs the release tag, for the settings in §4 | git diff against the release tag |
| Two builds of the same commit produce identical bundle hashes | your own determinism test |

### Determinism

Documented requirements: same Unity editor version, same Addressables version, same build scripts and settings, unchanged
`Internal Bundle Id Mode` / `Internal Asset Naming Mode`, unchanged Update Restriction flags (§4). From the determinism
manual: "Avoid timestamps or build-date suffixes in AssetBundle names and use static identifiers or semantic versions";
Addressable and group assignment order must be deterministic in editor automation; "Each build environment has identical
Addressable Asset Settings." CI hazard: `Group Guid Project Id Hash` "changes if the Project is bound to a different Cloud
Project Id" — an agent authenticated to a different Unity project or org silently re-hashes bundles.
> Unverified: byte-identical rebuilds across machines are guaranteed nowhere I could verify. Assert the documented
> invariants and test rebuild determinism in your own CI rather than assuming it.

### Artifact retention, per branch/release

Retain immutably, keyed `(platform, playerVersion / Player Version Override)`, alongside the documented
branch-per-release practice: the **state file**; the **build layout report** (patch-size diff base, §6); the published
**catalog + hash**; the uploaded bundle filename list; the **player binary** (needed for verification below); resolved
package versions and the profile name. The state file records `remoteCatalogLoadPath`, so it self-documents the
environment the release was built for — which is exactly what the update build refuses to contradict.

### Pre-publish verification

Documented observation points are only: the update build's own validation (§2), the layout/report artifacts (§6), and
Editor Play Mode with **Use Existing Build (requires built groups)** — where "Deleting local content bundles from the
Project Library folder causes asset loading failures in the Editor", which looks exactly like patch corruption and is not.
> Unverified: the "old player binary + new catalog on a clean device" gate is standard practice but is not described in
> Unity docs. The procedure below is assembled from documented pieces — present it as practice, not documented workflow.

1. Publish the patch to a **staging bucket whose URL matches the released player's baked-in remote load path**. If it differs, the installed player never looks there and the patch appears to do nothing — the build-time error `"Current 'Remote Catalog Load Path' does not match load path of original player."` is the build-time analogue of this runtime truth.
2. Install the **archived release binary** (not a fresh player build) on a clean device; wipe its cache.
3. Boot, let the catalog hash check run, and capture the §6 probe numbers on both a cached and a clean device.
4. Smoke-test **changed** content (edits visible) **and unchanged** content (no regressions, no missing textures — the `≤ 2.10.0` built-in-bundle bug in §4 surfaces exactly here).
5. If the app updates catalogs mid-session, test that path too (release all handles and unload remote bundles first, or accept the `UniqueBundleIds` cost — §5). Check device storage after the patch and after `CleanBundleCache`.
6. Only then repoint production at the same file set.

**Rollback** belongs to [remote-content.md](remote-content.md). Carry two facts there: the update build's catalog
overwrites the previous catalog of the same name, so rollback means restoring the previous `catalog_*.json` + `.hash`
pair, and that only works if the superseded bundles were never deleted.
> Unverified: no Addressables or CCD page I could fetch documents a rollback procedure, including whether a CCD badge may
> be moved back to an earlier release. Do not present badge rollback as officially supported.

---

## 8. Review questions

Severity ordering and the review output template live in [review-checklist.md](review-checklist.md).

**Release identity and artifacts**
- What is the artifact path of `addressables_content_state.bin` for the currently-live build? "In the repo on `main`" means it is effectively lost — `git log` on the file: a linear history of overwrites is the smell.
- One archived state file **per platform per released build**, or one file every build overwrites? Is the released **player binary** archived too?
- Is `Player Version Override` set per release, and what are the actual catalog filenames on the CDN?
- Which state file is this patch being built against — the release's, or accidentally a previous patch's?

**Restriction configuration**
- Per group: `Prevent Updates` value vs intent. Given the §3 doc conflict, verify against intent, not the team's description — and ask which doc page they configured from.
- Is any group's flag being changed *now*, mid-release-line? (Full-build-only.) Are all **local** groups static?
- Is the default group (or `SharedBundleSettings` CustomGroup) local — freezing `unitybuiltinassets` and the MonoScript bundle until the next player build?
- Last time the check tool ran: on a dedicated branch? Did anyone read the preview window's `Modified Group` rows for entries they did not edit? Is a `Content Update` / `content_update_group` group committed on the mainline deliberately?

**Constraint compliance**
- Any code, asmdef, namespace or class-name change since the release tag? Any Unity or Addressables version change? (Either makes this a player build, not a patch.)
- Have `Internal Asset Naming Mode`, `Internal Bundle Id Mode`, `Contiguous Bundles`, `Non-Recursive Dependency Calculation`, `Strip Unity Version`, TypeTree options or the catalog format been touched since the release?
- Are newly added entries landing in **local** groups? Is this a platform with its own patcher (Switch/Steam), where content update builds should not be used at all?

**Patch size**
- What are the four §6 numbers for the last patch (bundles changed, bytes changed, cached-device download, cold-install total)? If they do not exist, that is the first finding.
- Does any group span both immutable and weekly content? How large is the largest non-static bundle, and what fraction of it actually changes per patch?
- Is `Unique Bundle IDs` on, and is `UpdateCatalogs` ever called outside boot? Does anything call `CleanBundleCache` / `UpdateCatalogs(autoCleanBundleCache: true)`?
- Patches N+1 and N+2 are both diffed against the release — has anyone measured the re-shipping that implies?

**CI**
- Is the update build scripted, or does a human pick the `.bin` in a file dialog? Are the six §2 preflight conditions hard failures, including the editor-version warning?
- Do two builds of the same commit produce identical bundle hashes? Is the agent bound to the same Cloud Project Id as the release build (matters for `GroupGuidProjectIdHash`)?

---

## 9. Detection recipes

**Editor entry points.** Window → Asset Management → Addressables → **Groups**, then Tools → **Check for Content Update
Restrictions**, Build → **New Build → Default Build Script**, Build → **Update a Previous Build**. Evidence: Edit →
Preferences → Addressables → **Debug Build Layout**; …→ **Addressables Report**. Content-update settings (Content State
Build Path, the check-for-issues option) have their own section in the Addressables settings Inspector from `[A1.20.0+]`.

```bash
rg -n "m_StaticContent:" Assets/AddressableAssetsData/   # Prevent Updates per group (field name from mirror source)
rg -l --iglob "*.asset" "Content Update|content_update_group" Assets/AddressableAssetsData/   # tool mutation committed
# Build-wide switches: match the property name, then confirm in the Inspector (serialized names vary by version)
rg -in "UniqueBundleIds|BuildRemoteCatalog|OverridePlayerVersion|ContentStateBuildPath|MonoScriptBundleNaming|ShaderBundleNaming|ContiguousBundles|NonRecursiveBuilding|StripUnityVersion" Assets/AddressableAssetsData/
git log --oneline -- "**/addressables_content_state.bin"    # linear overwrite history = no per-release archive
git diff <release-tag> -- Assets/AddressableAssetsData/     # config drift since the release (§4)
git diff <release-tag> --stat -- "**/*.asmdef"              # asmdef moves/renames = MonoScript identity change
head -c 4 Assets/AddressableAssetsData/*/addressables_content_state.bin | xxd   # 'ACS'+0x01 = 2.10+ format
rg -n "CheckForCatalogUpdates|UpdateCatalogs|LoadContentCatalogAsync" Assets/   # any catalog work mid-session?
rg -n "GetDownloadSizeAsync|DownloadDependenciesAsync" Assets/                  # is there a sized patch gate?
rg -n "CleanBundleCache|ClearDependencyCacheAsync|Caching\.ClearCache" Assets/  # stale-bytes hygiene
```

An `UpdateCatalogs` call outside a boot or "return to title" gate is a finding: it blocks all other Addressables requests
and conflicts with already-loaded bundles (§5). Handle-ownership rules for these APIs:
[addressables-runtime.md](addressables-runtime.md).

**Log strings worth grepping in build and device logs**

| String (verbatim) | Meaning |
|---|---|
| `Content state file does not exist:` / `Invalid content state file.` | wrong archive path, or a pre-2.10 file on a 2.10+ package |
| `Current 'Remote Catalog Load Path' does not match load path of original player.` | profile/environment drift — do not "fix" it by editing the profile |
| `Previous build had 'Build Remote Catalog' disabled.` / `data was created with version` | release line was never patchable / editor drift (warning only — CI must fail it) |
| `A change was made in a remote group that required the unitybuiltinassets bundle to be rebuilt.` | shared-bundle trap; check the default group's paths, and Addressables `≤ 2.10.0` for the missing-texture bug |
| `Matching cached update state for … failed. Content not found in original build.` / `Cannot create remote builtin duplicate: no remote group found (no group with a URL load path).` | the state file does not describe the content being patched / no remote group exists to host the rebuilt built-in bundle |
| `Format converter tool not found at:` / `Failed to convert legacy content state file.` | legacy `BinaryFormatter` state file on Addressables 2.10+ |

**CDN listing checks** ([remote-content.md](remote-content.md) owns the detail): timestamped catalog names
(`catalog_2026.03.11.14.22.07.json`) mean no `Player Version Override`; bundles that vanished between releases mean
rollback is already impossible.

**Patch triage — symptom to first evidence** (general symptom catalogue: [pitfalls.md](pitfalls.md)):

| Symptom | First check |
|---|---|
| "The patch did nothing on device" | does the published URL equal `state.remoteCatalogLoadPath`? did the catalog `.hash` change? is `Only update catalogs manually` set with no explicit `UpdateCatalogs` call? |
| "Tiny change, enormous download" | non-static bundle size (law 2) and the preview window's fan-out rows (§3); then diff the two layout reports (§6) |
| "Missing textures / pink materials only after patching" | built-in bundle rebuild + default group paths + Addressables version vs the 2.10.1 fix (§4) |
| "Cannot build the update at all" / "device out of space after a few patches" | the six §2 preflight messages, in order / no `CleanBundleCache`, static-group dead bytes, `Cache Clear Behavior` (§6) |

---

## 10. Unverified in this file

- **`CheckForContentUpdateRestrictionsOptions` — now verified, no longer an open item.** The property is `AddressableAssetSettings.CheckForContentUpdateRestrictionsOption` (singular), type `CheckForContentUpdateRestrictionsOptions` (plural), "Informs the Addressable system how to handle checking for Content Update Restrictions during a Content Update build."; the Inspector label is **Check for Update Issues** — "Choose whether to perform a content update restriction as part of the update, and how to handle the result." Members ([A2.5 API](https://docs.unity3d.com/Packages/com.unity.addressables@2.5/api/UnityEditor.AddressableAssets.Build.CheckForContentUpdateRestrictionsOptions.html), [A2.5 settings](https://docs.unity3d.com/Packages/com.unity.addressables@2.5/manual/AddressableAssetSettings.html)): `Disabled` — "Updating a previous build does not automatically run the Check for Update Restrictions rule."; `FailBuild` — "If assets are modified that have been previously built in a Cannot Change Post Release group, the Content Update build will fail."; `ListUpdatedAssetsWithRestrictions` — "If assets are modified that have been previously built in a Cannot Change Post Release group, the build will be paused and the Update Restrictions Check window is opened". **CI stance (inference from the `ListUpdatedAssetsWithRestrictions` summary, not doc text):** a value that "paused" the build to open a window has no meaningful behavior under `-batchmode -quit`, so prefer `FailBuild` for CI and assert the value rather than inheriting whatever the last developer selected. > Unverified: what `ListUpdatedAssetsWithRestrictions` actually does in batch mode — test it in your own headless job before relying on either a failure or a pass-through.
- **Label-only edits and group-membership moves during an update** (§4). > Unverified: no official statement; reason from mechanism and confirm with a two-report diff before shipping.
- **Local non-static groups and newly added entries** (§4) — inferences from `RevertUnchangedAssetsToPreviousAssetState` `[MIRROR]` plus "an update build does include all of your local and remote content". > Unverified: verify on a device running the released binary.
- **Publishing a from-scratch full content build over a live catalog URL** as state-file-loss recovery (§2). > Unverified: docs say a full build is your only option, not that an installed player loads it safely.
- **The old-player + new-catalog gate and rollback** (§7). > Unverified: neither is a documented Unity workflow; present both as engineering practice.
- **"Catalog-only update" as a supported flow** (§6) and **diffing two build reports** (§6). > Unverified: the first is not an official name; the second has no built-in feature as of the 2.6 Report-window docs — re-check for the project's version.
- **Cumulative patch-over-patch churn** from reusing one state file (§1). Follows from "an update build does not change the state file" but is not discussed in docs. > Unverified: measure across two consecutive patches.
- **Cross-machine build determinism** (§7) and **catalog-format flips post-release** (§4). > Unverified: test both yourself — determinism in CI, format on a clean device with the released binary.
- **Addressables 4.x specifics.** The 4.0 pages restate the 2.x workflow and the `Prevent Updates` label; the behaviour changes verified from the changelog are the 4.0.0 restrictions-check fix for disabled schemas, the 4.1.0 fix for silently skipped catalog updates with binary catalogs ([remote-content.md](remote-content.md) §3.4), and the 4.2.0 change to what a content update moves out of an Addressable folder (§3). 5.0.0 adds nothing here. > Unverified: the 4.1 / 4.2 / 5.0 *manual* pages were not read — treat the workflow as "same as documented for 4.0" until checked against the doc set for the project's exact version.
