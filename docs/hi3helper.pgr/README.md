# Hi3Helper.Plugin.PGR Documentation

**Hi3Helper.Plugin.PGR** (`v0.1.0.0`) adds native support for **Punishing: Gray Raven** (*战双帕弥什*) inside [Collapse Launcher](https://github.com/CollapseLauncher/Collapse) using the **Plugin Standard API `0.1.7.0`** (`Hi3Helper.Plugin.Core` `0.1.7`) compiled as a `.NET 11` `win-x64` NativeAOT binary (`PGR.dll`).

> [!NOTE]
> The plugin ships with `ReleaseChannel` set to `OpenBeta`, supports **Global (`G143`)** and **CN Official (`G148`)** out of the box, and self-updates from [GitHub Releases](https://github.com/eneshalat/Hi3Helper.Plugin.PGR/releases/latest) over strict system TLS validation.

## Capabilities Overview

- **Full Kuro Game Lifecycle:** Fresh client downloads from `resource.json`, delta updates via `patchConfig[]` (`HDiff13`/`.krdiff`, Kuro `HDiff19`/`.krpdiff` + `zstd`, and `.krzip`), background preloading under `.pgr_predownload/`, and parallel MD5 verification & repair.
- **Resumable & Atomic Operations:** `.pgrdl` range resume + chunked per-chunk retry/timeout, tagged resumable `.pgr_patch_tmp/` state across cancellations, `.pgrbak` atomic batch rollback, and strict root-scoped path validation (`SafePathValidator`).
- **Unity PGR Detection & Launch Safety:** Registry + common-directory discovery (`PGR.exe` + `PGR_Data/`), ordered version detection (`launcherDownloadConfig.json` → `version.json` → `PGR_Data/globalgamemanagers`), and ACE-safe launch/wait/kill (`PgrProcessTracker`) plus a style-only resizable window hook (`WS_THICKFRAME | WS_MAXIMIZEBOX`).
- **Live Launcher Media & News Feeds:** Fetches dynamic backgrounds (video/image + `firstFrameImage` + slogan logo), event/notice/news announcements, carousels, and live Kuro social icons + QR codes with regional fallbacks.
- **In-App Settings & Token Rotation Overrides:** `update6` settings page (`pgr-plugin-settings.json`) for custom launch flags and overriding rotated Kuro `token` / `appId` / discovery host URLs without recompiling.

## Collapse Launcher Compatibility

| Collapse Launcher Version | Recommended Package | Compression | Notes |
| --- | --- | --- | --- |
| `1.83.14+` (including `<= 1.84.8`) | `PGR_<version>_sideload.zip` | Standard Deflate | Contains `manifest.json`, `PGR.dll`, `PGR.pdb`, `Hi3Helper.Plugin.Core.pdb` |
| `1.84.10+` / CDN Hosting | `PGR_<version>_API-0.1.7.0_<date>.zip` | `.zstd` entries | Produced by `PluginPackerAndIndexer` v1.3 and repacked/verified via .NET 11 `ZstandardStream` |

## Documentation Index

| Guide | Covers |
| --- | --- |
| [Installation & Game Lifecycle](installation.md) | Release downloads, sideloading in Collapse, auto-detection, version resolution, partial installs, and uninstall scope |
| [Configuration & Token Overrides](configuration.md) | Collapse Game Settings UI (`update6`), `pgr-plugin-settings.json` schema, self-update CDN overrides, and hash cache files |
| [Supported Regions & Adding Presets](regions.md) | Built-in `PgrGlobal` / `PgrCn` definitions and extending `PgrRegionDefinition` for JP / KR / TW / Bilibili |
| [Architecture & Wire Protocol](architecture.md) | NativeAOT ABI (`update1`–`update7`), Kuro endpoints, chunked download/patch pipelines, ACE filtering, and v0.1 scope |
| [Development, Testing & Packaging](development.md) | `.NET 11` prerequisites, 191-test suite, `ReleasePublish-O1` NativeAOT build, PE export verification, `package-plugin.ps1`, and CI |
