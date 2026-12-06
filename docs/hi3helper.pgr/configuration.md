# Configuration & Token Overrides

Kuro Games periodically rotates the `appId` / `token` path segment used in discovery URLs (`launcher/game/{gameId}/{appId}_{token}/index.json`). If a built-in token expires or returns HTTP `403`/`404`, `KuroApiClient` surfaces a `KuroTokenInvalidException` telling you which keys to update without needing to recompile the plugin.

## Option 1: Collapse Game Settings UI (`update6`)

Open the **Game Settings** panel in Collapse Launcher for **Punishing: Gray Raven** (`Global` or `CN Official`):

| Setting Key | Section | Label | Description |
| --- | --- | --- | --- |
| `launch.custom_arguments` | Launch | Custom Launch Arguments | Extra command-line flags appended after Collapse arguments when starting `PGR.exe` (placeholder example: `-popupwindow -screen-fullscreen 0`). |
| `api.token_override` | Kuro API Override | Launcher Token Override | Replaces the region's built-in Kuro launcher token (`DefaultToken`). |
| `api.app_id_override` | Kuro API Override | Launcher App ID Override | Replaces the region's built-in Kuro application ID (`DefaultAppId`). |
| `api.discovery_url_override` | Kuro API Override | Discovery Host Override | Absolute `http`/`https` base URL overriding the built-in discovery host list. |

Clicking **Apply** persists settings atomically to `pgr-plugin-settings.json` and immediately invalidates cached API responses (`PgrGameManager`, `PgrLauncherApiMedia`, `PgrLauncherApiNews`, and `PgrGameInstaller` manifest cache).

## Option 2: Editing `pgr-plugin-settings.json` Directly

Plugin settings are stored alongside `PGR.dll` (`SharedStaticV1Ext.CurrentPluginDirectory`) in `pgr-plugin-settings.json`. Entries under `"presets"` are keyed case-insensitively by each region's `ProfileName` (`PgrGlobal` or `PgrCn`):

```json
{
  "presets": {
    "PgrGlobal": {
      "customLaunchArguments": "-popupwindow",
      "tokenOverride": "<new-token>",
      "appIdOverride": "50015",
      "discoveryUrlOverride": "https://prod-alicdn-gamestarter.kurogame.com",
      "selfUpdateCdnOverride": null
    },
    "PgrCn": {
      "customLaunchArguments": null,
      "tokenOverride": null,
      "appIdOverride": null,
      "discoveryUrlOverride": null,
      "selfUpdateCdnOverride": null
    }
  }
}
```

### JSON Field Reference

| Field | Type | Default / Behavior |
| --- | --- | --- |
| `customLaunchArguments` | `string?` | Appended to Collapse's `startArgument` before launching `PGR.exe`. |
| `tokenOverride` | `string?` | Overrides `DefaultToken` for game index, launcher index, background, news, and social API requests. |
| `appIdOverride` | `string?` | Overrides `DefaultAppId` in API URLs and `launcherDownloadConfig.json` (`SaveConfig`). |
| `discoveryUrlOverride` | `string?` | Single `http`/`https` discovery host URL replacing `DiscoveryHosts`; validated before saving in UI (`update6`). |
| `selfUpdateCdnOverride` | `string?` | Prepended before GitHub Releases (`https://github.com/eneshalat/Hi3Helper.Plugin.PGR/releases/latest/download/`) when checking for plugin updates. Validated as absolute `http`/`https` URI; preserved across UI `Apply()` calls. |

## Related Runtime Files (`CurrentPluginDirectory`)

- `pgr-plugin-settings.json` — User preset overrides (written atomically via temp file + `Flush(flushToDisk: true)` + `File.Move`).
- `hash-cache-PgrGlobal.json` / `hash-cache-PgrCn.json` — Persisted file verification cache storing `(size, lastWriteTimeUtcTicks, md5)` per normalized relative path to skip redundant disk hashing on subsequent installs/repairs.
