---
name: winrack-phase-delivery
description: >-
  Use this skill when implementing a planned WinRack Phase 0-4 feature, service,
  CLI command, or WinUI page from docs/designs/winrack.md, or when running the
  full WinRack build, MTP test, coverage, and pre-PR verification gate.
---

# WinRack Phase Delivery Runbook

Execute planned `WinRack` work slices incrementally while keeping `main` releasable and aligned with [winrack.md](../../../docs/designs/winrack.md).

## 1. Scope & Branch
1. Read only the active Phase section, its **Target Files to Create/Modify**, and the relevant **Detailed Technical Contracts** subsection in `docs/designs/winrack.md`.
2. Work on a short-lived feature branch off `main` (e.g., `feat/phase0-foundation`, `feat/core-scoop-scanner`).

## 2. Pre-Implementation API & Package Checks
1. Verify WinUI 3 / Windows App SDK 2.7 / .NET 11 / Win32 APIs via `microsoft-learn` MCP before writing platform interop or XAML.
2. Activate domain-matched workspace skills only when needed (`dotnet11` for Process/System.Text.Json, `dotnet-pinvoke` for native interop, `winui-design` / `winui-code-review` for XAML).
3. Keep NuGet versions exclusively in `Directory.Packages.props` and verify via `nuget` MCP.

## 3. Implement Against Invariants
1. Enforce all rules in root `AGENTS.md` (domain isolation, `WinRackResult` union, `TimeProvider`, `ICrossProcessLockManager` lock order, `SensitiveDataRedactor`, no-BOM UTF-8 CLI, `zh-CN`/`en-US`/`zh-TW` resource parity).
2. Add or update unit/E2E/architecture tests alongside implementation using isolated temp sandboxes and real NTFS/COM/process primitives (`Core` Cobertura line coverage `>= 80%`).

## 4. Verification Gate
Run from the `WinRack` repository root (note: pass `rootFolder` as the active workspace root to `rider_mcp` tools when queried):
1. Check IDE diagnostics via Rider (`get_project_problems` / `post_edit_quality_check`).
2. Run Release x64 build (0 warnings, 0 errors) and verify `resources.pri` output:
   ```powershell
   $env:DOTNET_CLI_TELEMETRY_OPTOUT = "1"
   dotnet build WinRack.slnx -c Release -p:Platform=x64 -m:1 -nr:false
   ```
3. Run all 4 MTP test projects (with `BypassSandbox: true` if Windows sandbox blocks MTP named pipes) and collect Core coverage:
   ```powershell
   $env:DOTNET_CLI_TELEMETRY_OPTOUT = "1"
   dotnet test --project tests/ChonkyBird.WinRack.Core.Tests/ChonkyBird.WinRack.Core.Tests.csproj -c Release --coverage --coverage-output-format cobertura
   dotnet test --project tests/ChonkyBird.WinRack.Presentation.Tests/ChonkyBird.WinRack.Presentation.Tests.csproj -c Release
   dotnet test --project tests/ChonkyBird.WinRack.Cli.Tests/ChonkyBird.WinRack.Cli.Tests.csproj -c Release
   dotnet test --project tests/ChonkyBird.WinRack.Architecture.Tests/ChonkyBird.WinRack.Architecture.Tests.csproj -c Release
   ```

## 5. Pre-PR Hygiene Check
- Confirm zero machine-local paths/ports or secrets in tracked files, zero skipped/relaxed assertions, and clean PR scope ready for GitHub Actions, CodeRabbit, and SonarQube.
