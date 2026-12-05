# `Hi3Helper.Plugin.PGR` Implementation Plan

> **For agentic workers:** Use `subagent-driven-development` (fresh implementer subagent + fresh task reviewer per task, then final whole-branch review) to execute Tasks 1–8 sequentially. Read `C:\Users\Enes\.agents\skills\subagent-driven-development\SKILL.md` before starting Task 1. Note: the workspace `d:\Develop\Multiground\Hi3Helper.Plugin.Pgr` is currently empty (no git repo yet); initialize git on a feature branch (e.g. `feat/pgr-plugin-v0.1`) in Task 1.

**Goal:** Build a production-ready, NativeAOT (`win-x64`) Collapse Launcher plugin (`Hi3Helper.Plugin.PGR`) for Punishing: Gray Raven targeting `Hi3Helper.Plugin.Core` `0.1.7` (`v0.1.7.0`), with full Kuro download/patch/predownload/verify parity, ACE-safe launch, media/news, tests, and `PluginPackerAndIndexer` packaging.

**Architecture:** Approach 2 (Full-Engine Parity, Trim Optional Extras): full Kuro PGR protocol (`index.json`, `resource.json`, `patchConfig` `KrDiff`/`krpdiff`/`krzip` via `SharpHPatchZ 3.1.0`, `predownload{}` staging, parallel hash-cached MD5 verification, resumable ranged downloads with `SpeedLimiterService` and per-file progress), Global (`G143/50015`) & CN Official (`G148/10012`) via a data-driven region table, ACE-safe `PGR.exe` lifecycle, resizable window hook, live media/news, and per-region `update6` settings for launch arguments + Kuro token/appId/discovery URL overrides. Discord Rich Presence (`update2`) is wired cleanly returning `false` (`presenceId = 0`) for v0.1, and Unity Registry graphics editing is deferred.

**Tech Stack:** C# / `.NET 11.0.100` (`net11.0`, `LangVersion=preview`, `PublishAot=true`, `win-x64`), `Hi3Helper.Plugin.Core` `0.1.7` (NuGet), `SharpHPatchZ` `3.1.0` (NuGet), `System.Text.Json` source-generated `JsonSerializerContext` (zero reflection), xUnit (`Hi3Helper.Plugin.PGR.Tests`), `PluginPackerAndIndexer` v1.3.

**Spec:** Commit the approved design specification from this conversation to `docs/superpowers/specs/2026-12-06-pgr-plugin-design.md` and this plan to `docs/superpowers/plans/2026-12-06-pgr-plugin.md` in Task 1.

---

## Global Constraints

- Target framework: `net11.0` (`Features=runtime-async=on`, `AllowUnsafeBlocks=true`, `Nullable=enable`, `InvariantGlobalization=true`, `Platforms=x64`, `LangVersion=preview`, `ImplicitUsings=disable`).
- Dependencies: `Hi3Helper.Plugin.Core` `0.1.7` and `SharpHPatchZ` `3.1.0` via NuGet only (no third-party utility crates, no git submodules).
- Strictly zero reflection-based JSON (`JsonSerializer.Deserialize/Serialize` MUST always pass `PgrJsonContext.Default.*` or use `JsonDocument`/`Utf8JsonReader`/`Utf8JsonWriter`).
- Zero NativeAOT / trimming warnings on `dotnet publish Hi3Helper.Plugin.PGR/Hi3Helper.Plugin.PGR.csproj -p:PublishProfile=ReleasePublish-O1 -r win-x64`.
- All COM classes use `[GeneratedComClass]` and `partial`; all unmanaged memory (`PluginDisposableMemory<T>`, `SpeedLimiterService` context, COM instances) strictly follows `IFree` / `FreeableObject` / `Dispose` rules.
- Never copy WuWa Unreal Engine / `-krqlv` / quality-pack / Epic or Steam wrapper code.
- Never touch `%LOCALAPPDATA%Low\kurogame\PGR\` or files outside manifest/game layout; validate every manifest/patch/zip/delete relative path through `SafePathValidator` before any filesystem I/O.
- Always sniff gzip magic bytes (`0x1F 0x8B`) with `DecompressionMethods.None` rather than trusting `Content-Type` / `Content-Encoding`.
- Always join relative manifest/resource/patch paths against a selected `cdnList[]` root, never the discovery host.
- `AssemblyName` = `PGR`, `GetPluginAuthor` = `"Collapse Project Team, Community"`, `ProfileName` = `"PgrGlobal"` and `"PgrCn"`.
- Live verified region defaults:
  - Global (`G143`): hosts `["https://prod-alicdn-gamestarter.kurogame.com", "https://prod-volcdn-gamestarter.kurogame.net"]`, `AppId = "50015"`, `Token = "LWdk9D2Ep9mpJmqBZZkcPBU2YNraEWBQ"`, `Language = "en"`.
  - CN Official (`G148`): hosts `["https://prod-cn-alicdn-gamestarter.kurogame.com", "https://prod-volcdn-gamestarter.kurogame.xyz"]`, `AppId = "10012"`, `Token = "RnIUKs3r59Csliu3N0rl5uRWWBOFDaJL"`, `Language = "zh-Hans"`.
- Never download the live 70+ GB PGR client in automated tests; all tests use loopback HTTP mock servers and synthetic fixtures.
- On Windows PowerShell 5.1, use `;` (not `&&`) and PowerShell cmdlets.

## Review Focus

1. **HTTP `Range` ignored (`200 OK` instead of `206 Partial Content`) during `.pgrdl` resume:** Must truncate/rewind partial file to offset 0 before writing so resumed downloads never produce doubled/corrupted files (tested in Task 6).
2. **Zero-byte manifest files (`size == 0`) & empty/absent `patchConfig` / `predownload`:** Must create/verify 0-byte files (`md5 = d41d8cd98f00b204e9800998ecf8427e`) cleanly with zero divide-by-zero or bad Range headers (tested in Task 6).
3. **Adversarial manifest/patch/zip/delete paths (`../escape`, `a/../../b`, `C:\evil`, `\\srv\share`, `\0` NUL bytes, mixed slashes):** Must be rejected by `SafePathValidator` before any read, write, extraction, or delete (tested in Task 2, Task 6, Task 7).
4. **Live `4.9.0` vs `4.9.1` version quirk (`default.version == "4.9.0"`, `version.json == {package_version:4.9.1}`):** Must NOT report `HasUpdate == true` when `local >= remote`, and must resolve full-file URLs from server-provided `default.resources` / `default.resourcesBasePath` rather than synthesizing paths from version strings (tested in Task 2, Task 5).
5. **Corrupted local JSON state (`pgr-plugin-settings.json` or `hash-cache-*.json`):** Must log a warning and recover cleanly to defaults / empty cache instead of throwing unhandled exceptions during plugin load or repair (tested in Task 3, Task 6).

---

### Task 1: Repo Initialization, Spec/Plan Docs & Solution Scaffolding

**Files:**
- Create: `.gitignore`
- Create: `docs/superpowers/specs/2026-12-06-pgr-plugin-design.md`
- Create: `docs/superpowers/plans/2026-12-06-pgr-plugin.md`
- Create: `Hi3Helper.Plugin.PGR.sln`
- Create: `Hi3Helper.Plugin.PGR/Hi3Helper.Plugin.PGR.csproj`
- Create: `Hi3Helper.Plugin.PGR/Properties/PublishProfiles/ReleasePublish-O1.pubxml`
- Create: `Hi3Helper.Plugin.PGR/Properties/PublishProfiles/DebugPublish.pubxml`
- Create: `Hi3Helper.Plugin.PGR.Tests/Hi3Helper.Plugin.PGR.Tests.csproj`
- Create: `Hi3Helper.Plugin.PGR.Tests/Infrastructure/MockKuroServer.cs`

**Interfaces:**
- Produces:
  - Solution `Hi3Helper.Plugin.PGR.sln` referencing `Hi3Helper.Plugin.PGR` and `Hi3Helper.Plugin.PGR.Tests`.
  - `Hi3Helper.Plugin.PGR.csproj` with `<InternalsVisibleTo Include="Hi3Helper.Plugin.PGR.Tests" />`, `Hi3Helper.Plugin.Core` `0.1.7`, `SharpHPatchZ` `3.1.0`, `net11.0`, `AssemblyName=PGR`.
  - `ReleasePublish-O1.pubxml` mirroring `Hi3Helper.Plugin.Wuwa`'s `ReleasePublish-O1.pubxml` adapted for `<TargetFramework>net11.0</TargetFramework>`, `<RuntimeIdentifier>win-x64</RuntimeIdentifier>`, `<PublishAot>true</PublishAot>`, `<PublishTrimmed>true</PublishTrimmed>`, `<IlcOptimizationPreference>Size</IlcOptimizationPreference>`, `<IlcDisableReflection>false</IlcDisableReflection>`, `<IlcTrimMetadata>true</IlcTrimMetadata>`, `<IlcFoldIdenticalMethodBodies>true</IlcFoldIdenticalMethodBodies>`, `<IlcScanReflection>false</IlcScanReflection>`, `<InvariantGlobalization>true</InvariantGlobalization>`, `<StackTraceSupport>false</StackTraceSupport>`.
  - `MockKuroServer : IAsyncDisposable` (loopback `HttpListener` on an ephemeral free `127.0.0.1` port) with methods `MapBytes(string path, byte[] data, string contentType = "application/octet-stream", bool supportsRange = true)`, `MapJson(string path, string json, bool gzip = false)`, `MapStatus(string path, int statusCode, string? body = null, string contentType = "text/plain")`, `MapHandler(string path, Func<HttpListenerContext, Task> handler)`, `int GetRequestCount(string path)`, `Uri BaseUri`.

**Steps:**
1. Initialize git in `d:\Develop\Multiground\Hi3Helper.Plugin.Pgr` (`git init -b main; git checkout -b feat/pgr-plugin-v0.1`), create `.gitignore` (ignoring `bin/`, `obj/`, `publish/`, `.superpowers/`, `*.user`, `*.suo`, `dist/`, `tools/`).
2. Write the approved design spec to `docs/superpowers/specs/2026-12-06-pgr-plugin-design.md` and this implementation plan to `docs/superpowers/plans/2026-12-06-pgr-plugin.md`.
3. Create `Hi3Helper.Plugin.PGR.sln`, `Hi3Helper.Plugin.PGR/Hi3Helper.Plugin.PGR.csproj`, both `.pubxml` profiles, and `Hi3Helper.Plugin.PGR.Tests/Hi3Helper.Plugin.PGR.Tests.csproj` (referencing `xunit` `2.9.3`, `xunit.runner.visualstudio` `2.8.2`, `Microsoft.NET.Test.Sdk` `17.12.0`, and project reference to `Hi3Helper.Plugin.PGR`).
4. Implement `MockKuroServer.cs` supporting exact-path and prefix handlers, gzip encoding, HTTP `Range: bytes=start-[end]` (`206 Partial Content`, `416 Range Not Satisfiable`, or forced `200 OK` when `supportsRange: false`), and per-path request counters.
5. Verify restore & build:
   - Run: `dotnet build Hi3Helper.Plugin.PGR.sln`
   - Expected: `Build succeeded` with 0 errors.
6. Commit: `git add -A; git commit -m "chore: scaffold Hi3Helper.Plugin.PGR solution, docs, and mock server"`

---

### Task 2: Foundational Utilities — Path Safety, Semantic Version Comparison & Unity Version Detection

**Files:**
- Create: `Hi3Helper.Plugin.PGR/Utils/SafePathValidator.cs`
- Create: `Hi3Helper.Plugin.PGR/Utils/PgrVersionComparer.cs`
- Create: `Hi3Helper.Plugin.PGR/Utils/UnityVersionReader.cs`
- Create: `Hi3Helper.Plugin.PGR/Utils/PgrAssets.cs`
- Test: `Hi3Helper.Plugin.PGR.Tests/VersionDetectionAndCompareTests.cs`
- Test: `Hi3Helper.Plugin.PGR.Tests/SafePathValidatorTests.cs`

**Interfaces:**
- Produces:
  - `SafePathValidator`:
    - `static string ResolveSafePath(string rootDirectory, string relativePath)` (normalizes `/` and `\`, trims leading `./` only when explicitly safe or rejects rooted/UNC/drive/NUL/`..` traversal; verifies `Path.GetFullPath(combined)` starts with `Path.GetFullPath(rootDirectory)` + directory separator; throws `InvalidDataException` on violation).
    - `static bool TryResolveSafePath(string rootDirectory, string relativePath, out string fullPath)`
    - `static string NormalizeRelativeKey(string relativePath)` (forward-slash normalized, trimmed, validated relative key for hash cache & manifest lookups).
  - `PgrVersionComparer`:
    - `static bool TryParseSegments(ReadOnlySpan<char> version, out int major, out int minor, out int build, out int revision)` (trims whitespace & optional leading `v`/`V`, supports 1–4 numeric dot-separated segments, zero-pads missing trailing segments).
    - `static bool TryParseGameVersion(ReadOnlySpan<char> version, out GameVersion result)`
    - `static int Compare(ReadOnlySpan<char> left, ReadOnlySpan<char> right)` (zero-padded segment comparison: `"4.7"` == `"4.7.0"` == `"4.7.0.0"`, `"4.9.0"` < `"4.9.1"`, `"2.17.0.0"` < `"4.9.0"`).
    - `static int Compare(GameVersion left, GameVersion right)`
    - `static bool AreEqual(ReadOnlySpan<char> left, ReadOnlySpan<char> right)`
    - `static string ToNormalizedString(GameVersion version)` (returns `"Major.Minor.Build"` when `Revision == 0`, else `"Major.Minor.Build.Revision"`).
  - `UnityVersionReader`:
    - `static string? DetectInstalledVersion(string installDirectory)` — tries in order:
      1. `TryReadLauncherDownloadConfigVersion(string installDirectory)` (`launcherDownloadConfig.json` -> `"version"` via `JsonDocument`, zero reflection).
      2. `TryReadRootVersionJson(string installDirectory)` (`version.json` supporting both unquoted `{package_version:4.9.1}` and valid JSON `{"package_version":"4.9.1"}`).
      3. `TryReadUnityGlobalGameManagersVersion(string installDirectory)` (reads `PGR_Data/globalgamemanagers`; bounds-checked scan for Unity `PlayerSettings` `bundleVersion`: searches around company/product markers (`kurogame`, `PGR`, `Punishing`, `战双`) and Unity 4-byte length-prefixed aligned UTF-8 strings matching `^\d+\.\d+(\.\d+){0,2}$`, rejecting engine versions like `2021.3.*` / `2022.3.*` / `6000.*` and returning `null` safely on truncated/corrupt files).
  - `PgrAssets`:
    - `static string GetEmbeddedIconDataUri()` (valid small PNG `data:image/png;base64,...` icon for `PgrPlugin.GetPluginAppIconUrl`).

**Steps:**
1. Write failing unit tests in `SafePathValidatorTests.cs` (table-driven `[Theory]`: valid nested paths, `../evil`, `a/../../b`, `/etc/passwd`, `\Windows\System32`, `C:\evil.dll`, `\\server\share\x`, embedded `\0`, trailing `..`, and case-insensitive root prefix boundary like `C:\Game` vs `C:\GameEvil`) and `VersionDetectionAndCompareTests.cs` (table-driven comparisons `4.7` vs `4.7.0`, `4.9.0` vs `4.9.1`, `launcherDownloadConfig.json` precedence over `version.json` and `globalgamemanagers`, unquoted `{package_version:4.9.1}` parsing, synthetic Unity `globalgamemanagers` binary extraction ignoring `2021.3.28f1` engine version and reading `4.9.1`, plus truncated binary returning `null`).
2. Run `dotnet test Hi3Helper.Plugin.PGR.Tests` -> verify failure.
3. Implement `SafePathValidator.cs`, `PgrVersionComparer.cs`, `UnityVersionReader.cs`, `PgrAssets.cs`.
4. Run `dotnet test Hi3Helper.Plugin.PGR.Tests` -> verify all tests pass.
5. Commit: `git add -A; git commit -m "feat: add path safety validator, semantic version comparer, and Unity version reader"`

---

### Task 3: Reflection-Free Kuro API Models, Region Definitions, Settings Store & `KuroApiClient`

**Files:**
- Create: `Hi3Helper.Plugin.PGR/Management/PresetConfig/PgrRegionDefinition.cs`
- Create: `Hi3Helper.Plugin.PGR/Management/Api/KuroApiModels.cs`
- Create: `Hi3Helper.Plugin.PGR/Management/Api/PgrJsonContext.cs`
- Create: `Hi3Helper.Plugin.PGR/Management/Settings/PgrPluginSettingsStore.cs`
- Create: `Hi3Helper.Plugin.PGR/Management/Api/KuroApiClient.cs`
- Test: `Hi3Helper.Plugin.PGR.Tests/KuroApiClientTests.cs`
- Test: `Hi3Helper.Plugin.PGR.Tests/SettingsStoreTests.cs`

**Interfaces:**
- Consumes: `PgrVersionComparer`, `SafePathValidator`, `MockKuroServer`.
- Produces:
  - `PgrRegionDefinition` (sealed record): `ProfileName`, `GameId`, `DefaultAppId`, `DefaultToken`, `DiscoveryHosts` (`string[]`), `Language`, `ZoneName`, `ZoneFullName`, `ZoneDescription`, `ZoneHomePageUrl`, `LauncherGameDirectoryName`, `SupportedLanguages` (`string[]`), `SocialLinks` (`(string Name, string Url)[]`). Static presets `PgrRegionDefinition.Global` (`G143`/`50015`) and `PgrRegionDefinition.CnOfficial` (`G148`/`10012`), plus `IReadOnlyList<PgrRegionDefinition> AllRegions`.
  - `KuroApiModels.cs` (DTOs annotated for `PgrJsonContext` with `[JsonPropertyName]` and `[JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]` on `ulong`/`long` numeric fields):
    - `KuroIndexResponse` (`Default`, `Predownload`, `KeyFileCheckList`, `HashCacheCheckAccSwitch`)
    - `KuroChannelConfig` (`CdnList`, `Version`, `Resources`, `ResourcesBasePath`, `Config`)
    - `KuroCdnNode` (`Url`, `P`, `K1`, `K2`)
    - `KuroGameConfigRef` (`Version`, `IndexFile`, `IndexFileMd5`, `BaseUrl`, `Size`, `UnCompressSize`, `PatchType`, `PatchConfig`, `ZipConfig`)
    - `KuroResourceIndex` (`Resource`)
    - `KuroPatchIndex` (`Resource`, `DeleteFiles`, `GroupInfos`)
    - `KuroResourceEntry` (`Dest`, `Md5`, `Size`, `FromFolder`, `ChunkInfos`)
    - `KuroChunkInfo` (`Start`, `End`, `Md5`)
    - `KuroPatchDeleteEntry` (`Dest`)
    - `KuroPatchGroupInfo` (`Dest`, `SrcFiles`, `DstFiles`)
    - `KuroPatchFileRef` (`Dest`, `Md5`, `Size`, `ChunkInfos`)
    - `KuroLauncherIndexResponse` (`FunctionCode`: `Background`)
    - `KuroBackgroundResponse` (`FunctionSwitch`, `BackgroundFile`, `BackgroundFileType`, `FirstFrameImage`, `Slogan`)
    - `KuroInformationResponse` (`Guidance`: `Activity`, `Notice`, `News`; `Slideshow[]`)
    - `KuroLauncherDownloadConfig` (`Version`, `ReUseVersion`, `State`, `IsPreDownload`, `AppId`)
    - `PgrPresetUserSettings` (`CustomLaunchArguments`, `TokenOverride`, `AppIdOverride`, `DiscoveryUrlOverride`, `SelfUpdateCdnOverride`)
    - `PgrPluginSettingsDocument` (`Presets`: `Dictionary<string, PgrPresetUserSettings>`)
    - `PgrFileHashCacheEntry` (`Size`, `LastWriteTimeUtcTicks`, `Md5`) & `PgrFileHashCacheDocument` (`Entries`: `Dictionary<string, PgrFileHashCacheEntry>`)
    - `PgrPreloadStagingManifest` (`TargetVersion`, `SourceVersion`, `PatchIndexUrl`, `Entries`: `List<string>`)
  - `PgrJsonContext : JsonSerializerContext` with `[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true, WriteIndented = true)]` and `[JsonSerializable]` for every model above.
  - `PgrPluginSettingsStore`:
    - `PgrPluginSettingsStore(string? directoryOverride = null)` (defaults to `SharedStaticV1Ext.CurrentPluginDirectory ?? AppContext.BaseDirectory`).
    - `PgrPresetUserSettings GetPresetSettings(string profileName)` (recovers gracefully with warning log if `pgr-plugin-settings.json` is corrupt).
    - `void SavePresetSettings(string profileName, PgrPresetUserSettings settings)` (atomic temp file + replace).
  - `KuroTokenInvalidException : Exception` (properties: `FailedUrl`, `StatusCode`, `RegionProfileName`; message explicitly instructs updating `api.token_override` / `api.discovery_url_override` in Collapse Game Settings or `pgr-plugin-settings.json`).
  - `KuroApiClient`:
    - `KuroApiClient(HttpClient httpClient, PgrRegionDefinition region, PgrPluginSettingsStore settingsStore)` — note: caller/factory MUST configure `HttpClient` with `DecompressionMethods.None`.
    - `Task<KuroIndexResponse> FetchGameIndexAsync(CancellationToken token)` (honors `DiscoveryUrlOverride`, `AppIdOverride`, `TokenOverride`; tries discovery hosts in order; sniffs `0x1F 0x8B` gzip magic bytes; throws `KuroTokenInvalidException` on 403/404/OSS `<Code>NoSuchKey</Code>`/invalid JSON across all hosts).
    - `Task<KuroLauncherIndexResponse?> FetchLauncherIndexAsync(CancellationToken token)`
    - `Task<KuroBackgroundResponse?> FetchBackgroundAsync(string backgroundCode, CancellationToken token)`
    - `Task<KuroInformationResponse?> FetchInformationAsync(CancellationToken token)`
    - `static string[] OrderCdnRoots(KuroCdnNode[]? cdnList)` (filters valid absolute `http`/`https` URLs, puts `P > 0` ordered by `P` descending first, then `P <= 0` as fallback, deduplicates case-insensitively, ensures trailing `/`).
    - `Task<T> FetchFromCdnJsonAsync<T>(IReadOnlyList<string> cdnRoots, string relativePath, JsonTypeInfo<T> typeInfo, CancellationToken token)` (joins relative path against each CDN root in priority order, sniffs gzip magic, fails over across CDNs on HTTP/network error).
    - `static byte[] DecompressIfGzip(byte[] rawBytes)` (checks `rawBytes.Length >= 2 && rawBytes[0] == 0x1F && rawBytes[1] == 0x8B`).
    - `static Uri BuildCdnUri(string cdnRoot, string relativePath)`

**Steps:**
1. Write failing tests in `KuroApiClientTests.cs` (gzipped `index.json` even when `Content-Type: application/octet-stream` and no `Content-Encoding` header; plain UTF-8 `index.json`; discovery host failover from 500 host 1 to 200 host 2; `KuroTokenInvalidException` on 403, 404, and OSS XML `NoSuchKey` with actionable message; `OrderCdnRoots` weight sorting `P=13416 > P=2177 > P=0`; CDN failover from 503 CDN 1 to 200 CDN 2 fetching `resource.json` never touching discovery host; `TokenOverride`, `AppIdOverride`, `DiscoveryUrlOverride` routing) and `SettingsStoreTests.cs` (per-region isolation between `PgrGlobal` and `PgrCn`, atomic persistence round-trip, corrupt JSON recovery).
2. Run `dotnet test Hi3Helper.Plugin.PGR.Tests` -> verify failure.
3. Implement all 5 source files cleanly with zero reflection.
4. Run `dotnet test Hi3Helper.Plugin.PGR.Tests` -> verify all pass.
5. Commit: `git add -A; git commit -m "feat: add Kuro API models, source-gen JSON context, settings store, and KuroApiClient"`

---

### Task 4: PGR Game Manager & Media / News APIs

**Files:**
- Create: `Hi3Helper.Plugin.PGR/Management/PgrGameManager.cs`
- Create: `Hi3Helper.Plugin.PGR/Management/Api/PgrLauncherApiMedia.cs`
- Create: `Hi3Helper.Plugin.PGR/Management/Api/PgrLauncherApiNews.cs`
- Test: `Hi3Helper.Plugin.PGR.Tests/GameManagerAndMediaNewsTests.cs`

**Interfaces:**
- Consumes: `KuroApiClient`, `KuroApiModels`, `PgrJsonContext`, `PgrRegionDefinition`, `PgrPluginSettingsStore`, `UnityVersionReader`, `PgrVersionComparer`.
- Produces:
  - `[GeneratedComClass] internal partial class PgrGameManager : GameManagerBase`:
    - Constructor: `PgrGameManager(PgrRegionDefinition region, PgrPluginSettingsStore settingsStore, HttpClient? httpClientOverride = null)`
    - Internal properties exposed to `PgrGameInstaller` and `Exports`: `PgrRegionDefinition Region`, `KuroApiClient ApiClient`, `KuroIndexResponse? CachedIndex`, `IReadOnlyList<string> ActiveCdnRoots`, `string? CanonicalTargetVersionString`, `string? CanonicalPreloadVersionString`, `KuroGameConfigRef? FindPatchConfigForVersion(GameVersion installedVersion, bool preload)`.
    - `void InvalidateCache()` (clears `CachedIndex` and re-initializes on next call; invoked when `update6` overrides change).
    - `InitAsync(CancellationToken token)`: fetches `KuroIndexResponse`, populates `ActiveCdnRoots`, sets `ApiGameVersion` from `default.version` (fallback `default.config.version`), sets `ApiPreloadGameVersion` from `predownload.version` (only if newer than `ApiGameVersion` per `PgrVersionComparer`), returns `0`.
    - `IsInstalled`: `!string.IsNullOrEmpty(CurrentGameInstallPath) && File.Exists(Path.Combine(CurrentGameInstallPath, "PGR.exe")) && Directory.Exists(Path.Combine(CurrentGameInstallPath, "PGR_Data")) && CurrentGameVersion != GameVersion.Empty`.
    - `HasUpdate`: `IsInstalled && ApiGameVersion != GameVersion.Empty && PgrVersionComparer.Compare(CurrentGameVersion, ApiGameVersion) < 0` (explicitly prevents `4.9.1` vs `4.9.0` false update loops!).
    - `HasPreload`: `IsInstalled && ApiPreloadGameVersion != GameVersion.Empty && PgrVersionComparer.Compare(CurrentGameVersion, ApiPreloadGameVersion) < 0`.
    - `LoadConfig()` reads version via `UnityVersionReader.DetectInstalledVersion(CurrentGameInstallPath)`.
    - `SaveConfig()` atomically writes `launcherDownloadConfig.json` in `CurrentGameInstallPath` using `PgrJsonContext.Default.KuroLauncherDownloadConfig`.
    - `FindExistingInstallPathAsyncInner(CancellationToken token)`: probes `HKLM`/`HKCU` `Software\Microsoft\Windows\CurrentVersion\Uninstall\*` (matching `Punishing`, `PGR`, `战双`, `KRInstall`) and common drives/folders for `PGR.exe` + `PGR_Data/`.
    - `FindPatchConfigForVersion`: matches exact `PgrVersionComparer.AreEqual`, then falls back to same `Major.Minor` if only build/revision differs (handles `4.9.1` local matching `4.9.0` patch base when Kuro bumps to `4.10.0`).
  - `[GeneratedComClass] internal partial class PgrLauncherApiMedia : LauncherApiMediaBase`:
    - Fetches launcher index -> `functionCode.background` -> `background/{code}/{lang}.json` (using `KuroApiClient`).
    - Sets `GetBackgroundFlag` (`TypeIsVideo | IsSourceFile` when `BackgroundFileType == 2` and `BackgroundFile` present, else `TypeIsImage | IsSourceFile` when `BackgroundFile` or `FirstFrameImage` present, else `None`), `GetLogoFlag` (`TypeIsImage | IsSourceFile` when `Slogan` present, else `None`).
    - Allocates `PluginDisposableMemory<LauncherPathEntry>` cleanly; returns empty handles (`nint.Zero, 0, false, false`) on 404/failure without throwing.
    - `void InvalidateCache()`
  - `[GeneratedComClass] internal partial class PgrLauncherApiNews : LauncherApiNewsBase`:
    - Fetches `information/{lang}.json` via `KuroApiClient`.
    - Maps `guidance.activity` (`Event`), `guidance.notice` (`Notice`), `guidance.news` (`Info`) into `PluginDisposableMemory<LauncherNewsEntry>`, `slideshow[]` into `PluginDisposableMemory<LauncherCarouselEntry>`, and region `SocialLinks` into `PluginDisposableMemory<LauncherSocialMediaEntry>`.
    - Gracefully returns empty handles if API returns 404 or empty sections.
    - `void InvalidateCache()`

**Steps:**
1. Write failing tests in `GameManagerAndMediaNewsTests.cs`:
   - `PgrGameManager` initializes against `MockKuroServer` serving live-shaped `4.9.0` index with `4.9.1` resource paths; verifies `ApiGameVersion == 4.9.0`, `IsInstalled` requires `PGR.exe` + `PGR_Data/`, `HasUpdate` is `false` when local `version.json` is `{package_version:4.9.1}` and `true` when local is `4.8.0`, `HasPreload` toggles when `predownload` is present, and `SaveConfig()` writes valid `launcherDownloadConfig.json`.
   - `PgrLauncherApiMedia` parses video (`backgroundFileType == 2`) + slogan logo, falls back cleanly on 404 returning empty handles, and frees allocated `PluginDisposableMemory<LauncherPathEntry>` without leaks.
   - `PgrLauncherApiNews` maps activity/notice/news, slideshow carousel, and curated social links, and handles 404 gracefully.
2. Run `dotnet test Hi3Helper.Plugin.PGR.Tests` -> verify failure.
3. Implement `PgrGameManager.cs`, `PgrLauncherApiMedia.cs`, `PgrLauncherApiNews.cs`.
4. Run `dotnet test Hi3Helper.Plugin.PGR.Tests` -> verify all pass.
5. Commit: `git add -A; git commit -m "feat: implement PgrGameManager, PgrLauncherApiMedia, and PgrLauncherApiNews"`

---

### Task 5: Download Engine, Hash Cache, Integrity Verification/Repair & Safe Uninstall

**Files:**
- Create: `Hi3Helper.Plugin.PGR/Management/PgrFileHashCache.cs`
- Create: `Hi3Helper.Plugin.PGR/Management/PgrGameInstaller.cs`
- Create: `Hi3Helper.Plugin.PGR/Management/PgrGameInstaller.Download.cs`
- Create: `Hi3Helper.Plugin.PGR/Management/PgrGameInstaller.Verify.cs`
- Test: `Hi3Helper.Plugin.PGR.Tests/InstallerDownloadAndThrottleTests.cs`
- Test: `Hi3Helper.Plugin.PGR.Tests/VerifyHashCacheAndSafetyTests.cs`

**Interfaces:**
- Consumes: `PgrGameManager`, `KuroApiClient`, `KuroApiModels`, `PgrJsonContext`, `SafePathValidator`, `RetryableCopyToStreamTask`, `SpeedLimiterService`, `SharedStaticV1Ext.InvokePerFileProgress`.
- Produces:
  - `PgrFileHashCache`:
    - `PgrFileHashCache(string profileName, string? cacheDirectoryOverride = null)` (persists to `<cacheDir>/hash-cache-{profileName}.json`, defaulting to `SharedStaticV1Ext.CurrentPluginDirectory ?? AppContext.BaseDirectory`).
    - `void Load()` (recovers cleanly to empty dictionary on corrupt JSON).
    - `void Save()` (atomic temp + replace).
    - `bool TryGetVerifiedMd5(string relativeKey, long size, long lastWriteTimeUtcTicks, out string md5)`
    - `void SetVerifiedMd5(string relativeKey, long size, long lastWriteTimeUtcTicks, string md5)`
    - `void Remove(string relativeKey)`
    - `IReadOnlyCollection<string> GetAllTrackedKeys()`
  - `[GeneratedComClass] internal partial class PgrGameInstaller : GameInstallerBase`:
    - Constructor: `PgrGameInstaller(PgrGameManager gameManager, HttpClient? downloadHttpClientOverride = null, string? cacheDirOverride = null)`
    - Overrides `InitAsync`, `GetGameSizeAsyncInner`, `GetGameDownloadedSizeAsyncInner`, `StartInstallAsyncInner`, `StartUpdateAsyncInner` (delegates to Task 6 patch flow once implemented; falls back cleanly to full sync), `StartPreloadAsyncInner` (stubbed cleanly to Task 6), `UninstallAsyncInner`, `Dispose`.
    - `internal Task<VerifyAndRepairResult> VerifyAndRepairAsync(InstallProgressDelegate? progressDelegate, InstallProgressStateDelegate? progressStateDelegate, bool repairCorrupted, CancellationToken token)` (parallel streaming MD5 with `1 MiB` `ArrayPool<byte>.Shared` buffer, `MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 2, 8)`, hash cache hits skip disk reads, cache invalidation on size or mtime change, re-downloads missing/corrupted files, removes manifest-dropped stale files safely).
    - `internal Task DownloadFileWithResumeAsync(IReadOnlyList<string> cdnRoots, string relativeUrl, string destinationPath, long expectedSize, string? expectedMd5, KuroChunkInfo[]? chunkInfos, nint throttleContext, Action<long>? onBytesDelta, CancellationToken token)`:
      - Handles 0-byte files cleanly (`File.WriteAllBytes(destinationPath, [])` + MD5 check `d41d8cd98f00b204e9800998ecf8427e`).
      - Resumes `.pgrdl` via HTTP `Range: bytes={offset}-`; handles `206 Partial Content`, rewinds & truncates to 0 if server ignores Range and returns `200 OK`, discards partial on `416`.
      - Uses `RetryableCopyToStreamTask` with `SpeedLimiterServiceContext = throttleContext` (`update4`) and invokes `SharedStaticV1Ext.InvokePerFileProgress(fileDownloaded, expectedSize)` (`update5`).
      - Fails over across `cdnRoots` on network/5xx/404 errors.
      - Verifies case-insensitive MD5 before atomically moving `.pgrdl` to `destinationPath`.
    - `internal static Task<string> ComputeFileMd5HexAsync(string path, CancellationToken token)` (1 MiB pooled streaming `IncrementalHash`).
    - `UninstallAsyncInner`: deletes only manifest-tracked files and known PGR game layout files (`PGR.exe`, `PGR_Data/`, `AntiCheatExpert/`, `version.json`, `launcherDownloadConfig.json`, `.pgr_predownload/`, `baselib.dll`, `GameAssembly.dll`, `PGRBase.dll`, `UnityPlayer.dll`) inside `installDir`; NEVER touches `%LOCALAPPDATA%Low\kurogame\PGR\` or unrelated files outside the game layout.

**Steps:**
1. Write failing tests:
   - `InstallerDownloadAndThrottleTests.cs`: fresh install from mock `resource.json` (including a 0-byte file and multi-KB files); `.pgrdl` partial resume verifying HTTP `206` only fetches remaining bytes; server returning `200 OK` instead of `206` truncates cleanly with exact final MD5; `RegisterSpeedThrottlerService` / `SpeedLimiterService` unmanaged callback is actually invoked with downloaded byte counts; `SetPerFileProgressCallback` (`update5`) receives monotonically increasing per-file progress ending at `downloaded == total`.
   - `VerifyHashCacheAndSafetyTests.cs`: second verify pass hits `(size, mtimeUtc)` hash cache without re-hashing unchanged files (verified via read counter or cache hit counter on `VerifyAndRepairResult`); touching file content/mtime invalidates cache and repairs corrupted file; stale file previously tracked in cache/manifest is deleted while unrelated user data directory (simulated `%LOCALAPPDATA%Low\kurogame\PGR\`) is untouched; manifest containing `../escape.txt` or `C:\evil.txt` throws `InvalidDataException` before creating any file; corrupt `hash-cache-*.json` recovers cleanly; `UninstallAsyncInner` removes game files and leaves user saves untouched.
2. Run `dotnet test Hi3Helper.Plugin.PGR.Tests` -> verify failure.
3. Implement `PgrFileHashCache.cs`, `PgrGameInstaller.cs`, `PgrGameInstaller.Download.cs`, `PgrGameInstaller.Verify.cs`.
4. Run `dotnet test Hi3Helper.Plugin.PGR.Tests` -> verify all pass.
5. Commit: `git add -A; git commit -m "feat: implement resumable downloader, speed limiter, per-file progress, hash-cached verifier, and safe uninstall"`

---

### Task 6: `KrDiff` Delta Patching (`SharpHPatchZ`) & Pre-download Staging

**Files:**
- Create: `Hi3Helper.Plugin.PGR/Utils/HPatchZNative.cs`
- Create: `Hi3Helper.Plugin.PGR/Management/PgrGameInstaller.Patch.cs`
- Create: `Hi3Helper.Plugin.PGR/Management/PgrGameInstaller.Preload.cs`
- Modify: `Hi3Helper.Plugin.PGR/Management/PgrGameInstaller.cs` (wire `StartUpdateAsyncInner`, `StartPreloadAsyncInner`, `GetGameSizeAsyncInner`, `GetGameDownloadedSizeAsyncInner`)
- Test: `Hi3Helper.Plugin.PGR.Tests/KrDiffPatchAndFallbackTests.cs`

**Interfaces:**
- Consumes: `SharpHPatchZ` (`HPatch`, `HDiffInfo`, `InitializeOptions`, `PatchOptions`, `PatchResult`, `CreateStream`), `PgrGameInstaller` download/verify/hash-cache helpers, `SafePathValidator`, `PgrVersionComparer`.
- Produces:
  - `HPatchZNative`:
    - `static long GetExpectedOldSize(string diffFilePath)`
    - `static bool IsLikelySourceDataMismatch(Exception ex)`
    - `static void ApplyPatch(string sourceFilePath, string diffFilePath, string outputFilePath, CancellationToken token = default)` (uses `HPatch.CreateInstance(diffFilePath)` + bounded `CreateSectionStreams(info, diffFilePath)` so Zstd prefetch cannot over-read into the raw RLE section).
    - `static void ApplyDirPatch(string sourceDir, string diffFilePath, string outputDir, Action<long>? writeBytesDelegate = null, CancellationToken token = default)` (uses `HPatch.CreateInstance(diffFilePath, new InitializeOptions { IsKuroGamesHDiff = true })` + bounded `CreateSectionStreams(info, diffFilePath)`).
  - `PgrGameInstaller.Patch.cs`:
    - Resolves `patchConfig` for installed version; checks `<installDir>/.pgr_predownload/<targetVersion>/` for pre-staged patch files first.
    - Downloads missing patch archives (`.krpdiff`, `.krdiff`, `.hp`, `.krzip`) and direct `resource[]` files (honoring `entry.FromFolder` when present, else `patchConfig.BaseUrl`).
    - For `.krzip` entries: extracts via `ZipArchive` validating every entry path with `SafePathValidator.ResolveSafePath` into temp staging, verifies MD5, swaps atomically.
    - For `groupInfos[]` entries: validates `srcFiles` MD5 + `GetExpectedOldSize`, stages isolated source dir if possible, calls `ApplyDirPatch` (or `ApplyPatch` for single-file non-dir diffs) into `<installDir>/.pgr_patch_tmp/group_{i}/` keeping originals untouched, verifies case-insensitive MD5 of every output `dstFile`, swaps each file atomically via `.pgrbak` (`Move(dst, bak)` -> `Move(tmp, dst)` -> `Delete(bak)`, restoring `bak` -> `dst` on failure).
    - On missing `patchConfig`, missing/corrupt source file, corrupt diff, or MD5 verification failure: automatically falls back to downloading the target file(s) from `resource.json` (`resourcesBasePath`).
    - Applies validated `deleteFiles[]` strictly via `SafePathValidator`, cleans up `.pgr_patch_tmp` and consumed `.pgr_predownload/<targetVersion>`, updates `CurrentGameVersion`, `launcherDownloadConfig.json`, and hash cache.
  - `PgrGameInstaller.Preload.cs`:
    - When `predownload` block is present in `CachedIndex`, downloads patch files (or changed full files if no `patchConfig` matches) into `<installDir>/.pgr_predownload/<targetVersion>/` and writes `staging-manifest.json` without modifying any live game file.
    - `GetGameSizeAsyncInner(Preload)` and `GetGameDownloadedSizeAsyncInner(Preload)` return accurate total and already-staged byte counts.

**Pitfall to Note for Testing `SharpHPatchZ`:**
Construct a valid deterministic single-file `HDIFF13` (uncompressed cover + newData) AND/OR Kuro `HDIFF19`+`zstd` patch byte fixture in a small test helper (`SyntheticHdiffBuilder`) that `SharpHPatchZ`'s `HPatch.CreateInstance` + `HPatch.Patch` accepts natively, so `KrDiffPatchAndFallbackTests` exercises the real `HPatchZNative.ApplyPatch` / `CreateSectionStreams` code path without needing external CLI tools or binary blobs! If `SharpHPatchZ` requires specific header fields, inspect `SharpHPatchZ`'s `Header` types via reflection/decompilation in test development to match its exact `HDIFF13`/`HDIFF19` binary header layout.

**Steps:**
1. Write failing tests in `KrDiffPatchAndFallbackTests.cs`:
   - Valid HDiff delta patch transforms old file -> new file, passes case-insensitive MD5 verification, leaves zero leftover `.pgrbak`/`.pgrpatch.tmp` files, and updates `launcherDownloadConfig.json`.
   - Corrupt patch payload leaves original untouched during apply, triggers automatic fallback download of full file from `resource.json`, and ends with valid target file.
   - Missing `patchConfig` transition falls back cleanly to full-file sync and deletes `deleteFiles[]` while rejecting `../evil` in `deleteFiles[]`.
   - Atomic swap failure rollback restores `.pgrbak` to original path cleanly before fallback.
   - Pre-download (`StartPreloadAsyncInner`) stages files under `.pgr_predownload/<version>/` without modifying live `PGR.exe`/assets; subsequent `StartUpdateAsyncInner` consumes staged files (verified via mock server request count == 0 re-download of staged file).
2. Run `dotnet test Hi3Helper.Plugin.PGR.Tests` -> verify failure.
3. Implement `HPatchZNative.cs`, `PgrGameInstaller.Patch.cs`, `PgrGameInstaller.Preload.cs`, and wire into `PgrGameInstaller.cs`.
4. Run `dotnet test Hi3Helper.Plugin.PGR.Tests` -> verify all pass.
5. Commit: `git add -A; git commit -m "feat: add SharpHPatchZ KrDiff delta patching, atomic swap rollback, and predownload staging"`

---

### Task 7: Plugin Root, Region Presets, Self-Updater & Core/Extension Exports (`update1`–`update7`)

**Files:**
- Create: `Hi3Helper.Plugin.PGR/Management/PresetConfig/PgrPresetConfigBase.cs`
- Create: `Hi3Helper.Plugin.PGR/Management/PresetConfig/PgrGlobalPresetConfig.cs`
- Create: `Hi3Helper.Plugin.PGR/Management/PresetConfig/PgrCnPresetConfig.cs`
- Create: `Hi3Helper.Plugin.PGR/PgrPluginSelfUpdate.cs`
- Create: `Hi3Helper.Plugin.PGR/Plugin.cs`
- Create: `Hi3Helper.Plugin.PGR/Management/Settings/PgrGameSettings.cs`
- Create: `Hi3Helper.Plugin.PGR/Utils/PgrProcessTracker.cs`
- Create: `Hi3Helper.Plugin.PGR/Exports.cs`
- Create: `Hi3Helper.Plugin.PGR/Exports.GameLaunch.cs`
- Create: `Hi3Helper.Plugin.PGR/Exports.DiscordPresence.cs`
- Create: `Hi3Helper.Plugin.PGR/Exports.WindowHook.cs`
- Create: `Hi3Helper.Plugin.PGR/Exports.GameSettings.cs`
- Test: `Hi3Helper.Plugin.PGR.Tests/SettingsAndExportsTests.cs`

**Interfaces:**
- Consumes: `PgrRegionDefinition`, `PgrPluginSettingsStore`, `PgrGameManager`, `PgrGameInstaller`, `PgrLauncherApiMedia`, `PgrLauncherApiNews`, `PgrAssets`, `Hi3Helper.Plugin.Core` (`PluginBase`, `PluginPresetConfigBase`, `PluginSelfUpdateBase`, `SharedStaticV1Ext<T>`, `GameSettingsPage`, `GameSettingsSection`, `GameSettingEntry`).
- Produces:
  - `[GeneratedComClass] internal abstract partial class PgrPresetConfigBase : PluginPresetConfigBase` (takes `PgrRegionDefinition`, wires `PgrGameManager`, `PgrGameInstaller`, `PgrLauncherApiMedia`, `PgrLauncherApiNews`, exposes `Region`, `SettingsStore`, `InvalidateApiCaches()`).
  - `[GeneratedComClass] internal sealed partial class PgrGlobalPresetConfig : PgrPresetConfigBase` (`PgrRegionDefinition.Global`).
  - `[GeneratedComClass] internal sealed partial class PgrCnPresetConfig : PgrPresetConfigBase` (`PgrRegionDefinition.CnOfficial`).
  - `[GeneratedComClass] internal partial class PgrPluginSelfUpdate : PluginSelfUpdateBase` (5 Collapse mirror defaults under `inhouse-plugin/pgr/`, plus runtime override from settings if configured).
  - `[GeneratedComClass] public partial class PgrPlugin : PluginBase` (registers `[new PgrGlobalPresetConfig(), new PgrCnPresetConfig()]`, name `"Punishing: Gray Raven Plugin"`, author `"Collapse Project Team, Community"`, `GetPluginAppIconUrl` returning `PgrAssets.GetEmbeddedIconDataUri()`, `GetPluginSelfUpdater`).
  - `PgrGameSettings`: builds `GameSettingsPage` with two sections:
    - `"Launch"` -> `launch.custom_arguments` (`Text`)
    - `"Kuro API Override"` -> `api.token_override` (`Text`), `api.app_id_override` (`Text`), `api.discovery_url_override` (`Text`).
    - `SetValue(string key, string value)` validates `api.discovery_url_override` (must be empty or valid absolute `http`/`https` URI).
    - `Apply()` persists via `PgrPluginSettingsStore` and calls `preset.InvalidateApiCaches()`.
  - `PgrProcessTracker`:
    - `static bool IsAceHelperProcessName(string processName)` (returns `true` for `ACE-Service64`, `ACE-Setup64`, `SGuard64`, `SGuardSvc64`, `AntiCheatExpert*`).
    - `static bool MatchesGameExecutable(string processName, string? processImagePath, string expectedExecutablePath)` (returns `false` for ACE helpers; matches exact full path when available, falls back to exact `PGR` process name when access-denied on elevated process).
    - `static string MergeLaunchArguments(string? collapseArguments, string? userCustomArguments)` (never adds `-krqlv`).
    - `static IReadOnlyList<Process> FindRunningPgrProcesses(string installDirectory)`
  - `Exports : SharedStaticV1Ext<Exports>`:
    - Static ctor calls `Load<PgrPlugin>(!RuntimeFeature.IsDynamicCodeCompiled ? new GameVersion(0, 1, 0, 0) : default)`.
    - `[UnmanagedCallersOnly(EntryPoint = "TryGetApiExport", CallConvs = [typeof(CallConvCdecl)])] public static unsafe int TryGetApiExport(char* exportName, void** delegateP) => TryGetApiExportPointer(exportName, delegateP);`
    - `Exports.GameLaunch.cs` (`update1`): `LaunchGameFromGameManagerCoreAsync`, `IsGameRunningCore`, `WaitRunningGameCoreAsync`, `KillRunningGameCore` using `PgrProcessTracker` (ACE-safe, handles startup handoff with `_isGameLaunching`, kills only `PGR.exe`, catches UIPI `Win32Exception` gracefully).
    - `Exports.DiscordPresence.cs` (`update2`): `GetCurrentDiscordPresenceInfoCore` sets `presenceId = 0`, all strings `null`, returns `false`.
    - `Exports.WindowHook.cs` (`update3`): `StartResizableWindowHookCoreAsync` applies/maintains `WS_THICKFRAME | WS_MAXIMIZEBOX` via `[LibraryImport("user32.dll")]` (`GetWindowLongPtrW`, `SetWindowLongPtrW`, `SetWindowPos`) on `PGR.exe` main window while running.
    - `Exports.GameSettings.cs` (`update6`): `GetGameSettingsPageCore`, `SetGameSettingValueCore`, `ApplyGameSettingsCore` backed by per-profile `PgrGameSettings`.

**Steps:**
1. Write failing tests in `SettingsAndExportsTests.cs`:
   - `PgrPlugin` reports 2 presets (`PgrGlobal`, `PgrCn`), non-empty metadata/icon/self-updater.
   - `PgrGameSettings` round-trip: `CreatePage()` exposes all 4 keys, `SetValue` rejects invalid `api.discovery_url_override`, `Apply()` persists per-profile settings and invalidates `PgrGameManager` cache so next `InitAsync` uses the new token against `MockKuroServer` (turning a 403 stale token into 200 OK!).
   - `PgrProcessTracker` tests: `IsAceHelperProcessName` filters `ACE-Service64`, `SGuard64`, `AntiCheatExpert`; `MatchesGameExecutable` matches `<dir>\PGR.exe`, rejects `<otherDir>\PGR.exe` and `ACE-Service64.exe`; `MergeLaunchArguments` combines user args without `-krqlv`.
   - `Exports.GetCurrentDiscordPresenceInfoCore` returns `false` with `presenceId == 0`.
2. Run `dotnet test Hi3Helper.Plugin.PGR.Tests` -> verify failure.
3. Implement all 12 files cleanly.
4. Run `dotnet test Hi3Helper.Plugin.PGR.Tests` -> verify all pass.
5. Commit: `git add -A; git commit -m "feat: implement PgrPlugin, region presets, self-updater, and SharedStaticV1Ext update1-7 exports"`

---

### Task 8: NativeAOT Publish Verification, Packaging Script, GitHub Actions & README

**Files:**
- Create: `scripts/package-plugin.ps1`
- Create: `.github/workflows/build.yml`
- Create: `README.md`
- Test: `Hi3Helper.Plugin.PGR.Tests/NativeAotExportVerificationTests.cs` (conditional/opt-in or auto-locating published `PGR.dll` if present, plus explicit CLI verification command)

**Interfaces:**
- Produces:
  - `scripts/package-plugin.ps1`:
    - Parameters: `-PublishProfile ReleasePublish-O1`, `-OutputDir ./dist`, `-IndexerPath ""`
    - Step 1: Runs `dotnet publish Hi3Helper.Plugin.PGR/Hi3Helper.Plugin.PGR.csproj -c Release -r win-x64 /p:PublishProfile=$PublishProfile -o $publishDir`.
    - Step 2: Verifies `$publishDir/PGR.dll` exists.
    - Step 3: Resolves `Indexer.exe` (uses `-IndexerPath` if provided, else downloads `CollapseLauncher/PluginPackerAndIndexer` release `1.3` `Indexer.exe.xz` or builds `PluginPackerAndIndexer` if offline/fallback, extracts `Indexer.exe` to `./tools/Indexer.exe`), and runs `& $indexerExe $publishDir` so `manifest.json` and the sideload `.zip` are generated inside `$publishDir`.
    - Step 4: Copies `PGR.dll`, `manifest.json`, and `*.zip` summary output paths cleanly.
  - `.github/workflows/build.yml`:
    - Runs on `windows-latest`, sets up `.NET 11.0.x` (`dotnet-quality: preview` if needed), runs `dotnet test`, publishes NativeAOT `PGR.dll` (`ReleasePublish-O1`), runs `scripts/package-plugin.ps1`, and uploads build + packaged `.zip` + `manifest.json` artifacts.
  - `README.md`:
    - Concise documentation covering: supported regions (Global `G143`, CN Official `G148`, plus how to add JP/KR/TW in `PgrRegionDefinition`), Collapse Launcher `1.83.14+` sideloading steps (**Settings → Open Plugin Management Menu**), how to override rotated PGR launcher tokens via Collapse Game Settings (`update6`) or `pgr-plugin-settings.json`, and local build/test/publish/package commands.

**Steps:**
1. Create `scripts/package-plugin.ps1`, `.github/workflows/build.yml`, and `README.md`.
2. Run full test suite:
   - Run: `dotnet test Hi3Helper.Plugin.PGR.sln -c Release`
   - Expected: 100% tests pass, 0 failures.
3. Run NativeAOT publish:
   - Run: `dotnet publish Hi3Helper.Plugin.PGR/Hi3Helper.Plugin.PGR.csproj -c Release -r win-x64 /p:PublishProfile=ReleasePublish-O1 -o ./publish/Release`
   - Expected: Exit code 0, zero AOT/trimming warnings (`IL2*`/`IL3*`), `./publish/Release/PGR.dll` created.
4. Verify NativeAOT PE export & runtime ABI loading (via a quick PowerShell/C# smoke check or test loading `./publish/Release/PGR.dll` via `NativeLibrary.Load` + `GetExport("TryGetApiExport")`):
   - Verify `TryGetApiExport` resolves non-null pointers for: `GetPluginStandardVersion`, `GetPluginVersion`, `GetPlugin`, `FreePlugin`, `SetLoggerCallback`, `SetDnsResolverCallback`, `SetDnsResolverCallbackAsync`, `GetPluginUpdateCdnList`, `LaunchGameFromGameManagerAsync`, `IsGameRunning`, `WaitRunningGameAsync`, `KillRunningGame`, `GetCurrentDiscordPresenceInfo`, `StartResizableWindowHookAsync`, `RegisterSpeedThrottlerService`, `SetPerFileProgressCallback`, `GetGameSettingsPage`, `SetGameSettingValue`, `ApplyGameSettings`, `GetCurrentPluginPath`, `GetCurrentPluginDirectory`, `GetCurrentLoaderPath`, `GetCurrentLoaderDirectory`.
5. Run `./scripts/package-plugin.ps1` end-to-end (if `Indexer.exe.xz` downloads & runs cleanly) and confirm `manifest.json` + `.zip` are produced with valid `MainLibraryName: "PGR.dll"` and `PluginStandardVersion: "0.1.7.0"`. Clean any untracked scratch `publish/` / `dist/` / `tools/` outputs before final commit.
6. Commit: `git add -A; git commit -m "chore: add NativeAOT packaging script, GitHub Actions workflow, and README"`

---

## Re-plan If:

- `Hi3Helper.Plugin.Core` `0.1.7` fails to restore or has a breaking API/COM signature mismatch on `.NET 11.0.100` (`runtime-async` / `GeneratedComClass` / `SharedStaticV1Ext`).
- `SharpHPatchZ` `3.1.0` fails to link or trim under `PublishAot=true` on `net11.0` (`win-x64`) or its `HPatch.Patch` / `CreateSectionStreams` API differs from `Hi3Helper.Plugin.Wuwa`.
- `dotnet publish -p:PublishProfile=ReleasePublish-O1 -r win-x64` emits unresolvable `IL2xxx`/`IL3xxx` AOT/trimming errors originating from `Hi3Helper.Plugin.Core` or `SharpHPatchZ` that cannot be fixed in our plugin code.
- `PluginPackerAndIndexer` v1.3 fails to load the `.NET 11` NativeAOT `PGR.dll` or rejects the generated ABI layout.
