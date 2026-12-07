# Rider MCP (`rider`)

**WinRack** 工作空间专属的 JetBrains Rider 内置 MCP Server 插件包（位于工作空间根 `.agents/plugins/rider/`，不会污染用户全局配置或其他工作空间）。

## 包含内容

- `plugin.json` — 项目级插件清单（`rider`）。
- `mcp_config.example.json` — 可提交仓库的 Streamable HTTP MCP 示例配置模板（运行时服务名 `rider_mcp`）。
- `mcp_config.json` — 本机实际连接配置（包含本机端口与工作区路径，已加入 `.gitignore` 不入库）。
- `rules/AGENTS.md` — 插件启用期间常驻规则，引导在 `WinRack` 中优先使用 Rider 语义工具。
- `skills/rider/SKILL.md` — Rider MCP 工具集使用指南与排障手册。

## 本机首次配置步骤

1. 将 `.agents/plugins/rider/mcp_config.example.json` 复制为同目录下的 `mcp_config.json`（已被 `.gitignore` 忽略）。
2. 在 **JetBrains Rider** 中打开工作区根目录（或 `WinRack.slnx`），进入 **Settings | AI | MCP Server** 并勾选 **Enable MCP Server**。
3. 将 `mcp_config.json` 中的占位符替换为本机真实值：
   - **`url`**：填入 Rider 显示的 Streamable HTTP 地址 `http://127.0.0.1:<RIDER_MCP_PORT>/stream`
   - **`IJ_MCP_SERVER_PROJECT_PATH`**：填入本机 `WinRack` 仓库根目录（若调用工具时 Rider 提示未确定目标工程，请同时显式传入参数 `rootFolder` 为当前工作区根目录）
4. 在 **Exposed Tools** 中按需启用所需工具集（代码分析、重构、构建/测试、VCS 等）；*（可选）* 开启 **Brave Mode** 以免除运行配置确认弹窗。

> 注：示例与本机配置均已过滤与 Antigravity 原生能力重复的文件/文本搜索/终端工具，以及本项目无关的 Database / Unity / Unreal / CMake 工具，仅保留 C# / .NET 核心工具集；Antigravity 只要配置了 `url` 即原生采用 Streamable HTTP 传输，无需 `"type"` 字段。

## 端口变动处理

Rider 内置 MCP 服务的本地端口在重启或升级后可能变化。如遇连接失败，请在 Rider 的 **Settings | AI | MCP Server** 查看最新 Streamable HTTP 地址并同步修改本地 `mcp_config.json`。

## 参考文档

- [JetBrains Rider MCP Server 官方文档](https://www.jetbrains.com/help/rider/mcp-server.html)
