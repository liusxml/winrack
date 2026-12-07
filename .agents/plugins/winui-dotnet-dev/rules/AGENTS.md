# WinUI 3, Microsoft Learn & NuGet MCP Rules

When working in the `WinRack` workspace root:

- **Microsoft Learn Verification**: Prefer the bundled `microsoft-learn` MCP server (`microsoft_docs_search`, `microsoft_code_sample_search`, `microsoft_docs_fetch`) to verify WinUI 3, Windows App SDK 2.7, .NET 11, and Win32 APIs before writing or refactoring platform integration code.
- **NuGet Package Management & Auditing**: Prefer the bundled `nuget` MCP server (`get_latest_package_version`, `get_package_context`, `fix_vulnerable_packages`, `update_package_version`, `upgrade_packages_to_latest`, `review_supply_chain_security`) for package lookups, dependency upgrades, CVE remediation, and supply-chain checks.
- **Central Package Management (CPM)**: Keep all NuGet versions exclusively in `Directory.Packages.props` and keep `<PackageReference>` items in `.csproj` files versionless. When invoking `review_supply_chain_security`, pass full absolute paths and include only production `.csproj` files in `projectPaths` (exclude `*.Tests.csproj`).
- **Workflow & CLI Fallback**: Activate the `mslearn-nuget-workflow` skill for full end-to-end verification guidelines, WinRack architecture boundary checks (`AGENTS.md`, `BannedSymbols.txt`), and `dotnet` CLI fallbacks when MCP tools are offline or unavailable.
