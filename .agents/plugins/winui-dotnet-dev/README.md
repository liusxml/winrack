# WinUI 3 & .NET Desktop Dev (`winui-dotnet-dev`)

**WinRack** 工作空间专属插件包（位于 `.agents/plugins/winui-dotnet-dev/`）。

## 集成组件

### 1. MCP Servers（`mcp_config.json`）

- **`microsoft-learn`**（Streamable HTTP：`https://learn.microsoft.com/api/mcp`）
  - 无需身份验证或 API Key，提供微软官方最新技术文档检索能力：
    - `microsoft_docs_search`：语义检索 Microsoft Learn 官方文档。
    - `microsoft_docs_fetch`：拉取完整 Markdown 文档页面。
- **`nuget`**（Stdio：`dotnet dnx NuGet.Mcp.Server --source https://api.nuget.org/v3/index.json --yes`）
  - 基于 .NET 10+ / **.NET 11 SDK** 内置 `dotnet dnx` 按需执行官方 NuGet MCP Server（自动注入 `DOTNET_CLI_TELEMETRY_OPTOUT=1`），提供实时包查询、依赖求解与供应链审计能力：
    - `get_latest_package_version` / `get_package_context`
    - `update_package_version` / `upgrade_packages_to_latest` / `fix_vulnerable_packages`
    - `review_supply_chain_security`

> **前置条件**：`nuget` MCP 服务器依赖本机已安装 **.NET 10+ SDK**（仓库 `global.json` 锁定 `.NET 11.0.100`）并可访问 `https://api.nuget.org/v3/index.json`；`microsoft-learn` 依赖联网访问 `https://learn.microsoft.com/api/mcp`。

### 2. 规则（`rules/AGENTS.md`）

- 插件启用期间自动生效：优先使用 `microsoft-learn` MCP 核对 WinUI 3 / Windows App SDK 2.7 / .NET 11 / Win32 API，优先使用 `nuget` MCP 查询和审计 `Directory.Packages.props` 集中包版本（调用 `review_supply_chain_security` 时传绝对路径并仅包含正式工程 `.csproj`）。

### 3. 开发与诊断 Skills（`skills/`）

- **`mslearn-nuget-workflow`**：结合 Microsoft Learn MCP（辅以 `search_web` / `context7` 回退）与 NuGet MCP（辅以 `dotnet` CLI 验证）核对 WinUI 3 / .NET 11 API、管理 `Directory.Packages.props` 集中包版本并执行全仓构建与 MTP 测试门禁。
- **`winui-crash-diagnostics`**：针对 WinUI 3 `0xc000027b` (`STATUS_STOWED_EXCEPTION`)、事件日志、`.dmp` 崩溃转储、`resources.pri` 缺失及 C# 15 `partial` 属性构造回调空引用的标准化排查流程。

> 注：WinUI 3 实机 UI 自动化测试与 `winapp` CLI 技能已统一由工作区内的微软官方插件 `winui`（含 `winui-ui-testing`）与 `winappcli` 提供。

## 启用 / 停用管理

可在 Antigravity 的 Customizations 页面一键开启或关闭本插件；MCP 服务器、规则与所有 Skill 随插件生命周期统一生效，不会污染用户全局配置。
