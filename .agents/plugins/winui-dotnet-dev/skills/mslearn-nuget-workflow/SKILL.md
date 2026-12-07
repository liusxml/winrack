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
2. Filter all findings strictly against **WinRack** architecture rules (`AGENTS.md` and `BannedSymbols.txt`):
   - **Accept**: `Microsoft.UI.Xaml.*`, `Microsoft.UI.Dispatching.DispatcherQueue`, `Microsoft.Windows.AppLifecycle.AppInstance`, `[LibraryImport]`, `[GeneratedComInterface]`, `System.Text.Json` source generation (`JsonSerializerIsReflectionEnabledByDefault=false`), `System.Threading.Lock`, injected `TimeProvider`, `PeriodicTimer`.
   - **Reject**: legacy UWP (`Windows.UI.Xaml.*`, `CoreDispatcher`), WPF (`System.Windows.Application`), `[DllImport]`, `DateTime.Now`/`UtcNow`, `Type.GetTypeFromProgID`.
3. Verify `ChonkyBird.WinRack.Core`, `ChonkyBird.WinRack.Presentation`, and `ChonkyBird.WinRack.Cli` remain isolated per `ArchitectureBoundaryTests`.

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
3. Follow **Central Package Management (CPM)** strictly:
   - Edit versions **only** in `Directory.Packages.props`.
   - Keep `<PackageReference Include="..." />` versionless in every `.csproj`.
   - Prefer stable releases unless explicitly instructed otherwise.
   - Do **not** add `Microsoft.Extensions.DependencyInjection.Abstractions` directly to `Core.csproj` (already supplied by `net11.0-windows`; adding it triggers `NU1510`).

## 3. Post-Change Verification

After modifying APIs or package versions, validate from the `WinRack` repository root:

```powershell
$env:DOTNET_CLI_TELEMETRY_OPTOUT = "1"
dotnet build WinRack.slnx -c Release -p:Platform=x64 -m:1 -nr:false
dotnet test --project tests/ChonkyBird.WinRack.Core.Tests/ChonkyBird.WinRack.Core.Tests.csproj -c Release
dotnet test --project tests/ChonkyBird.WinRack.Presentation.Tests/ChonkyBird.WinRack.Presentation.Tests.csproj -c Release
dotnet test --project tests/ChonkyBird.WinRack.Cli.Tests/ChonkyBird.WinRack.Cli.Tests.csproj -c Release
dotnet test --project tests/ChonkyBird.WinRack.Architecture.Tests/ChonkyBird.WinRack.Architecture.Tests.csproj -c Release
```

Ensure 0 warnings / 0 errors (`TreatWarningsAsErrors=true`) and 100% passing test suites (including `ArchitectureBoundaryTests`).

- On Windows, `dotnet test` uses Microsoft.Testing.Platform named pipes that may fail with `UnauthorizedAccessException` inside the sandbox; try sandboxed first, then retry with `BypassSandbox: true` using the same `toolSummary`.
- Verify `src/ChonkyBird.WinRack.App/bin/x64/Release/net11.0-windows10.0.26100.0/resources.pri` exists (not `WinRack.App.pri`).
