# Design Specification: `Hi3Helper.Plugin.PGR`

**Date:** 2026-12-06 | **Status:** Approved

## 1. Intent & Why
Build **`Hi3Helper.Plugin.PGR`**, a proof-of-concept Collapse Launcher plugin for **Punishing: Gray Raven (PGR)** architected from day one to become an **official Collapse Launcher plugin**. Core NativeAOT ABI compliance, Kuro download/patch/predownload/verify engine, ACE-safe launch lifecycle, live media/news APIs, tests, and packaging match official plugin parity (`Hi3Helper.Plugin.Wuwa` on `Hi3Helper.Plugin.Core` `v0.1.7.0`), while curbing optional/placeholder UI extras for v0.1.

## 2. Goals, Non-Goals & Anti-Goals
- **Goals:**
  - Full `Hi3Helper.Plugin.Core` `0.1.7` (V1 standard `v0.1.7.0`) ABI compliance (`Exports : SharedStaticV1Ext<Exports>`, core exports + `update1`–`update7`).
  - Clean `win-x64` NativeAOT `.dll` (`PGR.dll`, `net11.0`, `PublishAot=true`, zero AOT/trimming warnings, strictly reflection-free source-generated JSON).
  - Data-driven region table shipping **PGR Global (`G143` / `50015`)** and **PGR CN Official (`G148` / `10012`)**, extensible to CN Bilibili (`10011`), JP, KR, TW via single table entries.
  - Full Kuro PGR protocol: gzip-sniffed `index.json`, weighted `cdnList[]` failover, `resource.json` fresh install, `patchConfig` `KrDiff`/`krpdiff`/`krzip` delta updates (`SharpHPatchZ 3.1.0` + bounded `PatchSectionStream`), `predownload{}` staging, resumable ranged downloads (`RetryableCopyToStreamTask`, `SpeedLimiterService` `update4`, per-file progress `update5`), and parallel MD5 verification with a persisted `(relativePath, size, mtimeUtcTicks)` hash cache.
  - Unity PGR lifecycle: `PGR.exe` + `PGR_Data/` auto-detection, `launcherDownloadConfig.json` → `version.json` → `PGR_Data/globalgamemanagers` version detection, zero-padded semantic version comparison, ACE-safe launch/wait/kill (`update1`), and resizable window hook (`update3`).
  - `update6` settings page: custom launch arguments + per-region Kuro token / appId / discovery URL overrides for token rotation.
  - Live PGR launcher background/media (`ILauncherApiMedia`) and news/carousel/social (`ILauncherApiNews`) APIs with graceful fallback.
  - Local loopback HTTP mock test suite (`Hi3Helper.Plugin.PGR.Tests`), `PluginPackerAndIndexer` packaging script, GitHub Actions workflow, and `README.md`.
- **Non-Goals (Deferred for v0.1):**
  - Discord Rich Presence live IDs (`update2` contract is wired cleanly and returns `false` / `presenceId = 0` until official Collapse Discord App IDs are assigned).
  - Unity Registry graphics/window PlayerPrefs editing (`HKCU\Software\kurogame\PGR`).
  - Extra regional presets beyond Global & CN Official.
  - WuWa Unreal Engine / `-krqlv` / quality-pack / Epic & Steam wrappers.
  - Live 70+ GB client downloads in automated tests.
- **Anti-Goals:**
  - Reflection-based JSON serialization or dynamic codegen breaking NativeAOT/trimming.
  - Unmanaged memory or COM reference leaks across P/Invoke (`PluginDisposableMemory<T>`, `SpeedLimiterService`, `IFree`).
  - Touching `%LOCALAPPDATA%Low\kurogame\PGR\` or non-manifest files during repair/uninstall, or accepting `..`/rooted/UNC manifest paths.
  - Hanging on ACE helper/service processes or terminating system-wide ACE services.
  - Opaque HTTP 403/404 errors when Kuro rotates launcher tokens.

## 3. Approaches Considered
1. **Full Official-Parity Build:** Full Kuro engine + Discord RPC + Unity Registry graphics editing — rejected for v0.1 to avoid shipping untested registry keys and placeholder Discord IDs.
2. **Full-Engine Parity, Trim Optional Extras *(Selected)*:** Full official-grade Kuro download, `KrDiff` patch, predownload, hash-cached repair, ACE-safe launch, media/news, self-updater, and tests, while keeping `update6` strictly to launch args + token/endpoint overrides and returning `false` from `update2` Discord RPC until official App IDs exist.
3. **Direct-File Sync PoC:** Drops `SharpHPatchZ` delta patching and predownload — rejected because it lacks official WuWa update/predownload parity.

## 4. Verified Wire Protocol & Schemas
- **Global (`G143` / `50015`):**
  - Discovery hosts: `https://prod-alicdn-gamestarter.kurogame.com`, `https://prod-volcdn-gamestarter.kurogame.net`
  - Default token: `LWdk9D2Ep9mpJmqBZZkcPBU2YNraEWBQ`, language: `en`
- **CN Official (`G148` / `10012`):**
  - Discovery hosts: `https://prod-cn-alicdn-gamestarter.kurogame.com`, `https://prod-volcdn-gamestarter.kurogame.xyz`
  - Default token: `RnIUKs3r59Csliu3N0rl5uRWWBOFDaJL`, language: `zh-Hans`
- **URL Templates:**
  - Game index: `{discoveryHost}/launcher/game/{gid}/{appId}_{token}/index.json`
  - Launcher index (for `functionCode.background`): `{discoveryHost}/launcher/launcher/{appId}_{token}/{gid}/index.json`
  - Background: `{discoveryHost}/launcher/{appId}_{token}/{gid}/background/{bgCode}/{lang}.json`
  - Information (news/notices/events/slideshow): `{discoveryHost}/launcher/{appId}_{token}/{gid}/information/{lang}.json`
- **Payloads:** All discovery/manifest requests use `DecompressionMethods.None` and sniff gzip magic bytes `0x1F 0x8B` manually.
  - `index.json`: `default` & optional `predownload` containing `cdnList[]` (`url`, `P`, `K1`, `K2`), `version`, `resources`, `resourcesBasePath`, `config` (`version`, `indexFile`, `indexFileMd5`, `baseUrl`, `size`, `unCompressSize`, `patchType`, `patchConfig[]`, `zipConfig`).
  - `resource.json` & patch `indexFile.json`: `resource[]` (`dest`, `md5`, `size`, `fromFolder`, `chunkInfos[]` with inclusive `[start, end]`), `deleteFiles[]` (`dest`), `groupInfos[]` (`dest`, `srcFiles[]`, `dstFiles[]`).
  - Relative manifest/resource paths are always joined against the selected `cdnList[]` root (ordered by descending `P`, `P > 0` first, with failover across all CDN roots), never the discovery host.

## 5. Component Architecture
- **Solution Layout:** `Hi3Helper.Plugin.PGR.sln` with `Hi3Helper.Plugin.PGR` (`net11.0`, `AssemblyName=PGR`, `ReleasePublish-O1.pubxml` matching WuWa's NativeAOT settings), `Hi3Helper.Plugin.PGR.Tests` (xUnit, `net11.0`), `scripts/package-plugin.ps1`, `.github/workflows/build.yml`, and `README.md`.
- **Exports (`Exports.*.cs`):**
  - `Exports : SharedStaticV1Ext<Exports>` + `[UnmanagedCallersOnly(EntryPoint = "TryGetApiExport", CallConvs = [typeof(CallConvCdecl)])]`.
  - `update1`: Direct launch of `<installDir>\PGR.exe` (`WorkingDirectory = installDir`, Collapse `startArgument` + `launch.custom_arguments`, no `-krqlv`). `PgrProcessTracker` matches strictly `<installDir>\PGR.exe`, ignoring `ACE-Service64`, `ACE-Setup64`, `SGuard64`, `SGuardSvc64`, `AntiCheatExpert*`; `WaitRunningGameCoreAsync` re-attaches across ACE startup handoff; `KillRunningGameCore` kills only `PGR.exe`.
  - `update2`: `GetCurrentDiscordPresenceInfoCore` returns `false` (`presenceId = 0`) cleanly for v0.1, with region metadata hook ready when official Discord App IDs are minted.
  - `update3`: `StartResizableWindowHookCoreAsync` applies and maintains `WS_THICKFRAME | WS_MAXIMIZEBOX` on `PGR.exe`'s main window while running, handling UIPI errors gracefully.
  - `update4` & `update5`: `SpeedLimiterService.CreateServiceContext()` passed into `RetryableCopyToStreamTaskOptions` (freed in `finally`); `SharedStaticV1Ext.InvokePerFileProgress(downloaded, total)` invoked on download/patch progress.
  - `update6`: Per-preset `GameSettingsPage` persisted atomically in `<CurrentPluginDirectory>/pgr-plugin-settings.json` with two sections: **Launch** (`launch.custom_arguments`) and **Kuro API Override** (`api.token_override`, `api.app_id_override`, `api.discovery_url_override`). Applying overrides invalidates cached discovery state immediately.
  - `update7`: Built-in `CurrentPluginDirectory` stores `pgr-plugin-settings.json` and `hash-cache-{ProfileName}.json`.
- **Game Manager (`PgrGameManager : GameManagerBase`):**
  - Auto-detection scans `HKLM`/`HKCU` Uninstall & Kuro registry keys plus common install paths for `PGR.exe` + `PGR_Data/`.
  - Local version chain (`UnityVersionReader`): `launcherDownloadConfig.json` → `version.json` (`{package_version:X.Y.Z}` tolerant parser) → bounds-checked `PGR_Data/globalgamemanagers` `PlayerSettings` `bundleVersion` scanner.
  - `PgrVersionComparer`: zero-padded semantic comparison (`4.7` == `4.7.0` == `4.7.0.0`).
  - `SaveConfig()` atomically writes `launcherDownloadConfig.json` (`version`, `reUseVersion`, `state`, `isPreDownload`, `appId`).
- **Installer, Updater, Preloader, Verifier & Uninstaller (`PgrGameInstaller.*.cs`):**
  - `SafePathValidator`: rejects rooted, drive-prefixed, UNC, NUL, or `..` traversal paths before any I/O.
  - Fresh install: `resource.json` → resumable `.pgrdl` downloads with HTTP `Range` (`206`/`200`/`416` handling), `chunkInfos` support, MD5 check, atomic move.
  - Delta update: resolves `patchConfig[]`, consumes `<installDir>/.pgr_predownload/<targetVersion>/` when staged, validates preflight/source hashes, applies `groupInfos[]` via `HPatchZNative` (`SharpHPatchZ 3.1.0` + bounded `PatchSectionStream`, supporting both directory-level and single-file HDiff plus safe `.krzip` extraction) into staging temp outputs, verifies case-insensitive MD5, swaps atomically with `.pgrbak` rollback, and falls back to full CDN file download from `resource.json` on missing transition or corrupt/failed patch. Deletes only validated `deleteFiles[]` / manifest-dropped files.
  - Pre-download: stages patches/files under `<installDir>/.pgr_predownload/<targetVersion>/` without modifying live files.
  - Verification & repair: parallel streaming MD5 (`1 MiB` pooled buffer, bounded concurrency) + `(relativePath, size, mtimeUtcTicks, md5)` hash cache in `<CurrentPluginDirectory>/hash-cache-{ProfileName}.json`.
  - Uninstall: removes only manifest/game files inside `installDir`, never `%LOCALAPPDATA%Low\kurogame\PGR\`.
- **Media, News & Self-Update:**
  - `PgrLauncherApiMedia`: fetches `launcher/launcher/.../index.json` → `functionCode.background` → `background/{code}/{lang}.json` (`TypeIsVideo` or `TypeIsImage` + `firstFrameImage` fallback + `slogan` logo), returning empty handles safely on 404.
  - `PgrLauncherApiNews`: fetches `information/{lang}.json` → activity (`Event`), notice (`Notice`), news (`Info`), `slideshow[]` (`LauncherCarouselEntry`), plus curated per-region official social links fallback.
  - `PgrPluginSelfUpdate`: `PluginSelfUpdateBase` with Collapse's 5-mirror `inhouse-plugin/pgr/` defaults, overridable via settings for local testing.
- **Verification & Packaging:**
  - Loopback `HttpListener` xUnit suite covering: (1) gzip/plain manifest parsing & CDN failover, (2) version detection (`launcherDownloadConfig.json` + `version.json` + synthetic `globalgamemanagers`) & comparison, (3) fresh install, Range resume, `SpeedLimiterService` throttling & `update5` per-file progress, (4) `KrDiff` (`HDIFF19`+`zstd`) patch apply, MD5 verify, `.pgrbak` atomic swap/rollback & full-file fallback on corrupt patch, (5) integrity repair, `(size, mtimeUtc)` hash cache hits/invalidations & path-traversal rejection, (6) stale token 403/404/XML error handling & `update6` override round-trip.
  - NativeAOT publish verification (`dotnet publish -p:PublishProfile=ReleasePublish-O1 -r win-x64`) + PE export inspection (`TryGetApiExport`) + dynamic load test of exported API pointers.
  - `scripts/package-plugin.ps1` invoking `PluginPackerAndIndexer` v1.3 (`Indexer.exe`) to emit `manifest.json` + sideload `.zip`, plus `.github/workflows/build.yml` and `README.md`.

## 6. Left to the Builder
- Internal helper decomposition, exact retry/timeout constants (within sensible defaults like 5 retries / 1s delay / 10s read timeout), log message phrasing, embedded PNG icon data URI, and exact xUnit fixture organization.
