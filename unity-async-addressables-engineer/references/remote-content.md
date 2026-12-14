# Remote content delivery: profiles, catalogs, CDN, client cache

**Read this when** content is (or should be) served from a server instead of shipped in the player: profiles and
build/load paths, environment separation, the remote catalog and its hash, CDN layout and headers, auth on content
requests, the on-device AssetBundle cache, publish atomicity and rollback. Also read it when a load works in the Editor
and 404s / hangs / serves stale bytes on device — nearly always a profile, catalog-URL, header or cache fact, not a
runtime-API fact. Scope: **getting content onto the device and keeping it serviceable** — patch semantics are
[content-update.md](content-update.md), packing is [bundle-packing.md](bundle-packing.md), handle/download API contracts
are [addressables-runtime.md](addressables-runtime.md) §6–§7. Run the version probe in [sources.md](sources.md) §3
first; nearly every row below is version-scoped.

## Contents
- [1. The delivery pipeline, hop by hop](#1-the-delivery-pipeline-hop-by-hop)
- [2. Profiles: where local vs remote is decided](#2-profiles-where-local-vs-remote-is-decided)
- [3. Catalogs](#3-catalogs)
- [4. The client AssetBundle cache](#4-the-client-assetbundle-cache)
- [5. CDN and hosting](#5-cdn-and-hosting)
- [6. Operations: publish, rollback, retry, consent](#6-operations-publish-rollback-retry-consent)
- [7. Evidence: which artifact proves what](#7-evidence-which-artifact-proves-what)
- [8. Review questions](#8-review-questions)
- [9. Detection recipes](#9-detection-recipes)
- [10. Unverified in this file](#10-unverified-in-this-file)

---

## 1. The delivery pipeline, hop by hop

```text
(1) Group --Build & Load Paths--> (2) Profile variables:  [] = build time,  {} = runtime
(3) Content build -> local: bundles + settings.json + catalog(+hash) + link.xml --> StreamingAssets
                  -> remote: bundles + catalog_<ver>.json + catalog_<ver>.hash --> ServerData/<Platform>/
                  -> addressables_content_state.bin   (release artifact: content-update.md)
(4) Publish: bundles first, catalog next, .hash LAST --> CDN / object storage
(5) Player build embeds settings.json + local catalog (+ its hash on 2.0.3+)
(6) Runtime init: settings.json -> fetch remote .hash -> differs? download + cache + use remote catalog
(7) Per-request id: catalog internalId -> InternalIdTransformFunc -> WebRequestOverride
(8) HTTP GET: TLS, CORS (Web), redirects, idle timeout, retry, MaxConcurrentWebRequests queue
(9) Cache write, key = (BundleName, Hash) from the catalog; recompressed to LZ4
(10) Bundle load -> asset load -> instantiate -> warm-up   (runtime stages 2-5 of addressables-runtime.md §7)
```

| Hop | What must be true | Typical defect | On-device symptom | First evidence |
|---|---|---|---|---|
| 1 | Remote groups point at a remote path pair; groups reference *variables*, never literal paths (literals need `Build & Load Paths = <custom>` plus both sub-fields `<custom>`) [Addressables 1.19+] | A group meant to be remote is still `Local` | Content ships inside the app; patches never reach players; app size too large | Group inspector **Path Preview**; group `.asset` path ids |
| 2 | Host/environment is `{}` (runtime) if it must change without a content rebuild; `[BuildTarget]` stays `[]` | Host baked in `[]` | One content build cannot serve staging and prod; teams rebuild per environment and churn hashes | Grep internal ids in `catalog_*.json` for a literal host; Report window **Summary** |
| 3 | Remote bundles reach the remote build path; **Build Remote Catalog** on if content will be updated (that is the [2.5 settings-reference](https://docs.unity3d.com/Packages/com.unity.addressables@2.5/manual/AddressableAssetSettings.html) label — "Enable this property to create a copy of the content catalog for storage on a remote server."; the build-artifacts page writes it plural, so search the Inspector for both) | Remote catalog never built | Player only ever uses its shipped catalog; publishes are invisible | `ls ServerData/<Platform>/` for `catalog_*.json` + `.hash` |
| 4 | Publish atomic, or ordered with the hash last; previous release retained | Partial upload; `.hash` visible before bundles | Catalog references 404 bundles; failures cluster right after publish | CDN 404s by URL; post-publish HEAD sweep of every internal id |
| 5 | Shipped `settings.json` names the catalog URL that player will fetch **for its whole life** | Catalog name changed after release (timestamp default) | Released build fetches a URL nobody publishes to | Diff the released build's `settings.json` against what CI uploads |
| 6 | Catalog check bounded by a timeout, with an offline fallback | Auto-check on, `Catalog Download Timeout = 0` (none) | Boot hangs forever behind a blackholed CDN, no error path | Launch with the host blackholed (not refused); time-to-first-catalog p99 |
| 7 | Hooks assigned **before** the first Addressables call | Hook set in a scene `Awake`; `CcdManager` set after something touched Addressables | Requests go to the baked/default URL, intermittently | Log the first resolved bundle URL at init |
| 8 | TLS valid; CORS on Web; sane redirect limit; deliberate concurrency | Permissive `CertificateHandler`; no CORS; `WhenAll` over 50 downloads | Web: "Cross-Origin Request Blocked"; mobile: slow tail, retries, timeouts | CDN logs by status; client retry/timeout counters; browser console |
| 9 | Caching on for remote groups; disk budget measured; CRC policy chosen | `Use Asset Bundle Cache` off; no `CleanBundleCache`; storage sized from wire bytes | Re-download every session; or storage creeps until the OS reclaims it | `Cache.spaceOccupied` telemetry; Profiler module source `Local/Cache/Download` |
| 10 | The loading state machine names which stage it completed | `size == 0` treated as "ready to play" | Stalls after the bar hits 100% | Device Profiler; [addressables-runtime.md](addressables-runtime.md) §7 |

Hop facts from [default paths 2.7](https://docs.unity3d.com/Packages/com.unity.addressables@2.7/manual/profiles-default-paths.html), [build artifacts 2.5](https://docs.unity3d.com/Packages/com.unity.addressables@2.5/manual/build-artifacts-included.html), [settings reference 2.5](https://docs.unity3d.com/Packages/com.unity.addressables@2.5/manual/AddressableAssetSettings.html).

---

## 2. Profiles: where local vs remote is decided

Five default variables ship with Addressables — `BuildTarget`, `Local.BuildPath`, `Local.LoadPath`,
`Remote.BuildPath`, `Remote.LoadPath` [Addressables 1.16+ through 2.x and 4.x]
([1.20](https://docs.unity3d.com/Packages/com.unity.addressables@1.20/manual/AddressableAssetsProfiles.html),
[2.7](https://docs.unity3d.com/Packages/com.unity.addressables@2.7/manual/profiles-default-paths.html)). Profile
definitions and the active profile id live in `Assets/AddressableAssetsData/AddressableAssetSettings.asset`.

| Variable | Default | Consequence |
|---|---|---|
| `Local.BuildPath` | `[UnityEngine.AddressableAssets.Addressables.BuildPath]/[BuildTarget]` | Build-time `[]`, resolves under `Library/`. The **only** local build path Addressables copies to StreamingAssets during a Player build |
| `Local.LoadPath` | `{UnityEngine.AddressableAssets.Addressables.RuntimePath}/[BuildTarget]` | Runtime `{}`; `RuntimePath` resolves to StreamingAssets in a player |
| `Remote.BuildPath` | `ServerData/[BuildTarget]` | "arbitrarily named `ServerData` folder under your Project directory" — a staging dir; nothing uploads it for you |
| `Remote.LoadPath` | docs [1.19–2.7]: `http://localhost/` + `[BuildTarget]`; source: `"http://localhost/[BuildTarget]"` at 1.21.21, `undefinedEntryValue` (`"<undefined>"`) at 2.11.2, 4.0.1 (mirror) and 5.0.0 | The localhost default is the classic "works in the office, dead everywhere else" bug |

Defaults verified in `Editor/Settings/AddressableAssetSettings.cs` (`kLocalBuildPathValue`, `kLocalLoadPathValue`,
`kRemoteBuildPathValue`, `kRemoteLoadPathValue`) on the **unofficial needle-mirror at 4.0.1**; prose from the 2.7 page.
Note the asymmetry: local *build* path is `[]`, local *load* path is `{}`. The docs' own "Default path values" list in
1.19–2.7 is **shifted by one** on those two rows (printing `[UnityEditor.EditorUserBuildSettings.activeBuildTarget]` as
the local build path) — do not quote them; read the consts in `Library/PackageCache/com.unity.addressables@<ver>/`.

### 2.1 The rule that decides your deployment model

> "Addressables evaluates entries surrounded by brackets at build time." / "Addressables evaluates entries
> surrounded by braces at runtime."
> ([2.5](https://docs.unity3d.com/Packages/com.unity.addressables@2.5/manual/ProfileVariables.html),
> [1.28](https://docs.unity3d.com/Packages/com.unity.addressables@1.28/manual/ProfileVariables.html))
> [Addressables 1.16+ … 4.x]

Entries may be other profile variables *or* fully-qualified static code members. Documented example: load path
`{MyNamespace.MyClass.MyURL}/content/[BuildTarget]` on a group producing `trees.bundle` lands in the catalog as
`{MyNamespace.MyClass.MyURL}/content/Android/trees.bundle`. `UnityEditor.*` members are legal only in `[]`.

| Change it without rebuilding content? | Mechanism |
|---|---|
| CDN host / environment / tenant | `{Fully.Qualified.StaticProperty}` in `Remote.LoadPath`, set before the first Addressables call — or keep the path abstract and rewrite with `InternalIdTransformFunc` (§5.3) |
| Platform subfolder | No: keep `[BuildTarget]` bracketed. Platform *is* a build-time fact |
| CCD environment/bucket/badge | `CcdManager.EnvironmentName/BucketId/Badge`, set before **any** Addressables call (§5.4) |
| Nothing (one host forever) | Fine for a single-environment title — but say so explicitly instead of discovering it at the first staging cut |

### 2.2 Environment separation and CI

Unity's guidance is a profile per environment, switched "before making a content build without worrying about
misconfiguring the paths"
([2.5](https://docs.unity3d.com/Packages/com.unity.addressables@2.5/manual/remote-content-profiles.html)). The active
profile is an Editor selection (Groups window **Profile** menu, or Profiles window → **Set Active**) with no build
argument, so CI must script it. Editor API [Addressables 1.x and 2.x]
([AddressableAssetProfileSettings](https://docs.unity3d.com/Packages/com.unity.addressables@2.5/api/UnityEditor.AddressableAssets.Settings.AddressableAssetProfileSettings.html)):
`GetProfileId`, `GetAllProfileNames`, `CreateValue`, `SetValue`, `GetValueByName`, `EvaluateString`, `AddProfile`,
`RemoveProfile`. `SetValue(string profileId, string variableName, string val)` requires that "The variable must exist in
order to have its value set. Use CreateValue to create the variable if needed."
([2.5 SetValue API](https://docs.unity3d.com/Packages/com.unity.addressables@2.5/api/UnityEditor.AddressableAssets.Settings.AddressableAssetProfileSettings.SetValue.html))
— a typo'd name is a **silent no-op** and the build uses the stored value. So the CI sequence is: `GetProfileId(name)`,
throw if empty → assign `settings.activeProfileId` → `SetValue` the remote paths → **read back** with `GetValueByName`,
throw on mismatch → `EvaluateString` and assert against an allowed-host regex → log the resolved paths.

Both CI accessors are documented (this replaces an earlier "unverified" note here):
`AddressableAssetSettings.activeProfileId` is `public string activeProfileId { get; set; }`, "The active profile id." —
settable, as the sequence above assumes
([2.5 API](https://docs.unity3d.com/Packages/com.unity.addressables@2.5/api/UnityEditor.AddressableAssets.Settings.AddressableAssetSettings.activeProfileId.html)).
`AddressableAssetSettingsDefaultObject.Settings` (namespace `UnityEditor.AddressableAssets`) "Gets the default
`AddressableAssetSettings` object", and carries a caveat that matters more than the accessor itself: "This will return
null during editor startup if `isUpdating` or `isCompiling` are true."
([2.5 API](https://docs.unity3d.com/Packages/com.unity.addressables@2.5/api/UnityEditor.AddressableAssets.AddressableAssetSettingsDefaultObject.html)) —
so a `-executeMethod` entry point that runs while the Editor is still compiling gets `null`, and a build script that
does not null-check turns a race into a `NullReferenceException` instead of a diagnosable failure. > Unverified: whether
the docs render `Settings` as static (the API page lists it under Properties without a modifier this fetch could read) —
the usual `AddressableAssetSettingsDefaultObject.Settings` form compiles in practice; confirm by compiling, not from the
page.

**Review rule — the shipped profile must be provable from artifacts, not asserted.** "We build with the prod profile" is
not a fact until one of these exists: (a) a CI log line printing the **resolved** remote paths and active profile; (b)
the produced catalog — grep internal ids in `catalog_*.json`, or for binary catalogs [2.x/4.x default] read the Report
window **Summary** tab, which lists catalog locations and the build profile
([2.6](https://docs.unity3d.com/Packages/com.unity.addressables@2.6/manual/addressables-report-window.html); mechanics in
[bundle-packing.md](bundle-packing.md) §6); (c) the allowlist assertion, which turns "wrong profile" from a live incident
into a red build.

Two more path facts. **Addressables moves nothing for you**: it "only copies data from `Addressables.BuildPath` to the
StreamingAssets folder during a Player build", non-default local paths must be copied manually, and remote content
"requires manual server upload to the URL specified in RemoteLoadPath"
([2.5](https://docs.unity3d.com/Packages/com.unity.addressables@2.5/manual/profiles-introduction.html)) — a custom
`Local.BuildPath` ships a player with missing local content and no build-time error. And **Editor hosting is not a
repointable build**: `HttpHostingService` serves from the Editor at `[PrivateIpAddress]:[HostingServicePort]`
([1.20](https://docs.unity3d.com/Packages/com.unity.addressables@1.20/manual/AddressableAssetsHostingServices.html)) —
bracketed, so baked at content-build time.

---

## 3. Catalogs

### 3.1 Artifacts and which side of the wire they live on

[Addressables 1.22+/2.x wording](https://docs.unity3d.com/Packages/com.unity.addressables@2.5/manual/build-artifacts-included.html)

| Artifact | In the player? | Purpose |
|---|---|---|
| local `*.bundle` | yes (StreamingAssets) | per group/profile/platform settings |
| `settings.json` | yes | "Addressables configuration data used at runtime" — **this is what tells the client where the remote catalog is** |
| `catalog.json` (2.x/4.x: binary unless `EnableJsonCatalog`) | yes | "used to locate and load assets at runtime if no newer remote catalog is available" |
| `AddressablesLink/link.xml` | yes | stops the linker stripping types your assets need |
| remote `*.bundle` | no | uploaded by you; nothing in Addressables does it |
| `catalog_{timestamp or player version}.json` | no | remote catalog; "only created if the **Build Remote Catalogs** option in Content update settings is enabled" |
| `catalog_{timestamp or player version}.hash` | no | "used to check whether the remote catalog has changed since the last time a client app downloaded it" |
| `addressables_content_state.bin`; `Library/com.unity.addressables/buildlayoutreport` | no | release artifact ([content-update.md](content-update.md)); build evidence ([bundle-packing.md](bundle-packing.md) §6) |

### 3.2 Catalog naming is a release-channel decision

**Player Version Override**: "Overrides the timestamp used to create the remote catalog name. If set, the remote
catalog is named, `Catalog_<Player Version Override>.json`"
([1.28](https://docs.unity3d.com/Packages/com.unity.addressables@1.28/manual/AddressableAssetSettings.html),
[2.5](https://docs.unity3d.com/Packages/com.unity.addressables@2.5/manual/AddressableAssetSettings.html))
[Addressables 1.x and 2.x]. Unset, the name carries a UTC timestamp (`PlayerBuildVersion` formats
year.month.day.hour.minute.second — mirror 4.0.1).

**Inference, not doc text** (grounded in catalog naming + hash revalidation + the content-state requirement): because
the shipped `settings.json` fixes the URL a released player fetches, an update for that player must publish the catalog
at the *same* URL it was built against — which is why a deterministic override per channel is far easier to operate
than a timestamp, and why the released build's content state file must be archived.

| Scheme | Fits when | Costs / fails when |
|---|---|---|
| `Player Version Override = <channel>.<release>` | You run release channels and want "which catalog does build 1.4.2 read?" answerable from the version string | You administer the values, and collisions are silent — two channels sharing one value fight over one catalog URL |
| Timestamp (default) | Single-channel titles; content that always ships with a player build | Opaque URL: only build output/content state tells you what a shipped player fetches. Fails when you must patch an old player whose catalog name you cannot reconstruct |

### 3.3 Hash revalidation and startup behavior

- Mechanism: "If a remote catalog is built and it has a different hash than the local catalog, it is downloaded,
  cached, and used in place of the built-in local catalog. When you produce a content update build, the hash is updated
  and the new remote catalog points to the changed versions of any updated assets." [1.22+/2.x] Default is automatic:
  "the Addressables system automatically checks for a new catalog, and downloads the new version and loads it into
  memory." [1.x, 2.x, 4.x] Opt out with **"Only update catalogs manually"** /
  `AddressableAssetSettings.DisableCatalogUpdateOnStartup` [1.4.0+]; mirror default `false`, i.e. checking is on.
- **[2.0.3]** "Catalog hashes get build with the local catalog now. This prevents remote catalogs from getting
  downloaded if they match what was shipped with a player." Before 2.0.3 a fresh install typically fetched a
  byte-identical remote catalog on first run — real cold-start cost on the 1.x line.
- **Catalog Download Timeout**: "Set how many seconds to wait for a catalog file to download. If you set this to 0
  there will be no timeout" — mirror shows the field initialized to **0**. And **[2.9.1]** "Setting catalog timeout
  correctly during the build so remote catalog operations can timeout successfully" → on 1.x and 2.x before 2.9.1 the
  setting may not be honored at runtime at all.

| Startup policy | Right when | Wrong when | Measurement |
|---|---|---|---|
| Automatic check (default) | Content publishes often; boot budget absorbs one round trip (skipped on 2.0.3+ when hashes match) | You need deterministic boot (offline-first, tournament builds, first launch on bad networks), or catalog swaps must be sequenced with a force-update gate | Time-to-interactive p50/p95/**p99** with warm cache, cold cache and CDN blackholed; count of boots where the check failed |
| Manual + your own patch state machine | You own boot flow and want a bounded timeout, retry, and "continue on the shipped catalog" fallback | Nobody writes the update path — then the game never sees new content | Same, plus: does a networkless build reach gameplay after a successful install? |

The fallback half is the important half: a game that cannot boot offline after a successful install is a defect, not
a network condition.

### 3.4 `CheckForCatalogUpdates` / `UpdateCatalogs` — boot/patch phase only

> `[Addressables 4.0.x]` with binary catalogs: remote catalog updates "could … be silently skipped" because `DisableCatalogUpdateOnStart` was not cleared on every catalog provider — fixed in **4.1.0**. A 4.0.x project whose live update "does nothing" should upgrade before anyone debugs its patch flow.

`UpdateCatalogs` **blocks the entire system**: "When you call the UpdateCatalog function, all other Addressable
requests are blocked until the operation is finished."
([2.5](https://docs.unity3d.com/Packages/com.unity.addressables@2.5/api/UnityEngine.AddressableAssets.Addressables.UpdateCatalogs.html))
Updating with content loaded is additionally hazardous: "there might be conflicts between the loaded AssetBundles and
the updated versions." Documented mitigations: update before loading, unload first, or enable **Unique Bundle Ids**
("requires rebuilding more bundles during updates" — a direct patch-size tax, [content-update.md](content-update.md)).
Mid-gameplay the call hands you a locator whose bundle identities may disagree with bundles already open; the
CRC/load failures surface later, elsewhere, looking unrelated.

> **Do not rely on the documented blocking to sequence anything.** In package source the only mechanism that would
> queue other requests behind an update is `ShouldChainRequest` / `ChainOperation` testing
> `m_ActiveUpdateOperation` — and no runtime code assigns that field (only the package's tests do)
> `[AddressablesImpl.cs, package source 1.21.21 / 2.11.2 / 5.0.0]`. Read as written, loads issued during
> `UpdateCatalogs` are **not** held back; they resolve against whichever locators are installed at that instant.
> Sequence the update yourself: nothing else in flight, boot or return-to-title only. Not reproduced in a player —
> if the distinction matters to a decision, test it: start a load in the same frame as `UpdateCatalogs` and log
> which completes first.

```csharp
// Boot/patch phase only: UpdateCatalogs blocks every other Addressables request while it runs.
// Releases both handles on success and failure; a check abandoned by cancellation is left to Addressables.
public static async UniTask<bool> UpdateCatalogsAsync(CancellationToken ct)
{
    var check = Addressables.CheckForCatalogUpdates(autoReleaseHandle: false);  // false so Result stays valid
    List<string> stale;
    try
    {
        var ids = await check.ToUniTask().AttachExternalCancellation(ct);   // owned-preempt: the finally owns it
        stale = ids == null ? null : new List<string>(ids);      // copy out before we release the handle
    }
    // IsDone: an abandoned check is left for Addressables, which releases the previous check itself when
    // the next one starts; releasing it here too over-releases (pitfalls.md OW12).
    finally { if (check.IsValid() && check.IsDone) Addressables.Release(check); }

    if (stale == null || stale.Count == 0) return false;         // shipped catalog stays in use

    // autoCleanBundleCache drops bundles the new catalogs no longer reference [Addressables 1.19.4+]
    var update = Addressables.UpdateCatalogs(autoCleanBundleCache: true, catalogs: stale, autoReleaseHandle: false);
    try { await update.ToUniTask(); }                            // NOT cancellable: abandoning the await would
                                                                 // not abort the swap, only hide it
    finally { if (update.IsValid()) Addressables.Release(update); }
    return true;
}
```

Three things this encodes. (a) The default `autoReleaseHandle: true` (confirmed on the
[2.5 CheckForCatalogUpdates API](https://docs.unity3d.com/Packages/com.unity.addressables@2.5/api/UnityEngine.AddressableAssets.Addressables.CheckForCatalogUpdates.html):
`CheckForCatalogUpdates(bool autoReleaseHandle = true)` → `AsyncOperationHandle<List<string>>`) plus the docs' warning —
"If you intend to use the Result of CheckForCatalogUpdates then store it as part of the Completed operation"
([A1.16 manual](https://docs.unity3d.com/Packages/com.unity.addressables@1.16/manual/UpdateCatalogs.html); that sentence
is on the **1.x manual page**, not on the 2.x API page, so quote it as 1.x wording of a contract that still holds) —
makes reading `.Result` a live bug class; Unity's own examples pass the default *and* then `Release`, a doc
inconsistency, not a pattern. (b) Addressables
has no cancel, so cancelling the await lets the swap complete and replace the locator after your patch screen moved on:
treat the catalog phase as non-cancellable, or re-read state after cancellation before loading
([addressables-runtime.md](addressables-runtime.md) §1, [unitask.md](unitask.md) §7). (c) On < 1.19.17
`CheckForCatalogUpdates` did not initialize the system when called first — call `InitializeAsync` first there.

### 3.5 Extra catalogs: DLC, chapters, per-tenant content

`LoadContentCatalogAsync(catalogPath, providerSuffix)` / `(catalogPath, bool autoReleaseHandle, providerSuffix)` adds
a secondary catalog and returns an `IResourceLocator` [Addressables 1.14+ … 4.x].

| Fact | Consequence |
|---|---|
| "If you give the catalog hash file at the same URL as the catalog, Addressables caches the secondary catalog"; the hash must have "the same name as the catalog. The only difference to the path should be the extension." ([2.5](https://docs.unity3d.com/Packages/com.unity.addressables@2.5/manual/LoadContentCatalogAsync.html)) | **Without a sibling hash file the catalog is re-downloaded every session** — a fixed round trip and parse cost per boot, and a boot path that fails offline |
| "Once you load a catalog, you can't unload it." and "You must release the operation handle for the operation that loaded the catalog before updating a catalog." — restated as "In order for the system to download a new remote catalog, any prior calls to `LoadContentCatalogAsync` that point to the catalog you want to load need to be released." ([2.5](https://docs.unity3d.com/Packages/com.unity.addressables@2.5/manual/LoadContentCatalogAsync.html)). The locator surface — `ResourceLocators`, `AddResourceLocator`, `RemoveResourceLocator`, `ClearResourceLocators` — is on the `Addressables` class, **not** on that manual page ([2.5 API index](https://docs.unity3d.com/Packages/com.unity.addressables@2.5/api/UnityEngine.AddressableAssets.Addressables.html)) | There is no "unload DLC" — plan locator lifetime as session-scoped. `ClearResourceLocators` "Clears all ResourceLocators from the Addressables runtime. This can be used to remove the default locators in order to add custom ones." — so it drops the built-in locator too: a re-bootstrap primitive, not DLC unload |
| `autoReleaseHandle` also controls the operation cache: it "automatically removes the operation from cache when true, enabling fresh remote catalog downloads on subsequent calls" | With `false`, calling again with the same path returns the cached operation, not a new fetch — the usual reason "the DLC catalog never refreshes" |

### 3.6 Format and size

Catalog parse sits on the startup critical path and scales with entry count; size scales with bundle count and the
address/GUID/label strings you include (`IncludeAddressInCatalog`, `IncludeGUIDInCatalog`, `IncludeLabelsInCatalog` —
[bundle-packing.md](bundle-packing.md) §2).

| Format | Scope | Fits when | Costs |
|---|---|---|---|
| JSON | only format on 1.x; 2.x/4.x via `EnableJsonCatalog = true` | You must diff/eyeball the catalog in CI; your version has the binary defects below; build and runtime .NET runtimes differ pre-4.0.0 | Larger, slower to load |
| Binary (**default** 2.x/4.x) | `EnableJsonCatalog`, mirror default `false` | Startup parse cost and catalog size matter, version past the defects | Not inspectable; version bugs below; mutually exclusive with `Compress Local Catalog` (safeguard 2.0.3+) |
| `Compress Local Catalog` (catalog in a compressed bundle) | 1.8.3 – 1.28.x | Local catalog storage matters on 1.x | "increases the time to build and to load the catalog"; historically broke remote `.json` catalogs [fixed 1.18.11] |

Binary-catalog defects (changelog) — ask on catalog-stage crashes or odd startup. **2.0.3**: "Binary Catalogs would not
be cached properly"; "using binary catalogs causes a crash on Android with ARM7". **2.0.8**: "missing asset data in the
Addressables Profiler for binary catalogs". **2.7.2**: Build Report mislabels remote binary catalogs as `.json`.
**4.0.0**: binary serialization embedded runtime-specific core library names (`mscorlib` / `System.Private.CoreLib`) in
generic type arguments and failed to resolve across .NET runtimes; "remote catalog URLs being generated with a double
slash". Stance: 2.0.x + binary + Android ARMv7 is known-bad ground; differing build/runtime .NET runtimes want 4.0.0+
or JSON.

The binary catalog's extension is **`.bin`**, with the hash beside it as `.hash`: `ContentCatalogProvider` derives one from
the other by replacing `.bin` ↔ `.hash` (package source 2.11.2), and at 5.0.0 `BinaryCatalogProvider.CatalogExtension`
returns `".bin"`. The docs still describe `catalog_{timestamp or player version}.json`.

> Unverified: the full remote *filename* for a given project (prefix, timestamp vs player version). Build with the
> binary format and list `ServerData/<Platform>/` rather than constructing the name.

---

## 4. The client AssetBundle cache

### 4.1 Where it lives — measure, do not quote

| Source | Claim |
|---|---|
| Addressables docs [2.x, 4.x] | bundles "are cached on the client device at the path defined by `Application.dataPath` after they're downloaded"; you can "further control where the cache is stored with the `Caching` API" ([2.7](https://docs.unity3d.com/Packages/com.unity.addressables@2.7/manual/remote-content-assetbundle-cache.html), verbatim) |
| Unity Manual [6.x] | the cache resides at a root folder such as `Application.temporaryCachePath`, structure `BundleName1/Hash1__data` (AssetBundle content) + `Hash1__info` (cache metadata) ([Manual 6000.3 AssetBundle caching](https://docs.unity3d.com/6000.3/Documentation/Manual/assetbundles-caching.html)) |
| Community, lower confidence | iOS observed as `…/Library/UnityCache/Shared` via `Caching.GetAllCachePaths()`; no Unity staff confirmation |

`Application.dataPath` is not writable app storage on most platforms, so that sentence cannot support a capacity plan.
**Review action:** log `Caching.defaultCache.path` and `Caching.GetAllCachePaths()` on every shipping platform and put
the strings in the runbook; support tooling that enumerates `Application.dataPath` to measure or clear bundle cache is
broken by construction. Relocation lever (a console's mandated writable directory, external storage):
`Caching.AddCache(path)`, then assign `Caching.currentCacheForWriting`.

### 4.2 The cache key is not the URL

`AssetBundleProvider.cs` (mirror 4.0.1) builds `new CachedAssetBundle(m_Options.BundleName, Hash128.Parse(m_Options.Hash))`
and passes it to `UnityWebRequestAssetBundle.GetAssetBundle` (with `m_Options.Crc` when `UseCrcForCachedBundle` or the
source is a download). The key is therefore `(BundleName, Hash)` **from the catalog**, not the URL: signed-URL query
strings and cache-busting tags added by `WebRequestOverride`/`InternalIdTransformFunc` do **not** fragment the bundle
cache. Hand-rolled `UnityWebRequest` code differs ("the last component of the download URL is used as the AssetBundle
name for the cache"), and only the cache-aware overloads (taking `Hash128`/`uint version`) use the cache at all
[Unity 2019+ … 6.x].

### 4.3 Group-level cache controls

`[Addressables 4.1.0+]` adds a fourth control not in the table: **Cache Probe Mode** — how Addressables decides a bundle version is already cached. The new default *Cached Versions* uses `Caching.GetCachedVersions`; *Version Marker File* restores the previous `Caching.IsVersionCached` check (4.1.0 changelog). If "is it cached?" answers changed across a 4.0 → 4.1 upgrade, this setting is the first suspect. The same release fixed three `GetDownloadSizeAsync` under-reports — [sources.md](sources.md) §6.

| Setting | Documented behavior | Stance |
|---|---|---|
| **Use Asset Bundle Cache** | "Enable this property to cache remotely distributed bundles." Off → bundles "are stored in memory when they're downloaded until you unload them or the application exits. The next time the application loads the AssetBundle, Addressables downloads it again" [1.x … 4.x] | On for anything loaded more than once. Off is defensible for genuinely single-use content or platforms with hostile write constraints — network bytes traded for zero disk. Measure per-bundle load count per install and `Cache.spaceOccupied` vs cellular bytes |
| **Cache Clear Behavior** | Inspector: "Determines when an installed application clears AssetBundles from the cache." Enum members, in declaration order ([2.5 API](https://docs.unity3d.com/Packages/com.unity.addressables@2.5/api/UnityEditor.AddressableAssets.Settings.GroupSchemas.BundledAssetGroupSchema.CacheClearBehavior.html)): `ClearWhenSpaceIsNeededInCache` — "Bundles are only removed from the cache when space is needed"; `ClearWhenWhenNewVersionLoaded` (literal double *When*) — "Bundles are removed from the cache when a newer version has been loaded successfully" | Implementation (mirror 4.0.1) is `Caching.ClearOtherCachedVersions(BundleName, Hash)` after a successful load — other versions of the *same* bundle only. It does **not** collect bundles that vanished from the catalog; that is `CleanBundleCache` |
| **Asset Bundle CRC** | `Disabled` / `Enabled, Including Cached` / `Enabled, Excluding Cached` | "Excluding Cached" still validates fresh downloads (§4.2 passes CRC when the source is a download) — integrity at download time without hashing whole bundles per load |

`Cache Clear Behavior` is a rollback decision as much as a storage one: space-needed keeps superseded versions on device
(disk cost, cheap rollback), while clear-on-new-version keeps disk tight but deletes the old version locally, so a "swap
the badge" rollback becomes a full re-download for every already-updated player. Decide from patch cadence, measured
`spaceOccupied` growth, and download volume in a rehearsed rollback.

Schema fields are owned by [bundle-packing.md](bundle-packing.md): the default is `ClearWhenSpaceIsNeededInCache` (§2,
from the `m_CacheClearBehavior` initialiser) and the `.asset` YAML mapping is `0`/`1` (§10) — and `m_UseDefaultSchemaSettings`
decides whether the group's own value was used at all.

### 4.4 Eviction, limits, storage multiplier

[[Manual 6000.3 AssetBundle caching](https://docs.unity3d.com/6000.3/Documentation/Manual/assetbundles-caching.html) +
[Cache ScriptReference](https://docs.unity3d.com/6000.0/Documentation/ScriptReference/Cache.html); behavior long-standing]

- Desktop: Unity performs cache clearing automatically on startup, clearing any AssetBundles that haven't been
  accessed in `Cache.expirationDelay` in the last 150 days; `expirationDelay` defaults to 150 days (**12,960,000 s**)
  and "cannot be set greater than 12,960,000 seconds" — i.e. default **and** maximum, so the only direction you can
  tune it is *shorter* ("Lower values will cause the cache to be cleaned more aggressively in order to minimize disk
  storage usage"). Mobile: "To explicitly clear the cache on mobile platforms use `Cache.ClearCache`" — **no
  time-based auto-eviction**;
  growth is bounded only by `Cache.maximumAvailableStorageSpace` and your cleanup. Budget surface:
  `maximumAvailableStorageSpace`, `spaceFree`, `spaceOccupied`, plus `path`, `readOnly`, `valid`, `ready`, `ClearCache()`.
- "When an AssetBundle is distributed, it's typically in LZMA format for optimal file size. If the AssetBundle is
  downloaded via Unity's built-in caching support (`UnityWebRequestAssetBundle`), Unity dynamically recompresses it to
  LZ4 when it's downloaded and written to the cache."; "You can force AssetBundles to be cached in an uncompressed
  format by setting `Caching.compressionEnabled` to `false`." ([Manual 6000.0 AssetBundle compression
  formats](https://docs.unity3d.com/6000.0/Documentation/Manual/assetbundles-compression-format.html); `compressionEnabled`
  is "Controls compression of cache data. Enabled by default.",
  [Caching ScriptReference](https://docs.unity3d.com/6000.0/Documentation/ScriptReference/Caching.html)) → **an LZMA
  remote bundle occupies more disk than its download size**, and turning `compressionEnabled` off makes that *worse*,
  not better — the
  standard explanation for "we downloaded 400 MB but the app now reports 600 MB". Measure the delta once per platform
  and carry a multiplier; budgets from `GetDownloadSizeAsync` alone under-report storage.
- Failed cached bundles self-heal: the provider calls `Caching.ClearCachedVersion(BundleName, Hash)` and retries —
  matching [1.14.2] "Bundles that fail to load from the cache are now removed from the Cache and will be redownloaded."

### 4.5 Clearing APIs: pick the narrowest

| API | Means | Use for | Version |
|---|---|---|---|
| `Addressables.CleanBundleCache(IEnumerable<string> catalogsIds = null)` → `AsyncOperationHandle<bool>` | delete what loaded catalogs no longer reference. Verbatim ([2.5 API](https://docs.unity3d.com/Packages/com.unity.addressables@2.5/api/UnityEngine.AddressableAssets.Addressables.CleanBundleCache.html)): "If null, all currently loaded catalogs will be preserved."; when ids are passed, "Any bundles that are used in other catalogs or old bundles from the specified catalogs are removed."; "Only AssetBundles loaded through UnityWebRequest are cached." (a statement about *what is cacheable*, so local/StreamingAssets bundles are simply out of scope — not a claim that the call filters by loader); "It is user's responsibility to release the returned operation; this can be done before or after the operation completes." | post-update hygiene, after init or after loading extra catalogs | 1.19.4+ |
| `UpdateCatalogs(autoCleanBundleCache: true, …)` | the same clean, folded into the update | the normal patch path | 1.19.4+ |
| `ClearDependencyCacheAsync(key…)` | force re-download of *this* content (void overloads give nothing to await; `(key, autoReleaseHandle)` returns `AsyncOperationHandle<bool>`) | narrow repair flows | handle overloads 1.14.2+ |
| `Caching.ClearCache()` | nuke everything the app cached | last resort, behind a debug/QA gate | — |

Two mirror-image defects: `Caching.ClearCache()` behind a "fix cache problems" button forces a full re-download of
content the player already had, on cellular, at the worst moment; never calling `CleanBundleCache`/`autoCleanBundleCache`
lets the cache grow until the OS reclaims app storage or the user uninstalls over app size, because nothing evicts by
time on mobile. Cleaning aggressively costs re-downloads of seasonal content and the cheap-rollback property — measure
hit rate per session, `spaceOccupied` trend, and re-download volume in the weeks after a clean.

### 4.6 Preflight: size, space, consent

`GetDownloadSizeAsync` "takes into account any previously downloaded AssetBundles that are still in Unity's AssetBundle
cache" ([2.7 pre-download](https://docs.unity3d.com/Packages/com.unity.addressables@2.7/manual/remote-content-predownload.html))
— the number is valid **only for the current cache state**; recompute after any cache clear, catalog update or OS
eviction and never persist it. No overload takes `autoReleaseHandle`
([2.5 API](https://docs.unity3d.com/Packages/com.unity.addressables@2.5/api/UnityEngine.AddressableAssets.Addressables.GetDownloadSizeAsync.html):
`(object key)`, `(string key)`, `(IEnumerable keys)`), so you always own the handle. `PercentComplete` is **sub-operation
progress, not byte progress**: the same page's example is an operation with six sub-operations where three finished reads
as 50% and "it doesn't matter how much data each operation loads" — so one small local dependency alongside one large
remote bundle reports half-done at nearly zero bytes. Use `GetDownloadStatus()`, which weights by download size, for
user-facing bars.

```csharp
// "May we start?" — this does not download. Owns and releases the size handle only.
// Full gate (progress, retry, consent UI): ../templates/PreloadGate.cs
public async UniTask<Preflight> PreflightAsync(object key, CancellationToken ct)
{
    var size = Addressables.GetDownloadSizeAsync(key);            // no autoReleaseHandle overload exists
    long wire;
    try { wire = await size.ToUniTask().AttachExternalCancellation(ct); }
    finally { if (size.IsValid()) Addressables.Release(size); }    // release on success, failure and cancel

    if (wire == 0) return Preflight.NothingToDownload;             // ON DISK only; stages 2-5 still pending
    // Cached LZMA is rewritten as LZ4: disk need > wire bytes. _diskMultiplier is MEASURED per platform.
    if (Caching.defaultCache.spaceFree < (long)(wire * _diskMultiplier)) return Preflight.NotEnoughSpace;
    if (_network.IsMetered && !_consent.HasConsentFor(wire)) return Preflight.NeedsConsent;  // your platform code
    return Preflight.Ready;   // re-query size immediately before starting; never cache `wire`
}
```

> Unverified: how `Cache.spaceFree` relates to real device free space when `maximumAvailableStorageSpace` is left at
> its default. Log `spaceFree`/`spaceOccupied`/`maximumAvailableStorageSpace` against OS-reported free space per
> platform before trusting it as a disk guard.

### 4.7 Platform differences

| Platform | Cache reality | Scope |
|---|---|---|
| Desktop | File cache; auto-clear on startup past `expirationDelay` | Unity 6.x docs; long-standing |
| Mobile | File cache; **no time-based eviction** — `CleanBundleCache` / `Cache.ClearCache` are the only levers; storage complaints are yours | Unity 6.x docs |
| Web | **No file-system bundle cache**: "The Web platform doesn't support file-system-based AssetBundle caching with `UnityWebRequestAssetBundle.GetAssetBundle`" — "the browser caches the WebRequest responses" instead ([Manual 6000.0 AssetBundles in Web](https://docs.unity3d.com/6000.0/Documentation/Manual/webgl-assetbundles.html)), so §4.1–§4.5 are not your cache story; headers are (§5.2). LZMA unavailable (LZ4 + server gzip/Brotli), and "the entire AssetBundle file is held in memory when an AssetBundle loads", so prompt unloading matters more | Unity 2023.x/6.x wording; limitation long-standing |
| Console | `Caching.AddCache` + `currentCacheForWriting` to satisfy a mandated writable directory | engine-level mechanism |

> Unverified: console certification requirements for where downloaded content may be written and how it is reported.
> Read the platform holder's cert documentation; do not quote rules.

---

## 5. CDN and hosting

### 5.1 Immutability sets your header policy

Two verified facts collide. Bundle Naming Mode offers `Filename` ("no hash appended"), `Append Hash to Filename`,
`Use Hash of AssetBundle`, `Use Hash of Filename`. And in a content update build "Bundles that haven't changed use the
same names as the originals and **will overwrite them**"
([2.5](https://docs.unity3d.com/Packages/com.unity.addressables@2.5/manual/content-update-builds-overview.html))
[1.x … 4.x] — with hash-free names, a given URL's bytes change over time.

| Model | Fits when | Costs / fails when |
|---|---|---|
| Hash in filename (content-addressed URLs) | Bundles cacheable forever, multi-version coexistence, trivial rollback, no stale-bytes bug class | Storage grows monotonically, so retention must be implemented; every change is a new object, growing object count and upload delta |
| `Filename` / overwrite-in-place | Small, stable object set; matches Unity's default update behavior | Forces short TTLs or deliberate cache-busting; rollback becomes restore-from-backup. Long-lived edge/client caches serve bytes whose hash no longer matches the catalog → CRC/load failures, intermittent and per-POP |

**Recommendation (inference from those facts plus Web `cacheControl` semantics — not Unity guidance):** hash-in-filename
for remote groups, `Cache-Control: public, max-age=31536000, immutable` on `*.bundle`, short/revalidated caching on
`catalog_*.hash` and the catalog. The `.hash` is the only object that *must* be revalidated, being the change detector:
cache it long and your publish is invisible; cache bundles short and you pay revalidation round trips per bundle per
session for nothing. Measure hit ratio and 304 volume per publish per object class, object count and storage cost,
publish duration, rollback duration.

Compression is an egress decision: LZMA ("smallest size, slowest to load; recommended for remote content only")
minimizes wire bytes, costs decompression CPU, does **not** reduce on-device storage (§4.4), and is unavailable on Web.
Measure all four: bytes transferred, wall-clock on a throttled link, decompression CPU, `Cache.spaceOccupied`
([bundle-packing.md](bundle-packing.md) §2).

### 5.2 Web: CORS and header-driven caching

- CORS is mandatory for cross-origin content: "To access cross-domain web resources in Web, the server you are trying
  to access needs to use cross-origin resource sharing (CORS)". Failure surfaces as "Cross-Origin Request Blocked:
  The Same Origin Policy disallows reading the remote resource." Unity's server-config guides set
  `Access-Control-Allow-Origin` (Node) and COOP/COEP/CORP (Nginx) [Unity 2021.x+ … 6.x].
- Bundle caching is opt-in via `unityInstance.Module.cacheControl(url)`: `must-revalidate` → "revalidated before being
  loaded from the cache"; `immutable` → "loads from the cache without revalidation"; `no-store` → "The cache is
  disabled". Unity's example returns `must-revalidate` for `.data`/`.bundle`. "Storage limits… maximum file size,
  maximum overall cache size, and eviction criteria are dependent on the browser and platform that you're using"
  ([Manual 6000.3 Web caching](https://docs.unity3d.com/6000.3/Documentation/Manual/webgl-caching.html); equivalent
  page back to 2020.x). With a content hash in the filename, `immutable` beats `must-revalidate` for bundles while the
  catalog and `.hash` stay revalidated — the §5.1 split in the Web mechanism.

### 5.3 Auth and URL rewriting

| Hook | Signature | Runs | Documented use | Caveat |
|---|---|---|---|---|
| `Addressables.InternalIdTransformFunc` | `Func<IResourceLocation, string>` | "when it looks up an asset", per location | "transform the ID to point towards a server specified at runtime… useful if your server IP address changes or if you use different URLs to provide different variants" | "You must assign the method before the relevant operation starts, otherwise the default URL is used" |
| `Addressables.WebRequestOverride` | `Action<UnityWebRequest>` [1.19.4+] | per request, "before being sent by web-based providers" | Unity's example rewrites `.bundle`, `.json` **and** `.hash` URLs — catalog and hash requests pass through it too | Same timing rule; Unity says nothing about auth headers, cookies or signed URLs |

Because `InternalIdTransformFunc` runs at *lookup*, a signature minted there can expire before a queued download
starts — only 3 requests run concurrently by default (§6.3), so a large preload's tail can 403 while its head
succeeded. Prefer minting auth **per request** in `WebRequestOverride`, or TTLs covering the whole queue; the cache
key is `(BundleName, Hash)` (§4.2), so varying query strings costs nothing in cache fragmentation.

**Custom certificate handler**: the settings dropdown lists "all classes in the project that extend
`UnityEngine.Networking.CertificateHandler`". A handler returning `true` unconditionally disables TLS validation for
**all** Addressables traffic — a shipping blocker, and a common "fix" for a broken CDN chain. If pinning is required,
implement real pinning.

> Unverified as documented practice: signed URLs and token/header auth through these hooks. Unity's page shows only
> query-string appending; header auth via `WebRequestOverride` is common industry practice — label it as such.

### 5.4 Unity Cloud Content Delivery, as one hosting option

CCD's model ([UGS CCD manual](https://docs.unity.com/ugs/en-us/manual/ccd/manual/UnityCCD)) is worth knowing even on
S3, because it names the primitives raw object storage lacks.

| Concept | Definition | Why it matters |
|---|---|---|
| Environment | "A project can contain multiple environments (such as production, staging and development), but only one of them is the default one" | Environment separation without a second project |
| Bucket / Entry | Bucket = "a single context for publishing content", can be per-platform; private buckets "protect read access… with an access token"; promotion-only buckets "restrict write access… and prevent mistakes such as uploading incorrect content to the wrong bucket". Entry = "a single unit of content within a bucket" with an MD5 content hash and a content version per change | Write-path safety, per-object identity |
| Release | "a snapshot of all the entries (at their current versions) contained in a bucket at that specific point in time"; "Creating or promoting a new release does not create copies of the entries"; promotion "move[s] releases between buckets" | Cheap immutable versioning; dev → staging → prod without re-upload |
| Badge | "Badges enable you to select which release your application uses"; one badge → one release, movable; default `latest` tracks the newest release | **The badge move is the publish** — and the rollback |

Remote load path URL forms [Addressables 1.19+ … 2.x]:

```text
https://(ProjectID).client-api.unity3dusercontent.com/client_api/v1/environments/(EnvironmentName)/buckets/(BucketID)/release_by_badge/(BadgeName)/entry_by_path/content/?path=
https://(ProjectID).client-api.unity3dusercontent.com/client_api/v1/environments/(EnvironmentName)/buckets/(BucketID)/releases/(ReleaseID)/entry_by_path/content/?path=
```

Badge form = follow-the-pointer (server-side rollback). Release form = **client-side pinning** to an exact immutable
release, so rollback needs a new client build or a runtime-configurable value. Usual resolution: badge as the default
plus a remote-config override (a `{}` static property, or `InternalIdTransformFunc`) to pin a release during an incident
or a staged rollout.

`CcdManager` (`EnvironmentName`, `BucketId`, `Badge`) "is used to notify Addressables which Environment, Bucket, and
Badge to load from at Runtime", with a hard constraint: "**ANY** Addressables call initializes the system so be sure to
set the `CcdManager` prior to any Addressables call." A `RuntimeInitializeOnLoadMethod` that sets it still races any
`Addressables.*` call in another one, in a static constructor, or in an autoload `Awake` — symptom: a staging build
intermittently downloads production content. Fix: one bootstrap that sets `CcdManager` then initializes Addressables,
with every entry point gated behind it ([async-patterns.md](async-patterns.md) §1,
[templates/PreloadGate.cs](../templates/PreloadGate.cs)). The CCD Management package automates the last mile — default
build script, upload for groups connected to a CCD bucket/badge, then it "create[s] a release for those remote
target[s] and update[s] their badge" [1.19+ … 2.x]; version fixes to check: [1.21.8] static-group upload, [2.0.8]
packed-separately upload, [2.0.8] CCD Automatic Profiles per-profile, [2.0.8] CCD Manager built by the standard Build
content menu.

> Unverified: how a CCD **private-bucket** access token reaches Addressables (`WebRequestOverride`, URL parameter, or
> CCD Management plumbing). Verify in the CCD and CCD Management docs for the project's version.

---

## 6. Operations: publish, rollback, retry, consent

### 6.1 Publish atomicity

Upload is not publish. Ordering rule that follows from hash revalidation (§3.3): **bundles first, catalog second,
`.hash` last** — the hash is the change trigger, so it must become visible only after everything it points at exists.
A partial upload with the hash already live gives clients a catalog referencing 404 bundles; retry cannot save them
because the object is genuinely absent. Better than ordering: flip the visible set at once — a CCD release plus badge
move, or a versioned prefix plus an atomic alias. Verify every publish with a job that fetches the published catalog,
enumerates every internal id and HEADs each one, alerting on any non-200; that job is also your partial-upload detector.

### 6.2 Rollback is a design requirement, not an incident response

A rollback you have never rehearsed is a hypothesis.

| Requirement | Concretely | Fails if absent |
|---|---|---|
| Retain N previous releases | Immutable versioned prefixes, or CCD releases (snapshots that "do not create copies of the entries") | You overwrote the old catalog/bundles; the bytes are gone and rollback is impossible |
| A pointer to swap | Badge move, alias object, or remote-config value feeding a `{}` runtime variable | Rollback needs a client update — days instead of minutes |
| Client behavior | Clients that already fetched the new `.hash` will not go back on their own; the pointer must serve the old catalog *and* the old hash | Half the population stays on the bad content |
| Local cache state | Space-needed `Cache Clear Behavior` keeps the superseded version on device; clear-on-new-version deleted it | A pointer swap becomes a mass re-download |
| Catalog naming | The rollback catalog must appear at the URL shipped players read (§3.2) | Rolled-back content exists but nobody fetches it |

Two questions expose the whole design: *what exactly do we PUT on publish, and what does it overwrite?* and *what is the
rollback runbook, and when was it last rehearsed?* Without a timed drill on a staging bucket with a real device and a
warm cache, mean-time-to-rollback is unknown, which in practice means long.

### 6.3 Retry, timeout, concurrency, resumption

Per-group network settings (defaults in [bundle-packing.md](bundle-packing.md) §2): **Request Timeout** is an *idle*
timeout — the provider's watchdog (`HasTimedOut => m_TimeoutTimer >= m_Options.Timeout && m_TimeoutOverFrames > 5`,
mirror 4.0.1) measures stalled progress and aborts the request; it is not a wall-clock budget for a large download.
**Retry Count** restarts the operation (`m_Retries++; BeginOperation();`) with no reachability check and no backoff.
**Http Redirect Limit** applies only in range (`>= 0 && < 129`). **Use Http Chunked Transfer** is "Deprecated and
ignored in Unity 2019.3+" — never a finding, never a fix. Version traps: [1.20.0] added a bundle request retry
override; **[2.0.0–2.0.2] remote provider failures were not retried at all**, fixed in [2.0.3].

**Resumption, officially:** "UnityWebRequest, which Unity uses to download assets doesn't resume failed downloads. If
a large AssetBundle is downloading and your user loses connection, the download is started over."
([2.7](https://docs.unity3d.com/Packages/com.unity.addressables@2.7/manual/PackingGroupsAsBundles.html)) That makes
maximum remote bundle size a **network** decision: cap it at what your worst-network cohort can finish inside a
realistic connectivity window. Resumable multi-GB delivery is your own chunking layer, not Addressables.

**MaxConcurrentWebRequests**: "Set the maximum amount of concurrent web requests. The system queues any requests beyond
this limit" ([2.5 settings](https://docs.unity3d.com/Packages/com.unity.addressables@2.5/manual/AddressableAssetSettings.html));
documented recommendation 2–4 ([addressables-runtime.md](addressables-runtime.md) §6). The default became **3 at
[1.20.0] - 2022-04-20** — "Set default max concurrent Web requests value to 3."
([1.21 CHANGELOG](https://docs.unity3d.com/Packages/com.unity.addressables@1.21/changelog/CHANGELOG.html)); the setting
itself was added at [1.14.2] - 2020-08-11, and `m_maxConcurrentWebRequests = 500` is verified in mirror source at tags
1.18.19 and 1.19.19 ([bundle-packing.md](bundle-packing.md) §7). `ResourceManager.WebRequestOverride` is the 1.19.4
addition — do not conflate the two. Read the settings-asset value together with the
resolved version — the default only tells you what a *fresh* settings asset holds, not what this project's asset holds.
The 1–1024 clamp is not on the settings-reference page but is in the setting itself: `Editor/Settings/AddressableAssetSettings.cs`
sets `m_maxConcurrentWebRequests = Mathf.Clamp(value, 1, 1024)` (package source 1.21.21, 2.11.2, 5.0.0).

| Direction | Right when | Costs | Measurement |
|---|---|---|---|
| Higher than 3 | High-bandwidth/high-latency links where 3 streams underutilize the pipe | Peak memory (each in-flight bundle buffers), decompression CPU, mobile radio thrash, CDN rate limits | Bytes/sec, peak memory, main-thread frame time during download, retry/failure rate at 3 vs 6 vs 12 — on target hardware and real networks |
| Lower | Constrained devices, predictable memory | Longer wall-clock on fast links | Same set |

So `UniTask.WhenAll` over 50 `DownloadDependenciesAsync` calls yields a 3-deep pipe plus a queue, 50 live operations, 50
retry/timeout state machines and 50 handles you now own — not 50 sockets. Batch keys into **one**
`DownloadDependenciesAsync` instead ([async-patterns.md](async-patterns.md) §2,
[templates/BoundedLoader.cs](../templates/BoundedLoader.cs)).

### 6.4 Metered networks and store policy

Addressables ships no metered-network guard and no disk guard. Gate large downloads on connection type plus a
user-visible size computed **fresh** (§4.6), and give not-enough-space and consent-declined real product states rather
than swallowed exceptions.

> Unverified: platform-holder policy on post-install downloads (Apple App Review, Google Play, console cert) — size
> thresholds, cellular prompts, permitted write locations. Do not quote rule numbers; ask what the platform holder
> requires for post-install downloads, cellular consent, and where content may be written, and verify against vendor
> documentation.

---

## 7. Evidence: which artifact proves what

Full routing table in [sources.md](sources.md) §5; this is the delivery subset. Never accept a conclusion about
downloads that rests on client logs alone.

| Question | Artifact | What to read | Proves |
|---|---|---|---|
| Are we shipping the right profile? | CI log + produced catalog (or Report window **Summary**) | Resolved `Remote.LoadPath`; internal ids' host; catalog locations + build profile | The host baked into this content build |
| Will the released player see this publish? | Released build's `settings.json` vs published filenames | Remote catalog URL match; `.hash` present | The player fetches what you upload |
| Did the catalog change? | `catalog_<ver>.hash` on the CDN vs the build's / previous release's | Byte difference | Whether clients download a new catalog at all |
| Is the publish complete? | Published catalog + HEAD sweep of every internal id | Any non-200 | Partial upload, or hash published too early |
| Which bundles exist, at what size? | Build Layout Report / Report window | per-bundle size, Explicit Assets, dependencies | Download- and patch-size claims ([bundle-packing.md](bundle-packing.md) §6) |
| What do players actually pay? | CDN access logs + client telemetry | Status by URL; hit ratio per object class; egress vs expected; per-bundle duration, retries, timeouts, cache-hit rate | Real bytes/latency, stale-bytes incidents, per-POP problems |
| Is caching working, and where? | Profiler module source column + `Cache.spaceOccupied` telemetry + `Caching.defaultCache.path` / `GetAllCachePaths()` logged on device | `Local`/`Cache`/`Download` per bundle; occupancy trend; actual paths | Cache participation, unbounded growth, capacity planning |
| How big is a clean install's download? | `GetDownloadSizeAsync` on a **freshly installed** build, per label cohort | bytes per cohort | The number the consent dialog should show — for that cache state only |
| Did rollback work? | Staging rehearsal: pointer swap → first client on old content | wall-clock | Mean-time-to-rollback |

---

## 8. Review questions

Run [sources.md](sources.md) §7 (version hygiene) first; output shape in [review-checklist.md](review-checklist.md).

1. Which groups are remote, and from which artifact do you know — Path Preview, or the group `.asset` path ids?
2. Is any environment/host inside `[]` in a load path? Then how does one content build serve staging and prod?
3. How does CI select the profile and set the remote paths; is the **resolved** path in the build log; does the build
   fail when it is not an allowed host?
4. **Build Remote Catalog** on (singular in the settings reference; plural on the build-artifacts page)? `Player Version Override` per channel or timestamp — and from a shipped version string
   alone, can you name the catalog URL that build fetches?
5. Automatic catalog check or manual? `Catalog Download Timeout` (default 0 = none, possibly unhonored pre-2.9.1), and
   what happens when the fetch hangs — is there a "continue on the shipped catalog" path?
6. Where is `UpdateCatalogs` called from, is gameplay content loaded then, and what happens if the player leaves the
   patch screen mid-update? Secondary catalogs: sibling `.hash` for each, which `autoReleaseHandle`, ever refreshed?
7. JSON or binary catalogs, and does the version predate the fixes that matter for your platforms (2.0.3 ARMv7, 4.0.0
   cross-runtime)? Is `Compress Local Catalog` also on?
8. Bundle Naming Mode for remote groups, and the real `Cache-Control` on `*.bundle` / `catalog_*.json` /
   `catalog_*.hash` — verified with `curl -I` from more than one POP after a publish?
9. `Use Asset Bundle Cache`, `Cache Clear Behavior`, `Asset Bundle CRC` per remote group; who calls `CleanBundleCache`
   and when; measured device storage after a full preload vs the download size?
10. Is there a disk-space and metered-network gate computed fresh at prompt time — or a size cached in a field?
11. Auth: which hook, minted where, what TTL, does the catalog/`.hash` carry it? Any `CertificateHandler`, returning what?
12. CCD: badge form or release-ID form? Where is `CcdManager` set, and can any Addressables call precede it?
13. Publish: what is PUT, in what order, what does it overwrite, what is retained and for how long?
14. Rollback: runbook, measured mean-time-to-rollback, last rehearsal date?
15. `MaxConcurrentWebRequests` value and the measurement behind it; largest remote bundle vs the worst supported
    network (no resume)?

---

## 9. Detection recipes

```bash
# Profiles / paths (project root; PowerShell: Select-String)
rg -n 'LoadPath|BuildPath|profileSettings|activeProfileId' Assets/AddressableAssetsData/AddressableAssetSettings.asset
rg -n 'localhost|127\.0\.0\.1|192\.168\.|:8080' Assets/AddressableAssetsData   # dev hosts baked into profiles
rg -n 'SetValue\(|GetProfileId\(|activeProfileId|CreateValue\(' --glob '*.cs' Assets Editor  # CI scripting profiles?

# What the built content points at (after a content build)
ls ServerData/*/                                                      # bundles + catalog_*.json + catalog_*.hash?
rg -o 'https?://[^"]+' ServerData/*/catalog_*.json | sort -u | head    # baked hosts (JSON catalogs only)
rg -c '\{[A-Za-z_][A-Za-z0-9_.]*\}' ServerData/*/catalog_*.json        # runtime {} variables survived into the catalog

# Runtime catalogs and cache
rg -n 'UpdateCatalogs|LoadContentCatalogAsync|ClearResourceLocators' --glob '*.cs' Assets
rg -n 'CheckForCatalogUpdates\(\)' -A6 --glob '*.cs' Assets            # default autoRelease + later .Result = bug
rg -n 'Caching\.ClearCache|ClearAllCachedVersions|ClearDependencyCacheAsync' --glob '*.cs' Assets  # debug-gated?
rg -n 'CleanBundleCache|autoCleanBundleCache' --glob '*.cs' Assets     # zero hits in a live-update game = growth defect
rg -n 'Application\.dataPath' --glob '*.cs' Assets                     # cache measured/cleared at the wrong path
rg -n 'GetDownloadSizeAsync' -A3 --glob '*.cs' Assets                  # size cached in a field? handle released?
rg -n 'PercentComplete' --glob '*.cs' Assets                           # not byte progress; use GetDownloadStatus()

# Auth / TLS / init order / fan-out
rg -n 'WebRequestOverride|InternalIdTransformFunc|CcdManager' -B3 --glob '*.cs' Assets
rg -n 'class .*: *CertificateHandler' -A8 --glob '*.cs' Assets         # ValidateCertificate returning true = blocker
rg -n 'RuntimeInitializeOnLoadMethod' -A6 --glob '*.cs' Assets | rg 'Addressables\.'   # init-order race
rg -n 'WhenAll' -B6 --glob '*.cs' Assets | rg 'DownloadDependenciesAsync'              # fan-out vs the 3-deep queue
```

By hand: Groups window → **Profile** menu; Profiles window; group inspector → **Build & Load Paths** + **Path
Preview**; Addressable Asset Settings → *Build Remote Catalogs*, *Player Version Override*, *Only update catalogs
manually*, *Catalog Download Timeout*, *Max Concurrent Web Requests*, *Custom certificate handler*, *Unique Bundle
Ids*, *Compress Local Catalog* / `Enable Json Catalog`; group schema → *Use Asset Bundle Cache*, *Asset Bundle CRC*,
*Cache Clear Behavior*, *Bundle Naming Mode*, *Request Timeout*, *Retry Count*, *Http Redirect Limit*. Per publish:
`curl -I` the catalog, the `.hash` and two bundles from more than one POP, confirm the §5.1 header split, and diff the
published `.hash` against the previous release's.

---

## 10. Unverified in this file

Not established by the sources behind this file. Do not assert; verify as noted. The `> Unverified:` notes inline in
§§2–6 (remote binary catalog full filename, CI settings accessor, `spaceFree` vs device free
space, console write-location cert rules, `WebRequestOverride` auth, CCD private-bucket tokens, store policy) apply
equally and are not repeated here.

1. **Where the remote catalog and its hash are cached on device** — only community evidence (`Application.persistentDataPath/com.unity.addressables/`); the 4.x mirror's `CachedFileProvider.cs` uses `"{Application.temporaryCachePath}/{providerData.LocalCachePath}"` with `File.Exists`-only validation, but that provider is not confirmed to serve remote catalogs. Log paths on device.
2. **Whether the Addressables `Application.dataPath` cache sentence is an error or shorthand** — report it as a discrepancy against the Manual's `Application.temporaryCachePath`, not as behavior.
3. **Where in 2.x the `Remote.LoadPath` default changed** — localhost in the 2.7 docs and in 1.21.21 source, `undefinedEntryValue` in 2.11.2 source and later; the exact 2.x version of the switch is unknown, so read `kRemoteLoadPathValue` in the installed package. Likewise the **exact version that introduced binary catalogs**: "present by 2.0.3" is safe, "2.0.0" is not.
4. **`Caching.ClearCache()` isolation** when multiple caches are registered via `AddCache`. Partially answered by the two ScriptReference summaries: static `Caching.ClearCache` "Removes all AssetBundle content that has been cached by the current application", while instance `Cache.ClearCache` "Removes all cached content in the cache that has been cached by the current application" — i.e. the instance form is cache-scoped and the static form app-scoped ([Caching](https://docs.unity3d.com/6000.0/Documentation/ScriptReference/Caching.html), [Cache](https://docs.unity3d.com/6000.0/Documentation/ScriptReference/Cache.html)). > Unverified: whether the static form spans *every* registered cache or only the default one — log `Caching.GetAllCachePaths()` and `spaceOccupied` per cache around the call.
   **`CleanBundleCache` in the Editor is documented.** ([2.5 API](https://docs.unity3d.com/Packages/com.unity.addressables@2.5/api/UnityEngine.AddressableAssets.Addressables.CleanBundleCache.html)) "In the Editor, calling CleanBundleCache when not using the 'Use Existing Build (requires built groups)' will clear all bundles. No bundles are used by 'Use Asset Database (fastest)' or 'Simulate Groups (advanced)' catalogs." So an Editor smoke test of your patch hygiene under *Use Asset Database* or *Simulate Groups* wipes the cache wholesale and tells you nothing about device behavior — run cache tests under **Use Existing Build**, or on device. Scope: *Simulate Groups (advanced)* is **Addressables 1.x only** ([addressables-runtime.md](addressables-runtime.md) §8 owns this — absent from `Editor/Build/DataBuilders` at mirror 2.3.16 / 2.7.6 / 3.1.0 / 4.0.x, and the @2.7 Groups-window page lists only two modes); the @2.5 API page quoted here still naming the mode is exactly why the scope has to be stated rather than inferred from the page.
5. **CDN `Cache-Control` recommendations** — Unity publishes none for Addressables content; §5.1 is a standard-HTTP inference from Unity's own facts.
6. **Runtime mutability of `MaxConcurrentWebRequests`** — documented only as a build-time `AddressableAssetSettings` value ([addressables-runtime.md](addressables-runtime.md) §6).
7. **Addressables 4.x "content directories" and remote content** — docs state it has no remote distribution mechanism; a 4.0+ project needing remote content uses the AssetBundles build system. Do not speculate further.
8. **`Addressables-Sample` as a catalog/CDN source** — the repo has no remote-catalog/CDN sample (Play Asset Delivery and On-Demand Resources are platform-delivery samples). Do not cite it here.

Cross-references: [sources.md](sources.md) (version probe, source ranking) · [addressables-runtime.md](addressables-runtime.md) §6–§7 (download/catalog API contracts) · [bundle-packing.md](bundle-packing.md) (group settings, build-layout evidence) · [content-update.md](content-update.md) (patch semantics, content state, restrictions) · [asset-ownership.md](asset-ownership.md) · [async-patterns.md](async-patterns.md) (retry, concurrency, cancellation composition) · [unitask.md](unitask.md) · [profiling.md](profiling.md) · [pitfalls.md](pitfalls.md) · [review-checklist.md](review-checklist.md).
