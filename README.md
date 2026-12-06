<div align="center">

<img src="https://is1-ssl.mzstatic.com/image/thumb/Purple211/v4/f2/db/86/f2db8629-a697-d3a8-345c-16e1cc9c6f89/AppIcon-1x_U007emarketing-0-8-0-85-220-0.png/512x512bb.jpg" alt="Punishing: Gray Raven Icon" width="112" />

# Hi3Helper.Plugin.PGR

**A native `.NET 11` NativeAOT [Collapse Launcher](https://github.com/CollapseLauncher/Collapse) plugin for *Punishing: Gray Raven* (*战双帕弥什*)**

[![Latest Release](https://img.shields.io/github/v/release/eneshalat/Hi3Helper.Plugin.PGR?label=release&style=flat-square)](https://github.com/eneshalat/Hi3Helper.Plugin.PGR/releases/latest)
[![Build & Package](https://img.shields.io/github/actions/workflow/status/eneshalat/Hi3Helper.Plugin.PGR/build.yml?branch=main&label=CI&style=flat-square)](https://github.com/eneshalat/Hi3Helper.Plugin.PGR/actions/workflows/build.yml)
![Collapse API](https://img.shields.io/badge/Collapse%20Plugin%20API-0.1.7.0-blue?style=flat-square)
![.NET 11 NativeAOT](https://img.shields.io/badge/.NET%2011-NativeAOT-512BD4?style=flat-square)
![Platform](https://img.shields.io/badge/Platform-Windows%20x64-0078D6?style=flat-square)
[![License: MIT](https://img.shields.io/badge/License-MIT-green.svg?style=flat-square)](LICENSE)

[Quick Start](#quick-start) • [Supported Regions](#supported-regions) • [Configuration](#configuration--token-overrides) • [Architecture](#architecture-overview) • [Documentation](#documentation) • [Build & Package](#build-test--package)

<br />

<img src="https://zspms-alicdn-gamestarter.kurogame.net/launcher/clientUpload/pwzxiysqkrm93ow6h4.webp" alt="Punishing: Gray Raven Banner" width="780" />

</div>

---

**Hi3Helper.Plugin.PGR** (`v0.1.0.0`) integrates **Punishing: Gray Raven** into Collapse Launcher with full Kuro discovery, resumable downloads, `HDiff` / `krpdiff` delta patching, background preloading, hash-cached integrity repair, live launcher media/news/QR feeds, and ACE-safe process management — compiled with zero reflection to a standalone `win-x64` NativeAOT binary (`PGR.dll`).

> [!NOTE]
> Presets advertise `ReleaseChannel = OpenBeta` and target **Collapse Launcher `1.83.14+`** (via Plugin Standard `0.1.7.0` / `Hi3Helper.Plugin.Core` `0.1.7`). Built-in self-updates pull from [GitHub Releases](https://github.com/eneshalat/Hi3Helper.Plugin.PGR/releases/latest) over strict system TLS validation.

---

## Highlights

- **Resumable Kuro Downloader & Chunk Retry** — Supports `resource.json` syncs with `.pgrdl` range resume, `chunkInfos[]` per-chunk MD5 validation, per-read stall timeouts with transient retries, weighted `cdnList[]` failover, gzip magic-byte sniffing, Collapse speed throttling (`update4`), and per-file progress reporting (`update5`).
- **Delta Updates & Background Preloading** — Applies `HDiff13` (`.krdiff`), Kuro `HDiff19` (`.krpdiff` + `zstd`), and `.krzip` patches via `SharpHPatchZ` `3.1.0` with bounded section streams, `.pgrbak` atomic batch rollback, tagged resumable `.pgr_patch_tmp/` state, `.pgr_predownload/` staging, and automatic fallback to full CDN downloads on source mismatch.
- **Fast Verification & Safe Uninstall** — Parallel MD5 verification backed by `(relativePath, size, mtimeUtcTicks)` hash caching in `hash-cache-{ProfileName}.json`, O(1) install-state polling, and manifest-scoped uninstalls that never touch `%LOCALAPPDATA%Low\kurogame\PGR\`.
- **ACE-Safe Launch & Window Hook** — Launches `<installDir>\PGR.exe` directly (`update1`), ignores AntiCheatExpert helper processes (`ACE-Service64`, `ACE-Setup64`, `SGuard64`, `SGuardSvc64`, `AntiCheatExpert*`), tracks ACE startup handoff, and applies a style-only resizable frame (`WS_THICKFRAME | WS_MAXIMIZEBOX`) via `update3`.
- **Live Launcher Media, News & Social QR** — Pulls official animated/static backgrounds, slogan overlays, event/notice/news feeds, carousels, and Kuro social icons + QR codes with regional fallbacks.
- **Zero-Recompile Token Overrides (`update6`)** — Override rotated Kuro tokens, App IDs, discovery hosts, custom launch arguments, and self-update mirrors from Collapse Game Settings or `pgr-plugin-settings.json`.

---

## Supported Regions

| Profile Name | Region | Game ID | Default App ID | Primary Discovery Host | Language |
| --- | --- | --- | --- | --- | --- |
| `PgrGlobal` | Global | `G143` | `50015` | `https://prod-alicdn-gamestarter.kurogame.com` | `en` |
| `PgrCn` | CN Official | `G148` | `10012` | `https://prod-cn-alicdn-gamestarter.kurogame.com` | `zh-Hans` |

> Want to add **JP**, **KR**, **TW**, or **CN Bilibili**? Regions are table-driven in [PgrRegionDefinition.cs](Hi3Helper.Plugin.PGR/Management/PresetConfig/PgrRegionDefinition.cs) — see [Supported Regions & Adding Presets](docs/hi3helper.pgr/regions.md).

---

## Quick Start

1. Download the latest archive from **[GitHub Releases](https://github.com/eneshalat/Hi3Helper.Plugin.PGR/releases/latest)** (or build locally into `./dist`):
   - **Collapse Launcher `1.83.14+` (including `<= 1.84.8`):** `PGR_<version>_sideload.zip` (standard Deflate zip with `manifest.json`, `PGR.dll`, `PGR.pdb`, and `Hi3Helper.Plugin.Core.pdb`).
   - **Collapse Launcher `1.84.10+` / CDN Hosting:** `PGR_<version>_API-0.1.7.0_<date>.zip` (`.zstd`-compressed package produced by `PluginPackerAndIndexer` v1.3 and verified with `.NET 11`).
2. Open **Collapse Launcher** → **Settings** → **Open Plugin Management Menu**.
3. Import the `.zip` package and restart Collapse Launcher if prompted.
4. Select **Punishing: Gray Raven** (**Global** or **CN Official**).

Existing installations are detected automatically via Windows Registry (`HKCU`/`HKLM`) and common game directories (`PGR.exe` + `PGR_Data/`), resolving local versions across `launcherDownloadConfig.json` → `version.json` → `PGR_Data/globalgamemanagers`. See [Installation & Game Lifecycle](docs/hi3helper.pgr/installation.md).

---

## Configuration & Token Overrides

Kuro periodically rotates `{appId}_{token}` in discovery URLs. If an endpoint returns HTTP `403` / `404`, update overrides in Collapse's **Game Settings** page (`update6`) without rebuilding:

- `launch.custom_arguments` — Extra CLI flags appended when starting `PGR.exe` (e.g., `-popupwindow -screen-fullscreen 0`)
- `api.token_override` — Kuro launcher API token override
- `api.app_id_override` — Kuro launcher application ID override
- `api.discovery_url_override` — Custom `http` / `https` discovery host URL

<details>
<summary>Editing <code>pgr-plugin-settings.json</code> directly (next to <code>PGR.dll</code>)</summary>

```json
{
  "presets": {
    "PgrGlobal": {
      "customLaunchArguments": "-popupwindow",
      "tokenOverride": "<new-token>",
      "appIdOverride": "50015",
      "discoveryUrlOverride": "https://prod-alicdn-gamestarter.kurogame.com",
      "selfUpdateCdnOverride": null
    }
  }
}
```

See [Configuration & Token Overrides](docs/hi3helper.pgr/configuration.md) for all fields and cache invalidation behavior.

</details>

---

## Architecture Overview

```mermaid
flowchart LR
    Collapse["Collapse Launcher (v1.83.14+)"] -->|TryGetApiExport + COM| Exports["Exports & PgrPlugin (API 0.1.7.0)"]
    Exports --> Preset["PgrPresetConfigBase (Global / CN)"]
    Preset --> Api["KuroApiClient (Strict TLS + Gzip)"]
    Api --> Discovery["Discovery & Media/News/QR"]
    Api --> CDN["Weighted cdnList[] Failover"]
    Preset --> Installer["PgrGameInstaller"]
    CDN --> Installer
    Installer --> Download["Resumable Chunked Sync (.pgrdl)"]
    Installer --> Patch["SharpHPatchZ 3.1.0 (HDiff13 / HDiff19 / .krzip)"]
    Installer --> Preload["Preload Staging (.pgr_predownload)"]
    Exports --> Launch["PgrProcessTracker & WindowHook (ACE-safe)"]
```

<details>
<summary>Repository layout</summary>

```text
Hi3Helper.Plugin.PGR/
├── docs/hi3helper.pgr/                 # Product guides, architecture, and developer reference
├── Hi3Helper.Plugin.PGR/               # .NET 11 NativeAOT plugin (AssemblyName=PGR)
│   ├── Exports*.cs                     # Core V1 + update1..update7 ABI entrypoints
│   ├── Plugin.cs                       # IPlugin implementation & preset registry
│   ├── PgrPluginSelfUpdate.cs          # GitHub Releases self-updater
│   ├── Management/                     # KuroApiClient, PgrGameManager, PgrGameInstaller*, Settings
│   └── Utils/                          # HPatchZNative, PgrProcessTracker, SafePathValidator, PgrLog
├── Hi3Helper.Plugin.PGR.Tests/         # 191 loopback-HTTP & NativeAOT xUnit tests
├── scripts/package-plugin.ps1          # Publish, Indexer, .zstd repack & sideload bundler
└── .github/workflows/build.yml         # Windows CI test, AOT publish & artifact upload
```

</details>

---

## Build, Test & Package

Prerequisites: **.NET 11 SDK** (`11.0.100+`), **Desktop Development with C++** (MSVC linker for NativeAOT), and Git.

```powershell
# Run the full unit & integration test suite (191 tests)
dotnet test Hi3Helper.Plugin.PGR.sln -c Release

# Publish NativeAOT PGR.dll (win-x64, zero IL2*/IL3* warnings)
dotnet publish Hi3Helper.Plugin.PGR/Hi3Helper.Plugin.PGR.csproj -c Release -r win-x64 /p:PublishProfile=ReleasePublish-O1 -o ./publish/Release

# Verify real NativeAOT PE exports and COM JSON round-trip against ./publish/Release/PGR.dll
$env:PGR_REQUIRE_AOT_DLL = "1"
dotnet test Hi3Helper.Plugin.PGR.sln -c Release --no-build --filter FullyQualifiedName~NativeAotExportVerificationTests

# Publish + index + verify/repack .zstd + bundle sideload & CDN packages into ./dist
powershell -ExecutionPolicy Bypass -File ./scripts/package-plugin.ps1
```

---

## Documentation

Full product and developer guides live in [`docs/hi3helper.pgr/`](docs/hi3helper.pgr/README.md):

| Document | Description |
| --- | --- |
| [Overview](docs/hi3helper.pgr/README.md) | Capabilities summary, Collapse compatibility matrix, and guide index |
| [Installation & Game Lifecycle](docs/hi3helper.pgr/installation.md) | Sideloading, auto-detection, version fallback chain, partial installs, and safe uninstall |
| [Configuration & Token Overrides](docs/hi3helper.pgr/configuration.md) | `update6` settings UI, `pgr-plugin-settings.json` reference, and hash cache files |
| [Supported Regions & Adding Presets](docs/hi3helper.pgr/regions.md) | Built-in `PgrGlobal` / `PgrCn` specs and adding JP / KR / TW / Bilibili regions |
| [Architecture & Wire Protocol](docs/hi3helper.pgr/architecture.md) | NativeAOT `update1`–`update7` exports, Kuro API protocol, patching, and security model |
| [Development, Testing & Packaging](docs/hi3helper.pgr/development.md) | Toolchain setup, 191-test verification, NativeAOT publishing, `package-plugin.ps1`, and CI |

---

## Scope & Roadmap

- **Discord Rich Presence (`update2`):** Export contract is wired (`Exports.DiscordPresence.cs`) and returns `false` / `presenceId = 0` until official Collapse Discord Application IDs are assigned.
- **Additional Regions:** JP, KR, TW, and CN Bilibili can be enabled via `PgrRegionDefinition` + thin preset wrappers.

---

## Acknowledgements & Disclaimer

- Built for **[Collapse Launcher](https://github.com/CollapseLauncher/Collapse)** on `Hi3Helper.Plugin.Core` `0.1.7`.
- Delta patching powered by [`SharpHPatchZ`](https://www.nuget.org/packages/SharpHPatchZ) (`3.1.0`).
- *Punishing: Gray Raven* (*战双帕弥什*) and all related assets and trademarks belong to **Kuro Games**. This repository is an unofficial community plugin not affiliated with or endorsed by Kuro Games.

## License

Licensed under the [MIT License](LICENSE).
