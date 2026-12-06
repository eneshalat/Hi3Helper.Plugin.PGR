# Supported Regions & Adding Presets

Region metadata is defined declaratively in [PgrRegionDefinition.cs](../../Hi3Helper.Plugin.PGR/Management/PresetConfig/PgrRegionDefinition.cs).

## Built-In Regions

| Profile Name | Region | Game ID | Default App ID | Primary Discovery Host | Fallback Discovery Host | Language |
| --- | --- | --- | --- | --- | --- | --- |
| `PgrGlobal` | Global | `G143` | `50015` | `https://prod-alicdn-gamestarter.kurogame.com` | `https://prod-volcdn-gamestarter.kurogame.net` | `en` |
| `PgrCn` | CN Official | `G148` | `10012` | `https://prod-cn-alicdn-gamestarter.kurogame.com` | `https://prod-volcdn-gamestarter.kurogame.xyz` | `zh-Hans` |

### Preset Details

- **`PgrGlobal` (`Punishing: Gray Raven (Global)`):**
  - Default game directory name: `Punishing Gray Raven`
  - Supported languages advertised to Collapse: `English`, `Japanese`, `Chinese`, `Korean`
  - Fallback social links: Official Website, X / Twitter, YouTube, Discord (live icons/QR links are fetched dynamically when available via Kuro social API)
- **`PgrCn` (`战双帕弥什 (官服)`):**
  - Default game directory name: `Punishing Gray Raven`
  - Supported languages advertised to Collapse: `Chinese`
  - Fallback social links: 官方网站, Bilibili, 微博

All presets expose `ReleaseChannel => GameReleaseChannel.OpenBeta`, `GameExecutableName => "PGR.exe"`, and save/log location `%LOCALAPPDATA%Low\kurogame\PGR` (`Player.log`).

## Adding Additional Regions (JP / KR / TW / CN Bilibili)

To add a new server preset without duplicating downloader, patcher, or API logic:

1. **Define the region entry** in [PgrRegionDefinition.cs](../../Hi3Helper.Plugin.PGR/Management/PresetConfig/PgrRegionDefinition.cs):
   - Add a new `public static PgrRegionDefinition` property specifying `ProfileName`, `GameId`, `DefaultAppId`, `DefaultToken`, `DiscoveryHosts`, `Language`, `ZoneName`, `ZoneFullName`, `ZoneDescription`, `ZoneHomePageUrl`, `LauncherGameDirectoryName`, `SupportedLanguages`, and `SocialLinks`.
   - Include the new entry in `PgrRegionDefinition.AllRegions` so `PgrPluginSelfUpdate` also picks up any per-region `selfUpdateCdnOverride`.
2. **Create a thin preset COM wrapper** inheriting `PgrPresetConfigBase` in `Hi3Helper.Plugin.PGR/Management/PresetConfig/` (matching [PgrGlobalPresetConfig.cs](../../Hi3Helper.Plugin.PGR/Management/PresetConfig/PgrGlobalPresetConfig.cs) / [PgrCnPresetConfig.cs](../../Hi3Helper.Plugin.PGR/Management/PresetConfig/PgrCnPresetConfig.cs)) annotated with `[GeneratedComClass]`.
3. **Register the preset** in `PgrPlugin`'s `_presets` array in [Plugin.cs](../../Hi3Helper.Plugin.PGR/Plugin.cs).
4. **Add verification coverage** in `Hi3Helper.Plugin.PGR.Tests` confirming preset count, profile names, and `SupportedLanguages`.
