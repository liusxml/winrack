---
name: mslearn-nuget-workflow
description: >-
  Use this skill when verifying WinUI 3, Windows App SDK 2.7, .NET 11, or Win32 APIs against
  official Microsoft Learn documentation (via Microsoft Learn MCP, search_web, or context7), or
  when auditing NuGet package versions, dependency updates, supply-chain security, and
  vulnerabilities via NuGet MCP and dotnet CLI.
---

# Microsoft Learn & NuGet Verification Workflow

Verify WinUI 3, .NET 11, and NuGet dependencies against authoritative first-party sources before introducing, replacing, or upgrading APIs and packages in **WinRack**.

## 1. Verifying WinUI 3 / .NET 11 / Win32 APIs (Microsoft Learn MCP)

1. Prefer the bundled **Microsoft Learn MCP Server** (`microsoft-learn` via `https://learn.microsoft.com/api/mcp`):
   - Call `microsoft_docs_search` first for overview and relevant official doc URLs.
   - Call `microsoft_code_sample_search` (optionally filtering by `language: "csharp"`) for verified code snippets.
   - Call `microsoft_docs_fetch` on a returned Microsoft Learn URL when full article context, signatures, or prerequisites are needed.
   - Fall back to `search_web` (`domain: "learn.microsoft.com"`) or `context7` MCP (`resolve-library-id` / `query-docs`) if the Microsoft Learn MCP server is unavailable.
2. Filter all findings strictly against root `AGENTS.md` and `BannedSymbols.txt` (prefer WinUI 3 `Microsoft.UI.*` APIs; reject legacy UWP `Windows.UI.Xaml.*` / `CoreDispatcher` and WPF APIs; keep `Core`, `Presentation`, and `Cli` isolated per `ArchitectureBoundaryTests`).

## 2. Auditing & Upgrading Dependencies (NuGet MCP & `dotnet` CLI)

1. Prefer the bundled **NuGet MCP Server** (`nuget` via `dotnet dnx NuGet.Mcp.Server`) for real-time package intelligence:
   - `get_latest_package_version` / `get_package_context` to inspect latest stable releases and package docs.
   - `update_package_version` / `upgrade_packages_to_latest` / `fix_vulnerable_packages` to plan CPM-safe upgrades and CVE fixes.
   - `review_supply_chain_security` to audit Central Package Management, `NuGetAudit`, and Package Source Mapping (always pass full absolute paths, and include **only production `.csproj` files** in `projectPaths`, excluding `*.Tests.csproj`).
2. Use `dotnet` CLI from the `WinRack` repository root as an authoritative verification check or offline fallback (use `BypassSandbox: true` if NuGet network/config access is blocked inside the sandbox):
   ```powershell
   $env:DOTNET_CLI_TELEMETRY_OPTOUT = "1"
   dotnet package search <PackageId> --take 5
   dotnet list WinRack.slnx package --outdated
   dotnet list WinRack.slnx package --vulnerable --include-transitive
   ```
3. Follow Central Package Management rules in root `AGENTS.md` (versions only in `Directory.Packages.props`, prefer latest stable, avoid `NU1510`).

## 3. Post-Change Verification

After modifying APIs or package versions, verify a zero-warning Release x64 build from the `WinRack` repository root, then run the full MTP test, Cobertura coverage, and `resources.pri` verification gate defined in the `winrack-phase-delivery` skill:

```powershell
$env:DOTNET_CLI_TELEMETRY_OPTOUT = "1"
dotnet build WinRack.slnx -c Release -p:Platform=x64 -m:1 -nr:false
```
