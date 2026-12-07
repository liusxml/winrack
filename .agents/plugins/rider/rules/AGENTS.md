# WinRack JetBrains Rider MCP Server

When working on `WinRack` open in JetBrains Rider and the `rider_mcp` MCP server tools are available:

- Prefer Rider's IDE-backed tools over raw text search or ad-hoc shell inspection for symbol lookup, find usages/implementations, ReSharper/compiler diagnostics, semantic refactoring, code formatting, solution build/run/test execution, and VCS status queries.
- Pass the active workspace root folder as `rootFolder` when calling `rider_mcp` tools if Rider prompts that the target project cannot be determined automatically.
- Check the live tool list exposed by `rider_mcp` (including its `execute_tool` router when Rider marks tools as **Router-only**) instead of assuming a fixed tool set; tool visibility is configured in Rider under **Settings | AI | MCP Server | Exposed Tools**.
- Activate the `rider` skill for detailed toolset workflows, Unpackaged run configuration notes, and troubleshooting (confirmation prompts / Brave Mode, port changes, project path routing, and missing tools).
