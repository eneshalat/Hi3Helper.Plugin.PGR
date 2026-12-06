# Installation & Game Lifecycle

## Sideloading into Collapse Launcher (`1.83.14+`)

1. Download the latest packaged release from [GitHub Releases](https://github.com/eneshalat/Hi3Helper.Plugin.PGR/releases/latest) or build locally into `./dist` (see [Development & Packaging](development.md)):
   - **Collapse Launcher `1.83.14+` (including `<= 1.84.8`):** Use `PGR_<version>_sideload.zip` (standard Deflate zip containing `manifest.json`, `PGR.dll`, `PGR.pdb`, and `Hi3Helper.Plugin.Core.pdb`), or extract `manifest.json` and all asset files together into one directory.
   - **Collapse Launcher `1.84.10+` & CDN Indexing:** Use `PGR_<version>_API-0.1.7.0_<date>.zip` (`.zstd`-compressed package produced by `PluginPackerAndIndexer` v1.3 and repacked/verified with `.NET 11`).
2. Open **Collapse Launcher** (`1.83.14` or newer).
3. Navigate to **Settings → Open Plugin Management Menu**.
4. Import/sideload the `.zip` package and restart Collapse Launcher if prompted.
5. Select **Punishing: Gray Raven** (**Global** or **CN Official**) from the game selector.

## Self-Update Behavior

`PgrPluginSelfUpdate` checks `https://github.com/eneshalat/Hi3Helper.Plugin.PGR/releases/latest/download/` by default (prepended with any valid `http`/`https` `selfUpdateCdnOverride` configured in [Configuration](configuration.md)). Certificate validation uses standard system TLS verification — untrusted or self-signed certificates are rejected.

## Existing Install Auto-Detection

When locating an existing Punishing: Gray Raven installation, `PgrGameManager` searches in order:

1. Configured `CurrentGameInstallPath` (if `PGR.exe` + `PGR_Data/` exist and the install is complete).
2. Windows Registry (`HKCU` and `HKLM`, both 64-bit and 32-bit views):
   - `Software\Microsoft\Windows\CurrentVersion\Uninstall` subkeys matching `"Punishing"`, `"PGR"`, `"战双"`, `"KRInstall"`, or `"kurogame"`.
   - Direct vendor keys: `Software\kurogame\PGR`, `Software\KuroGame\Punishing Gray Raven`, and `Software\KRInstall` (`InstallPath`, `InstallLocation`, `GamePath`, `Path`, `ExePath`).
3. Common folders on fixed, ready drives (`Punishing Gray Raven`, `Games\Punishing Gray Raven`, `Kuro Game\Punishing Gray Raven`, `PGR`, `战双帕弥什`, and `Program Files` / `Program Files (x86)` variants).

## Version Detection & Incomplete-Install Handling

`UnityVersionReader` resolves the installed game version using a three-stage fallback chain:

1. `launcherDownloadConfig.json` (`version` property written by Kuro Launcher or `PgrGameManager.SaveConfig()`).
2. `version.json` (`package_version`, supporting both standard JSON and Kuro's unquoted `{package_version:4.9.1}` format).
3. `PGR_Data/globalgamemanagers` binary `PlayerSettings` `bundleVersion` lookup bounded near Kuro/PGR string markers (filtering out Unity engine versions `>= 2017`).

To prevent interrupted fresh installs from falsely appearing installed:

- While a fresh install is in progress, `.pgr_installing` is created inside the target folder and removed only after `launcherDownloadConfig.json` is written with `"state": "finish"`.
- Checking `IsInstalled` uses an O(1) marker check (`.pgr_installing` and `launcherDownloadConfig.json` state) so UI polling never triggers recursive directory walks on large imported installs.
- `LoadConfig()` and directory probing (`IsValidInstallDirectory`) additionally scan for stray `.pgrdl` partial files outside `.pgr_predownload/` and `.pgr_patch_tmp/` so legacy partial downloads are still caught.

## Verification, Repair & Safe Uninstall

- **Verify & Repair:** Checks expected file sizes and MD5 hashes in parallel against `resource.json`, trusting `(relativePath, size, lastWriteTimeUtcTicks)` cache hits in `hash-cache-{ProfileName}.json`. Repairs re-fetch only missing or corrupted files and prune stale tracked files inside the install directory.
- **Uninstall Scope:** Removes only files tracked in the hash cache, `resource.json` entries, known game root binaries/folders (`PGR.exe`, `PGR_Data`, `AntiCheatExpert`, `.pgr_predownload`, `.pgr_patch_tmp`), and `hash-cache-{ProfileName}.json`. User save/config data under `%LOCALAPPDATA%Low\kurogame\PGR\` and unrelated user files in the folder are never deleted.
