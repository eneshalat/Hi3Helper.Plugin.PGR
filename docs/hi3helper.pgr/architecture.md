# Architecture & Wire Protocol

`Hi3Helper.Plugin.PGR` is built with `.NET 11` NativeAOT (`PublishAot=true`, `EnableTrimAnalyzer=true`, `JsonSerializerIsReflectionEnabledByDefault=false`) to expose a C ABI + COM `[GeneratedComClass]` plugin boundary to Collapse Launcher (`Hi3Helper.Plugin.Core` `0.1.7`, Plugin Standard `0.1.7.0`).

## High-Level Data Flow

```mermaid
flowchart LR
    Host["Collapse Launcher (Host)"] -->|TryGetApiExport + COM| Exports["PgrPlugin & Exports"]
    Exports --> Preset["PgrPresetConfigBase (Global / CN)"]
    Preset --> Api["KuroApiClient (Gzip + Strict TLS)"]
    Api --> Discovery["Discovery Hosts -> index.json / info / bg / social"]
    Api --> CDN["Weighted cdnList[] Failover"]
    Preset --> Installer["PgrGameInstaller"]
    CDN --> Installer
    Installer -->|Install / Repair| Dl["Download Engine (.pgrdl + Chunk Retry + SpeedLimiter)"]
    Installer -->|Patch Update| Patch["HPatchZNative (HDiff13 / HDiff19 / .krzip + .pgrbak)"]
    Installer -->|Preload| Preload["Staging (.pgr_predownload/<ver>)"]
    Exports -->|update1 / update3| Proc["PgrProcessTracker & WindowHook (ACE-safe)"]
    Preset --> Settings["PgrPluginSettingsStore (pgr-plugin-settings.json)"]
```

## Collapse ABI & Exports (`update1`–`update7`)

| Extension / Entrypoint | Implementation | Purpose |
| --- | --- | --- |
| Core V1 (`TryGetApiExport`) | [Exports.cs](../../Hi3Helper.Plugin.PGR/Exports.cs), [Plugin.cs](../../Hi3Helper.Plugin.PGR/Plugin.cs) | Plugin identity, icon/poster base64 assets, preset enumeration, `PgrPluginSelfUpdate` |
| `update1` (Launch / Wait / Kill) | [Exports.GameLaunch.cs](../../Hi3Helper.Plugin.PGR/Exports.GameLaunch.cs) | Launches `<installDir>\PGR.exe` with merged Collapse + custom args, tracks launch handoff window, kills only matching game PIDs |
| `update2` (Discord RPC) | [Exports.DiscordPresence.cs](../../Hi3Helper.Plugin.PGR/Exports.DiscordPresence.cs) | Wired contract returning `false` / `presenceId = 0` cleanly until official Discord App IDs are assigned |
| `update3` (Resizable Window) | [Exports.WindowHook.cs](../../Hi3Helper.Plugin.PGR/Exports.WindowHook.cs) | Polls matching game windows via `PgrProcessTracker` (honoring `executableName`) and maintains `WS_THICKFRAME \| WS_MAXIMIZEBOX`; intentionally ignores `width`/`height` so Unity keeps sizing ownership |
| `update4` (Speed Limiter) | [PgrGameInstaller.cs](../../Hi3Helper.Plugin.PGR/Management/PgrGameInstaller.cs), [Download.cs](../../Hi3Helper.Plugin.PGR/Management/PgrGameInstaller.Download.cs), [Patch.cs](../../Hi3Helper.Plugin.PGR/Management/PgrGameInstaller.Patch.cs), [Preload.cs](../../Hi3Helper.Plugin.PGR/Management/PgrGameInstaller.Preload.cs), [Verify.cs](../../Hi3Helper.Plugin.PGR/Management/PgrGameInstaller.Verify.cs) | Allocates and frees `SpeedLimiterService` native context around `RetryableCopyToStreamTask` and chunked loops |
| `update5` (Per-File Progress) | [PgrGameInstaller.Download.cs](../../Hi3Helper.Plugin.PGR/Management/PgrGameInstaller.Download.cs) | Emits `SharedStaticV1Ext.InvokePerFileProgress(downloaded, total)` during file transfers |
| `update6` (Game Settings UI) | [Exports.GameSettings.cs](../../Hi3Helper.Plugin.PGR/Exports.GameSettings.cs), [PgrGameSettings.cs](../../Hi3Helper.Plugin.PGR/Management/Settings/PgrGameSettings.cs) | Exposes `Launch` and `Kuro API Override` sections backed by `pgr-plugin-settings.json` |
| `update7` (Plugin Directory) | [PgrPluginSettingsStore.cs](../../Hi3Helper.Plugin.PGR/Management/Settings/PgrPluginSettingsStore.cs), [PgrFileHashCache.cs](../../Hi3Helper.Plugin.PGR/Management/PgrFileHashCache.cs) | Stores settings and per-profile hash caches under `SharedStaticV1Ext.CurrentPluginDirectory` |

## Kuro Wire Protocol & NativeAOT Serialization

- **Strict TLS & Manual Gzip Sniffing:** Both `PgrGameManager.CreateDefaultHttpClient()` and `PgrPluginSelfUpdate` enforce system TLS certificate validation (no untrusted cert bypass) and disable automatic HTTP decompression (`DecompressionMethods.None`) so `KuroApiClient.DecompressIfGzip` inspects `0x1F 0x8B` magic bytes directly on mislabeled CDN payloads.
- **Discovery URL Templates:**
  - Game index: `{host}/launcher/game/{gameId}/{appId}_{token}/index.json`
  - Launcher index: `{host}/launcher/launcher/{appId}_{token}/{gameId}/index.json`
  - Background: `{host}/launcher/{appId}_{token}/{gameId}/background/{bgCode}/{lang}.json`
  - Information (events/notices/news/slideshow): `{host}/launcher/{appId}_{token}/{gameId}/information/{lang}.json`
  - Social icons & QR codes: `{host}/launcher/{gameId}/{appId}_{token}/social/{lang}.json`
- **Reflection-Free JSON:** Every DTO in [KuroApiModels.cs](../../Hi3Helper.Plugin.PGR/Management/Api/KuroApiModels.cs) is source-generated through [PgrJsonContext.cs](../../Hi3Helper.Plugin.PGR/Management/Api/PgrJsonContext.cs) (`JsonSerializerIsReflectionEnabledByDefault=false`).
- **CDN Ordering & URI Fallback:** `KuroApiClient.OrderCdnRoots` prioritizes `P > 0` nodes descending by weight, resolves relative paths inside `BuildCdnUri` (rejecting scheme/host overrides, NUL bytes, or `..` segments), and retries re-encoded paths (`TryCreateReEncodedUri`, e.g., escaping `+` as `%2B`).

## Download, Patch & Security Engines

- **Whole-File & Chunked Resume (`PgrGameInstaller.Download.cs`):**
  - Uses `.pgrdl` temporary files and `RetryableCopyToStreamTask` (5 retries, 10s timeout, 1s delay) for whole-file transfers, handling HTTP `206`, `200`, `416`, and strict `Content-Range` validation.
  - When contiguous `chunkInfos[]` exist, `DownloadChunkedFromUriAsync` validates existing chunk MD5s, applies a 10s per-read stall timeout (disarmed during disk writes and speed throttling) with up to 5 transient retries per chunk, immediately fails over on permanent 4xx (`400`/`401`/`403`/`404`/`405`/`410`), and wipes any stale `.pgrdl` before falling back to whole-file mode on `200 OK`.
- **Delta Patching (`PgrGameInstaller.Patch.cs`, `HPatchZNative.cs`):**
  - Resolves exact or major.minor `patchConfig[]` transitions, consumes preloaded files from `.pgr_predownload/<targetVersion>/`, and tags `.pgr_patch_tmp/.patch-state.txt` (`source|target|indexFile`) so cancelled updates preserve `downloads/` and `direct_*` for resume.
  - Applies single-file `HDiff13` (`.krdiff`/`.hdiff`) and Kuro directory `HDiff19` (`.krpdiff`) patches through `SharpHPatchZ` `3.1.0` with bounded `PatchSectionStream` wrappers, plus Zip-slip-guarded `.krzip` extraction.
  - Stages outputs and swaps into the live directory via `AtomicSwapBatchWithRollback` (`.pgrbak` backups with full rollback on error), falling back to full `resource.json` sync if patching fails. Path security violations (`PatchSecurityViolationException`) bypass fallback, wipe `.pgr_patch_tmp`, and raise `InvalidDataException`.
- **Path Traversal Defense:** [SafePathValidator.cs](../../Hi3Helper.Plugin.PGR/Utils/SafePathValidator.cs) rejects NUL bytes, rooted paths, drive prefixes, UNC paths, invalid filename chars, and `..` segments across `resource.json`, `patchIndex.json`, `.krzip` entries, and `HDiff19` metadata tables before touching disk.
- **Shared Utilities & Concurrency:** [PgrLog.cs](../../Hi3Helper.Plugin.PGR/Utils/PgrLog.cs) centralizes safe warning logging, `RunWithSingleRetryPassAsync<TItem>` deduplicates 2-pass parallel download/verify/preload retries, and `ReportProgressState` serializes state delegate callbacks under `_progressCallbackLock`.

## ACE-Safe Process Tracking & Pre-Compiled Components

- `PgrProcessTracker` matches processes strictly to `<installDir>\<executableName>` (default `PGR.exe`) and explicitly ignores `ACE-Service64`, `ACE-Setup64`, `SGuard64`, `SGuardSvc64`, and `AntiCheatExpert*` even if process image query falls back to name-only matching on UIPI-elevated handles.
- **v0.1 Intentional Scope / Non-Goals:** Live Discord Rich Presence IDs (`update2`), Unity PlayerPrefs registry graphics editing, and `-krqlv`/Unreal Engine flags are intentionally omitted in v0.1.
