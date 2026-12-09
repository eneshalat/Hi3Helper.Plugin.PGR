# Configuration, Display Settings & Token Overrides

Punishing: Gray Raven plugin settings control display/window preferences, launch flags, and Kuro API overrides per region (`PgrGlobal` and `PgrCn`).

Kuro Games also periodically rotates the `appId` / `token` path segment used in discovery URLs (`launcher/game/{gameId}/{appId}_{token}/index.json`). If a built-in token expires or returns HTTP `403`/`404`, `KuroApiClient` surfaces a `KuroTokenInvalidException` telling you which keys to update without needing to recompile the plugin.

## Option 1: Collapse Game Settings UI (`update6`)

Open the **Game Settings** panel in Collapse Launcher for **Punishing: Gray Raven** (`Global` or `CN Official`):

| Setting Key | Section | UI Type (`update6`) | Label | Values / Behavior |
| --- | --- | --- | --- | --- |
| `display.mode` | Display & Window | `Choice` | Display Mode | `follow_game` ("Follow Game"), `borderless` ("Borderless Fullscreen"), `exclusive_fullscreen` ("Exclusive Fullscreen"), `windowed` ("Windowed"). Synced to PlayerPrefs and Unity launch flags unless set to `follow_game`. |
| `display.resolution_preset` | Display & Window | `Choice` | Resolution Preset | `follow_game` ("Follow Game"), `3840x2160`, `2560x1440`, `2560x1080`, `1920x1080`, `1680x1050`, `1600x900`, `1280x720`, `1024x768`, `800x600`, or `custom` ("Custom (use Width / Height below)"). |
| `display.custom_width` | Display & Window | `Number` | Custom Width | Integer `640`–`3840` (step `1`, default `1920`). Applied when `display.resolution_preset` is `custom`. |
| `display.custom_height` | Display & Window | `Number` | Custom Height | Integer `480`–`2160` (step `1`, default `1080`). Applied when `display.resolution_preset` is `custom`. |
| `display.vsync` | Display & Window | `Choice` | VSync | `follow_game` ("Follow Game"), `on` ("On"), `off` ("Off"). |
| `display.fps_limit` | Display & Window | `Choice` | FPS Limit | `follow_game` ("Follow Game"), `0` ("30 FPS"), `1` ("45 FPS"), `2` ("60 FPS"), `3` ("90 FPS"), `4` ("120 FPS"), or `raw:<n>` when a non-negative custom index exists in PlayerPrefs. |
| `display.monitor` | Display & Window | `Choice` | Target Monitor | `follow_game` ("Follow Game"), `0` ("Monitor 1 (Primary)"), `1` ("Monitor 2"), `2` ("Monitor 3"), `3` ("Monitor 4"), or `raw:<n>` when a higher zero-based monitor index exists in PlayerPrefs. |
| `launch.custom_arguments` | Launch | `Text` | Custom Launch Arguments | Extra command-line flags appended when starting `PGR.exe` (placeholder example: `-popupwindow -screen-fullscreen 0`). |
| `api.token_override` | Kuro API Override | `Text` | Launcher Token Override | Replaces the region's built-in Kuro launcher token (`DefaultToken`). |
| `api.app_id_override` | Kuro API Override | `Text` | Launcher App ID Override | Replaces the region's built-in Kuro application ID (`DefaultAppId`). |
| `api.discovery_url_override` | Kuro API Override | `Text` | Discovery Host Override | Absolute `http`/`https` base URL overriding the built-in discovery host list. |

Clicking **Apply** persists settings atomically to `pgr-plugin-settings.json`, syncs non-`follow_game` display values to Unity PlayerPrefs in the Windows registry, and immediately invalidates cached API responses (`PgrGameManager`, `PgrLauncherApiMedia`, `PgrLauncherApiNews`, and `PgrGameInstaller` manifest cache).

### `"Follow Game"` Semantics & Hydration

- When a display setting is not locked in `pgr-plugin-settings.json`, opening the settings page (`CreatePage()`) hydrates its initial value from `HKCU\Software\kurogame\PGR` if present, or falls back to `"Follow Game"` (`follow_game`) when unset.
- Untouched live registry values are **not** locked into `pgr-plugin-settings.json` when you click **Apply**; only settings you explicitly modify are persisted.
- Setting an option back to `follow_game` and clicking **Apply** clears its override in `pgr-plugin-settings.json` (`null`), stops emitting CLI flags for that option, and leaves the existing registry PlayerPrefs values untouched.

### Windows PlayerPrefs Sync vs. Collapse Metadata

- **PlayerPrefs Target (`HKCU\Software\kurogame\PGR`):** `PgrWindowsPlayerPrefsStore` reads and writes Unity's `kurogame\PGR` PlayerPrefs subkey directly:
  - Display mode: `Screenmanager Fullscreen mode_h3630240806` (and `Screenmanager Fullscreen mode Default_h401710285`, `LastFullScreen_h577202448`, `LastFullScreenMode_h1799216915`, `LastNoFrame_h2103166099`).
  - Resolution: `Screenmanager Resolution Width_h182942802`, `Screenmanager Resolution Height_h2627697771` (plus `Default`, `Window`, `Screenmanager Resolution Use Native*`, `LastResolution_h1893709025`, and `LastScreen_h2228486371`).
  - VSync: `UseVSync_h265078935` (`1` = On, `0` = Off).
  - FPS limit: `___X_HIGH_FRAME_RATE___h351278316` and `___X_BIGWORLD_HIGH_FRAME_RATE___h4279863933`.
  - Target monitor: `UnitySelectMonitor_h17969598`.
- **Collapse Preset Metadata:** `PgrPresetConfigBase.GameVendorName` intentionally remains `"Kuro Games"` (with `GameRegistryKeyName = "PGR"` and `GameAppDataPath = %LocalAppData%Low\kurogame\PGR`) for Collapse launcher metadata compatibility, independent of the `HKCU\Software\kurogame\PGR` registry path used by `PGR.exe`.

### Running-Game `Apply()` Guard

Before writing either `pgr-plugin-settings.json` or `HKCU\Software\kurogame\PGR`, `Apply()` checks `PgrProcessTracker.IsAnyPgrProcessRunning()` (filtering out ACE anti-cheat helper processes). If any `PGR.exe` process is running, `Apply()` throws an `InvalidOperationException`, leaves both JSON and the registry untouched, and preserves your pending UI edits until the game exits.

### CLI Launch Argument Precedence

When starting `PGR.exe`, `PgrProcessTracker.BuildLaunchArguments` merges arguments with strict precedence:

1. **`launch.custom_arguments`** (highest priority)
2. **Display & Window overrides** from `pgr-plugin-settings.json`
3. **Collapse `startArgument`** (lowest priority)

Conflicting Unity flags are deduplicated per conflict group (case-insensitive, supporting both `-flag value` and `-flag=value`), while non-conflicting and quoted arguments are preserved:

- **Display mode group** (`-screen-fullscreen`, `-popupwindow`, `-window-mode`):
  - `borderless` emits `-screen-fullscreen 1 -popupwindow`
  - `exclusive_fullscreen` emits `-screen-fullscreen 1 -window-mode exclusive`
  - `windowed` emits `-screen-fullscreen 0`
- **Resolution group** (`-screen-width`, `-screen-height`): emits `-screen-width <W> -screen-height <H>` when both `resolutionWidth` and `resolutionHeight` are positive.
- **Monitor group** (`-monitor`): emits `-monitor <index>` when `monitorIndex >= 0`.

### `"Mostly works"` Caveats

- **Shared Windows Registry Across Regions:** `PgrGlobal` and `PgrCn` both read/write `HKCU\Software\kurogame\PGR` on Windows. Applying Display settings updates the shared PlayerPrefs keys seen by both clients, while JSON overrides in `pgr-plugin-settings.json` remain stored separately per preset.
- **Exit Overwrite Prevention:** Unity overwrites `Screenmanager` and related PlayerPrefs keys when `PGR.exe` exits, which is why `Apply()` is blocked while `PGR.exe` is running.
- **FPS Index Mapping (`0..4`):** PGR encodes frame-rate caps as indices `0..4` (`0` = 30 FPS, `1` = 45 FPS, `2` = 60 FPS, `3` = 90 FPS, `4` = 120 FPS). Any other non-negative registry value is surfaced and preserved as `raw:<n>`.
- **`XResolutionManager` Clamping:** PGR's `XResolutionManager` clamps game resolutions to `(640, 480)..(3840, 2160)` on startup, matching the plugin's `640..3840` width and `480..2160` height validation bounds.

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
      "selfUpdateCdnOverride": null,
      "displayMode": "borderless",
      "resolutionWidth": 1920,
      "resolutionHeight": 1080,
      "vSyncEnabled": false,
      "fpsLimitIndex": 4,
      "monitorIndex": 0
    },
    "PgrCn": {
      "customLaunchArguments": null,
      "tokenOverride": null,
      "appIdOverride": null,
      "discoveryUrlOverride": null,
      "selfUpdateCdnOverride": null,
      "displayMode": null,
      "resolutionWidth": null,
      "resolutionHeight": null,
      "vSyncEnabled": null,
      "fpsLimitIndex": null,
      "monitorIndex": null
    }
  }
}
```

### JSON Field Reference

| Field | Type | Default / Behavior |
| --- | --- | --- |
| `customLaunchArguments` | `string?` | Highest-precedence command-line flags appended when launching `PGR.exe` (`launch.custom_arguments`). |
| `tokenOverride` | `string?` | Overrides `DefaultToken` for game index, launcher index, background, news, and social API requests. |
| `appIdOverride` | `string?` | Overrides `DefaultAppId` in API URLs and `launcherDownloadConfig.json` (`SaveConfig`). |
| `discoveryUrlOverride` | `string?` | Single `http`/`https` discovery host URL replacing `DiscoveryHosts`; validated before saving in UI (`update6`). |
| `selfUpdateCdnOverride` | `string?` | Prepended before GitHub Releases (`https://github.com/eneshalat/Hi3Helper.Plugin.PGR/releases/latest/download/`) when checking for plugin updates. Validated as absolute `http`/`https` URI; preserved across UI `Apply()` calls. |
| `displayMode` | `string?` | `"borderless"`, `"exclusive_fullscreen"`, `"windowed"`, or `null` (`Follow Game`). |
| `resolutionWidth` | `int?` | Horizontal resolution override in pixels (`640`–`3840` via UI), or `null` (`Follow Game`). Paired with `resolutionHeight`. |
| `resolutionHeight` | `int?` | Vertical resolution override in pixels (`480`–`2160` via UI), or `null` (`Follow Game`). Paired with `resolutionWidth`. |
| `vSyncEnabled` | `bool?` | `true` (`on`), `false` (`off`), or `null` (`Follow Game`). |
| `fpsLimitIndex` | `int?` | Non-negative PGR FPS index (`0`–`4` for `30/45/60/90/120` FPS, or custom index via `raw:<n>`), or `null` (`Follow Game`). |
| `monitorIndex` | `int?` | Zero-based Unity monitor index (`0`–`3`, or custom index via `raw:<n>`), or `null` (`Follow Game`). |

## Related Runtime Files (`CurrentPluginDirectory`)

- `pgr-plugin-settings.json` — User preset overrides (written atomically via temp file + `Flush(flushToDisk: true)` + `File.Move`).
- `hash-cache-PgrGlobal.json` / `hash-cache-PgrCn.json` — Persisted file verification cache storing `(size, lastWriteTimeUtcTicks, md5)` per normalized relative path to skip redundant disk hashing on subsequent installs/repairs.
