# Design Specification: Code Review Hardening (`Hi3Helper.Plugin.PGR`)

**Date:** 2026-12-06 | **Status:** Approved

## 1. Intent & Why
Address all six findings and two duplication items surfaced by the code review on `Hi3Helper.Plugin.PGR` (`abb0a1f`), hardening TLS verification, making delta patch updates genuinely resumable across cancellation/retry, eliminating the synchronous full-tree disk walk inside `PgrGameManager.IsInstalled`, hardening chunked download reliability and fallback, clarifying and honoring `executableName` in the resizable window hook, locking `Patch.cs` progress state callbacks consistently, and removing duplicated logging and parallel retry boilerplate.

## 2. Goals & Non-Goals
- **Goals:**
  - Enforce standard system TLS certificate verification on both `PgrPluginSelfUpdate` and `PgrGameManager` HTTP clients by removing `.AllowUntrustedCert()`.
  - Keep `PgrGameManager.IsInstalled` O(1) while preserving legacy `*.pgrdl` partial-install detection inside `LoadConfig()` and `IsIncompleteInstallDirectory()`.
  - Add per-chunk stall timeout and transient retry inside `DownloadChunkedFromUriAsync`, and purge corrupt `.pgrdl` state before falling back to `DownloadWholeFileFromUriAsync` on `200 OK`.
  - Persist `.pgr_patch_tmp` with a patch-state tag (`currentVersion|targetVersion|indexFile`) across cancellations/transient errors so resumed patch updates keep downloaded diffs/direct files and count progress accurately, while cleaning temp state on completion, target mismatch, or path-security failure.
  - Lock `Patch.cs` `progressStateDelegate` calls with `ReportProgressState` and unify the 2-pass parallel retry loop into `RunWithSingleRetryPassAsync<TItem>`.
  - Deduplicate all 7 `TryLogWarning`/`LogWarning`/`LogLaunchWarning` copies into `PgrLog.Warn`.
  - Honor `executableName` in `StartResizableWindowHookCoreAsync` / `PgrProcessTracker` while documenting style-only (`WS_THICKFRAME | WS_MAXIMIZEBOX`) window behavior.
- **Non-Goals:**
  - Resizing or repositioning the game window from `width`/`height` in `Exports.WindowHook.cs`.
  - Changing `HPatchZNative.cs` SharpHPatchZ `3.1.0` workarounds.
  - Adding runtime user config knobs for untrusted TLS certs.

## 3. Approaches Considered
1. **TLS Validation:** Remove `.AllowUntrustedCert()` from self-update only vs. removing from both `PgrPluginSelfUpdate` and `PgrGameManager` *(Selected)* — prevents MITM on both plugin updates and Kuro CDN manifests/binaries while keeping all loopback tests unaffected.
2. **Legacy `*.pgrdl` Partial Detection vs. `IsInstalled`:** Drop `*.pgrdl` scan everywhere vs. splitting O(1) quick marker checks (`HasQuickIncompleteMarkers`) for `IsInstalled` from full `IsIncompleteInstallDirectory()` used by `LoadConfig()` and `IsValidInstallDirectory()` *(Selected)* — eliminates per-poll disk walks on imported installs without breaking existing partial-install tests.
3. **Patch Resume:** Always wipe `.pgr_patch_tmp` (broken resume) vs. preserving `.pgr_patch_tmp` tagged by active patch state, resetting transient `group_*`/`krzip_*` dirs on start, and wiping on completion/target-change/security-violation *(Selected)* — enables multi-GB diff resume and aligns with existing `TryGetPatchDownloadedSizeAsync` progress counting.
4. **Resizable Window Hook:** Apply `width`/`height` via `SetWindowPos` vs. style-only (`WS_THICKFRAME | WS_MAXIMIZEBOX`) + honoring `executableName` *(Selected)* — avoids overriding Unity's own window dimensions while matching the host hook signature cleanly.

## 4. Left to the Builder
- Internal helper names, local control flow, and exact unit/loopback test implementations satisfying the plan's assertions and NativeAOT constraints.
