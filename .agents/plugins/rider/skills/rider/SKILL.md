---
name: rider
description: >-
  Project-level JetBrains Rider built-in MCP server workflow for WinRack:
  IDE-backed C#/.NET code intelligence, ReSharper diagnostics, semantic refactoring,
  solution build and test execution, run configurations, and VCS operations.
  Activate when inspecting, refactoring, building, testing, or checking Git state of
  WinRack via JetBrains Rider.
---

# WinRack JetBrains Rider MCP Server

Use the project-scoped `rider_mcp` MCP server to interact with JetBrains Rider's solution model, ReSharper engine, build/test runner, debugger/profiler, and VCS subsystems for the active `WinRack` workspace.

## 1. Inspect Live Exposed Tools First

The tools exposed by Rider depend on the Rider version, enabled plugins, and toggles under **Settings | AI | MCP Server | Exposed Tools**.

- Inspect the live tool schemas exposed by `rider_mcp` before calling them instead of assuming parameter names.
- If a tool is not listed at top level, check whether `execute_tool` is available (Rider's router for tools configured as **Router-only**).

## 2. Core Toolset Workflows

Official reference: [JetBrains Rider MCP Server](https://www.jetbrains.com/help/rider/mcp-server.html).

### Code Intelligence & Navigation
- Prefer semantic tools (`get_symbol_info`, `find_usages`, `find_implementations`, `search_symbol`) over raw text grep when tracing C# 15 / .NET 11 types, DI registrations, ViewModels, and cross-project references across `ChonkyBird.WinRack.Core`, `ChonkyBird.WinRack.Presentation`, `ChonkyBird.WinRack.Cli`, and `ChonkyBird.WinRack.App`.

### ReSharper Diagnostics & Quality Checks
- After editing C# or XAML files, run `get_file_problems`, `get_project_problems`, or `post_edit_quality_check` to catch compiler errors, nullability warnings, banned-symbol violations, and ReSharper inspections before building.

### Semantic Refactoring & Formatting
- Prefer `rename_refactoring`, `extract_method`, `extract_interface`, `move_type_to_namespace`, `safe_delete`, and `reformat_file` for semantic refactoring and formatting so edits respect `.editorconfig` and update all solution usages; use Antigravity's native `read_file`/`edit_file`/`write_file` and `run_command` for regular file, text-search, and shell operations (overlapping Rider file/search/terminal tools and unused Database/Unity/Unreal/CMake toolsets are disabled in local `mcp_config.json`).

### Solution Build, Tests & Run Configurations
- Prefer the shared `.run/*.run.xml` configurations via `execute_run_configuration` for Release builds, multi-project test gates, and coverage collection (all set `DOTNET_CLI_TELEMETRY_OPTOUT=1` and run cleanly outside the Windows sandbox without shell permission prompts):
  - `Restore Solution`: `dotnet restore WinRack.slnx`
  - `Build Release x64`: `dotnet build WinRack.slnx --no-restore -c Release -p:Platform=x64 -m:1 -nr:false -tl:off`
  - `Test All (Release)`: `dotnet test --solution WinRack.slnx -c Release --no-build --results-directory TestResults`
  - `Test Core Coverage (Release)`: runs `ChonkyBird.WinRack.Core.Tests` with Cobertura output at `TestResults/Core/coverage/core-coverage.cobertura.xml` (inside gitignored `TestResults/`).
- You can also use `get_solution_projects`, `build_solution_start` / `build_solution_state`, `findTests`, and `test_run_start` / `test_run_state` to build `WinRack.slnx` and run xUnit v3 tests inside Rider's IDE runner.
- For launching the WinUI 3 app from Rider (`get_run_configurations` / `execute_run_configuration`), use the Unpackaged launch profile or a `.NET Executable` configuration pointing to `WinRack.App.exe`, since default builds use `WindowsPackageType=None` and do not produce `.build.appxrecipe`.

### VCS Operations
- Use `get_repositories`, `git_status`, and changelist tools to inspect repository topology and uncommitted changes safely inside the IDE.

## 3. Troubleshooting & Guardrails

- **Local Config (`mcp_config.json`)**: `.agents/plugins/rider/mcp_config.json` is gitignored because it holds machine-local port and workspace paths; copy `.agents/plugins/rider/mcp_config.example.json` to `mcp_config.json` and fill in your local values before first use.
- **Project Routing (`IJ_MCP_SERVER_PROJECT_PATH` & `rootFolder`)**: Set `IJ_MCP_SERVER_PROJECT_PATH` in your local `mcp_config.json` to `<workspace-root>`, and ensure `WinRack.slnx` (or the workspace root folder) is open in Rider with **Settings | AI | MCP Server -> Enable MCP Server** checked. If Rider responds that it cannot determine the target project, explicitly pass the active workspace root path as `rootFolder` in the MCP tool arguments.
- **Port Changes / Connection Refused**: Configure `url` in `mcp_config.json` as `http://127.0.0.1:<port>/stream`. Rider's built-in MCP port can change across restarts or installations. Do not guess ports; if connection fails, tell the user to check the active Streamable HTTP URL in **Settings | AI | MCP Server** and update `.agents/plugins/rider/mcp_config.json`.
- **Confirmation Prompts / Brave Mode**: Run-configuration execution (`execute_run_configuration`) may block awaiting user approval in Rider unless *"Run shell commands or run configurations without confirmation (brave mode)"* is enabled under **Settings | AI | MCP Server**. If a call stalls, ask the user to check Rider for a confirmation prompt.
- **Missing Tools**: Check both `.agents/plugins/rider/mcp_config.json` (`disabledTools`) and Rider's **Settings | AI | MCP Server | Exposed Tools** to confirm the needed tool is enabled.
