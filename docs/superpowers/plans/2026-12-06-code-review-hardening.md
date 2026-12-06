# Code Review Hardening Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Fix all six code review findings and two duplication issues in `Hi3Helper.Plugin.PGR` while maintaining zero NativeAOT/trimming warnings and all 182+ passing xUnit tests.

**Architecture:** Extract `PgrLog` for safe warning logging and remove `.AllowUntrustedCert()` from HTTP clients; split O(1) quick install-marker checks from full `*.pgrdl` scanning; add per-chunk timeout/retries and clean `200 OK` fallback reset in `PgrGameInstaller.Download.cs`; tag `.pgr_patch_tmp` for resumable patch updates, lock `Patch.cs` progress state calls, and extract `RunWithSingleRetryPassAsync<TItem>`; pass `executableName` through `Exports.WindowHook.cs` to `PgrProcessTracker`.

**Tech Stack:** .NET 11 (`net11.0`, `win-x64` NativeAOT), `Hi3Helper.Plugin.Core` `0.1.7`, `SharpHPatchZ` `3.1.0`, xUnit.

**Spec:** `docs/superpowers/specs/2026-12-06-code-review-hardening-design.md`

## Global Constraints

- Target framework: `net11.0`, `win-x64`, `PublishAot=true`, `EnableTrimAnalyzer=true`, `JsonSerializerIsReflectionEnabledByDefault=false`, `AllowUnsafeBlocks=true`, zero AOT/trimming warnings.
- No new NuGet packages or third-party dependencies.
- Preserve all 182 existing xUnit tests unless explicitly extended; never silently swallow errors or add blanket `catch {}` blocks.
- Keep surgical diffs; do not touch unrelated lines or `HPatchZNative.cs` workarounds.

## Review Focus

- Untrusted self-signed TLS certificates rejected by both `PgrGameManager.CreateDefaultHttpClient()` and `PgrPluginSelfUpdate` (pinned in Task 1).
- `IsInstalled` never walks `PGR_Data` on property read yet `LoadConfig()` still detects legacy `*.pgrdl` and `.pgr_installing` / `state != finish` flips `IsInstalled` immediately (pinned in Task 2).
- Corrupt chunked `.pgrdl` followed by CDN `200 OK` (`RangeNotSupported`) truncates before whole-file fallback, and stalled chunk reads time out without false-tripping on outer user cancellation or speed throttling (pinned in Task 3).
- Cancelled patch update preserves `.pgr_patch_tmp` for resume, target/source patch change wipes stale `.pgr_patch_tmp`, and path-security failures always wipe `.pgr_patch_tmp` (pinned in Task 4).
- Custom `executableName` passed to `StartResizableWindowHookCoreAsync` / `PgrProcessTracker` still rejects ACE helper processes even when `processImagePath` is null (pinned in Task 5).

---

### Task 1: Shared `PgrLog` Helper & TLS Certificate Hardening

**Files:**
- Create: `Hi3Helper.Plugin.PGR/Utils/PgrLog.cs`
- Modify: `Hi3Helper.Plugin.PGR/PgrPluginSelfUpdate.cs:126-130`
- Modify: `Hi3Helper.Plugin.PGR/Management/PgrGameManager.cs:405-411,573,899-908`
- Modify: `Hi3Helper.Plugin.PGR/Exports.GameLaunch.cs:90,198,222,255,284,382-414`
- Modify: `Hi3Helper.Plugin.PGR/Management/PgrFileHashCache.cs:52,62,90,97,219-239`
- Modify: `Hi3Helper.Plugin.PGR/Management/PgrGameInstaller.cs:443,555,1102-1111`
- Modify: `Hi3Helper.Plugin.PGR/Management/PgrGameInstaller.Download.cs:377,532,724-733`
- Modify: `Hi3Helper.Plugin.PGR/Management/PgrGameInstaller.Patch.cs:85,197,218,315,319,375,409,590,943,1189`
- Modify: `Hi3Helper.Plugin.PGR/Management/Api/KuroApiClient.cs:512,558-567`
- Modify: `Hi3Helper.Plugin.PGR/Management/Settings/PgrPluginSettingsStore.cs:112,122,131,159-179`
- Test: `Hi3Helper.Plugin.PGR.Tests/SettingsAndExportsTests.cs`

**Interfaces:**
- Consumes: `Hi3Helper.Plugin.Core.SharedStatic.InstanceLogger`, `PluginHttpClientBuilder`
- Produces: `Hi3Helper.Plugin.PGR.Utils.PgrLog.Warn(string message, params object?[] args)` and `PgrLog.Warn(Exception exception, string message, params object?[] args)` (used across all plugin classes).

- [ ] **Step 1: Write the failing test**

In `Hi3Helper.Plugin.PGR.Tests/SettingsAndExportsTests.cs`, add `DefaultHttpClients_RejectUntrustedSelfSignedTlsCertificate`:
- Generate an ephemeral self-signed `X509Certificate2` with `RSA.Create(2048)` + `CertificateRequest("CN=127.0.0.1", ...)` (including SAN `127.0.0.1`), start a `TcpListener` on `IPAddress.Loopback:0` that accepts two sequential TLS connections and calls `SslStream.AuthenticateAsServerAsync(cert)`.
- Obtain `using HttpClient gameClient = PgrGameManager.CreateDefaultHttpClient();` and `using var selfUpdate = new TestableSelfUpdate(store); HttpClient updateClient = selfUpdate.GetUpdateHttpClientForTest();`.
- Issue `GET https://127.0.0.1:{port}/` with both clients and assert each throws `HttpRequestException` with `AuthenticationException` in its exception chain.

- [ ] **Step 2: Run test to verify it fails**

Run: `dotnet test Hi3Helper.Plugin.PGR.sln -c Release --filter "FullyQualifiedName~DefaultHttpClients_RejectUntrustedSelfSignedTlsCertificate"`
Expected: FAIL because `.AllowUntrustedCert()` currently accepts the self-signed certificate.

- [ ] **Step 3: Implement `PgrLog`, replace all 7 warning-logger duplicates, and remove `.AllowUntrustedCert()`**

- Create `Hi3Helper.Plugin.PGR/Utils/PgrLog.cs`:
  ```csharp
  internal static class PgrLog
  {
      public static void Warn(string message, params object?[] args)
      public static void Warn(Exception exception, string message, params object?[] args)
  }
  ```
  Both guard `SharedStatic.InstanceLogger?.LogWarning(...)` inside `catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException or NullReferenceException)`.
- Replace all local `TryLogWarning`, `LogWarning`, and `LogLaunchWarning` methods and call sites across the 9 listed source files with `PgrLog.Warn(...)`, removing unused `using Microsoft.Extensions.Logging;` directives where no longer needed.
- Remove `.AllowUntrustedCert()` from `PgrPluginSelfUpdate.CreateDefaultUpdateHttpClient()` and `PgrGameManager.CreateDefaultHttpClient()`.

- [ ] **Step 4: Run test to verify it passes**

Run: `dotnet test Hi3Helper.Plugin.PGR.sln -c Release --filter "FullyQualifiedName~SettingsAndExportsTests"`
Expected: PASS

- [ ] **Step 5: Commit**

```powershell
git add Hi3Helper.Plugin.PGR/Utils/PgrLog.cs Hi3Helper.Plugin.PGR/PgrPluginSelfUpdate.cs Hi3Helper.Plugin.PGR/Management/PgrGameManager.cs Hi3Helper.Plugin.PGR/Exports.GameLaunch.cs Hi3Helper.Plugin.PGR/Management/PgrFileHashCache.cs Hi3Helper.Plugin.PGR/Management/PgrGameInstaller.cs Hi3Helper.Plugin.PGR/Management/PgrGameInstaller.Download.cs Hi3Helper.Plugin.PGR/Management/PgrGameInstaller.Patch.cs Hi3Helper.Plugin.PGR/Management/Api/KuroApiClient.cs Hi3Helper.Plugin.PGR/Management/Settings/PgrPluginSettingsStore.cs Hi3Helper.Plugin.PGR.Tests/SettingsAndExportsTests.cs
git commit -m "fix: enforce TLS cert validation and unify PgrLog warning helper"
```

---

### Task 2: O(1) `IsInstalled` Incomplete-Install Check (Preserving Legacy `*.pgrdl` Scan)

**Files:**
- Modify: `Hi3Helper.Plugin.PGR/Management/PgrGameManager.cs:113-118,433-468`
- Test: `Hi3Helper.Plugin.PGR.Tests/InstallerDownloadAndThrottleTests.cs`

**Interfaces:**
- Consumes: `PgrGameManager.InstallingMarkerFileName`, `TryReadDownloadConfigState`
- Produces: O(1) `PgrGameManager.HasQuickIncompleteMarkers(string? directoryPath)` used by `IsInstalled`, while preserving `PgrGameManager.IsIncompleteInstallDirectory(string? directoryPath)` for `LoadConfig()` and `IsValidInstallDirectory()`.

- [ ] **Step 1: Write the failing test**

In `Hi3Helper.Plugin.PGR.Tests/InstallerDownloadAndThrottleTests.cs`, add `IsInstalled_DoesNotRecursivelyScanPgrdlOnPropertyRead_WhileLoadConfigDetectsLegacyAndMarkersActImmediately`:
- Seed an imported install (`PGR.exe`, `PGR_Data/`, `version.json` = `{package_version:4.9.1}`, NO `launcherDownloadConfig.json`), call `SetGamePath(_gameDir)` + `LoadConfig()`, assert `IsGameInstalled` is `true`.
- Create `PGR_Data/late.pgrdl` without calling `LoadConfig()`; assert `IsGameInstalled` remains `true` (proving no recursive scan on property read).
- Call `gm.LoadConfig()`; assert `IsGameInstalled` is `false` and `CurrentGameVersion == GameVersion.Empty`.
- Delete `PGR_Data/late.pgrdl` and call `gm.LoadConfig()`; assert `IsGameInstalled` is `true`.
- Create `.pgr_installing`; assert `IsGameInstalled` immediately becomes `false` without calling `LoadConfig()`.
- Delete `.pgr_installing` and write `launcherDownloadConfig.json` with `"state":"downloading"`; assert `IsGameInstalled` immediately becomes `false` without calling `LoadConfig()`.

- [ ] **Step 2: Run test to verify it fails**

Run: `dotnet test Hi3Helper.Plugin.PGR.sln -c Release --filter "FullyQualifiedName~IsInstalled_DoesNotRecursivelyScanPgrdlOnPropertyRead_WhileLoadConfigDetectsLegacyAndMarkersActImmediately"`
Expected: FAIL because `IsInstalled` currently triggers `Directory.EnumerateFiles(..., "*.pgrdl", SearchOption.AllDirectories)` and returns `false` on `PGR_Data/late.pgrdl` before `LoadConfig()`.

- [ ] **Step 3: Implement O(1) marker check in `Hi3Helper.Plugin.PGR/Management/PgrGameManager.cs`**

- Add `private static bool TryCheckQuickIncompleteMarkers(string directoryPath, out bool isIncomplete)` checking `.pgr_installing` first and `TryReadDownloadConfigState(...)` second.
- Add `private static bool HasQuickIncompleteMarkers(string? directoryPath)` checking `Directory.Exists(directoryPath)` + `TryCheckQuickIncompleteMarkers(...)` inside `IOException or UnauthorizedAccessException or NotSupportedException`.
- Update `IsInstalled` to `!HasQuickIncompleteMarkers(CurrentGameInstallPath)`.
- Update `IsIncompleteInstallDirectory(string? directoryPath)` to return immediately if `TryCheckQuickIncompleteMarkers` decides, otherwise run the `*.pgrdl` scan. Keep `LoadConfig()` and `IsValidInstallDirectory()` calling `IsIncompleteInstallDirectory(...)`.

- [ ] **Step 4: Run test to verify it passes**

Run: `dotnet test Hi3Helper.Plugin.PGR.sln -c Release --filter "FullyQualifiedName~InstallerDownloadAndThrottleTests"`
Expected: PASS

- [ ] **Step 5: Commit**

```powershell
git add Hi3Helper.Plugin.PGR/Management/PgrGameManager.cs Hi3Helper.Plugin.PGR.Tests/InstallerDownloadAndThrottleTests.cs
git commit -m "perf: keep IsInstalled O(1) while preserving LoadConfig legacy partial scan"
```

---

### Task 3: Chunked Download Per-Chunk Retry/Timeout & Safe Whole-File Fallback

**Files:**
- Modify: `Hi3Helper.Plugin.PGR/Management/PgrGameInstaller.Download.cs:115-178,295-449`
- Test: `Hi3Helper.Plugin.PGR.Tests/InstallerDownloadAndThrottleTests.cs`

**Interfaces:**
- Consumes: `PgrLog.Warn`, `SpeedLimiterService`, `DownloadWholeFileFromUriAsync`
- Produces: `internal TimeSpan ChunkAttemptTimeout { get; set; }`, `internal TimeSpan ChunkRetryDelay { get; set; }`, resilient `DownloadChunkedFromUriAsync`, and clean partial reset on `ChunkedDownloadOutcome.RangeNotSupported`.

- [ ] **Step 1: Write the failing tests**

In `Hi3Helper.Plugin.PGR.Tests/InstallerDownloadAndThrottleTests.cs`, add 4 tests (setting `installer.ChunkAttemptTimeout = TimeSpan.FromMilliseconds(150)` and `installer.ChunkRetryDelay = TimeSpan.FromMilliseconds(10)`):
1. `DownloadFileWithResume_ChunkedTransient503AndMidStreamDrop_RetriesSameChunkWithoutRestartingPriorChunks`: chunk 0 succeeds (`bytes=0-16383`), chunk 1 returns HTTP `503` then drops mid-stream via `PartialFailStream` (resuming from partial byte range on next retry) then completes, chunk 2 succeeds; assert chunk 0 was only requested once and final file + aggregate progress match payload.
2. `DownloadFileWithResume_ChunkedStallTimeout_RetriesAndCompletes`: first chunk GET stalls past `ChunkAttemptTimeout`, second succeeds; assert download completes cleanly.
3. `DownloadFileWithResume_ChunkedCorruptPartialThenRangeNotSupported200Ok_ResetsPartialAndSucceeds`: pre-seed `.pgrdl` with wrong bytes at chunk 0 without chunk MD5, first CDN returns `200 OK` (no `Range` support) or fails after `RangeNotSupported`; assert `.pgrdl` is deleted/truncated before `DownloadWholeFileFromUriAsync` so the final file matches exact payload and MD5.
4. `DownloadFileWithResume_Chunked404_FailsOverImmediatelyWithoutRetrying`: first CDN returns HTTP `404` on chunk 0, second CDN serves valid `206` chunks; assert first CDN saw exactly 1 request and second CDN completes download.

- [ ] **Step 2: Run tests to verify they fail**

Run: `dotnet test Hi3Helper.Plugin.PGR.sln -c Release --filter "FullyQualifiedName~DownloadFileWithResume_Chunked"`
Expected: FAIL (`ChunkAttemptTimeout` / `ChunkRetryDelay` do not exist yet; retry/fallback bugs present).

- [ ] **Step 3: Implement chunk retry/timeout & safe fallback reset in `Hi3Helper.Plugin.PGR/Management/PgrGameInstaller.Download.cs`**

- Add `private const int ChunkMaxRetryCount = 5;`, `internal TimeSpan ChunkAttemptTimeout { get; set; } = TimeSpan.FromSeconds(10);`, and `internal TimeSpan ChunkRetryDelay { get; set; } = TimeSpan.FromSeconds(1);`.
- In `DownloadFileWithResumeAsync`, when `chunkOutcome == ChunkedDownloadOutcome.RangeNotSupported`: delete `tempPartPath`, `SyncAggregateProgress(0)`, `Array.Clear(chunkTracked!)`, and set `fallbackToWholeFile = true`.
- In `DownloadChunkedFromUriAsync`, loop each chunk up to `ChunkMaxRetryCount` retries:
  - Link `CancellationTokenSource.CreateLinkedTokenSource(token)` with `CancelAfter(ChunkAttemptTimeout)` for `client.SendAsync` and refresh before each `content.ReadAsync`.
  - Pass outer `token` to `SpeedLimiterService.AddBytesOrWaitAsync`.
  - Immediately exit/rethrow without retry on `token.IsCancellationRequested`, `HttpStatusCode.OK` (`ChunkedDownloadOutcome.RangeNotSupported`), permanent 4xx (`BadRequest`, `Unauthorized`, `Forbidden`, `NotFound`, `MethodNotAllowed`, `Gone`), or invalid `Content-Range`.
  - On transient `HttpRequestException`, `IOException`, `EndOfStreamException`, timeout `OperationCanceledException` (`!token.IsCancellationRequested`), or chunk MD5 mismatch `InvalidDataException` (resetting chunk tracked progress back to 0 when MD5 fails), log via `PgrLog.Warn` and delay `ChunkRetryDelay` before retrying.

- [ ] **Step 4: Run tests to verify they pass**

Run: `dotnet test Hi3Helper.Plugin.PGR.sln -c Release --filter "FullyQualifiedName~InstallerDownloadAndThrottleTests"`
Expected: PASS

- [ ] **Step 5: Commit**

```powershell
git add Hi3Helper.Plugin.PGR/Management/PgrGameInstaller.Download.cs Hi3Helper.Plugin.PGR.Tests/InstallerDownloadAndThrottleTests.cs
git commit -m "fix: add per-chunk retries and timeout and reset corrupt partial before 200 OK fallback"
```

---

### Task 4: Resumable Patch Updates, Progress-Lock Consistency & Parallel Retry Helper

**Files:**
- Modify: `Hi3Helper.Plugin.PGR/Management/PgrGameInstaller.cs:429-455,899-1022`
- Modify: `Hi3Helper.Plugin.PGR/Management/PgrGameInstaller.Preload.cs:154-178`
- Modify: `Hi3Helper.Plugin.PGR/Management/PgrGameInstaller.Verify.cs:235-259`
- Modify: `Hi3Helper.Plugin.PGR/Management/PgrGameInstaller.Patch.cs:18-132,274,480,517-560,695-727,802-835`
- Test: `Hi3Helper.Plugin.PGR.Tests/KrDiffPatchAndFallbackTests.cs`

**Interfaces:**
- Consumes: `PgrLog.Warn`, `ReportProgressState`, `VerifyDownloadedFileAsync`, `IsExistingFileValidAsync`, `PgrVersionComparer.ToNormalizedString`
- Produces: `PgrGameInstaller.RunWithSingleRetryPassAsync<TItem>`, tagged resumable `.pgr_patch_tmp/.patch-state.txt`, and `PatchSecurityViolationException` (subclassing `InvalidDataException`).

- [ ] **Step 1: Write the failing tests**

In `Hi3Helper.Plugin.PGR.Tests/KrDiffPatchAndFallbackTests.cs`, add:
1. `StartUpdate_CancelledMidPatch_PreservesPatchTempReportsDownloadedSizeAndResumesWithoutRedownloading`: set up two patch items (`exe.krdiff` + direct `version.json` or second archive); cancel during the second item after the first diff downloads; assert `.pgr_patch_tmp/downloads/exe.krdiff` and `.patch-state.txt` survive cancellation, `GetGameDownloadedSizeInternalAsync(GameInstallerKind.Update)` counts the preserved diff size, and a second `StartUpdateInternalAsync` completes the update without re-requesting `exe.krdiff` (`requestCount == 1`) and cleans up `.pgr_patch_tmp` on completion.
2. `StartUpdate_WhenPatchTargetChanges_WipesStalePatchTempAndIgnoresStaleDownloadedSize`: seed `.pgr_patch_tmp` with `.patch-state.txt` for `4.9.0|4.10.0|launcher/game/G143/patch_4.9_4.10/patchIndex.json` and a partial `exe.krdiff.pgrdl`; point the mock index to `4.11.0` (`patch_4.9_4.11/patchIndex.json`); assert `GetGameDownloadedSizeInternalAsync(GameInstallerKind.Update)` ignores the stale `.pgr_patch_tmp` bytes (`== 0`), and `StartUpdateInternalAsync` wipes the stale `.pgr_patch_tmp`, succeeds on `4.11.0`, and removes `.pgr_patch_tmp`.

- [ ] **Step 2: Run tests to verify they fail**

Run: `dotnet test Hi3Helper.Plugin.PGR.sln -c Release --filter "FullyQualifiedName~StartUpdate_CancelledMidPatch|FullyQualifiedName~StartUpdate_WhenPatchTargetChanges"`
Expected: FAIL because `StartUpdateAsyncInner` unconditionally deletes `.pgr_patch_tmp` in `finally` and before start.

- [ ] **Step 3: Implement shared retry helper, progress-lock fixes, and resumable `.pgr_patch_tmp`**

- In `PgrGameInstaller.cs`, add `RunWithSingleRetryPassAsync<TItem>(...)` and replace the 3 duplicated 2-pass retry blocks in `PgrGameInstaller.cs`, `PgrGameInstaller.Preload.cs`, and `PgrGameInstaller.Verify.cs`.
- In `PgrGameInstaller.Patch.cs`:
  - Replace all 3 direct `progressStateDelegate?.Invoke(...)` calls (lines 34, 274, 480) with `ReportProgressState(progressStateDelegate, ...)`.
  - Define `private const string PatchStateMarkerFileName = ".patch-state.txt";` and `private sealed class PatchSecurityViolationException(string message) : InvalidDataException(message);`. Throw `PatchSecurityViolationException` when `isSecurityFailure` / `isGroupSecurityFailure` is triggered so `Assert.ThrowsAsync<InvalidDataException>` remains satisfied while `StartUpdateAsyncInner` can catch `PatchSecurityViolationException` and wipe `.pgr_patch_tmp`.
  - Tag `.pgr_patch_tmp` with `BuildPatchStateTag(currentVersion, targetVersionDir, patchConfig.IndexFile)`; on matching tag, clean only `group_*` / `krzip_*` dirs and preserve `downloads/` + `direct_*`; on mismatch/missing marker, recreate `.pgr_patch_tmp` and write `.patch-state.txt`.
  - Clean `.pgr_patch_tmp` and `preloadDir` only on successful patch completion (plus `.pgr_patch_tmp` on `PatchSecurityViolationException`), keeping them intact on cancellation/transient failure.
  - Skip re-downloading verified diff/krzip/direct artifacts already staged in `.pgr_patch_tmp`, and skip re-patching groups whose `dstFiles` already verify on disk.
- In `PgrGameInstaller.cs` `TryGetPatchDownloadedSizeAsync`: accept `GameVersion currentVersion`, compute expected tag via `BuildPatchStateTag`, read `.patch-state.txt` if present, and ignore `patchTempDir` files only when `.patch-state.txt` exists and mismatches.

- [ ] **Step 4: Run tests to verify they pass**

Run: `dotnet test Hi3Helper.Plugin.PGR.sln -c Release --filter "FullyQualifiedName~KrDiffPatchAndFallbackTests|FullyQualifiedName~VerifyHashCacheAndSafetyTests"`
Expected: PASS

- [ ] **Step 5: Commit**

```powershell
git add Hi3Helper.Plugin.PGR/Management/PgrGameInstaller.cs Hi3Helper.Plugin.PGR/Management/PgrGameInstaller.Preload.cs Hi3Helper.Plugin.PGR/Management/PgrGameInstaller.Verify.cs Hi3Helper.Plugin.PGR/Management/PgrGameInstaller.Patch.cs Hi3Helper.Plugin.PGR.Tests/KrDiffPatchAndFallbackTests.cs
git commit -m "fix: preserve resumable patch temp state, lock progress callbacks, and extract retry helper"
```

---

### Task 5: Resizable Window Hook `executableName` Support & Style-Only Contract

**Files:**
- Modify: `Hi3Helper.Plugin.PGR/Utils/PgrProcessTracker.cs:42-79,104-154`
- Modify: `Hi3Helper.Plugin.PGR/Exports.WindowHook.cs:25-98`
- Test: `Hi3Helper.Plugin.PGR.Tests/SettingsAndExportsTests.cs`

**Interfaces:**
- Consumes: `PgrProcessTracker.IsAceHelperProcessName`
- Produces: `PgrProcessTracker.FindRunningPgrProcesses(string? installDirectory, string? executableName = null)` and `MatchesGameExecutable` deriving expected process name from `expectedExecutablePath`.

- [ ] **Step 1: Write the failing test**

In `Hi3Helper.Plugin.PGR.Tests/SettingsAndExportsTests.cs`, add `PgrProcessTracker_MatchesGameExecutable_HonorsCustomExecutableNameAndRejectsAceHelpers`:
- Assert `PgrProcessTracker.MatchesGameExecutable("PGR_Custom", null, Path.Combine(_gameDir, "PGR_Custom.exe"))` is `true`.
- Assert `PgrProcessTracker.MatchesGameExecutable("pgr_custom.exe", Path.Combine(_gameDir, "PGR_Custom.exe"), Path.Combine(_gameDir, "PGR_Custom.exe"))` is `true`.
- Assert `PgrProcessTracker.MatchesGameExecutable("PGR", null, Path.Combine(_gameDir, "PGR_Custom.exe"))` is `false`.
- Assert `PgrProcessTracker.MatchesGameExecutable("ACE-Service64", null, Path.Combine(_gameDir, "ACE-Service64.exe"))` is `false` and `PgrProcessTracker.MatchesGameExecutable("SGuard64", null, Path.Combine(_gameDir, "PGR_Custom.exe"))` is `false`.

- [ ] **Step 2: Run test to verify it fails**

Run: `dotnet test Hi3Helper.Plugin.PGR.sln -c Release --filter "FullyQualifiedName~PgrProcessTracker_MatchesGameExecutable_HonorsCustomExecutableNameAndRejectsAceHelpers"`
Expected: FAIL because `MatchesGameExecutable` currently hardcodes `"PGR"` when `processImagePath` is null.

- [ ] **Step 3: Implement `executableName` support in `PgrProcessTracker.cs` and `Exports.WindowHook.cs`**

- In `PgrProcessTracker.cs`:
  - Update `MatchesGameExecutable` fallback (when `processImagePath` is null/empty) to compare `NormalizeProcessName(processName)` against `NormalizeProcessName(Path.GetFileName(normalizedExpectedPath))`.
  - Add `NormalizeExecutableFileName(string? executableName)` defaulting to `"PGR.exe"` when null/whitespace (stripping directory parts via `Path.GetFileName` and appending `.exe` if absent).
  - Add optional `string? executableName = null` parameter to `FindRunningPgrProcesses(string? installDirectory, string? executableName = null)` using `NormalizeExecutableFileName(executableName)` for both `expectedExecutablePath` and `Process.GetProcessesByName(NormalizeProcessName(exeFileName))`.
- In `Exports.WindowHook.cs`:
  - Add 1-line comment above `StartResizableWindowHookCoreAsync`: `// Intentionally style-only (WS_THICKFRAME | WS_MAXIMIZEBOX): width/height are ignored so Unity keeps owning window sizing.`
  - Thread `executableName` through `MaintainResizableWindowStyleAsync(targetDir, executableName, token)` to `PgrProcessTracker.FindRunningPgrProcesses(installDir, executableName)`.

- [ ] **Step 4: Run test to verify it passes**

Run: `dotnet test Hi3Helper.Plugin.PGR.sln -c Release --filter "FullyQualifiedName~SettingsAndExportsTests"`
Expected: PASS

- [ ] **Step 5: Commit**

```powershell
git add Hi3Helper.Plugin.PGR/Utils/PgrProcessTracker.cs Hi3Helper.Plugin.PGR/Exports.WindowHook.cs Hi3Helper.Plugin.PGR.Tests/SettingsAndExportsTests.cs
git commit -m "fix: honor executableName in window hook process tracking"
```
