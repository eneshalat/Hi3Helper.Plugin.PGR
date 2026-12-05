# Hi3Helper.Plugin.PGR

A Collapse Launcher plugin (`v0.1.0.0`, Plugin Standard `0.1.7.0`) for **Punishing: Gray Raven** (*战双帕弥什*), built on `Hi3Helper.Plugin.Core` (`0.1.7`) with `.NET 11` NativeAOT (`win-x64`).

## Supported Regions

| Profile Name | Region | Game ID | Default App ID | Primary Discovery Host | Language |
| --- | --- | --- | --- | --- | --- |
| `PgrGlobal` | Global | `G143` | `50015` | `https://prod-alicdn-gamestarter.kurogame.com` | `en` |
| `PgrCn` | CN Official | `G148` | `10012` | `https://prod-cn-alicdn-gamestarter.kurogame.com` | `zh-Hans` |

### Adding Additional Regions (JP / KR / TW)

Regions are defined declaratively in [PgrRegionDefinition.cs](Hi3Helper.Plugin.PGR/Management/PresetConfig/PgrRegionDefinition.cs). To add a new server (for example JP, KR, or TW):

1. Add a new `PgrRegionDefinition` static property with the region's `ProfileName`, `GameId`, `DefaultAppId`, `DefaultToken`, `DiscoveryHosts`, `Language`, and metadata, and register it in `PgrRegionDefinition.AllRegions`.
2. Add a thin `[GeneratedComClass]` preset class inheriting `PgrPresetConfigBase` (following `PgrGlobalPresetConfig` / `PgrCnPresetConfig`).
3. Register the new preset instance in `PgrPlugin`'s `_presets` array in [Plugin.cs](Hi3Helper.Plugin.PGR/Plugin.cs).

## Sideloading in Collapse Launcher (`1.83.14+`)

1. Build or download the packaged release from `./dist`:
   - **Collapse Launcher `1.83.14+` (including `<= 1.84.8`):** use `PGR_<version>_sideload.zip` (standard Deflate zip containing `manifest.json`, `PGR.dll`, `PGR.pdb`, and `Hi3Helper.Plugin.Core.pdb`), or extract `manifest.json` and all asset files together into a folder.
   - **Collapse Launcher `1.84.10+` & CDN indexing:** `PGR_<version>_API-0.1.7.0_<date>.zip` (`.zstd`-compressed package produced by `PluginPackerAndIndexer` v1.3) is also supported.
2. Open **Collapse Launcher** (`1.83.14` or newer).
3. Go to **Settings → Open Plugin Management Menu**.
4. Import/sideload `PGR_<version>_sideload.zip` (or `PGR_<version>_API-0.1.7.0_<date>.zip` on `1.84.10+`) and restart Collapse Launcher if prompted.
5. Select **Punishing: Gray Raven** (`Global` or `CN Official`) from the game selector.

## Overriding Rotated Kuro Launcher Tokens & Endpoints

Kuro Games periodically rotates the launcher `appId` / `token` path segment (`launcher/game/{gameId}/{appId}_{token}/index.json`). If a built-in token stops working (HTTP `403`/`404` from discovery), you can override it without recompiling:

### Option 1: Collapse Game Settings UI (`update6`)

In Collapse Launcher's plugin game settings page for your region:

- **`launch.custom_arguments`** — Additional command-line arguments appended when launching `PGR.exe`.
- **`api.token_override`** — Override for the Kuro launcher API token.
- **`api.app_id_override`** — Override for the Kuro launcher App ID.
- **`api.discovery_url_override`** — Custom `http`/`https` base URL for Kuro discovery index endpoints.

Applying settings writes to `pgr-plugin-settings.json` and immediately invalidates cached API responses.

### Option 2: Editing `pgr-plugin-settings.json` Directly

Settings are stored next to `PGR.dll` in `pgr-plugin-settings.json` (per-region keys match `ProfileName`, e.g. `PgrGlobal` and `PgrCn`):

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

## Local Build, Test, Publish & Package

Prerequisites: **.NET 11 SDK** (`11.0.100+`), **Desktop Development with C++** (MSVC linker for NativeAOT), and Git.

```powershell
# Run the full unit & integration test suite
dotnet test Hi3Helper.Plugin.PGR.sln -c Release

# Publish NativeAOT PGR.dll (win-x64, zero IL2*/IL3* warnings)
dotnet publish Hi3Helper.Plugin.PGR/Hi3Helper.Plugin.PGR.csproj -c Release -r win-x64 /p:PublishProfile=ReleasePublish-O1 -o ./publish/Release

# Verify NativeAOT PE exports and ABI entrypoints against ./publish/Release/PGR.dll
$env:PGR_REQUIRE_AOT_DLL = "1"
dotnet test Hi3Helper.Plugin.PGR.sln -c Release --filter FullyQualifiedName~NativeAotExportVerificationTests

# Publish + index + package manifest.json, all assets, PGR_<version>_sideload.zip, and Indexer .zstd .zip into ./dist
powershell -ExecutionPolicy Bypass -File ./scripts/package-plugin.ps1
```
