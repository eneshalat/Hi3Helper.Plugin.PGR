# Development, Testing & Packaging

## Prerequisites

- **.NET 11 SDK** (`11.0.100` or newer, `net11.0`, `LangVersion=preview`, `runtime-async=on`)
- **Visual Studio / Build Tools with Desktop Development with C++** (MSVC linker for `win-x64` NativeAOT compilation)
- **Git** (and `PowerShell` / `dotnet fsi` for packaging)

## Repository Layout

```text
Hi3Helper.Plugin.PGR/
├── Hi3Helper.Plugin.PGR/              # Core NativeAOT plugin assembly (AssemblyName=PGR)
│   ├── Exports*.cs                    # SharedStaticV1Ext<Exports> Core V1 + update1..update7 entrypoints
│   ├── Plugin.cs / PgrPluginSelfUpdate.cs
│   ├── Management/
│   │   ├── Api/                       # KuroApiClient, source-gen DTOs, PgrJsonContext, Media & News
│   │   ├── PresetConfig/              # PgrRegionDefinition, PgrPresetConfigBase, Global & CN presets
│   │   ├── Settings/                  # PgrPluginSettingsStore & update6 PgrGameSettings UI
│   │   ├── PgrGameManager.cs          # Install/registry probing, config, version state
│   │   ├── PgrGameInstaller*.cs       # Install, chunked/resumed download, patch, preload, verify
│   │   └── PgrFileHashCache.cs
│   └── Utils/                         # HPatchZNative, PgrProcessTracker, SafePathValidator, PgrLog, assets
├── Hi3Helper.Plugin.PGR.Tests/        # xUnit loopback-HTTP & NativeAOT integration tests (191 tests)
├── scripts/package-plugin.ps1         # NativeAOT publish + Indexer + zstd repack + sideload zip
└── .github/workflows/build.yml        # GitHub Actions CI pipeline
```

## Build & Test Commands

Run all commands from the repository root in PowerShell:

```powershell
# 1. Run the full xUnit suite (191 tests)
dotnet test Hi3Helper.Plugin.PGR.sln -c Release

# 2. Publish NativeAOT PGR.dll (win-x64, zero IL2*/IL3* trimming/AOT warnings)
dotnet publish Hi3Helper.Plugin.PGR/Hi3Helper.Plugin.PGR.csproj -c Release -r win-x64 /p:PublishProfile=ReleasePublish-O1 -o ./publish/Release

# 3. Verify real NativeAOT PE exports (TryGetApiExport, update1..update7, COM JSON round-trip)
$env:PGR_REQUIRE_AOT_DLL = "1"
dotnet test Hi3Helper.Plugin.PGR.sln -c Release --no-build --filter FullyQualifiedName~NativeAotExportVerificationTests
```

### About `NativeAotExportVerificationTests`

When `PGR_REQUIRE_AOT_DLL=1` is set (and `./publish/Release/PGR.dll` exists), [NativeAotExportVerificationTests.cs](../../Hi3Helper.Plugin.PGR.Tests/NativeAotExportVerificationTests.cs) loads the compiled native DLL via `NativeLibrary.Load`, resolves `TryGetApiExport` and all 23 Core V1 + extension exports, invokes `GetPluginStandardVersion` (`0.1.7.0`), `GetPluginVersion` (`0.2.0.0`), `GetPlugin`, and `FreePlugin`, and executes a live COM `IGameManager.SaveConfig()` / `LoadConfig()` source-generated JSON round-trip.

## Packaging (`scripts/package-plugin.ps1`)

```powershell
powershell -ExecutionPolicy Bypass -File ./scripts/package-plugin.ps1 -PublishProfile ReleasePublish-O1 -OutputDir ./dist
```

The packaging script performs four steps:

1. Publishes `PGR.dll` with `ReleasePublish-O1` into `./publish/Release`.
2. Resolves `PluginPackerAndIndexer` (`tools/Indexer.exe`, `tools/indexer-bin/Indexer.exe`, GitHub release `1.3`, or fallback source build) and runs it to emit `manifest.json` and `PGR_<version>_API-0.1.7.0_<date>.zip`.
3. **Auto-repacks `.zstd` entries via `.NET 11` `ZstandardStream`:** `PluginPackerAndIndexer` v1.3 calls `ZstandardStream.Flush()` rather than `Dispose()`, which omits the end-of-frame trailer. `package-plugin.ps1` checks every `.zstd` entry with `dotnet fsi` and repacks/verifies them automatically if needed.
4. Builds `PGR_<version>_sideload.zip` (standard Deflate archive containing `manifest.json` + all manifest assets) for Collapse `1.83.14+` and copies all outputs into `./dist`.

## Continuous Integration (`.github/workflows/build.yml`)

Triggered on pushes to `main` and `feat/**`, PRs into `main`, and manual dispatch on `windows-latest` with `.NET 11.0.x`:

1. `dotnet test Hi3Helper.Plugin.PGR.sln -c Release`
2. `dotnet publish` (`ReleasePublish-O1`, `win-x64`)
3. `NativeAotExportVerificationTests` with `PGR_REQUIRE_AOT_DLL=1`
4. `./scripts/package-plugin.ps1 -PublishProfile ReleasePublish-O1 -OutputDir ./dist`
5. Uploads `dist/PGR.dll`, `dist/manifest.json`, `dist/*.pdb`, and `dist/*.zip` as `pgr-plugin-win-x64`.
