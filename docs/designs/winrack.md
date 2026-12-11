# WinRack

*   **Author:** chonkybird.com
*   **Website:** https://winrack.chonkybird.com
*   **Status:** Draft
*   **Date:** 2026-12-07 (Updated 2026-12-10)

--------------------------------------------------------------------------------

## Overview

`WinRack` 是一款面向 Windows 11（兼容 Windows 10 2004 / Build 19041+）的 `Apache-2.0` 开源桌面与无头命令行工作台，部署于独立 Git 仓库，基于 **C# 15 / .NET 11 + WinUI 3** 构建桌面端（`WinRack.App.exe`），并以共享同一运行时的同步控制台程序（`winrack.exe`）承载命令行接口。

`WinRack` 将“基础终端基础设施检查与安全配置 + Scoop 应用与推荐配置检查 + `vfox` 本机多版本 SDK + 无后台常驻的 `Win + R` 快速启动 + 统一网络代理中心 + 桌面端关闭时仍可工作的同步命令行与 Skill”整合为一套互不越界的个人与开发者工作流：不注册开机自启，退出主界面与命令行后无后台常驻进程；保持 Scoop 与 `vfox` 原有配置目录及文件名不变，零静默改写外部脚本；以 Unpackaged 形态（便携 `.zip`、Scoop 清单、Inno Setup 安装包）分发。

## The Problem

在 Windows 上维持可预期的软件安装目录、多版本开发环境与快捷启动习惯，当前需要同时维护彼此割裂的三套命令行与启动工具（Scoop、`vfox`、第三方启动器），在实际使用与 AI 辅助编程中暴露出四个问题：

1. **可视化能力缺失与开箱默认配置不足**：Scoop 与 `vfox` 均无官方图形界面；新安装的 Scoop 默认未配置多线程下载工具、原生归档与 MSI 解压工具及常用官方源，用户需自行检索并逐条修改配置。
2. **软件安装与 `Win + R` 快速启动脱节**：大量 Scoop 桌面 GUI 应用仅生成开始菜单快捷方式而不暴露 `Win + R` 短命令入口；手工维护外部启动器在应用升级变更版本号目录或卸载后易残留无效链接。
3. **Scoop 与 `vfox` 并存引发路径遮蔽与前提条件隐蔽**：两者均可管理 Java、Node.js、Python、Go 等运行时，叠加 Windows 系统与用户 `PATH` 后可能导致版本切换不生效或同名命令被高优先级路径覆盖；同时 `vfox` 在 Windows 上依赖目录符号链接，未开启开发者模式会导致首次切换失败。
4. **AI 助手缺乏低噪声、有权限边界的本机协同通道**：由 AI 直接调用原生包管理命令会产生大量终端控制符消耗上下文、缺乏与桌面端的跨进程写锁互斥、且缺乏针对任意外部源与系统保留命令的约束策略。

## Goals

*   **紧凑模块化开源架构**：在独立仓库以 `Apache-2.0` 协议与 `ChonkyBird.WinRack.*` 命名空间构建 4 个正式工程与 4 个测试工程，各业务域与 UI 壳层边界清晰隔离。
*   **零后台常驻与性能目标预算**：不写入开机自启，退出桌面端与命令行后无常驻进程。针对主流 NVMe 固态硬盘（非首次冷缓存惩罚后或代码签名完成后）的目标预算为：桌面端冷启动 `< 500 ms`、前台工作集（Private Working Set）`≤ 95 MB`、5,000+ 本地清单检索 `< 50 ms`、任务取消 `< 300 ms` 且无残留子进程；共享 `.NET 11` 运行时 ReadyToRun 预编译的 `winrack.exe` 冷启动 `< 200 ms`、峰值工作集 `< 35 MB`。
*   **五功能域对齐工作台（概览 / 基础终端工具 / Apps / SDKs / Run / AI & CLI / 设置）**：侧栏顺序与 4 步初始化向导严格对齐（`概览 → 基础终端工具 → 应用 · Scoop → SDK · vfox → 启动器 · Run → AI & CLI → 设置`）：
    *   **基础终端工具（Terminal Tools）**：集中承载 Windows Terminal 与 PowerShell 7 就绪探测及官方 Microsoft Store / 封闭双 ID WinGet 引导、PowerShell 官方环境变量开关（`POWERSHELL_TELEMETRY_OPTOUT`、`POWERSHELL_UPDATECHECK`）、5 项可选开源终端效率组件（`starship`、`zoxide`、`fzf`、`bat`、`jetbrains-mono-nerd-font`）与 Starship 官方预设套用，以及 GUI 专属经用户显式确认的 PowerShell `$PROFILE` 独立围栏块（`# >>> WinRack managed block >>>`）幂等写入/去重/一键移除与多 Shell 片段复制。
    *   **Apps（Scoop）与统一推荐优化检查**：沿用本地文件直读与跨进程串行写分离模式，覆盖已装管理、本地全量检索、软件源管理、缓存与旧版清理、Scoop 配置与安装后注意事项展示；统一配置检查引擎整合系统环境检查（含 `WindowsTerminalRule` 与升级版 `PowerShellVersionRule`）与 Scoop 推荐优化规则（`aria2` 多线程三档调优默认 `split=8`、`7zip`/`lessmsi` 等归档与 MSI 解压工具及 `use_lessmsi=true`、`BaselineScoopPolishRule` 对应的 `use_isolated_path`/`use_sqlite_cache`/`show_update_log`/`autostash_on_conflict` 及 `cat_style`、`extras` 官方源、长路径与开发者模式），新机引导默认勾选，存量 Scoop 用户获非侵入优化提示并支持单项或批量启用及“不再提醒”（安全敏感的 Windows Defender 目录排除仅作为带风险说明的手动独立操作，不列入默认推荐）；支持 **P0/P1/P2 按需更新占锁协调**（平时零后台轮询、概览与应用列表不展示被动“运行中”角标，点击更新时按需瞬时检测并协调关闭与自动重开）。
    *   **SDKs（`vfox`）**：将 `vfox`（Scoop 官方 `main` 源）纳入 Scoop 初始化默认可选项（先行检测并经 UAC 开启系统开发者模式、检查已有 `>= v1.1.0` 版本并按需幂等安装、弱网或低版本异常可降级跳过）。桌面端提供全局版本高亮标示与单次点击切换、插件源管理、精确版本安装卸载（支持 `--use` 与 `--as`）、单版本精确目录复制（经 `vfox info --json` 读取 `.Home`）、`vfox migrate` 存储目录迁移、本机已有 SDK 扫描纳入托管、版本短别名管理、无状态 `.vfox.toml` 生成与保留注释合并导出、完整 `config.yaml` 官方配置编辑（含 `cache.availableHookDuration`、`gitignore.enable`、`diagnostics.onUse`、`github.baseUrl` 与默认留空的 `path.preserve`，以及从 WinRack 统一代理同步）、`vfox doctor` 集成、Windows `PATH` 冲突诊断与多 Shell（含 Nushell、CMD+Clink）只读片段复制（PowerShell `$PROFILE` 写入入口统一收敛至「基础终端工具」页）。
    *   **Run（基于用户 `PATH` 的无常驻 `Win + R` 启动器）**：通过加入用户 `PATH` 的原生快捷方式目录管理可执行程序、目录与网址三类入口；关联 Scoop 应用时维持升级不变的当前版本联接路径，支持安装引导绑短名、界面卸载及显式对账清理失效托管项，同时兼作无头 CLI 启动白名单；支持单选经典右键菜单“添加到 WinRack”、Run 页拖拽多目标批量添加、系统保留词与同名命令遮蔽检测。
    *   **AI & CLI（无头同步工具与 `SKILL.md`）**：由同步控制台程序 `winrack.exe` 与桌面端共享核心业务与跨进程锁，v1 交付 `--json` CLI 与 `SKILL.md` 格式导出；强制执行 `L0`–`L3` 权限分级、输出长度截断、基于最新注册表环境启动受管可执行文件，并在桌面端提供 CLI 可用性检查、安全策略说明与变更审计日志浏览。
*   **配置路径保持、统一代理中心与可逆快照**：Scoop 与 `vfox` 默认配置文件目录及文件名保持不变；`WinRack` 仅在独立数据根管理 `settings.json`（含可选的 WinRack 统一网络代理中心配置：支持跟随系统/直连/自定义三态、凭据经 Windows DPAPI 加密持久化、按 `Settings → Scoop → Vfox` 锁序自动转换格式同步并支持单域覆盖）与 `shortcuts.json`，写入外部系统配置及用户 `$PROFILE` / `starship.toml` 前留存多版本回滚快照（支持 `TextFile` 快照，非原子包操作部分提供明确界定提醒）与按角色分文件的脱敏审计日志；支持跟随系统、简体中文、English、繁體中文四态界面切换；全仓零编译警告且核心库单元测试行覆盖率 `≥ 80%`。

## Non-Goals

*   **不做旧 `nTrun` 文件兼容与常驻热键弹窗**：不解析 `.ini`/`.nbs` 旧启动器配置，不实现全局热键常驻搜索浮窗。
*   **不做 MSIX 打包与微软商店上架**：不采用隔断宿主机 `Win + R` 与用户态经典右键的 MSIX 容器。
*   **v1 不做原生 STDIO MCP 服务端、异步后台 CLI 与 `NativeAOT` 双运行时**：无头 AI 接入在 v1 聚焦同步 `--json` CLI 与 `SKILL.md`（原生 STDIO MCP 服务端与安全异步任务模型延后至 v1.1）；命令行共享桌面端 `.NET 11` 运行时，不另编独立原生运行时副本；不自动改写外部 AI 客户端或 IDE 私有配置，不内置聊天框。
*   **v1 不做 Windows 11 现代第一层右键菜单、右键多选及 `PATHEXT` 注册表改写**：v1 仅提供用户态单选经典右键菜单，多文件导入通过界面拖拽完成；Windows `Win + R` 原生解析 `PATH` 中的 `.lnk`/`.url`，禁止向 `HKCU\Environment\PATHEXT` 写入值以免覆盖遮蔽系统级 `.EXE/.CMD/.BAT` 扩展名。
*   **v1 不做 `vfox` 多项目目录监听与静默 Shell Profile 修改**：不构建跨目录项目列表监听器，严禁静默改写任何外部用户脚本；仅允许在桌面 GUI 经用户显式勾选或二次确认弹窗授权后，以 `# >>> WinRack managed block >>>` 独立围栏块幂等写入 PowerShell `$PROFILE` 并免管理员设置 `Set-ExecutionPolicy RemoteSigned -Scope CurrentUser`（写前留存 `ChangeJournal` 快照、自动跳过围栏外重复行并支持一键移除）；无头 CLI（`winrack.exe`）、`.bashrc`、CMD `AutoRun`、`HKCU\Environment\PATHEXT` 与 Windows Terminal `settings.json` 仍严格禁止自动写入；不在界面暴露 `use -s`、`upgrade`（Scoop 托管版由 Scoop 升级）与 `exec`。
*   **v1 不扩展通用第三方包管理器后端**：`Apps` 域不接入通用 `winget`、`Chocolatey` 或 `conda` 包管理后端；仅允许在桌面 GUI 经用户显式点击时针对 **`Microsoft.WindowsTerminal`** 与 **`Microsoft.PowerShell`** 两个系统终端基础设施封闭白名单 ID 触发一次性 `winget install`（无 `winget.exe` 时自动降级跳转 Microsoft Store）。

## Open Questions

当前无未决阻塞问题。

## Critical User Journeys (CUJs)

### CUJ 1: 单主窗内嵌 4 步引导、目录自选与终端/Scoop/`vfox`/快速启动初始化

*   **Given**: 一台未安装 Scoop 或缺少核心运行条件的 Windows 11/10 用户机，未开启长路径与开发者模式，用户首次启动 `WinRack.App.exe`。
*   **When**: 用户在单主窗 `MainWindow` 全幅内嵌的 4 步按软件拆分向导（`OnboardingPage`，无独立次级引导窗口）中依次完成：步骤 1 终端工具（Windows Terminal / PowerShell 7 就绪检查与官方引导）与可选下载代理（可勾选保存并同步为 WinRack 统一代理） → 步骤 2 Scoop 目录（本地存在 NTFS `D:\` 且未装时预填 `D:\Applications\Scoop` / `D:\Applications\ScoopGlobal`，清空即走官方默认路径）与基线初始化项 → 步骤 3 `vfox` 开关、SDK 目录（`D:\Applications\vfox-sdks` 或清空走默认）与折叠高级优化项 → 步骤 4 `Win + R` 快速启动、折叠的 5 项可选终端增强工具与条件显隐的 PowerShell `$PROFILE` 围栏块写入确认，并启动执行。
*   **Then**:
    *   向导先按需通过临时官方安装脚本（离散传参 `-ScoopDir` / `-ScoopGlobalDir`，结束后清理）安装 Scoop；随后**前置检查** Windows 长路径与开发者模式，通过受限权限 UAC 提权通道引导用户确认开启，以满足后续 `vfox` 创建目录符号链接的系统权限条件。
    *   若用户拒绝 UAC 提权或网络不可达，向导不阻断主窗口进入：`Apps` 与 `Run` 正常工作，`SDKs` 域明确降级展示未就绪原因与手动修复入口。
    *   前置条件或基础环境探测就绪后，检查 `git` 与 `vfox` 状态并按需幂等安装（本机已装 `vfox >= v1.1.0` 则直接复用；若已有非 Scoop 安装的低于 `v1.1.0` 版本则提示用户按原安装渠道或改用 Scoop 升级，不静默覆盖）；随后安装已勾选的优化工具与可选终端效率组件，原子覆写 Scoop 与 `vfox` 配置文件，注册可选的 `Win + R` `PATH` 与单选经典右键，并在用户显式勾选且存在需要激活的组件时以独立围栏块幂等写入 PowerShell `$PROFILE`（自动开启 `CurrentUser` `RemoteSigned` 并留存快照），完成后平滑切入常规工作台。

### CUJ 2: 安装与更新 Scoop 桌面应用、按需占锁协调与显式死链清理

*   **Given**: `WinRack` 已就绪，用户在 Apps 探索页发现包含桌面启动入口的应用（如已添加对应源的 `wechat`），或准备更新一批包含正在运行程序的 Scoop 软件。
*   **When**: 用户完成安装并在引导弹窗中绑定短命令 `wx`；随后点击单个「更新」或「一键更新全部」（含运行中软件或 `WinRack` 自身）；最终用户在界面内卸载或于外部终端卸载该软件。
*   **Then**:
    *   绑定前校验 `wx` 不命中系统保留词且不被现行系统/用户 `PATH` 同名程序遮蔽，写入带有托管归属标记与未展开当前版本联接路径的快捷方式条目，同时呈现该软件包声明的 `notes` 提示。
    *   关闭 `WinRack` 主界面后（后台零常驻），在 `Win + R` 输入 `wx` 即可拉起微信；升级新版后 `wx` 仍指向 `current` 联接继续可用。
    *   平时概览与应用列表不轮询也不展示被动“运行中”角标；仅在点击更新时按需瞬时扫描占用 `<ScoopRoot>\apps\<app>\` 的进程：优先批量更新所有空闲软件，对更新 Scoop 托管 `pwsh` 自动切至系统 `powershell.exe` 防自锁（P0），对占用中的桌面应用弹出协调弹窗引导优雅关闭 → 更新 → 按 `current` 联接自动重开（P1），对处于 Scoop 目录内的 `WinRack` 自身则引导经用户确认的一次性短命脱离进程完成关闭、更新并重启新版（P2）。
    *   在界面内卸载同步清理 `wx`；若在外部命令行卸载，`winrack doctor` 等只读检查仅标记失效链接而不自动删除文件，待用户在桌面端 Run 页或命令行执行显式对账后才移除失效托管条目，仅操作清单内归属 `WinRack` 的文件。

### CUJ 3: 单选经典右键与界面拖拽收纳非 Scoop 本机程序、目录或网址

*   **Given**: 用户在设置页启用了经典右键菜单集成；桌面存有非 Scoop 软件快捷方式（`.lnk`）、工作目录或本地可执行程序。
*   **When**: 用户右键单个文件/快捷方式点击“添加到 WinRack”（或将多个目标拖入桌面端 Run 页拖拽区），输入别名并保存。
*   **Then**:
    *   桌面右键菜单仅在单选时展示（多选文件统一走 Run 页拖拽批量弹窗）；常规 `.lnk` 自动解析目标路径、参数、工作目录与图标（命中 Scoop 目录时自动规范回 `current` 联接，遇到 MSI 广告快捷方式或 UWP 应用则明确提示暂不支持）。
    *   保存后条目即时写入快捷方式托管目录并对 `Win + R` 与无头白名单同时生效；在设置中关闭右键菜单开关或卸载软件时完整移除写入 `HKCU` 的注册表键与托管 `PATH` 条目。

### CUJ 4: `vfox` 全局 SDK 单击快切、单版本复制路径、目录迁移、`.vfox.toml` 导出与 `PATH` 冲突诊断

*   **Given**: 本机 `vfox` 已安装 `java`（`8`、`21`，当前全局为 `8`）与 `nodejs`（`16`、`18`、`24`），且系统或 Scoop 中另装有冲突的 `openjdk`。
*   **When**: 用户在 SDKs 页查看当前全局版本、点击某版本行「复制路径」供 IDE 配置、单击将 `java` 切换为 `21`、必要时触发 `vfox migrate` 迁移 SDK 存储目录，随后勾选 `java 21` 与 `nodejs 24` 复制或导出 `.vfox.toml` 至已含旧配置的项目目录，最后执行环境冲突诊断。
*   **Then**:
    *   语言卡片高亮标注各语言当前全局版本；单次点击切换即同步更新全局设置并发送系统环境变更广播，提示用户根据自身是否启用 Shell Hook 选择重开终端或刷新会话；单版本「复制路径」经 `vfox info --json` 精确解析 `.Home` 目录写入剪贴板；修改 `storage.sdkPath` 时弹窗区分「仅修改配置」与「执行 `vfox migrate` 迁移现有 SDK」。
    *   `.vfox.toml` 生成器遵循“跨语言多选、同语言互斥”，并将本机短别名反解为精确版本号；导出遇目标目录已存在 `.vfox.toml` 时弹窗询问“仅增量合并 `[tools]`（保留原有注释与其他段落）”或“覆盖”。
    *   诊断引擎合并 `vfox doctor` 原生输出与 Windows 有效 `PATH` 顺序枚举，定位压制 `vfox` 的同名 `java` 来源并给出修复指引（如卸载 Scoop 重复运行时、调整 `path.mode` 或 `vfox` 外部链接），并直接在 `SDKs` 页的「vfox Shell 集成」卡片内完成显式确认的 PowerShell `$PROFILE` 局部围栏合并（保留「终端工具」页已启用的 PSReadLine / Starship / zoxide）或多 Shell 只读片段复制。

### CUJ 5: 桌面端关闭状态下的无头命令行协同

*   **Given**: 桌面端完全关闭；用户已将 `WinRack` 导出的 `SKILL.md` 配置给支持终端的 AI 编程助手。
*   **When**: AI 依次调用 `--json` 命令行获取摘要、搜索本地索引、从官方核心源同步安装命令行工具，并调用受管启动命令拉起已登记应用。
*   **Then**:
    *   所有无头查询输出严格遵守上界截断与合法 JSON 格式；写命令受跨进程锁约束，若遇桌面端正占锁则在短等待超时后返回 `LOCK_BUSY` 及占锁信息。
    *   无头通过 Scoop 安装被划归为开发运行时的包时拒绝并提示改用 `sdk install`（但放行对已有 Scoop 运行时执行 `uninstall` 以便自动清理冲突）；尝试添加第三方源、未登记任意本地路径启动、跳过哈希校验或执行回滚等动作一律返回 `REQUIRES_INTERACTIVE_GUI` 并引导至桌面端确认。
    *   启动已登记可执行应用前从注册表重建环境块并合并白名单隔离变量；操作记录按进程角色写入脱敏审计日志；用户或工具按 `Ctrl+C` 退出时绑定作业对象立即结束关联子进程树。

### CUJ 6: 存量 Scoop 优化检查、统一代理同步、桌面端 `WinRackMcp (Beta)` 管理与多版本快照回滚

*   **Given**: 已装 Scoop 但尚未开启加速下载与归档/MSI 解压工具的存量用户，在桌面端查看优化检查建议、在设置页配置统一网络代理、进入 `WinRackMcp (Beta)` 页面导出 `SKILL.md`，或需要撤回早先一次配置（含 `$PROFILE` 或 `starship.toml`）更改。
*   **When**: 用户在优化列表勾选条目启用优化并对不适用项点选“忽略”（已忽略项显示“恢复”，已通过项仅展示“已就绪”徽章）；在设置页切换统一代理模式并点击「一键同步到 Scoop 与 vfox」；在 `WinRackMcp (Beta)` 页复制 `SKILL.md` 并检索审计记录；随后在设置页回滚列表选取更早快照执行还原。
*   **Then**:
    *   所有优化均在用户显式点击前不改写既有配置文件，忽略条目持久保存不再弹窗提示。
    *   统一网络代理按 `Settings → Scoop → Vfox` 锁序将 DPAPI 加密持久化后的代理偏好自动格式转换并直写 Scoop/vfox 配置文件（零命令行凭据泄露），且 Scoop 与 `vfox` 配置页均展示同步状态徽章与「从 WinRack 同步」入口（概览页不再重复占位展示独立代理卡片）。
    *   `WinRackMcp (Beta)` 页面准确展示 `winrack.exe` 就绪状态与策略规则，并能将不同进程角色产生的审计日志按时间归并展示。
    *   回滚前对比目标配置（含 JSON、YAML、文本文件 `$PROFILE`/`starship.toml` 与受管注册表键值）自快照生成后是否被外部工具改动，若有外部新变更则明确弹出确认警告，经确认后仅恢复快照涵括内容（原不存在的文件在回滚时干净删除，并清楚声明已下载/卸载的软件本体不受回滚覆盖）。

## Technical Plan (Architecture)

### 1. 解决方案结构与模块化边界

`WinRack` 采用 **4 个正式工程 + 4 个测试工程** 的紧凑模块化单体结构，全仓禁用反射式 JSON 序列化。桌面端 `WinRack.App.exe` 采用自包含 `.NET 11` 分发，同目录 `winrack.exe` 共享该运行时并启用 ReadyToRun 预编译。

```text
+----------------------------------+      +-----------------------------------+
|  ChonkyBird.WinRack.App (WinUI3) |      |  ChonkyBird.WinRack.Cli (Sync Exe)|
|  WinRack.App.exe                 |      |  winrack.exe (--json & Human CLI) |
+----------------+-----------------+      +----------------+------------------+
                 |                                         |
                 v                                         |
+----------------------------------+                       |
|  ChonkyBird.WinRack.Presentation |                       |
|  UI-Free ViewModels & Services   |                       |
+----------------+-----------------+                       |
                 |                                         |
                 +--------------------+--------------------+
                                      v
+-----------------------------------------------------------------------------+
|  ChonkyBird.WinRack.Core (Zero WinUI & Zero MVVM References)                |
|                                                                             |
|  [Orchestration]  PackageDomainClassifier · PathConflictAnalyzer            |
|                   BootstrapOrchestrator · HeadlessPolicyGuard · Launcher    |
|                   UnifiedProxyService · Terminal (Profile/Infra/Starship)   |
|                   Updates (OnDemandInspector · P1 Coordinator · P2 Updater) |
|        -------------------------------------------------------------        |
|  [Scoop]                   [Vfox]                     [Launcher]            |
|  Workspace & Catalog       Direct vfox Runner         User PATH ShortcutDir |
|  Unified CheckupEngine     YAML Config & TOML Export  Native COM .lnk/.url  |
|  Notes & P0 pwsh Routing   Doctor, Migrate & Snippets Collision & Reconcile |
|        -------------------------------------------------------------        |
|  [Foundation]  Single DataRoot · CrossProcessLocks · AtomicWrite & Snapshots|
|                ProcessRunner (JobObject & EnvBlock) · DPAPI & ProcessQuery  |
|                Audit & PerRoleLogs · ManualUpdateChecker                    |
+-----------------------------------------------------------------------------+

Tests:
  Core.Tests (xUnit v3 + MTP) · Presentation.Tests · Cli.Tests · Architecture.Tests
```

**工程与域隔离边界（由 `Architecture.Tests` 的 `ArchUnitNET` 规则强制验证）**：
*   `WinRack.Core`、`WinRack.Presentation` 与 `WinRack.Cli` 不得引用 WinUI / `WindowsAppSDK`；`WinRack.Core` 与 `WinRack.Cli` 不得引用 `CommunityToolkit.Mvvm` 或视图层。
*   `WinRack.Core` 内部划分为三个互不依赖的业务领域命名空间（`Scoop`、`Vfox`、`Launcher`），彼此零直接引用，跨领域协同全部收敛于 `Orchestration`；与产品顶层的 5 个功能工作区（`Apps`、`SDKs`、`快速启动 (Run)`、`终端工具 (Terminal)`、`WinRackMcp (Beta)`，辅以 `概览` 与 `设置`）及基础层中的 4 个并发锁域（`Settings`、`Scoop`、`Vfox`、`Launcher`）各自保持清晰职责对应。
*   `WinRack.Cli` 严禁引用或解析 GUI 专属 `L3` 编排服务（`ManagedProfileWriter`、`DetachedSelfUpdateLauncher`、`TerminalInfraInspector`、`AppUpdateCoordinator`），由 `Architecture.Tests` 强制守卫。
*   视图层禁止多参数协调门面代创建子视图模型（`Presentation` 层 `*ViewModel` 命名禁止包含 `Coordinator` 或 `Facade`），各子页面与弹窗视图模型经依赖注入直接装配。

### 2. 数据隔离、并发控制、可观测性与回滚机制（`Core.Foundation`）

*   **上游配置路径保持**：Scoop 默认配置（`~/.config/scoop/config.json` 或尊重 `XDG_CONFIG_HOME`）与 `vfox` 默认配置（`~/.vfox/config.yaml` 或尊重 `VFOX_HOME`）保留原目录与原文件名，仅执行用户触发的读写操作，不搬迁、不重命名；卸载 `WinRack` 后上游 CLI 保持完整独立可用。
*   **统一数据根与防环境变量劫持**：默认解析链路为 `程序同目录 .portable 标记或既有 data/ 目录 → 默认用户目录 %USERPROFILE%\.winrack\`；仅当显式同时开启沙箱允许标志环境变量时才读取 `WINRACK_HOME`，避免无头命令被恶意进程借 `WINRACK_HOME` 篡改启动白名单。`WinRack` 自身仅管理 `settings.json` 与 `shortcuts.json` 两份核心配置，其余目录为锁、快照、索引缓存、三角色日志与按角色分片审计日志。
*   **固定加锁序与并发读租约**：按资源域拆分 `Settings`、`Scoop`、`Vfox`、`Launcher` 四把排他写锁，以“写句柄排他、读句柄共享”方式持有（进程崩溃由操作系统内核即时回收），同时强制约定全局加锁顺序 **`Settings → Scoop → Vfox → Launcher`** 防止多域嵌套死锁；提权工作进程不请求域锁，由调用方父进程代持。写入锁租约时定长截断并刷盘，等待方以只读兼容方式提取简明占锁摘要供阻塞提醒。
*   **按角色分片审计与多版本快照**：滚动运行日志与操作审计日志均严格按进程角色（`gui`、`cli`、`uac`）分文件写入（每文件定容/按期淘汰），避免跨进程追加竞争与单行交错损坏；改动外部配置或受管注册表键值前留存多版本快照，支持桌面端浏览、冲突预检与单步还原，无头命令行仅开放快照只读查询。
*   **共享进程作业隔离与环境重建**：通用进程执行器绑定 Win32 Job Object 确保退出与中断不遗留子进程；环境重建器先通过系统 API 从最新系统/用户及易失注册表重建并展开变量，再仅叠加进程白名单内的测试/代理与会话变量，统一服务于需要最新环境变量的内部编排与受管可执行文件启动。
*   **全局未捕获异常兜底与配置自愈**：桌面端、命令行与提权工作进程统一挂载顶层与全局未捕获异常钩子，经脱敏刷盘落日志（命令行 `--json` 仍返回合法 JSON 错误信封、提权端优先删令牌并回传错误帧）；本地配置文件损坏或遇更高版本 Schema 时保留 `.corrupt-*.bak` 备份并阻断盲目覆写；桌面主窗关闭前拦截在途任务并经作业对象有序回收资源。

### 3. 五功能工作区垂直架构（`Apps` / `SDKs` / `快速启动` / `终端工具` / `WinRackMcp (Beta)`）

#### 3.1 Apps 域（`Core.Scoop` & `Apps` 视图）
*   兼容 Scoop v0.6.0 与旧版双格式元数据及目录联接解析；采用紧凑本地编译索引缓存目录清单，读取前仅解析本地桶实际 Git 引用（兼容分支符号引用、`packed-refs`、worktree 与非 Git 本地目录文件时间戳）执行按桶增量更新。
*   将系统健康检查（核心工具、NTFS 文件系统、`PowerShellVersionRule`、`WindowsTerminalRule`）与推荐优化规则（`aria2` 下载三档默认 `split=8`、`7zip` 与 `lessmsi` 解压、`BaselineScoopPolishRule` 对应的 `use_isolated_path`/`use_sqlite_cache`/`show_update_log`/`autostash_on_conflict`、官方 `extras` 源、长路径与开发者模式）统一归入单一配置检查引擎，复用检测、修复、提权与按规则 ID 持久化“不再提醒”。
*   写操作遇到针对 Scoop 托管 `pwsh` 的更新/卸载/重置/清理或全量更新时，自动路由至系统 `System32\WindowsPowerShell\v1.0\powershell.exe` 防止文件自锁（P0）；`Apps` 视图拆分为已装列表、全量探索、软件源与维护检查四个独立子页面，接入底部任务日志抽屉与统一代理同步入口。

#### 3.2 SDKs 域（`Core.Vfox` & `SDKs` 视图）
*   直接构建面向 `vfox.exe`（要求 `>= v1.1.0`）的薄封装具体服务，所有写命令直传精确版本并关闭标准输入防止交互卡死。若已有 `vfox` 非 Scoop 安装则仅在 Scoop 内置引导外提醒升级，由 Scoop 安装的版本统一经 Scoop 更新。
*   视图覆盖当前全局高亮与单击切换（连带系统环境广播与终端提示）、插件源与版本装卸（支持 `--use` 与 `--as`）、单版本精确目录复制（`vfox info --json` 解析 `.Home`）、`vfox migrate` 存储目录迁移、`vfox link --detect`/`link` 外部链接、短别名管理、`vfox doctor --json` 集成与内置的「vfox Shell 集成」卡片（支持显式确认的 PowerShell `$PROFILE` 局部围栏合并，与「终端工具」页的 PSReadLine/Starship/zoxide 互不覆盖，同时提供 Git Bash / Nushell / CMD + Clink 只读片段复制）。
*   `config.yaml` 采用 `VYaml` 只读解析展示全量核心配置（含 `cache.availableHookDuration`、`gitignore.enable`、`diagnostics.onUse`、`github.baseUrl` 及默认留空的 `path.preserve`）；写入无凭据项优先调用原生 `vfox config` 保留注释，同步含凭据的统一代理则通过轻量按行更新直改目标行+原子替写（避免命令行明文泄露账号密码）。`.vfox.toml` 生成器采用 `Tomlyn` 语法树支持跨语言多选、同语言互斥、反解精确版本及对既有文件的保留注释增量合并。

#### 3.3 Run 域（`Core.Launcher` & `Run` 视图）
*   在加入用户 `PATH` 的统一数据根运行目录下以源生成 COM 生成 `.lnk`（禁用分布式链接跟踪以保留 Scoop `current` 联接不随升级展开版本号）与 `.url` 入口；不写入用户级 `PATHEXT`。
*   创建别名强制校验系统保留词黑名单与系统/用户 `PATH` 遮蔽；明确分离只读状态检查（`doctor`）与托管清理（`reconcile`，仅按清单删除已失效的 `ScoopManaged` 条目，不触碰非托管手工文件）。
*   用户态经典右键菜单显式限定仅单选触发并安全处理磁盘根目录引号转义；多文件批量添入统一由 Run 页拖拽区承载；安装卸载弹窗均支持直接绑定与清理快捷启动。

#### 3.4 WinRackMcp (Beta) 域（`Core.Orchestration`、`WinRack.Cli` & `AiCliPage` 视图）
*   **同步无头与权限边界**：v1 命令行全同步执行，无头白名单除校验官方三源名称（`main`/`extras`/`versions`）外，须校验本地 `.git/config` 的 `origin` URL 确认为官方 `ScoopInstaller` 仓库，降低通过改写配置目录名或恶意本地源绕过策略的风险；同时面向 `PackageDomainClassifier` 仅拦截 `app install` 引导至 `vfox`，允许 `app uninstall` / `update` 以支持无头自动清理被诊断出的冲突包。
*   **环境诊断与冷机引导顺序**：按 Windows 有效 `PATH` 顺序枚举同名程序来源并合并 `vfox doctor --json`；冷机引导坚持在安装或首次使用 `vfox` 前引导完成长路径与开发者模式前置 UAC 开启。
*   **桌面 `WinRackMcp (Beta)` 视图**：提供 `winrack.exe` 命令行就绪检查、`SKILL.md` 文件导出与复制、无头 `L0`–`L3` 策略说明，以及按时间归并排序的三角色脱敏审计日志查阅。

#### 3.5 终端工具、统一代理中心与更新占锁协调（`Core.Orchestration`）
*   **终端工具（`Core.Orchestration.Terminal` & `TerminalToolsPage`）**：提供 Windows Terminal 与 PowerShell 7 只读探测、完整可执行路径展示与一键复制及封闭双 ID（`Microsoft.WindowsTerminal`、`Microsoft.PowerShell`）WinGet / Microsoft Store 引导、PowerShell 官方环境变量开关、5 项可选终端增强工具（`starship`、`zoxide`、`fzf`、`bat`、`jetbrains-mono-nerd-font`）与 Starship 官方预设套用（覆写前留快照）；PowerShell `$PROFILE` 写入采用 `CompositeProfileSnippetGenerator`（严格按 `PSReadLine → Starship → vfox → zoxide` 顺序拼接）与 GUI 专属 `ManagedProfileWriter`（独立围栏块 `# >>> WinRack managed block >>>`、支持局部组件更新以实现「终端工具」页与「SDK」页互不覆盖、免管理员 `CurrentUser` `RemoteSigned`、GPO 锁定温和降级、围栏外去重、写前快照与一键移除）。
*   **WinRack 统一网络代理中心（`Core.Orchestration.Proxy`）**：在 `settings.json` 持久化 `跟随系统 / 直连 / 自定义` 代理偏好（含凭据时经 `Win32DataProtectionInterop` 调用 Windows DPAPI 当前用户作用域加密，零新增 NuGet 依赖），按 `Settings → Scoop → Vfox` 锁序自动执行格式转换（Scoop 剥离 `http://` 协议头、vfox 保留完整 URL、SOCKS5 兼容性警示），并支持 Scoop/vfox 配置页查看同步状态、一键从 WinRack 同步或独立覆盖。
*   **按需进程占锁协调与脱离式自更新（`Core.Orchestration.Updates`）**：`RunningAppProcessInspector` 严格按需经 `Win32ProcessQueryInterop`（`QueryFullProcessImageNameW`，单次 ~2–5 ms，绝不后台轮询）定位占用 `<ScoopRoot>\apps\<app>\` 的进程；`AppUpdateCoordinator`（P1）在点击更新时优先更新空闲软件，再弹窗引导对占用应用执行优雅 `CloseMainWindow` → 更新 → 按 `current` 联接自动重开（严禁开启 `ignore_running_processes`）；`DetachedSelfUpdateLauncher`（P2，仅注册于 `ProcessRole.Gui`）负责 Scoop 目录内 `WinRack` 自身的一次性短命脱离进程升级。

### 4. 桌面端壳层与三语国际化

*   **单主窗两态桌面壳层与可操作概览驾驶舱（`WinRack.App` + `WinRack.Presentation`）**：采用「概览 + 五功能工作区（`应用` / `SDK` / `快速启动` / `终端工具` / `WinRackMcp (Beta)`）+ 底部设置与任务日志抽屉」导航结构；概览页采用一站式可操作驾驶舱布局（顶部环境就绪胶囊条 → 4 列 KPI 卡片 → 全宽 4 列「全局 SDK 快速切换（`vfox use -g`）」与 `.vfox.toml` 导出 → 底部 50/50「待更新 Scoop 应用（直连 P1 占锁协调更新）」与「跨领域健康与配置待办」双栏，移除独立代理占位卡片）；全应用统一采用区块级 `HelpInfoButton`（`ⓘ` 知识库气泡）收纳底层配置键、安全机制与技术原理说明，并采用固定占位高度 `ProgressBar` 与原位集合同步消除刷新抖动。取消独立 `OnboardingWindow`，改由 `MainWindow` 通过 `IsOnboardingFullScreen` 两态切换承载首次冷启动全幅 4 步内嵌向导 `OnboardingPage`（冷启动态隐藏侧栏、全局搜索与底部任务抽屉，复用同一 `TitleBar`、Mica/Acrylic 材质、`FilePickerService`、`DialogService` 与 `AppWindow.Closing` 在途任务拦截）。Windows 11 默认采用 Mica 材质，兼容 Windows 10 19041+ 时回退至亚克力或主题纯色笔刷，全界面自动适配浅色、深色与系统高对比度字典。通过 `AppInstance` 单实例标识并经线程池卸载重负载激活转发，避免界面卡死；主窗口最小尺寸 `960 × 640`，恢复窗口位置时按 `DisplayArea` 校验当前可见工作区防多屏断连越界；全界面纯图标控件配齐本地化 `AutomationProperties.Name` 与 `ToolTip`，统一支持 `Ctrl+F`、`F5` 与 `Esc` 快捷键。
*   **共享三语体系**：错误码说明及跨端共用提示文本收敛于 `WinRack.Core` 内置 `zh-CN`/`en-US`/`zh-TW` `.resx` 资源，由共享运行时的 `WinRack.Cli` 与 `WinRack.Presentation` 共同零反射读取；桌面界面专属文案留存 `.resw`，启动 XAML 前同步读取 `settings.json` 重设首选项语言，并在打包期裁剪非三语系统 `.mui` 区域目录；命令行启动前同步读取 `settings.json` 设置 `CultureInfo.CurrentUICulture`，并强制无 BOM UTF-8 标准输出编码以防中文系统代码页乱码或 BOM 破坏 JSON 解析；并在 CI 单元测试中强制校验三语 `.resx` 与 `.resw` 键集合完全一致。

## Alternatives Considered

### Alternative A: 兼容旧 `nTrun` 数据文件或构建常驻快捷键搜索框

*   **Pros**: 便于迁移少数旧 `nTrun` 配置，或支持任意热键即时呼出搜索浮窗。
*   **Cons**: 旧 `nTrun` 配置存在跨版本私有格式断层；常驻热键弹窗违背“平时零后台进程、零常驻内存”的核心定位。
*   **Reason for Rejection**: 未采纳。仅保留零后台常驻系统 `PATH` 启动理念，以单一清单管理配合保留词和遮蔽检测保护现有系统命令。

### Alternative B: `Win + R` 入口采用 `.cmd` 垫片、转发器 `.exe` 硬链接或原生注册表 `App Paths`

*   **Pros**: `.cmd` 垫片无需 COM 接口且全终端天然免 `PATHEXT`；转发器 `.exe` 无后缀直调兼容性高；`App Paths` 免去用户 `PATH` 变动。
*   **Cons**: `.cmd` 垫片在拉起桌面 GUI 软件时会闪出控制台黑窗且无法内嵌软件图标；自定义转发 `.exe` 在首发取得开源签名之前面临较高的安全软件误报风险且需随新程序版本重发多份；`App Paths` 既不支持目录/网址与参数也无法在主流终端中直接按短名运行。
*   **Reason for Rejection**: 未采纳。统一使用原生 `.lnk` 与 `.url` 文件承担，既原生支持程序带参、目录、网址与图标且无黑窗闪烁，也避开未签名自定义转发二进制的风险。

### Alternative C: v1 即引入 Sparse Package + Win11 第一层现代右键菜单及多选管道集成

*   **Pros**: 可在 Windows 11 右键第一层免展开直接点击，并支持资源管理器多选右键添入。
*   **Cons**: Sparse Package（外部位置包）仍要求代码签名（含自签或公开签名证书）并维护原生 `IExplorerCommand` COM 扩展 DLL 注入资源管理器（容易在卸载/更新时锁文件）；经典右键若放开多选则会由资源管理器并发拉起多个完整 WinUI 进程实例引发资源争用与冷启竞态。
*   **Reason for Rejection**: 未采纳纳入 v1。首版采用零额外 DLL 与免签名的单选经典右键配合桌面端拖拽批量录入，待后续接入代码签名后再评估可选 Sparse Package 现代菜单拓展。

### Alternative D: v1 同步交付原生 STDIO MCP 与异步后台 CLI

*   **Pros**: 支持无终端权限的桌面 AI 客户端直接连入。
*   **Cons**: 短命控制台退出即随作业对象终止子进程的防残留约定，与异步命令行返回作业 ID 后立刻退出在生命周期上互斥；硬拆独立后台一次性守护进程、跨进程取消通道与孤儿作业恢复将大幅扩张首版安全与测试面积，而 MCP 服务亦同步引入协议适配器依赖与超长会话维护成本。
*   **Reason for Rejection**: 未采纳纳入 v1。首版专注高可靠同步 `--json` CLI 与 `SKILL.md`（已覆盖所有支持终端命令行的 AI 助手），将原生 STDIO MCP 与完整分离异步架构统筹安排至 v1.1。

### Alternative E: `winrack.exe` 采用独立 `NativeAOT` 单文件编译 vs 共享同目录 `.NET 11` 运行时

*   **Pros**: 独立 `NativeAOT` 编译可将无头单文件命令行冷启动缩至最短并允许独立拷出安装目录单独分发。
*   **Cons**: 虽然核心工程已禁用反射式 JSON 并选用源生成配置库，但同目录桌面程序 `WinRack.App.exe` 已经必须打包完整的自包含 `.NET 11` 运行库；为 `winrack.exe` 启用第二套独立 `NativeAOT` 编译会在安装包内平白增加一份重复机器码运行时体量，并使第三方命令行/YAML/TOML 依赖在构建流水线上同步承受两套不同的工具链与剪裁验证开销。
*   **Reason for Rejection**: 未采纳。`winrack.exe` 作为随桌面端配套分发的工具，改为共享同目录 `.NET 11` 运行时并开启 ReadyToRun 预编译，在不增大包体与双工具链成本的前提下满足 `< 200 ms` 命令行响应要求。

### Alternative F: 对 `vfox` 静态逆向扫盘，或提前预设 `mise` 多后端通用抽象

*   **Pros**: 静态扫盘免去子进程开销；提前预设抽象似乎方便未来多后端接入。
*   **Cons**: `vfox` 环境变量依赖运行时计算，静态扫盘易失真；当前仅有一个真实后端时提前抽象带有 `vfox` 独有语义的方法（如插件索引、短别名、`.vfox.toml`）只会增加空壳封装。
*   **Reason for Rejection**: 未采纳。通过专用 `IVfoxService` 直调原生 CLI，未来接入第二个真实引擎时再抽象共性接口。

### Alternative G: 极简单份 `.bak` 备份（放弃回滚历史、审计与结构化 YAML/TOML 保留注释合并）

*   **Pros**: 仅靠修改前覆盖 `.bak` 并去掉审计页面和额外配置库可缩减核心工程代码量与依赖数。
*   **Cons**: 单份 `.bak` 会在连续两次操作后丢失初始版本，无法支持多步还原与无头变动溯源；不使用结构化语法树处理 `.vfox.toml` 则无法在保留项目原有注释与其他节配置的前提下增量写入新版工具依赖。
*   **Reason for Rejection**: 未采纳。保留完整多版本 `snapshots/` 回滚、按角色拆分的 `audit` 日志以及 `VYaml` + `Tomlyn` 保留注释方案，仅删去单机多余的分布式链路追踪，并将跨进程锁调整为固定加锁序与兼容只读查询，以可控复杂度换取变更安全。

### Alternative H: MSIX / 微软商店分发或采用 `MIT` / `GPL-3.0`

*   **Pros**: 商店提供托管分发与代签；`MIT` 简短，`GPL` 强制衍生开源。
*   **Cons**: MSIX 沙箱隔离阻碍宿主机 `Win + R` 与用户态经典右键集成；`MIT` 缺少专利保护与反制条款，`GPL` 强传染性影响社区库引用。
*   **Reason for Rejection**: 未采纳。坚持 `Apache-2.0` 纯开源与 Unpackaged 三渠道自由分发，并在首个公开正式发布后申请接入免费开源代码签名。

## Non-Functional Requirements

### Security & Privacy
*   **应用层无头分级约束**：CLI 按 `L0`–`L3` 区分能力等级；强制通过校验官方三源 `.git` 远程地址及禁止高危标志位降低提示词注入造成的非预期外部源与路径劫持风险；`launch` 仅受理解 `shortcuts.json` 合法逻辑标识。
*   **受限 ACL 提权、DPAPI 凭据保护与无凭据参数**：提权管道 ACL 限定仅当前用户与管理员访问并禁用跨越提权隔离失败标记，双向校验进程号并用临时受保护文件传递 256-bit CSPRNG 令牌，封闭白名单仅开放系统开关与手动触发目录排除；WinRack 统一代理含凭据时经 `[LibraryImport("crypt32.dll")]` DPAPI（`CurrentUser` 作用域，零新增 NuGet 依赖）加密存盘并在同步至 Scoop/vfox 时直写配置文件；任何代理账密、DPAPI 密文与 UAC 令牌严禁出现在命令行参数、运行日志、审计文件或诊断导出包中。
*   **零遥测、零启动联网与脱敏排障导出**：不集成任何遥测/埋点 SDK，启动期零外网请求、无后台定时版本检查（仅支持设置页用户手动触发单次 GitHub Releases 查询，不自动下载执行）；支持基于标准库 `ZipArchive` 的只读脱敏诊断包导出，默认替换 `%USERPROFILE%` 与代理凭据并排除环境变量表及私有路径明细。

### Performance, Footprint & Token Economics
*   **桌面与命令行资源预算**：在常规 NVMe SSD 环境下，桌面端目标冷启动 `< 500 ms`、Private Working Set `≤ 95 MB`、5,000+ 清单筛选 `< 50 ms`；共享运行时命令行目标冷启动 `< 200 ms`、峰值工作集 `< 35 MB`；进程中止树回收 `< 300 ms`。
*   **无头输出预算**：按 `Math.Ceiling(utf8Bytes / 3.0)` 保守估算截断以保持返回合法完整 `--json`：默认 `summary ≤ 600 tokens`、`find ≤ 2,000 tokens`、安装报错仅保留去控制符的最后 40 行异常段落与退出摘要。

### Rollout, Isolation & Rollback
*   **配置路径隔离与可控离开**：不改变 Scoop 与 `vfox` 原配置目录和文件；变更外部状态前生成快照并在回滚时检测并发外部改动告警；提供专用命令行清理命令与设置按钮，同时保证安装器卸载时完整移除 `WinRack` 创建的经典右键注册表项与用户 `PATH` 条目。
*   **本地化与质量保障**：提供 `zh-CN`、`en-US`、`zh-TW` 三语完整支持，构建强制零警告与核心测试覆盖率门禁。

## Risks & Limits

| 风险 / 边界项 | 技术影响 | 缓解策略 |
| :--- | :--- | :--- |
| **首发前未签名二进制拦截** | `SignPath Foundation` 须在首个公开正式版发布后才可提交申请；在此之前 Windows SmartScreen 会弹窗提示，Windows Defender 实时扫描会拖慢冷启动首测耗时。 | 官网文档公开 SHA-256 校验和与构建可追溯流水线；首发完成即刻提交流水线签名申请；性能门禁记录签名/排除前后两态基线。 |
| **单机应用层信任边界** | 拥有本机文件写权限的 AI 工具可直接改写用户目录 `shortcuts.json` 或 `settings.json`；`L0`–`L3` 属于软件逻辑边界而非 OS 内核级隔离。 | 默认屏蔽无头 `WINRACK_HOME` 覆盖并严格校验官方桶远程 URL；面向高级用户的强安全隔离须由用户在外部 AI 客户端限制文件写范围或借助容器环境运行。 |
| **系统全局开关生效限制与 OTS 上下文** | 非管理员标准账户提权会触发跨账号 OTS（Over-The-Shoulder）凭证框导致原用户文件与日志访问差异；域控 GPO 可禁用开发者模式；`LongPathsEnabled` 对当前已打开进程不生效。 | 提示用户在开启系统级开关后重开相关进程；提权管道及令牌文件显式授予 `BUILTIN\Administrators` 权限；检测到 GPO 策略锁定时引导联系管理员或降级运行非符号链接功能。 |
| **回滚快照非事务性与并发覆写** | `Change Journal` 仅备份配置与受管注册表键值，无法回滚已装卸的软件/SDK 二进制体；且快照之后外部终端可能已更新 `PATH` 或 `config.yaml`。 | 触发回滚前对比当前文件哈希/内容与快照后状态，存在外部新增修改时弹窗提示并发差异并留出人工预览；所有 `run/`、`locks/`、`audit/` 数据设定量淘汰上限防无限膨胀。 |
| **冷机弱网/代理与并发外部操作** | 未装 Scoop 前尚无 Scoop 代理可同步，企业内网冷机无法拉取安装脚本；外部终端并发跑 `scoop update` 与程序写入存在状态竞争。 | 引导向导首步内建独立临时代理输入项直接注入安装进程；外部终端改写由桶索引指纹校验与单文件原子重命名退避自动兜底。 |
| **系统机制固有上限与更新占锁 / 自更新自锁** | Windows `HKCU\Environment\Path` 存在环境变量总长度限制；FAT32/exFAT 分区不支持目录联接；Scoop 托管的 `pwsh`、运行中的桌面应用以及处于自身 Scoop 目录运行的 `WinRack` 在更新时会因进程占用文件句柄触发升级失败。 | 检查规则强制告警非 NTFS 目标盘与路径长度接近上限；**P0** 更新 Scoop 托管 `pwsh` 时自动切至系统 `System32\WindowsPowerShell\v1.0\powershell.exe`；**P1** 点击更新时按需扫描运行中进程（平时零后台轮询），先更新空闲软件再弹窗协调优雅关闭→更新→按 `current` 联接自动重开（禁开 `ignore_running_processes`）；**P2** 无头 CLI 严格拦截自更新并返回 `SELF_UPDATE_REQUIRES_EXTERNAL_SHELL`，桌面 GUI 经用户确认后由一次性短命脱离进程（脱离 `Win32JobObject`，15s 超时保护）完成关闭、更新与重开新版后立即退出。 |

## Additional Resources

*   官方网站与文档入口：https://winrack.chonkybird.com
*   上游开源规范与签名指南：[Scoop](https://scoop.sh)、[vfox](https://vfox.dev)、[SignPath Foundation](https://signpath.org)

## Future Improvements

*   **原生 STDIO MCP 与安全异步任务机制（v1.1）**：基于官方 C# MCP SDK 补充按需随用随起、会话结束即退出的 STDIO MCP 服务端，并配套实现与短命终端解耦的安全异步进度机制及主流 AI 客户端配置安全合并向导。
*   **多源非 Scoop 独立桌面软件发现（v1.1）**：增加面向 JetBrains Toolbox 与系统标准安装注册表的只读探测管道，降低助手重复安装本机已有开发工具的概率。
*   **`vfox` 多项目工作区管理与多后端抽象（v2）**：支持登记多个本地代码仓库集中维护 `.vfox.toml` 版本矩阵，并在确认引入第二引擎（如 `mise`）时从 `IVfoxService` 抽离通用后端接口。
*   **Windows 11 现代第一层右键菜单与 UWP 启动（v2）**：在具备合法开源代码签名后，以独立可选组件形式评估基于 Sparse Package 与 `IExplorerCommand` 的第一层右键菜单，以及 `shell:AppsFolder` UWP 应用启动支持。
*   **跨机环境快照导入与导出（v2）**：支持生成不含凭据令牌的可移植环境迁移清单，快速还原 Scoop 应用、全局 SDK 与 `Win + R` 快捷入口。

--------------------------------------------------------------------------------

## Detailed Implementation Plan

本实施计划面向 `WinRack` 独立 Git 仓库根目录（下文全部源码与测试路径均相对仓库根），按 **Phase 0 → Phase 5** 逐期构建推进，确保每一阶段结束均能**独立通过完整构建与对应测试**，并全面闭合接口契约、数据结构、MSBuild 属性与精确文件边界。

### Detailed Technical Contracts & Specifications

#### 1. Scoop 探测链（User/Global）、`PrimaryExecutablePath` 与 `NotesExtractor`
*   **`ScoopPathResolver`**：同时解析 `UserRoot` 与 `GlobalRoot`（`SCOOP_GLOBAL` → `%ProgramData%\scoop`）：
    1. `settings.json` 中的 `customScoopRoot`（必须验证其下存在 `apps\scoop\current` 目录，否则向 UI 返回失效阻断提示而非静默回退至默认目录创建双份库）；
    2. `SCOOP` 环境变量；
    3. `~/.config/scoop/config.json`（或 `$XDG_CONFIG_HOME/scoop/config.json`）的 `root_path` 字段；
    4. 从当前进程 `PATH` 中扫描 `<dir>\shims\scoop.ps1` 或 `scoop.cmd` 逆推上级目录；
    5. 默认路径 `%USERPROFILE%\scoop`。
*   **`PrimaryExecutablePath`**：按序解析：
    1. 清单 `architecture.<arch>.shortcuts`（其中 `<arch>` 为 `64bit`/`arm64`/`32bit`）→ 退回顶层 `shortcuts` 二维数组的第一个合法条目 `[target, name?, args?, icon?]`；
    2. 若无 `shortcuts` 字段且需提取桌面快捷入口，再检查 `bin` 数组中以 `.exe` 结尾的首个文件（跳过仅含 `shim` 名的纯命令行包装或以 `unins` 开头、含 `uninstall`/`setup` 字样的卸载引导程序）；
    3. 若应用目录下存在 1 个唯一业务 `.exe` 则选中，若存在 ≥ 2 个候选业务 `.exe` 则返回候选列表（GUI 弹窗让用户单选，无头 `winrack run add --scoop` 若未传 `--exe <relPath>` 则报错 `AMBIGUOUS_EXECUTABLE_CANDIDATE` 退出码 `2`）。
*   **`NotesExtractor`**：同时支持 Scoop 清单 `notes` 字段为单个 `string` 或 `string[]`，渲染前统一执行模板变量替换：`$dir` → 应用当前版本目录、`$persist_dir` → 持久化目录、`$version` → 解析后的实际版本号、`$architecture` → 安装架构、`$app` → 应用名。

#### 2. 统一 `CheckupEngine` 双分类规则集
*   `CheckupEngine` 规则实现统一接口 `ICheckupRule`，包含 `RuleId`、`RuleCategory`（`Baseline` 优化建议 | `SystemHealth` 基础检查）、`RequiresElevation` 与 `CanAutoFix`。
*   `Baseline` 规则（新机引导默认勾选；存量用户仅只读比对，通过 `settings.json` `dismissedCheckupRuleIds` 支持单项忽略）：
    *   `BaselineAria2`：安装 `main/aria2`，设置 `aria2-enabled=true`、`aria2-warning-enabled=false`、`aria2-split=8`（评估兼容 `5 / 8 / 16` 三档用户选择）、`aria2-max-connection-per-server=8`、`aria2-min-split-size="1M"`（注：Scoop 官方默认 `aria2-min-split-size` 为 `"5M"`，此处按常规宽带调优为 `"1M"`）；
    *   `BaselineExtractTools`：安装 `main/7zip`（保持 `use_external_7zip=false`——Scoop 官方语义下 `use_external_7zip=true` 表示忽略 Scoop 自管 `main/7zip` 而改用系统 `PATH` 中已装外部 `7z.exe`）、`main/lessmsi`（并向 `config.json` 写入 `use_lessmsi=true` 以替代慢速/易报错的 `msiexec` 解包），推荐伴随安装 `main/innounp` 与 `main/dark`；仅当探测到系统 `PATH` 已存在外部 `7z.exe` 且未装 Scoop `7zip` 时，才于配置项提供可选的 `use_external_7zip=true` 开关；
    *   `BaselineScoopPolish`（`baseline.scoop-polish`）：检测并开启 `use_isolated_path=true`、`use_sqlite_cache=true`、`show_update_log=false`、`autostash_on_conflict=true`（`ScoopConfigStore` 同步正式接管 `aria2-*`、`use_lessmsi`、`use_external_7zip`、`use_isolated_path`、`use_sqlite_cache`、`show_update_log`、`autostash_on_conflict`、`cat_style` 及只读 `global_path`）；
    *   `BaselineExtrasBucket`：检测 `extras` 源并在缺失时执行添加（外网 Git 克隆，不纳入配置原子替换描述）；
    *   `BaselineLongPaths`（`RequiresElevation=true`）：读取/经 UAC 设置 `HKLM\SYSTEM\CurrentControlSet\Control\FileSystem\LongPathsEnabled`（`RegistryValueKind.DWord = 1`）；
    *   `BaselineDeveloperMode`（`RequiresElevation=true`）：读取/经 UAC 设置 `HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\AppModelUnlock\AllowDevelopmentWithoutDevLicense`（`RegistryValueKind.DWord = 1`），若发现受 GPO 策略锁（`HKLM\SOFTWARE\Policies\Microsoft\Windows\Appx`）覆盖则标注受策略限制。
*   `SystemHealth` 规则：
    *   `CoreToolsRule`：检测 `git`、`7zip`、`lessmsi`、`aria2`、`innounp`、`dark` 及 `<ScoopRoot>\cache` 目录读写权限与非阻塞临时锁状态（无写入锁定）；
    *   `DiskHealthRule`：检测 Scoop 与 `WinRack` 所在卷文件系统必须为 `NTFS`（非 `FAT32`/`exFAT`），且可用空间 `≥ 2 GB`；
    *   `PowerShellVersionRule`：检测 `pwsh.exe`（`≥ 7.2` 判为 `Pass`）与系统 `powershell.exe`（`≥ 5.1` 判为非阻断 `Warning`）；移除 `scoop install main/pwsh` 建议，改引导通过 Microsoft Store（`9MZ1SNWT0N5D`）或官方 WinGet MSIX 安装；
    *   `WindowsTerminalRule`（`health.windows-terminal`，`CanAutoFix=false`）：经 `LocalPathGuard` 探测 `%LOCALAPPDATA%\Microsoft\WindowsApps\wt.exe` 与 `PATH` 中的 `wt.exe`，只读检查 `HKCU\Console\%%Startup` 默认终端状态；
    *   `CheckupOutputParser`：解析上述结构化规则结果及外调命令 stderr 关键字形成统一检查摘要。
*   **维护页独立手动操作**：Windows Defender 目录排除仅于 `AppsMaintenancePage` 提供独立手动确认按钮（带安全说明），触发 `ElevatedActionKind.AddDefenderExclusion`，不列入任何自动优化基线或勾选向导。

#### 3. `vfox` 服务契约、`config.yaml` 保注释策略与 `.vfox.toml`
*   **`VfoxPathResolver`**：配置根按顺序探测：`settings.json` 中的 `customVfoxHome` → 环境变量 `VFOX_HOME` → `%USERPROFILE%\.vfox` → `%USERPROFILE%\.version-fox`（若两者并存以 `.vfox` 为主且不搬移原文件）。`vfox.exe` 可执行文件按顺序探测：`customVfoxHome` 内置路径 → `<ScoopRoot>\apps\vfox\current\vfox.exe` → `<ScoopRoot>\shims\vfox.exe` → `PATH` 遍历。每次初始化通过执行 `vfox --version` 解析 SemVer，要求 `≥ 1.1.0`；同时记录 `IsScoopManaged` 布尔标记（命中有 `<ScoopRoot>\apps\vfox\` 前缀即为 `true`，仅 `true` 时允许通过 `WinRack` 发起 `vfox` 本体升级）；Scoop 安装 `vfox` 默认走官方 `main` 源（若目标环境缺失对应清单则回退提示添加官方 `versionfox` 源 `https://github.com/version-fox/scoop-bucket.git`）。
*   **`VfoxConfigStore`（注释保留与无命令行明文凭据）**：
    *   读配置一律使用 `VYaml` 源生成上下文（`VfoxYamlContext`）反序列化 `storage.sdkPath`、`proxy.enable/url`、`path.mode`（`baseline` 为 `v1.1.0` 默认，将既有系统路径移至 `vfox` 之后并保留激活后新增路径如 Python venv；`legacy` 保留首个 `vfox` 目录前的系统路径；`aggressive` 强制 `vfox` 置顶）与 `path.preserve`（默认留空 `[]`）、`legacyVersionFile.enable/strategy`、`registry.address`、`diagnostics.ignore`（支持静默已知合法的 `path.shadowed:<sdk>` 提示）、`cache.availableHookDuration`、`gitignore.enable`、`diagnostics.onUse` 与 `github.baseUrl`（仅允许 `https://` URL 或空字符串清除，界面明确提示安全风险）；
    *   写非敏感键一律调用 `vfox config <key> <value>`（由 Go 二进制原生保留用户注释）；
    *   仅当同步可能含 `user:pass@host` 凭据的 `proxy.url`（先过滤并拦截 `default`/`currentuser` 特殊 Scoop 字面量）时，**禁止通过进程参数传递**，改由受 `Vfox` 跨进程锁保护的轻量 YAML 行替换器仅原地替换 `proxy:` 节下 `enable`/`url` 行（保留其余行与注释）、记录 `ChangeJournal` 快照并通过 `AtomicFileWriter` 原子替写。
*   **`IVfoxService` 增强契约**：
    *   `InstallVersionAsync` 支持 `bool useAfterInstall = false`（透传 `--use`）与 `string? aliasName = null`（透传 `--as`，仅非重装态有效）；
    *   `MigrateStorageAsync(string targetSdkPath, ...)` 持有 `LockDomain.Vfox` 写锁、经 `LocalPathGuard` 校验目标路径并留存 `ChangeJournal` 快照后调用 `vfox migrate <targetPath>`；
    *   `GetVersionHomePathAsync(string sdkName, string version, ...)` 只读调用 `vfox info --json <sdk>@<version>` 解析精确 `.Home` 目录，支撑单版本行「复制路径」。
*   **`VfoxTomlGenerator`**：
    *   执行 `vfox list <sdk>` 与 `vfox alias list <sdk>` 反解任何选定短别名为精确 SemVer（管理子命令为 `vfox alias list/set/unset`，禁止将本地 alias 写入 `.vfox.toml`）；
    *   经 `Tomlyn` 语法树（CST）仅替换或插入 `[tools]` 表中被勾选语言的键值，完整保留目标 `.vfox.toml` 内其余语言条目、其他配置段（如 `[env]`、`[hooks]`）与全部注释；无 `.vfox.toml` 时创建标准文件，存在旧文件时 GUI 弹窗供选“增量合并”或“全量覆盖”。
*   **`ShellHookSnippetProvider`**：提供只读配置片段供复制——PowerShell (`Invoke-Expression "$(vfox activate pwsh)"`)、Git Bash (`eval "$(vfox activate bash)"`)、Nushell (`vfox activate nu`) 与 CMD + Clink (`clink_vfox.lua` 引导)，并明确提示原生 CMD 无内建 Shell Hook（CMD 仅能依赖全局模式下的当前默认配置与 `WM_SETTINGCHANGE` 重开会话刷新）。
*   **`vfox doctor` 与外部 SDK 纳管语义**：明确区分 `vfox link` / `vfox link --detect`（纳管本机外部已装 SDK 目录）与 `vfox doctor --adopt`（为追踪回执机制上线前安装的 SDK 补建基准回执）；识别 `vfox doctor --json` 中的 `sdk.drift` 漂移项（如就地执行 `flutter upgrade` 修改了托管目录）并引导用户经 `vfox install --reinstall <sdk>@<version>` 恢复一致状态。

#### 4. 锁、存储、快照与审计 Schema
*   **统一数据根与防环境变量篡改**：默认仅解析 `.portable` / 既有 `<InstallDir>\data\` → `%USERPROFILE%\.winrack\`；仅当环境同时存在 `WINRACK_ALLOW_CUSTOM_HOME=1` 时才采用 `WINRACK_HOME`。
*   **跨进程域锁与固定加锁序**：`ICrossProcessLockManager` 管理 `Settings`、`Scoop`、`Vfox`、`Launcher` 四把锁；多锁请求强制通过 `AcquireManyAsync` 按固定全序 **`Settings → Scoop → Vfox → Launcher`** 获取，内部以同序 `SemaphoreSlim` 协调同进程多线程；禁止 `--elevated-worker` 请求任何域锁。锁句柄采用 `FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read)`，写入时 `Seek(0, Begin)` → 写入紧凑租约 JSON `{"pid":123,"role":"Gui|Cli","operation":"...","acquiredAtUtc":"..."}` → **`SetLength(bytes.Length)`** → `Flush(flushToDisk: true)`。CLI 等锁超时 `2,000 ms` 返回 `LOCK_BUSY`；GUI 等锁超时 `10,000 ms`。
*   **原子替写重试与淘汰策略**：`AtomicFileWriter` 与 `CatalogIndexStore` 写入同目录唯一临时文件 `.tmp.<guid>` 后，调用 `File.Move(tmp, target, overwrite: true)` 并对短暂 `IOException`/`UnauthorizedAccessException` 执行 5 次指数退避（20, 40, 80, 120, 160 ms），所有只读打开均附 `FileShare.Read | FileShare.Delete`。淘汰上限：`logs/` 单文件滚动上限 `10 MB` 保留 7 天；`snapshots/` 最多保留 30 份按时间 FIFO 淘汰；`audit/audit-<role>-yyyyMM.jsonl` 按角色分文件写入并保留最近 12 个月。
*   **`cache/scoop-catalog.idx` 格式与 Git 指纹解析**：
    *   `BucketFingerprintResolver` 解析每个本地源：先定位 `.git`（支持普通目录与 `.git` 文件内的 `gitdir: ...`），读取 `HEAD` 若为 `ref: <relRef>` 则读取对应 `<gitDir>/<relRef>` 或检索 `packed-refs` 得到 40 位 Commit SHA（避免只读 `HEAD` 内容不变失效）；对于非 Git 本地源或检测到存在未提交变更的桶，改为聚合 `bucket/` 下 `.json` 清单数量与最大 `LastWriteTimeUtc` 合成指纹。
    *   `cache/scoop-catalog.idx` 采用自定义小端二进制格式：魔数 `WRC1`（4B）、格式版本 `uint16`（`1`）、桶数量与指纹表、字符串池化 `CatalogEntry` 记录（包名、桶名、版本、描述、架构、是否有桌面快捷方式及二进制哈希 CRC32），读取时核验魔数、版本与 CRC32，异常则自动删除重建；`CatalogIndexStore` 对内存 `FrozenDictionary` 仅按需要增量更新变动桶，写入 `idx` 前获取 `File.Move` 退避保护且不持有长期文件句柄。
*   **完整 JSON Schema**：
    *   `settings.json`（`camelCase`，保持 `schemaVersion = 1` 向后兼容）：`{"schemaVersion":1,"hasCompletedOnboarding":false,"theme":"system","language":"system","enableClassicContextMenu":false,"dismissedCheckupRuleIds":[],"customScoopRoot":null,"customVfoxHome":null,"windowPlacement":null,"unifiedProxy":null}`（其中 `theme` 取值 `"system" | "light" | "dark"`，Windows 系统高对比度模式由 `ThemeResources.xaml` 系统 `HighContrast` 资源字典自动响应；`windowPlacement` 为可选 `{"x":int,"y":int,"width":int,"height":int,"isMaximized":bool}`，退出时静默持久化、不入 `ChangeJournal`；`unifiedProxy` 为可选 `{"mode":"System|None|Custom","protectedUrlBase64":null,"redactedDisplayUrl":null}`，缺失或 `null` 时等价于 `System`，`protectedUrlBase64` 为 DPAPI `CurrentUser` 加密密文）。
    *   `shortcuts.json`：`{"schemaVersion":1,"items":[{"aliasId":"<32位小写无连字符GUID>","alias":"<匹配 ^[A-Za-z0-9][A-Za-z0-9._-]{0,31}$ >","owner":"ScoopManaged|UserCustom","scoopScope":"User|Global|null","scoopAppName":null,"kind":"Executable|Directory|Url","targetPath":"...","arguments":null,"workingDirectory":null,"iconPath":null,"createdAtUtc":"..."}]}`。
    *   `snapshots/<timestamp>-<id>.json`：`{"schemaVersion":1,"snapshotId":"...","createdAtUtc":"...","trigger":"CheckupBaseline|Settings|VfoxConfig|LauncherRegistry|PowerShellProfile|TerminalConfig|UnifiedProxySync","sourceSummary":"...","entries":[{"targetKind":"JsonFile|YamlFile|TextFile|RegistryValue","targetPath":"...","registryKey":null,"valueName":null,"valueKind":null,"existedBefore":true,"previousContent":"...","previousHash":"..."}]}`（回滚时若 `existedBefore == false` 则精确删除对应注册表值/新建文件，包括首次创建的 `$PROFILE` 或 `starship.toml`；若为 `HKLM` 注册表项则经受限 UAC 通道执行还原；若目标当前内容/值哈希与回滚链记录后续外部操作冲突则弹窗让用户确认）。
    *   `audit/audit-<role>-yyyyMM.jsonl` 每行：`{"timestampUtc":"...","role":"Gui|Cli|Uac","operation":"...","target":"...","outcome":"Success|Rejected|Failed","errorCode":"NONE","detail":"..."}`（全字段经 `SensitiveDataRedactor` 脱敏）。
*   **本地配置损坏自愈与 Schema 降级保护**：读取 `settings.json` 或 `shortcuts.json` 遇 `JsonException` 时，先将原文件重命名为 `<name>.corrupt-<timestamp>.bak` 保留现场，禁止静默清空；`settings.json` 回退默认值并弹窗提示，`shortcuts.json` 切入只读降级态（阻断自动覆写并引导人工修复/重置）。读取到 `schemaVersion > 1`（降级运行旧版程序）时，阻断写入覆盖并返回版本不兼容提示。
*   **全局未捕获异常兜底、CLI 编码/文化初始化与子进程分级超时**：
    *   `WinRack.App.exe`：挂载 `Application.Current.UnhandledException`（非致命 UI 异常脱敏刷盘后弹窗/信息条提示并置 `Handled = true`；致命状态异常如 `OutOfMemoryException`/`AccessViolationException`/`SEHException` 仅记录刷盘后放行退出）、`AppDomain.CurrentDomain.UnhandledException` 与 `TaskScheduler.UnobservedTaskException`（记录并 `SetObserved()`）；
    *   `winrack.exe`：启动即设 `Console.OutputEncoding = new UTF8Encoding(false)` 与 `Console.InputEncoding = new UTF8Encoding(false)`（无 BOM UTF-8）并按 `settings.json` 同步设置 `CultureInfo.CurrentUICulture`；`Program.cs` 顶层 `try/catch` 叠加全局钩子，意外异常经脱敏写入 `winrack-cli-*.log`，且 `--json` 模式仍向 `stdout` 输出合法错误 JSON 信封（`ok=false`、`error.code="GENERAL_ERROR"`）并以退出码 `1` 结束；
    *   `--elevated-worker`：顶层 `try/catch` 保障删除临时 `.tok` 令牌文件、脱敏刷盘 `winrack-uac-*.log`，并在管道仍连通时回传 `ElevatedActionResponse(success: false, errorCode: "GENERAL_ERROR")`；
    *   **防二次异常与子进程分级超时**：全部异常兜底复用 `GlobalExceptionRecorder`（自带防御性 `try/catch`，主日志不可写时降级写 `%LOCALAPPDATA%\Temp\winrack-crash-*.log` 或 `stderr`，全量经 `SensitiveDataRedactor` 脱敏）；只读短探测子进程（如 `vfox --version`/`list`/`current`/`doctor`、Scoop 环境探测）默认 `15,000 ms` 超时返回 `PROCESS_TIMEOUT`，长耗时下载/安装不设硬短超时，由用户取消或 `Ctrl+C` 经 Job Object 终止。
*   **零启动联网手动更新检查与脱敏诊断包导出**：
    *   **手动检查更新（`IManualUpdateChecker`）**：启动期与后台零网络请求；仅当用户在设置页点击“检查更新”时由 `HttpClient` 单次只读 GET GitHub Releases 最新稳定版接口（`10,000 ms` 超时、不携带 Cookie 或设备指纹、源生成 JSON DTO），仅展示新版本号与手动下载 / `scoop update winrack` 指引，不自动下载或执行二进制；
    *   **脱敏诊断包导出（`ISupportBundleExporter`）**：使用 `.NET 11` 标准库 `System.IO.Compression.ZipArchive`（零新增依赖），全程只读且不请求跨进程写锁（日志文件按 `FileShare.ReadWrite | FileShare.Delete` 读取）；包内固定仅收 `environment.json`、`doctor.json`、最近 3 天三角色 `logs/`（压缩前原始体积上限 `10 MB`，按最新优先保留）与脱敏后的 `configs/`（`settings.json` 导出时强制剥离 `unifiedProxy.protectedUrlBase64` 密文字段、Scoop `config.json`、`vfox` `config.yaml`），默认排除系统环境变量全表、`shortcuts.json` 私有路径明细与 `audit/` 全量明细（仅留计数摘要）；写入 ZIP 前统一经 `SensitiveDataRedactor` 脱敏代理账密/令牌并将 `%USERPROFILE%`（兼容 `\` 与 `/`）替换为 `<USERPROFILE>`，界面导出前提示用户公开上传前复查并在生成后在资源管理器定位选中 `.zip`。

#### 5. `.lnk`/`.url`、环境重建、经典右键与受限 ACL UAC 通道
*   **COM `.lnk` 与单选经典右键**：使用 `CoCreateInstance` + `StrategyBasedComWrappers` 与 `[GeneratedComInterface]` 封装 `IShellLinkW`、`IPersistFile`、`IShellLinkDataList`；写入 `.lnk` 前调用 `GetFlags` 并按位或 `SLDF_FORCE_NO_LINKINFO (0x00000100) | SLDF_FORCE_NO_LINKTRACK (0x00040000) | SLDF_DISABLE_LINK_PATH_TRACKING (0x00100000)`，不调用 `File.ResolveLinkTarget`。读取桌面 `.lnk` 时检查 flags：若命中 `SLDF_HAS_DARWINID (0x00001000)`（MSI Advertised）或目标前缀为 `shell:AppsFolder` 则返回 `UNSUPPORTED_SHORTCUT_TARGET`；若命中 `SLDF_HAS_EXP_SZ (0x00000200)`（对应数据块结构 `EXP_SZ_LINK`）则读取环境变量目标并通过 `Environment.ExpandEnvironmentVariables` 展开；命中 Scoop 版本目录则规范回 `current` 联接。经典右键写入 `HKCU\Software\Classes\*\shell\AddToWinRack` 与 `Directory\shell\AddToWinRack`，均在动词子键 `AddToWinRack` 下直接写入字符串值 `MultiSelectModel = "Single"`（`REG_SZ`，严禁写入 `command` 子键内）与 `Icon = "<AppExe>,0"`，并在其 `command` 子键默认值写入 `"<AppExe>" --add-launch "%1"`；`Program.cs` 解析 `--add-launch` 时从 `Environment.CommandLine` 提取原始尾参，自动修正用户右键磁盘根目录 `D:\` 因 `"D:\"` 被系统当成引号转义产生的尾引号问题。**禁止修改 `HKCU\Environment\PATHEXT`**。
*   **清理托管环境条目**：仅 `WinRack.iss` 真卸载分支清理经典右键与 `<WinRackHome>\run\` `PATH` 条目；`packaging/winrack.json` 不含会在 `scoop update` 期间运行的卸载清理脚本，便携版与 Scoop 用户通过 `winrack run cleanup-host`（`L2`）或在 GUI 设置页点选“清理系统环境注册表痕迹”安全清理经典右键与 `<WinRackHome>\run\` `PATH` 条目。
*   **`IFreshEnvironmentProvider`**：调用 Win32 `CreateEnvironmentBlock(out envBlock, userToken, bInherit: false)` 获取已展开的 `HKLM + HKCU + Volatile Environment` 注册表字典并释放块（`DestroyEnvironmentBlock`），随后仅从当前进程读取并覆盖白名单环境变量：`WINRACK_HOME`、`WINRACK_ALLOW_CUSTOM_HOME`、`SCOOP`、`SCOOP_GLOBAL`、`VFOX_HOME`、`XDG_CONFIG_HOME`、`HTTP_PROXY`、`HTTPS_PROXY`、`NO_PROXY`、`NO_COLOR`、`SSH_AUTH_SOCK`。若打开目标为 `Directory`/`Url` 而 `ShellExecuteExW` 不接收自定义 `lpEnvironment`，则在文档与返回结果中明确仅对 `Executable` 走带自定义新环境块直启，目录/网址交由系统外壳执行。
*   **单实例与单选右键交互**：`Program.cs` 使用 Windows App SDK `AppInstance.FindOrRegisterForKey("ChonkyBird.WinRack.Main")`，若非首个实例则通过 `Task.Run(() => keyInstance.RedirectActivationToAsync(args))` 在线程池完成转发避免 STA 消息循环死锁；已运行实例在 `Activated` 回调解包 `--add-launch` 请求：若窗口最小化则恢复置前，若正在显示模态对话框则推入队列在当前弹窗关闭后顺序弹出 `AddShortcutDialog`。若桌面端当前以管理员提权启动而被普通权限资源管理器唤起发生 UIPI 隔离限制，界面提示用户关闭提权副本或从页面拖拽加入。
*   **桌面端安全关闭与在途任务回收**：`MainWindow` 监听 `AppWindow.Closing`；若存在在途安装/卸载或持锁写任务，先拦截关闭并弹窗确认，用户确认后取消活动 `CancellationTokenSource`、等待 Job Object 在 `≤ 300 ms` 内回收子进程树并释放跨进程域锁与 `ScoopFileWatcher`，最后刷盘并释放日志提供器再退出进程。
*   **窗口边界钳制、基础无障碍与快捷键约定**：`MainWindow` 固定最小尺寸 `960 × 640`，启动恢复 `windowPlacement` 时经 Windows App SDK `DisplayArea.GetFromRect(rect, DisplayAreaFallback.Primary)` 验证标题栏与工作区落于当前已连接显示器内，副屏断连或越界时自动钳制尺寸并居中回主屏；全界面纯图标按钮、状态徽章与搜索框声明本地化 `AutomationProperties.Name` 与 `ToolTipService.ToolTip` 并维持有序键盘 `Tab` 遍历；窗口/页面统一绑定 `KeyboardAccelerator`：`Ctrl+F` 聚焦当前活动页搜索框、`F5` 刷新当前页面视图、`Esc` 关闭弹窗或收起底部任务日志抽屉。
*   **受限 ACL 与双向 PID/令牌 UAC 提权协议**：
    1. 非提权端使用 `RandomNumberGenerator.GetBytes(32)` 生成 256-bit 一次性令牌并写入 `%LOCALAPPDATA%\Temp\winrack-uac-<guid>.tok`（文件 ACL 仅允许当前用户 SID 与 `BUILTIN\Administrators` 读写）；
    2. 创建命名管道服务端：`NamedPipeServerStreamAcl.Create(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance, 0, 0, pipeSecurity)`（`pipeSecurity` 授予当前用户 SID 与 `BUILTIN\Administrators` 读写访问，**严禁设置 `PipeOptions.CurrentUserOnly`** 防止跨提权级别失败）；
    3. 以 `Verb = "runas"`, `UseShellExecute = true` 启动 `WinRack.App.exe --elevated-worker --pipe <name> --parent-pid <pid> --token-file <tokPath>`；用户取消 UAC 触发 `Win32Exception`（`NativeErrorCode == 1223`）立即删除临时令牌文件并返回 `ELEVATION_DENIED`；
    4. `Program.cs` 在 `Application.Start` 之前检测到 `--elevated-worker` 立刻进入无 UI Worker，单独挂载 `logs/winrack-uac-yyyyMMdd.log`；Worker 读取并立即删除 `.tok` 文件，连入管道后双方立即执行 `GetNamedPipeClientProcessId` 与 `GetNamedPipeServerProcessId` 互相校验 PID；
    5. 传输协议采用 **4 字节小端长度前缀 + UTF-8 JSON 帧**（单帧上限 `64 KB`，连接与读响应超时 `15,000 ms`）：首帧 Worker 发送 `{"tokenHex":"...","workerPid":...}`，服务端校验恒定时间相等后下发 `ElevatedActionRequest`（仅支持封闭枚举 `ElevatedActionKind`：`SetLongPaths(bool enabled)`、`SetDeveloperMode(bool enabled)`、`AddDefenderExclusion(string validatedScoopRoot)`），Worker 执行并返回 `ElevatedActionResponse {"success":bool,"errorCode":"...","detail":"..."}` 后退出。
*   **原生 DPAPI、按需进程镜像查询与 P2 脱离式自更新协议**：
    *   `Win32DataProtectionInterop`：通过 `[LibraryImport("crypt32.dll", SetLastError = true)]` + `[DefaultDllImportSearchPaths(DllImportSearchPath.System32)]` 封装 `CryptProtectData` / `CryptUnprotectData`（`CRYPTPROTECT_UI_FORBIDDEN`，`CurrentUser` 作用域）与 `LocalFree` 释放原生缓冲区，支撑零新增 NuGet 依赖的统一代理凭据持久化。
    *   `Win32ProcessQueryInterop`：通过 `[LibraryImport("kernel32.dll", SetLastError = true)]` + `[DefaultDllImportSearchPaths(DllImportSearchPath.System32)]` 封装 `CreateToolhelp32Snapshot` / `Process32FirstW` / `Process32NextW`、`OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION)` 与 `QueryFullProcessImageNameW`，严格按需（单次 ~2–5 ms，零后台轮询）匹配占用 Scoop 应用目录的活动进程，并标记提权/不可访问进程与交互终端进程（`pwsh`/`powershell`/`WindowsTerminal`/`wt`/`cmd` 禁止自动关闭）。
    *   `DetachedSelfUpdateLauncher`（仅 `ProcessRole.Gui`）：校验当前 `WinRack.App.exe` 位于 Scoop 目录内，生成一次性短命脱离脚本并以独立进程组启动（**显式不加入 `Win32JobObject`**），等待当前主进程 PID 退出（超过 `15 s` 自动中止并退出）→ 执行 `scoop update winrack` → 成功后拉起新版 `<ScoopRoot>\apps\winrack\current\WinRack.App.exe` 并立即退出，保证退出后零后台进程残留。

#### 6. 核心结果模型、CLI 全量文法、错误码映射与 `Presentation` 抽象
*   **`WinRackResult` / `WinRackResult<T>`**：采用 C# 15 `union` 声明：
    *   `public record struct WinRackFailure(WinRackErrorCode Code, string? Detail = null, IReadOnlyDictionary<string, string>? Parameters = null);`
    *   `public union WinRackResult(WinRackSuccess, WinRackFailure);`（与泛型 `public union WinRackResult<T>(T, WinRackFailure);`，符合 C# 15 正式版 `union` 语法，支持泛型类型参数用例隐式转换与 `switch` 穷尽检查），全局替代异常流程控制与硬编码中文错误文案。
*   **`WinRackErrorCode` 枚举与序列化映射（全仓统一 `UPPER_SNAKE_CASE`，完整覆盖退出码）**：
    | C# 枚举成员 | JSON 序列化字符串 | CLI 退出码 | 典型触发场景 |
    | :--- | :--- | :---: | :--- |
    | `None` | `NONE` | `0` | 执行成功 |
    | `ValidationFailed` / `InvalidArguments` / `InvalidAlias` / `AmbiguousExecutableCandidate` | `VALIDATION_FAILED` / `INVALID_ARGUMENTS` / `INVALID_ALIAS` / `AMBIGUOUS_EXECUTABLE_CANDIDATE` | `2` | 命令参数缺失、别名不合正则、多 `.exe` 未传 `--exe` |
    | `RequiresInteractiveGui` / `ElevationDenied` / `SdkManagedByVfox` / `SelfUpdateRequiresExternalShell` | `REQUIRES_INTERACTIVE_GUI` / `ELEVATION_DENIED` / `SDK_MANAGED_BY_VFOX` / `SELF_UPDATE_REQUIRES_EXTERNAL_SHELL` | `3` | 无头请求 `L3` 动作、第三方/篡改源、取消 UAC、Scoop 安装运行时、在自身 Scoop 目录更新 WinRack |
    | `LockBusy` | `LOCK_BUSY` | `4` | 域锁 `2,000 ms` 争用超时 |
    | `AliasShadowed` / `ReservedCommandConflict` / `VfoxNotFound` / `VfoxVersionTooOld` / `DeveloperModeDisabled` / `UnsupportedShortcutTarget` / `ProcessTimeout` / `GeneralError` | 对应大写蛇形 | `1` | 别名遮蔽/保留词、缺少或过旧 `vfox`、未开开发者模式、不支持 MSI/UWP `.lnk`、执行超时与通用失败 |
    | `Cancelled` | `CANCELLED` | `130` | 用户通过 `Ctrl+C`（`SIGINT`）取消同步执行 |
*   **CLI `--json` 响应信封与命令文法**：
    *   顶层 JSON 信封（源生成 `CliJsonContext`）：`{"schemaVersion":1,"ok":true,"command":"...","data":{...},"error":null,"truncated":false}`（失败时 `ok=false`、`data=null`、`error={"code":"...","message":"...","lockHolder":null}`）。
    *   全部 CLI 子命令文法与风险等级（`--json` 全支持，未标注默认人类可读渲染）：
        | 精确命令文法 | 等级 | 精确约束与输出边界 |
        | :--- | :---: | :--- |
        | `winrack env-check [--json]` | `L0` | Phase 0 基础环境探测命令，返回数据根路径、Scoop/vfox 探测状态与锁目录可用性 |
        | `winrack summary [--json]` | `L0` | 返回运行环境状态、全局 SDK 与计数摘要（按 `Math.Ceiling(utf8Bytes / 3.0)` 截断备注字段确保整包 `≤ 600 tokens`） |
        | `winrack find <query> [--scope all\|apps\|installed\|run] [--limit 15] [--no-cache] [--json]` | `L0` | 直读 `cache/scoop-catalog.idx`（`--no-cache` 强制刷盘），按 `limit` 分页与描述截断控制整包 `≤ 2,000 tokens` |
        | `winrack doctor [--no-cache] [--export [<zipPath>]] [--json]` | `L0` | 纯只读汇总 Scoop 检查、基线缺口、`vfox doctor --json`、有效 PATH 遮蔽及托管死链，不改写配置；传 `--export` 时生成脱敏诊断 `.zip`（默认保存至下载目录）并在 `--json` 中返回 `exportPath` 与条目摘要 |
        | `winrack launch <aliasId> [--json]` | `L1` | 仅接收 `shortcuts.json` 合法 `aliasId`；可执行应用通过 `IFreshEnvironmentProvider` 新环境启动 |
        | `winrack app install <name> [--json]` | `L2` | 仅限源名 `{main, extras, versions}` 且经校验 `.git` `origin` 属官方 `ScoopInstaller` 仓库；命中运行时包正交拦截返 `SDK_MANAGED_BY_VFOX`；禁 `-g`/`-p`/`-s`；同步流式执行 |
        | `winrack app update <name> [--json]` | `L2` | 允许更新已装 Scoop 包（含清理中的旧包），仅对在自身运行目录更新 `winrack` 返回 `SELF_UPDATE_REQUIRES_EXTERNAL_SHELL` |
        | `winrack app uninstall <name> [--json]` | `L2` | 允许卸载已装 Scoop 包（含被 `doctor` 查出的冲突运行时如 `openjdk`）并同步清理对应 `ScoopManaged` 快捷方式 |
        | `winrack sdk list \| current \| link-detect [--json]` | `L0` | 查询已装 SDK、当前全局、本地可托管 SDK 候选 |
        | `winrack sdk install <sdk>@<exactVersion> [--json]` | `L2` | 仅限 `vfox` 官方插件索引并传入精确版本、关闭 `stdin` |
        | `winrack sdk use-global <sdk>@<exactVersion> [--json]` / `winrack sdk unuse-global <sdk> [--json]` | `L2` | 切换或取消全局默认版本并广播 `WM_SETTINGCHANGE` |
        | `winrack sdk export-toml [--sdk <sdk>@<ver>...] [--dir <path>] [--merge \| --overwrite] [--json]` | `L0`/`L2` | 未传 `--sdk` 时默认导出全部当前全局 SDK；无 `--dir` 输出文本至 `data.toml` 属 `L0`；传 `--dir` 落盘属 `L2`（遇旧文件未显式传 `--merge` 或 `--overwrite` 返回 `VALIDATION_FAILED`） |
        | `winrack run list [--json]` | `L0` | 列出受管快捷启动白名单 |
        | `winrack run add --scoop <app> --alias <alias> [--exe <relPath>] [--json]` | `L2` | 无头仅允许绑定已装 Scoop 应用；多可执行文件未传 `--exe` 返回 `AMBIGUOUS_EXECUTABLE_CANDIDATE` |
        | `winrack run remove <aliasId> [--json]` | `L2` | 仅允许删除 `owner == ScoopManaged` 条目（删除 `UserCustom` 需 `L3` GUI） |
        | `winrack run reconcile [--json]` / `winrack run cleanup-host [--json]` | `L2` | `reconcile` 仅清理清单中目标已丢失的 `ScoopManaged` 死链；`cleanup-host` 清理经典右键与 `<WinRackHome>\run\` `PATH` |
        | `winrack journal list [--limit 20] [--json]` | `L0` | 列出 `snapshots/` 可用回滚快照 |
        | 第三方源 / 任意本地 `run add` / `sdk link` / `journal rollback` / UAC | `L3` | 无头态一律返回 `REQUIRES_INTERACTIVE_GUI`（退出码 `3`） |
*   **`PackageDomainClassifier`**：剥离 `<bucket>/` 前缀后以不区分大小写正则 `^(java|openjdk|temurin|zulu|corretto|graalvm|nodejs|node|python|go|golang|flutter|maven|gradle|dotnet)([-0-9].*)?$` 匹配运行时，仅在 `winrack app install`（及 GUI 推荐流）拦截指引至 `vfox`（维护页与探索页提供显式手动覆盖复选框）。
*   **`Presentation` 与 `Orchestration` 核心抽象接口签名**：
    *   `ILocalizationService`: `string GetString(string resourceKey); string Format(string resourceKey, params object[] args); WinRackLanguage CurrentLanguage { get; }`
    *   `INavigationService`: `bool NavigateTo(AppPageKey pageKey, object? parameter = null);`（枚举 `AppPageKey`：`Overview`, `Terminal`, `Apps`, `Sdks`, `Run`, `AiCli`, `Settings`, `Placeholder`, `Onboarding`）
    *   `IDialogService`: `Task<bool> ShowConfirmationAsync(string title, string message, CancellationToken ct); Task<string?> PickFolderAsync(CancellationToken ct); Task<TResult?> ShowCustomDialogAsync<TResult>(object dialogViewModel, CancellationToken ct);`
    *   `IFilePickerService`: `Task<string?> PickFolderAsync(CancellationToken ct); Task<string?> PickSaveFileAsync(string suggestedFileName, string fileTypeLabel, string extension, CancellationToken ct);`
    *   `IShellLauncher`: `void RevealInExplorer(string filePath); void OpenUrl(string url);`
    *   `IUiDispatcher`: `Task EnqueueAsync(Action action); Task<T> EnqueueAsync<T>(Func<T> func);`
    *   `PlaceholderPageViewModel`: 接收 `string featureDomainKey, string targetPhaseLabel, ILocalizationService` 构造本地化占位视图模型。
    *   `Core.Orchestration` Phase 5 扩展接口：`IUnifiedProxyService`（统一代理持久化与 `Settings → Scoop → Vfox` 三态/单域同步）、`ITerminalInfraInspector`（WT/pwsh7/5 项套装探测、PowerShell 环境变量开关与双 ID 白名单 WinGet 引导）、`CompositeProfileSnippetGenerator`（按 `PSReadLine → Starship → vfox → zoxide` 顺序拼接围栏片段）、`IManagedProfileWriter`（GUI 专属 `$PROFILE` 围栏幂等写/去重/移除/快照与 `CurrentUser` `RemoteSigned`）、`IRunningAppProcessInspector`（按需进程路径扫描）、`IAppUpdateCoordinator`（P1 拆批更新与优雅关闭重开协调；对应 Presentation 弹窗 ViewModel 必须命名为 `RunningAppsUpdateDialogViewModel` 以遵守无 `*CoordinatorViewModel` 守卫）及 `IDetachedSelfUpdateLauncher`（GUI 专属 P2 脱离式自更新）；所有细粒度状态（如组策略锁定、占用进程清单）经由强类型结果 DTO 返回，复用既有 `WinRackErrorCode` 以维持 CLI `schemaVersion = 1` 零破坏。

#### 7. 构建、包锁定与工程级 MSBuild 契约
*   **`global.json`**：`{"sdk":{"version":"11.0.100","rollForward":"latestFeature","allowPrerelease":false},"test":{"runner":"Microsoft.Testing.Platform"}}`。
*   **`Directory.Packages.props`（锁定全量 21 个精确包版本）**：
    *   核心与基础设施：`CliWrap` `3.10.5`、`Microsoft.Extensions.DependencyInjection` `11.0.0`、`Microsoft.Extensions.Logging` `11.0.0`、`VYaml` `1.6.1`、`Tomlyn` `2.11.1`；
    *   桌面界面：`Microsoft.WindowsAppSDK` `2.7.0`（官方推荐引用主元包而非零散子包）、`Microsoft.Windows.SDK.BuildTools` `10.0.28000.3231`、`CommunityToolkit.WinUI.Controls.SettingsControls` `8.2.251219`、`CommunityToolkit.WinUI.Converters` `8.2.251219`、`WinUIEx` `2.9.3`、`CommunityToolkit.Mvvm` `8.4.2`；
    *   分析器：`Microsoft.CodeAnalysis.BannedApiAnalyzers` `5.6.0`、`SonarAnalyzer.CSharp` `10.38.0.16364`；
    *   测试与架构：`xunit.v3` `4.0.4`（默认内置 MTP v2）、`xunit.runner.visualstudio` `4.0.2`（与 `Microsoft.NET.Test.Sdk` `18.12.0` 一并保留以兼容传统 IDE 发现器）、`Microsoft.Testing.Extensions.CodeCoverage` `18.12.0`、`Microsoft.Testing.Extensions.HangDump` `2.5.3`、`Microsoft.Testing.Extensions.CrashDump` `2.5.3`、`Microsoft.Extensions.TimeProvider.Testing` `11.0.1`、`TngTech.ArchUnitNET.xUnitV3` `0.13.5`。
*   **`Directory.Build.props`**：固定设置 `Product=WinRack`、`Company=chonkybird.com`、`Authors=chonkybird.com`、`PackageProjectUrl=https://winrack.chonkybird.com`、`VersionPrefix=1.0.0`、`LangVersion=15`、`Nullable=enable`、`ImplicitUsings=enable`、`AnalysisLevel=latest-recommended`、`EnableNETAnalyzers=true`、`EnforceCodeStyleInBuild=true`、`TreatWarningsAsErrors=true`、`GenerateDocumentationFile=true`（全部 `.Tests.csproj` 显式设为 `false`）、`JsonSerializerIsReflectionEnabledByDefault=false`、`NuGetAudit=true`、`NuGetAuditMode=all`、`Deterministic=true`、`ContinuousIntegrationBuild`、`EmbedUntrackedSources=true`；全局挂入 `Microsoft.CodeAnalysis.BannedApiAnalyzers`、`SonarAnalyzer.CSharp` 与 `BannedSymbols.txt`。在 `Condition="'$(UseWinUI)' == 'true'"` 下保留 `_GenerateWinAppSdkBannedApiSuppression` 构建 Target，为 Windows App SDK 生成且调用 `[DllImport]` 的命名空间 `~N:Microsoft.Windows.Foundation.UndockedRegFreeWinRTCS` 生成定向 `[SuppressMessage("ApiDesign", "RS0030:Do not use banned APIs", ...)]`，避免放松业务层禁用 API 门禁。
*   **`BannedSymbols.txt` 与 `.editorconfig`**：`BannedSymbols.txt` 禁用 `T:System.Runtime.InteropServices.DllImportAttribute`、`P:System.DateTime.Now`、`P:System.DateTime.UtcNow`（统一经注入 `TimeProvider` 获取时间）、`M:System.Type.GetTypeFromProgID(System.String)`、`T:System.Windows.Application`（WPF）；禁止非终端输出层调用 `Console.Write*` 由 `Architecture.Tests` 按命名空间规则检验；`.editorconfig` 配置生成代码（`obj` 目录）豁免 `CS1591`。
*   **关键工程属性**：
    *   `ChonkyBird.WinRack.Core.csproj`：启用 `<AllowUnsafeBlocks>true</AllowUnsafeBlocks>`（支撑 `[LibraryImport]` 与 `[GeneratedComInterface]`）。
    *   `ChonkyBird.WinRack.App.csproj`：设置 `<TargetFramework>net11.0-windows10.0.26100.0</TargetFramework>`（为 `.NET 11.0.100` 捆绑最高标准 Windows SDK 目标；`.1` 后缀对应 CsWinRT 3.0，待 `CommunityToolkit.WinUI` 与 `WinUIEx` 全面迁移后再评估启用）、`<TargetPlatformMinVersion>10.0.19041.0</TargetPlatformMinVersion>`、`<Platforms>x64;ARM64</Platforms>`、`<RuntimeIdentifiers>win-x64;win-arm64</RuntimeIdentifiers>`、`<UseWinUI>true</UseWinUI>`、`DISABLE_XAML_GENERATED_MAIN`、`<StartupObject>ChonkyBird.WinRack.App.Program</StartupObject>`、`<WindowsPackageType>None</WindowsPackageType>`、`<WindowsAppSDKSelfContained>true</WindowsAppSDKSelfContained>`、`<SelfContained Condition="'$(RuntimeIdentifier)' != ''">true</SelfContained>`、`<ProjectPriFileName>resources.pri</ProjectPriFileName>`、`<PublishSingleFile>false</PublishSingleFile>`、`<PublishTrimmed>false</PublishTrimmed>`、`<CsWinRTAotOptimizerEnabled>false</CsWinRTAotOptimizerEnabled>`；包含 `RemoveUnneededPublishDiagnosticBinaries`、`PruneUnusedWinUiMuiLocales`（保留 `zh-CN`、`en-US`、`zh-TW`），将 `Assets/WinRack.ico` 与 `packaging/skill/SKILL.md` 复制到输出目录 `Assets/SKILL.md`；`App.Tests` 如需引用测试友元或保留 `<NoWarn>$(NoWarn);CS0436</NoWarn>`；`app.manifest` 声明 Win10/Win11 `supportedOS`、`longPathAware=true`、`dpiAwareness=PerMonitorV2` 与 `requestedExecutionLevel=asInvoker`。
    *   `ChonkyBird.WinRack.Cli.csproj`：设置 `<OutputType>Exe</OutputType>`、`<AssemblyName>winrack</AssemblyName>`、`<SelfContained>false</SelfContained>`、`<PublishReadyToRun Condition="'$(Configuration)' == 'Release' and '$(RuntimeIdentifier)' != ''">true</PublishReadyToRun>`。
    *   全部 4 个 `.Tests.csproj`：显式设置 `<OutputType>Exe</OutputType>` 与 `<GenerateDocumentationFile>false</GenerateDocumentationFile>` 以契合 `xunit.v3 4.0.4` 与 `Microsoft.Testing.Platform v2` 原生可执行测试模型。

---

### Target Files to Create/Modify

以下全部文件按执行阶段严格枚举仓库相对路径与操作动作（零通配符、零缩写）；每一阶段末均配置可独立构建与通过测试的检查点。

#### Phase 0: 仓库脚手架、核心基础设施（`Core.Foundation`）、同步 CLI 骨架与首批测试工程

**Checkpoint 0**：`dotnet build WinRack.slnx -c Release` 与阶段内 3 个测试工程（`Core.Tests`、`Cli.Tests`、`Architecture.Tests`）全部编译 0 警告并通过。

1. **根目录配置与门禁文件 (`Create`)**:
   *   `LICENSE` (`Create`): 完整 `Apache-2.0` 许可证文本。
   *   `NOTICE` (`Create`): `chonkybird.com` 版权与开源声明。
   *   `.gitignore` (`Create`): 忽略 `bin/`、`obj/`、`artifacts/`、`TestResults/`、`.vs/`、`.idea/`。
   *   `.gitattributes` (`Create`): 统一仓库文本行尾换行符规则（C#/JSON/Markdown 使用 `LF`、PowerShell/Inno 脚本显式声明规则）。
   *   `.editorconfig` (`Create`): C# 15 代码风格与 `obj` 生成目录规则。
   *   `AGENTS.md` (`Create`): 仓库级编码规范与日常约束（含异步上下文、默认 `sealed`、`[LoggerMessage]`、`x:Bind`、页面卸载退订与认知复杂度检查约定）。
   *   `global.json` (`Create`): 锁定 `.NET 11.0.100`、`latestFeature`、`allowPrerelease=false` 与 `Microsoft.Testing.Platform`。
   *   `README.md` (`Create`): 产品简介、官网 `https://winrack.chonkybird.com` 与构建指引。
   *   `PRIVACY.md` (`Create`): 本地运行、无遥测数据收集声明。
   *   `WinRack.slnx` (`Create`): Phase 0 阶段先行登记 `ChonkyBird.WinRack.Core`、`ChonkyBird.WinRack.Cli`、`ChonkyBird.WinRack.Core.Tests`、`ChonkyBird.WinRack.Cli.Tests`、`ChonkyBird.WinRack.Architecture.Tests` 共 5 个工程。
   *   `Directory.Build.props` (`Create`): 统一编译门禁、文档生成、禁用反射 JSON、`NuGetAuditMode=all` 与 `_GenerateWinAppSdkBannedApiSuppression`。
   *   `Directory.Packages.props` (`Create`): 锁定全部 21 个精确 NuGet 包版本。
   *   `BannedSymbols.txt` (`Create`): 静态 CLR 禁用符号清单。

2. **核心库骨架与基础设施 (`src/ChonkyBird.WinRack.Core/`, `Create`)**:
   *   `src/ChonkyBird.WinRack.Core/ChonkyBird.WinRack.Core.csproj` (`Create`)
   *   `src/ChonkyBird.WinRack.Core/DependencyInjection/CoreServiceCollectionExtensions.cs` (`Create`)
   *   `src/ChonkyBird.WinRack.Core/Foundation/Errors/WinRackErrorCode.cs` (`Create`)
   *   `src/ChonkyBird.WinRack.Core/Foundation/Errors/WinRackFailure.cs` (`Create`)
   *   `src/ChonkyBird.WinRack.Core/Foundation/Errors/WinRackResult.cs` (`Create`)
   *   `src/ChonkyBird.WinRack.Core/Foundation/Localization/WinRackLanguage.cs` (`Create`)
   *   `src/ChonkyBird.WinRack.Core/Foundation/Localization/CoreStrings.zh-CN.resx` (`Create`)
   *   `src/ChonkyBird.WinRack.Core/Foundation/Localization/CoreStrings.en-US.resx` (`Create`)
   *   `src/ChonkyBird.WinRack.Core/Foundation/Localization/CoreStrings.zh-TW.resx` (`Create`)
   *   `src/ChonkyBird.WinRack.Core/Foundation/Localization/CoreErrorMessageProvider.cs` (`Create`): 采用 `PublicResXFileCodeGenerator` 强类型静态资源生成与线程文化读取。
   *   `src/ChonkyBird.WinRack.Core/Foundation/Paths/IWinRackPathProvider.cs` (`Create`)
   *   `src/ChonkyBird.WinRack.Core/Foundation/Paths/WinRackPathProvider.cs` (`Create`)
   *   `src/ChonkyBird.WinRack.Core/Foundation/Concurrency/LockDomain.cs` (`Create`)
   *   `src/ChonkyBird.WinRack.Core/Foundation/Concurrency/LockLeaseInfo.cs` (`Create`)
   *   `src/ChonkyBird.WinRack.Core/Foundation/Concurrency/ICrossProcessLockManager.cs` (`Create`)
   *   `src/ChonkyBird.WinRack.Core/Foundation/Concurrency/FileCrossProcessLockManager.cs` (`Create`)
   *   `src/ChonkyBird.WinRack.Core/Foundation/Persistence/AtomicFileWriter.cs` (`Create`)
   *   `src/ChonkyBird.WinRack.Core/Foundation/Persistence/WinRackSettings.cs` (`Create`)
   *   `src/ChonkyBird.WinRack.Core/Foundation/Persistence/WinRackSettingsStore.cs` (`Create`)
   *   `src/ChonkyBird.WinRack.Core/Foundation/Persistence/ChangeSnapshotModels.cs` (`Create`)
   *   `src/ChonkyBird.WinRack.Core/Foundation/Persistence/IChangeJournal.cs` (`Create`)
   *   `src/ChonkyBird.WinRack.Core/Foundation/Persistence/FileChangeJournal.cs` (`Create`)
   *   `src/ChonkyBird.WinRack.Core/Foundation/Persistence/FoundationJsonContext.cs` (`Create`)
   *   `src/ChonkyBird.WinRack.Core/Foundation/Interop/Win32JobObject.cs` (`Create`)
   *   `src/ChonkyBird.WinRack.Core/Foundation/Interop/Win32NamedPipeInterop.cs` (`Create`)
   *   `src/ChonkyBird.WinRack.Core/Foundation/Interop/Win32EnvironmentInterop.cs` (`Create`)
   *   `src/ChonkyBird.WinRack.Core/Foundation/Interop/Win32ShellIconExtractor.cs` (`Create`)
   *   `src/ChonkyBird.WinRack.Core/Foundation/Execution/IProcessRunner.cs` (`Create`)
   *   `src/ChonkyBird.WinRack.Core/Foundation/Execution/CliWrapProcessRunner.cs` (`Create`)
   *   `src/ChonkyBird.WinRack.Core/Foundation/Execution/IFreshEnvironmentProvider.cs` (`Create`)
   *   `src/ChonkyBird.WinRack.Core/Foundation/Execution/Win32FreshEnvironmentProvider.cs` (`Create`)
   *   `src/ChonkyBird.WinRack.Core/Foundation/Execution/AnsiLogParser.cs` (`Create`)
   *   `src/ChonkyBird.WinRack.Core/Foundation/Elevation/ElevatedActionRequest.cs` (`Create`)
   *   `src/ChonkyBird.WinRack.Core/Foundation/Elevation/ElevatedPipeProtocol.cs` (`Create`)
   *   `src/ChonkyBird.WinRack.Core/Foundation/Elevation/ElevationHelper.cs` (`Create`)
   *   `src/ChonkyBird.WinRack.Core/Foundation/Diagnostics/SensitiveDataRedactor.cs` (`Create`): 支持代理账密/令牌正则脱敏及面向诊断包的 `%USERPROFILE%` 路径匿名化替换。
   *   `src/ChonkyBird.WinRack.Core/Foundation/Diagnostics/ProcessRole.cs` (`Create`)
   *   `src/ChonkyBird.WinRack.Core/Foundation/Diagnostics/PerRoleRollingFileLoggerProvider.cs` (`Create`)
   *   `src/ChonkyBird.WinRack.Core/Foundation/Diagnostics/GlobalExceptionRecorder.cs` (`Create`): 统一三入口未捕获异常脱敏记录、强制刷盘与主日志不可写时临时目录回退。
   *   `src/ChonkyBird.WinRack.Core/Foundation/Diagnostics/AuditLogEntry.cs` (`Create`)
   *   `src/ChonkyBird.WinRack.Core/Foundation/Diagnostics/IAuditLogWriter.cs` (`Create`)
   *   `src/ChonkyBird.WinRack.Core/Foundation/Diagnostics/JsonlAuditLogWriter.cs` (`Create`)
   *   `src/ChonkyBird.WinRack.Core/Foundation/Updates/IManualUpdateChecker.cs` (`Create`)
   *   `src/ChonkyBird.WinRack.Core/Foundation/Updates/GitHubReleaseUpdateChecker.cs` (`Create`): 用户手动触发单次只读检查 GitHub Releases，`10,000 ms` 超时、零设备指纹。

3. **命令行宿主初始骨架 (`src/ChonkyBird.WinRack.Cli/`, `Create`)**:
   *   `src/ChonkyBird.WinRack.Cli/ChonkyBird.WinRack.Cli.csproj` (`Create`)
   *   `src/ChonkyBird.WinRack.Cli/Program.cs` (`Create`): 强制无 BOM UTF-8 编码、同步读取 `settings.json` 语言设置 `CultureInfo.CurrentUICulture` 与顶层全局异常兜底输出合法 JSON 信封。
   *   `src/ChonkyBird.WinRack.Cli/CliCommandRouter.cs` (`Create`)
   *   `src/ChonkyBird.WinRack.Cli/CliExitCodes.cs` (`Create`)
   *   `src/ChonkyBird.WinRack.Cli/Output/CliJsonEnvelope.cs` (`Create`)
   *   `src/ChonkyBird.WinRack.Cli/Output/CliJsonContext.cs` (`Create`)
   *   `src/ChonkyBird.WinRack.Cli/Output/HumanOutputFormatter.cs` (`Create`)
   *   `src/ChonkyBird.WinRack.Cli/Commands/EnvCheckCommand.cs` (`Create`): Phase 0 基础环境探测命令。

4. **Phase 0 测试工程与共享沙箱基础设施 (`tests/`, `Create`)**:
   *   `tests/ChonkyBird.WinRack.Core.Tests/ChonkyBird.WinRack.Core.Tests.csproj` (`Create`)
   *   `tests/ChonkyBird.WinRack.Core.Tests/Infrastructure/IsolatedWinRackSandbox.cs` (`Create`): 管理临时 `WINRACK_ALLOW_CUSTOM_HOME=1` 沙箱目录、假时钟与自动销毁句柄。
   *   `tests/ChonkyBird.WinRack.Core.Tests/Foundation/CrossProcessLockManagerTests.cs` (`Create`): 覆盖 4 域 `FileShare.Read` 排他、固定加锁序、`SetLength` 截断验证与极短不完整 JSON 租约并发降级读取。
   *   `tests/ChonkyBird.WinRack.Core.Tests/Foundation/AtomicFileWriterAndJournalTests.cs` (`Create`): 覆盖重命名退避重试、原不存在项回滚删除、FIFO 30 份淘汰、并发外部改写差异判定、损坏配置 `.corrupt-*.bak` 备份自愈与高 `schemaVersion` 写阻断。
   *   `tests/ChonkyBird.WinRack.Core.Tests/Foundation/ProcessRunnerAndEnvTests.cs` (`Create`): 覆盖 Job Object 树回收、超长命令行标准输入回退与 `CreateEnvironmentBlock` + 白名单变量叠层合并。
   *   `tests/ChonkyBird.WinRack.Core.Tests/Foundation/ElevationProtocolTests.cs` (`Create`): 覆盖临时令牌文件 ACL、双向 PID 验证、帧编解码与 `ERROR_CANCELLED` 映射。
   *   `tests/ChonkyBird.WinRack.Core.Tests/Foundation/DiagnosticsAndRedactorTests.cs` (`Create`): 覆盖凭据正则、三角色滚动日志、三角色分片 `audit-*-yyyyMM.jsonl` 并发写入与归并读及 `GlobalExceptionRecorder` 脱敏与只读路径降级落盘，以及 `<USERPROFILE>` 匿名化与 `GitHubReleaseUpdateChecker` 假 HTTP 响应测试。
   *   `tests/ChonkyBird.WinRack.Cli.Tests/ChonkyBird.WinRack.Cli.Tests.csproj` (`Create`)
   *   `tests/ChonkyBird.WinRack.Cli.Tests/Infrastructure/CliProcessFixture.cs` (`Create`): 隔离沙箱真实拉起已编译 `winrack.exe`。
   *   `tests/ChonkyBird.WinRack.Cli.Tests/EnvCheckCommandTests.cs` (`Create`)
   *   `tests/ChonkyBird.WinRack.Architecture.Tests/ChonkyBird.WinRack.Architecture.Tests.csproj` (`Create`)
   *   `tests/ChonkyBird.WinRack.Architecture.Tests/ArchitectureBoundaryTests.cs` (`Create`): 强制守卫命名空间零互引、禁 WinUI/MVVM 污染与非 Cli 禁止直接写 `Console.Write*`。

---

#### Phase 1: Scoop 领域（`Core.Scoop`）、无 UI 表现层与桌面主壳（`Apps` + `Settings` + `Placeholder`）

**Checkpoint 1**：更新解决方案注册 `Presentation`、`App` 及 `Presentation.Tests`；全解决方案 Release 构建（含 x64 Unpackaged）0 警告，运行通过 4 个测试工程 Phase 1 全量测试用例。

5. **Scoop 核心领域 (`src/ChonkyBird.WinRack.Core/Scoop/`, `Create` / `Modify`)**:
   *   `src/ChonkyBird.WinRack.Core/Scoop/Models/ScoopModels.cs` (`Create`)
   *   `src/ChonkyBird.WinRack.Core/Scoop/Models/ScoopVersionComparer.cs` (`Create`)
   *   `src/ChonkyBird.WinRack.Core/Scoop/Models/ScoopJsonContext.cs` (`Create`)
   *   `src/ChonkyBird.WinRack.Core/Scoop/Paths/IScoopPathResolver.cs` (`Create`)
   *   `src/ChonkyBird.WinRack.Core/Scoop/Paths/ScoopPathResolver.cs` (`Create`): 5 级 UserRoot + GlobalRoot + 失效阻塞判定。
   *   `src/ChonkyBird.WinRack.Core/Scoop/Scanner/IScoopScanner.cs` (`Create`)
   *   `src/ChonkyBird.WinRack.Core/Scoop/Scanner/ScoopScanner.cs` (`Create`)
   *   `src/ChonkyBird.WinRack.Core/Scoop/Scanner/ManifestReader.cs` (`Create`)
   *   `src/ChonkyBird.WinRack.Core/Scoop/Scanner/JunctionVersionResolver.cs` (`Create`)
   *   `src/ChonkyBird.WinRack.Core/Scoop/Scanner/BucketFingerprintResolver.cs` (`Create`): 正确解引用 Git `HEAD` → `refs/heads/<branch>` / `packed-refs`、worktree 与本地目录时间。
   *   `src/ChonkyBird.WinRack.Core/Scoop/Scanner/CatalogIndexStore.cs` (`Create`): 二进制 `WRC1` 索引读取/增量刷新/CRC32 损坏重建。
   *   `src/ChonkyBird.WinRack.Core/Scoop/Scanner/ScoopWorkspaceStore.cs` (`Create`)
   *   `src/ChonkyBird.WinRack.Core/Scoop/Scanner/ScoopFileWatcher.cs` (`Create`): 提供 `EnterWriteSuppression()` 写自抑制作用域，GUI 关闭或命令行模式下不启用常驻监听。
   *   `src/ChonkyBird.WinRack.Core/Scoop/Execution/ScoopPowerShellAdapter.cs` (`Create`): 写前获锁并激活 `EnterWriteSuppression()`、关闭 `stdin`。
   *   `src/ChonkyBird.WinRack.Core/Scoop/Execution/ScoopCommandBuilder.cs` (`Create`)
   *   `src/ChonkyBird.WinRack.Core/Scoop/Execution/NotesExtractor.cs` (`Create`): 支持字符串/数组与 5 个模板变量替换。
   *   `src/ChonkyBird.WinRack.Core/Scoop/Config/ScoopConfigStore.cs` (`Create`): 接入 `aria2-*`、`use_lessmsi` 与 `use_external_7zip` 键及 `ChangeJournal`。
   *   `src/ChonkyBird.WinRack.Core/Scoop/Checkup/CheckupModels.cs` (`Create`)
   *   `src/ChonkyBird.WinRack.Core/Scoop/Checkup/ICheckupRule.cs` (`Create`)
   *   `src/ChonkyBird.WinRack.Core/Scoop/Checkup/ICheckupEngine.cs` (`Create`)
   *   `src/ChonkyBird.WinRack.Core/Scoop/Checkup/CheckupEngine.cs` (`Create`)
   *   `src/ChonkyBird.WinRack.Core/Scoop/Checkup/CheckupOutputParser.cs` (`Create`)
   *   `src/ChonkyBird.WinRack.Core/Scoop/Checkup/Rules/BaselineAria2Rule.cs` (`Create`)
   *   `src/ChonkyBird.WinRack.Core/Scoop/Checkup/Rules/BaselineExtractToolsRule.cs` (`Create`)
   *   `src/ChonkyBird.WinRack.Core/Scoop/Checkup/Rules/BaselineExtrasBucketRule.cs` (`Create`)
   *   `src/ChonkyBird.WinRack.Core/Scoop/Checkup/Rules/BaselineLongPathsRule.cs` (`Create`)
   *   `src/ChonkyBird.WinRack.Core/Scoop/Checkup/Rules/BaselineDeveloperModeRule.cs` (`Create`)
   *   `src/ChonkyBird.WinRack.Core/Scoop/Checkup/Rules/CoreToolsRule.cs` (`Create`)
   *   `src/ChonkyBird.WinRack.Core/Scoop/Checkup/Rules/DiskHealthRule.cs` (`Create`)
   *   `src/ChonkyBird.WinRack.Core/Scoop/Checkup/Rules/PowerShellVersionRule.cs` (`Create`)
   *   `src/ChonkyBird.WinRack.Core/DependencyInjection/CoreServiceCollectionExtensions.cs` (`Modify`): 注册 `Scoop` 领域全量服务。

6. **无 UI 表现层 (`src/ChonkyBird.WinRack.Presentation/`, `Create`)**:
   *   `src/ChonkyBird.WinRack.Presentation/ChonkyBird.WinRack.Presentation.csproj` (`Create`)
   *   `src/ChonkyBird.WinRack.Presentation/DependencyInjection/PresentationServiceCollectionExtensions.cs` (`Create`)
   *   `src/ChonkyBird.WinRack.Presentation/Localization/ILocalizationService.cs` (`Create`)
   *   `src/ChonkyBird.WinRack.Presentation/Localization/ErrorCodeLocalizer.cs` (`Create`)
   *   `src/ChonkyBird.WinRack.Presentation/Services/INavigationService.cs` (`Create`)
   *   `src/ChonkyBird.WinRack.Presentation/Services/IDialogService.cs` (`Create`)
   *   `src/ChonkyBird.WinRack.Presentation/Services/IUiDispatcher.cs` (`Create`)
   *   `src/ChonkyBird.WinRack.Presentation/Services/IClipboardService.cs` (`Create`)
   *   `src/ChonkyBird.WinRack.Presentation/Services/IFilePickerService.cs` (`Create`): 含文件夹选择与诊断包保存路径选择（`PickSaveFileAsync`）。
   *   `src/ChonkyBird.WinRack.Presentation/Services/IShellLauncher.cs` (`Create`): 含外部链接打开与资源管理器定位选中文件（`RevealInExplorer`）。
   *   `src/ChonkyBird.WinRack.Presentation/ViewModels/Shell/MainShellViewModel.cs` (`Create`)
   *   `src/ChonkyBird.WinRack.Presentation/ViewModels/Shell/TaskDrawerViewModel.cs` (`Create`)
   *   `src/ChonkyBird.WinRack.Presentation/ViewModels/Shell/PlaceholderPageViewModel.cs` (`Create`): Phase 1 为 `SDKs`、`Run`、`AI & CLI` 提供可运行占位导航页，Phase 2–4 逐一替换。
   *   `src/ChonkyBird.WinRack.Presentation/ViewModels/Apps/AppsInstalledViewModel.cs` (`Create`)
   *   `src/ChonkyBird.WinRack.Presentation/ViewModels/Apps/AppsExploreViewModel.cs` (`Create`)
   *   `src/ChonkyBird.WinRack.Presentation/ViewModels/Apps/AppsBucketsViewModel.cs` (`Create`)
   *   `src/ChonkyBird.WinRack.Presentation/ViewModels/Apps/AppsMaintenanceViewModel.cs` (`Create`): 包含统一 `CheckupEngine` 提示条（含忽略项开关）及手动触发 `AddDefenderExclusion` 风险确认入口。
   *   `src/ChonkyBird.WinRack.Presentation/ViewModels/Settings/SettingsViewModel.cs` (`Create`): Phase 1 落地主题、三语切换、Scoop 根配置、日志打开、手动检查更新与 `ChangeJournal` 多版本快照浏览还原（右键快捷切换留待 Phase 2、诊断包导出留待 Phase 4 接入）。

7. **WinUI 3 桌面壳 (`src/ChonkyBird.WinRack.App/`, `Create`)**:
   *   `src/ChonkyBird.WinRack.App/ChonkyBird.WinRack.App.csproj` (`Create`)
   *   `src/ChonkyBird.WinRack.App/app.manifest` (`Create`)
   *   `src/ChonkyBird.WinRack.App/Assets/WinRack.ico` (`Create`)
   *   `src/ChonkyBird.WinRack.App/Program.cs` (`Create`): 拦截 `--elevated-worker`、解析 `--add-launch`、启动前设置 `ApplicationLanguages.PrimaryLanguageOverride` 并运行 `AppInstance` 单实例线程池转发，并为 `--elevated-worker` 入口提供顶层异常兜底与 `.tok` 必删保障。
   *   `src/ChonkyBird.WinRack.App/App.xaml` (`Create`)
   *   `src/ChonkyBird.WinRack.App/App.xaml.cs` (`Create`): 挂载 `UnhandledException` / `AppDomain` / `TaskScheduler` 三道全局异常防线并接入 `GlobalExceptionRecorder`。
   *   `src/ChonkyBird.WinRack.App/Styles/ThemeResources.xaml` (`Create`): 定义浅色、深色与系统高对比度样式字典。
   *   `src/ChonkyBird.WinRack.App/Services/WinUiLocalizationService.cs` (`Create`)
   *   `src/ChonkyBird.WinRack.App/Services/LogBatchDispatcherQueue.cs` (`Create`)
   *   `src/ChonkyBird.WinRack.App/Services/AppIconService.cs` (`Create`)
   *   `src/ChonkyBird.WinRack.App/Services/NavigationService.cs` (`Create`)
   *   `src/ChonkyBird.WinRack.App/Services/DialogService.cs` (`Create`)
   *   `src/ChonkyBird.WinRack.App/Services/UiDispatcherService.cs` (`Create`)
   *   `src/ChonkyBird.WinRack.App/Services/ClipboardService.cs` (`Create`)
   *   `src/ChonkyBird.WinRack.App/Services/FilePickerService.cs` (`Create`)
   *   `src/ChonkyBird.WinRack.App/Services/ShellLauncherService.cs` (`Create`)
   *   `src/ChonkyBird.WinRack.App/Services/ThemeService.cs` (`Create`): Win11 启用 `MicaBackdrop`、Win10 19041+ 回退至 `DesktopAcrylicBackdrop`（官方最低支持 Build 17763）或主题纯色笔刷。
   *   `src/ChonkyBird.WinRack.App/Strings/zh-CN/Resources.resw` (`Create`)
   *   `src/ChonkyBird.WinRack.App/Strings/en-US/Resources.resw` (`Create`)
   *   `src/ChonkyBird.WinRack.App/Strings/zh-TW/Resources.resw` (`Create`)
   *   `src/ChonkyBird.WinRack.App/Views/Windows/MainWindow.xaml` (`Create`)
   *   `src/ChonkyBird.WinRack.App/Views/Windows/MainWindow.xaml.cs` (`Create`): 监听 `AppWindow.Closing` 拦截在途任务并有序回收 Job Object、文件锁与日志刷盘，并落地 `960 × 640` 最小尺寸、`DisplayArea` 多屏断连钳制与 `Ctrl+F`/`F5`/`Esc` 快捷键绑定。
   *   `src/ChonkyBird.WinRack.App/Views/Controls/TaskDrawerControl.xaml` (`Create`)
   *   `src/ChonkyBird.WinRack.App/Views/Controls/TaskDrawerControl.xaml.cs` (`Create`)
   *   `src/ChonkyBird.WinRack.App/Views/Pages/AppsPage.xaml` (`Create`)
   *   `src/ChonkyBird.WinRack.App/Views/Pages/AppsPage.xaml.cs` (`Create`)
   *   `src/ChonkyBird.WinRack.App/Views/Pages/AppsInstalledPage.xaml` (`Create`)
   *   `src/ChonkyBird.WinRack.App/Views/Pages/AppsInstalledPage.xaml.cs` (`Create`)
   *   `src/ChonkyBird.WinRack.App/Views/Pages/AppsExplorePage.xaml` (`Create`)
   *   `src/ChonkyBird.WinRack.App/Views/Pages/AppsExplorePage.xaml.cs` (`Create`)
   *   `src/ChonkyBird.WinRack.App/Views/Pages/AppsBucketsPage.xaml` (`Create`)
   *   `src/ChonkyBird.WinRack.App/Views/Pages/AppsBucketsPage.xaml.cs` (`Create`)
   *   `src/ChonkyBird.WinRack.App/Views/Pages/AppsMaintenancePage.xaml` (`Create`)
   *   `src/ChonkyBird.WinRack.App/Views/Pages/AppsMaintenancePage.xaml.cs` (`Create`)
   *   `src/ChonkyBird.WinRack.App/Views/Pages/PlaceholderPage.xaml` (`Create`)
   *   `src/ChonkyBird.WinRack.App/Views/Pages/PlaceholderPage.xaml.cs` (`Create`)
   *   `src/ChonkyBird.WinRack.App/Views/Pages/SettingsPage.xaml` (`Create`)
   *   `src/ChonkyBird.WinRack.App/Views/Pages/SettingsPage.xaml.cs` (`Create`)
   *   `src/ChonkyBird.WinRack.App/Views/Dialogs/ConfirmActionDialog.xaml` (`Create`)
   *   `src/ChonkyBird.WinRack.App/Views/Dialogs/ConfirmActionDialog.xaml.cs` (`Create`)

8. **Phase 1 解决方案与测试扩展 (`Create` / `Modify`)**:
   *   `WinRack.slnx` (`Modify`): 加入 `Presentation`、`App` 与 `Presentation.Tests`。
   *   `tests/ChonkyBird.WinRack.Core.Tests/Scoop/ScoopScannerAndIndexTests.cs` (`Create`): 双格式元数据、真实 NTFS 联接、`PrimaryExecutablePath`（含多候选与忽略 `unins*.exe`）、`NotesExtractor`（字符串/数组与 5 个变量）、Git `HEAD` 引用解析与 5,000 清单 `< 50 ms` 检索基准。
   *   `tests/ChonkyBird.WinRack.Core.Tests/Scoop/CheckupEngineAndBaselineTests.cs` (`Create`): `CheckupEngine` 8 条规则、忽略规则持久化与 `use_lessmsi`/`use_external_7zip` 配置语义测试。
   *   `tests/ChonkyBird.WinRack.Core.Tests/Foundation/LocalizationResourceParityTests.cs` (`Create`): 静态 XML 解析校验 `CoreStrings.*.resx` 与 `App/Strings/*/Resources.resw` 三语键集合完全一致、无空值且覆盖全部 `WinRackErrorCode` 枚举项（不引用 `App` 程序集）。
   *   `tests/ChonkyBird.WinRack.Presentation.Tests/ChonkyBird.WinRack.Presentation.Tests.csproj` (`Create`)
   *   `tests/ChonkyBird.WinRack.Presentation.Tests/Infrastructure/FakePresentationServices.cs` (`Create`)
   *   `tests/ChonkyBird.WinRack.Presentation.Tests/LocalizationAndAppsViewModelTests.cs` (`Create`)
   *   `tests/ChonkyBird.WinRack.Architecture.Tests/ArchitectureBoundaryTests.cs` (`Modify`): 增加对 `Presentation` 与 `App` 依赖及无协调门面构造参数上限的架构断言。

---

#### Phase 2: `Win + R` 快捷启动（`Core.Launcher`）与单选经典右键

**Checkpoint 2**：全解决方案编译 0 警告且 Phase 2 全部新增单元测试通过；`RunPage` 正式接替占位页上线。

9. **Launcher 核心与 UI 接入 (`Create` / `Modify`)**:
   *   `src/ChonkyBird.WinRack.Core/Launcher/Models/ShortcutEntry.cs` (`Create`)
   *   `src/ChonkyBird.WinRack.Core/Launcher/Models/ShortcutCollisionReport.cs` (`Create`)
   *   `src/ChonkyBird.WinRack.Core/Launcher/Models/LauncherJsonContext.cs` (`Create`)
   *   `src/ChonkyBird.WinRack.Core/Launcher/Interop/ShellLinkComInterfaces.cs` (`Create`): COM 接口与 `SHELL_LINK_DATA_FLAGS`（`SLDF_FORCE_NO_LINKINFO`/`SLDF_FORCE_NO_LINKTRACK`/`SLDF_DISABLE_LINK_PATH_TRACKING`/`SLDF_HAS_EXP_SZ`/`SLDF_HAS_DARWINID`）定义。
   *   `src/ChonkyBird.WinRack.Core/Launcher/Interop/NativeShortcutFileService.cs` (`Create`): `CoCreateInstance` + `GetFlags`/`SetFlags`、`SLDF_HAS_EXP_SZ`（`EXP_SZ_LINK` 数据块）展开及 MSI/UWP 拒绝错误码。
   *   `src/ChonkyBird.WinRack.Core/Launcher/Registry/IUserPathRegistrar.cs` (`Create`)
   *   `src/ChonkyBird.WinRack.Core/Launcher/Registry/UserPathRegistrar.cs` (`Create`): `<WinRackHome>\run\` `PATH` 管理与 `cleanup-host`（不动 `PATHEXT`）。
   *   `src/ChonkyBird.WinRack.Core/Launcher/Registry/IContextMenuRegistrar.cs` (`Create`)
   *   `src/ChonkyBird.WinRack.Core/Launcher/Registry/ClassicContextMenuRegistrar.cs` (`Create`): 在动词子键 `AddToWinRack` 下写入单选标记 `MultiSelectModel="Single"`。
   *   `src/ChonkyBird.WinRack.Core/Launcher/Services/IShortcutCatalogService.cs` (`Create`)
   *   `src/ChonkyBird.WinRack.Core/Launcher/Services/ShortcutCatalogService.cs` (`Create`)
   *   `src/ChonkyBird.WinRack.Core/Launcher/Services/AliasCollisionDetector.cs` (`Create`)
   *   `src/ChonkyBird.WinRack.Core/Launcher/Services/ShortcutReconciler.cs` (`Create`): 仅清理失效 `ScoopManaged` 条目。
   *   `src/ChonkyBird.WinRack.Core/DependencyInjection/CoreServiceCollectionExtensions.cs` (`Modify`): 注册 `Launcher` 服务。
   *   `src/ChonkyBird.WinRack.Presentation/ViewModels/Run/RunViewModel.cs` (`Create`)
   *   `src/ChonkyBird.WinRack.Presentation/ViewModels/Run/BatchAddShortcutViewModel.cs` (`Create`)
   *   `src/ChonkyBird.WinRack.Presentation/ViewModels/Settings/SettingsViewModel.cs` (`Modify`): 注入 `IContextMenuRegistrar` 与 `IUserPathRegistrar` 提供经典右键与清理痕迹开关。
   *   `src/ChonkyBird.WinRack.Presentation/DependencyInjection/PresentationServiceCollectionExtensions.cs` (`Modify`)
   *   `src/ChonkyBird.WinRack.App/App.xaml.cs` (`Modify`): 处理单实例激活排队弹窗与 DI 注入。
   *   `src/ChonkyBird.WinRack.App/Services/NavigationService.cs` (`Modify`): `Run` 页由占位切换为 `RunPage`。
   *   `src/ChonkyBird.WinRack.App/Views/Pages/RunPage.xaml` (`Create`)
   *   `src/ChonkyBird.WinRack.App/Views/Pages/RunPage.xaml.cs` (`Create`)
   *   `src/ChonkyBird.WinRack.App/Views/Dialogs/AddShortcutDialog.xaml` (`Create`)
   *   `src/ChonkyBird.WinRack.App/Views/Dialogs/AddShortcutDialog.xaml.cs` (`Create`)
   *   `src/ChonkyBird.WinRack.App/Views/Dialogs/BatchAddShortcutDialog.xaml` (`Create`)
   *   `src/ChonkyBird.WinRack.App/Views/Dialogs/BatchAddShortcutDialog.xaml.cs` (`Create`)
   *   `src/ChonkyBird.WinRack.App/Views/Pages/SettingsPage.xaml` (`Modify`)
   *   `src/ChonkyBird.WinRack.App/Strings/zh-CN/Resources.resw` (`Modify`)
   *   `src/ChonkyBird.WinRack.App/Strings/en-US/Resources.resw` (`Modify`)
   *   `src/ChonkyBird.WinRack.App/Strings/zh-TW/Resources.resw` (`Modify`)
   *   `tests/ChonkyBird.WinRack.Core.Tests/Launcher/NativeShortcutAndReconcilerTests.cs` (`Create`): 覆盖 COM `.lnk` 不展开 `current` 联接、`.url` 读写、根目录带斜杠参数解析、MSI/UWP 拒绝、保留词校验及仅 `ScoopManaged` 清理。
   *   `tests/ChonkyBird.WinRack.Presentation.Tests/RunViewModelTests.cs` (`Create`)

---

#### Phase 3: `vfox` 全局 SDK 管理与 `.vfox.toml` 生成器（`Core.Vfox`）

**Checkpoint 3**：全解决方案编译 0 警告且 Phase 3 测试全部通过；`SdksPage` 正式替换占位页上线。

10. **Vfox 核心与 UI 接入 (`Create` / `Modify`)**:
    *   `src/ChonkyBird.WinRack.Core/Vfox/Abstractions/IVfoxService.cs` (`Create`)
    *   `src/ChonkyBird.WinRack.Core/Vfox/Models/VfoxModels.cs` (`Create`)
    *   `src/ChonkyBird.WinRack.Core/Vfox/Paths/IVfoxPathResolver.cs` (`Create`)
    *   `src/ChonkyBird.WinRack.Core/Vfox/Paths/VfoxPathResolver.cs` (`Create`): 支持 `customVfoxHome`、`vfox.exe` 定位、`SemVer ≥ 1.1.0` 判定与 `IsScoopManaged`。
    *   `src/ChonkyBird.WinRack.Core/Vfox/Runner/VfoxCommandRunner.cs` (`Create`)
    *   `src/ChonkyBird.WinRack.Core/Vfox/Runner/VfoxService.cs` (`Create`): 实现全局高亮读取、切换（含 `vfox unuse -g`）并发送 `WM_SETTINGCHANGE`、插件、安装卸载、`vfox alias list/set/unset`、`link --detect` 与 `vfox doctor --json`（含 `sdk.drift` 与 `--adopt` 映射）。
    *   `src/ChonkyBird.WinRack.Core/Vfox/Config/VfoxConfigStore.cs` (`Create`): `VYaml` 只读解析、`vfox config` 写入无凭据项、带凭据代理行替换保存注释。
    *   `src/ChonkyBird.WinRack.Core/Vfox/Config/VfoxYamlContext.cs` (`Create`)
    *   `src/ChonkyBird.WinRack.Core/Vfox/ProjectExport/IVfoxTomlGenerator.cs` (`Create`)
    *   `src/ChonkyBird.WinRack.Core/Vfox/ProjectExport/VfoxTomlGenerator.cs` (`Create`): `Tomlyn` CST 生成 `[tools]`、别名反解与保留注释增量合并。
    *   `src/ChonkyBird.WinRack.Core/Vfox/ShellHooks/ShellHookSnippetProvider.cs` (`Create`)
    *   `src/ChonkyBird.WinRack.Core/DependencyInjection/CoreServiceCollectionExtensions.cs` (`Modify`): 注册 `Vfox` 服务。
    *   `src/ChonkyBird.WinRack.Presentation/ViewModels/Sdks/SdksOverviewViewModel.cs` (`Create`)
    *   `src/ChonkyBird.WinRack.Presentation/ViewModels/Sdks/SdkPluginsAndVersionsViewModel.cs` (`Create`)
    *   `src/ChonkyBird.WinRack.Presentation/ViewModels/Sdks/VfoxSettingsViewModel.cs` (`Create`)
    *   `src/ChonkyBird.WinRack.Presentation/ViewModels/Sdks/ExportVfoxTomlViewModel.cs` (`Create`)
    *   `src/ChonkyBird.WinRack.Presentation/DependencyInjection/PresentationServiceCollectionExtensions.cs` (`Modify`)
    *   `src/ChonkyBird.WinRack.App/Services/NavigationService.cs` (`Modify`)
    *   `src/ChonkyBird.WinRack.App/Views/Pages/SdksPage.xaml` (`Create`)
    *   `src/ChonkyBird.WinRack.App/Views/Pages/SdksPage.xaml.cs` (`Create`)
    *   `src/ChonkyBird.WinRack.App/Views/Dialogs/ExportVfoxTomlDialog.xaml` (`Create`)
    *   `src/ChonkyBird.WinRack.App/Views/Dialogs/ExportVfoxTomlDialog.xaml.cs` (`Create`)
    *   `src/ChonkyBird.WinRack.App/Strings/zh-CN/Resources.resw` (`Modify`)
    *   `src/ChonkyBird.WinRack.App/Strings/en-US/Resources.resw` (`Modify`)
    *   `src/ChonkyBird.WinRack.App/Strings/zh-TW/Resources.resw` (`Modify`)
    *   `tests/ChonkyBird.WinRack.Core.Tests/Vfox/VfoxServiceAndConfigTests.cs` (`Create`): 验证参数拼装、`stdin` 关闭、全局切换广播、含密码代理行替换不泄露凭据至参数且保留注释、`customVfoxHome` 优先级、`Tomlyn` 保注释合并及 `vfox doctor --json` 解析。
    *   `tests/ChonkyBird.WinRack.Presentation.Tests/SdksViewModelTests.cs` (`Create`)

---

#### Phase 4: 跨领域编排、冷启动引导、`AI & CLI` 闭环与打包发布

**Checkpoint 4（终验）**：全部 4 正式 + 4 测试工程构建 0 警告、全部单测与 `Core` `≥ 80%` 覆盖率通过、发布产物合并校验通过。

11. **Orchestration 编排层与冷启动界面 (`Create` / `Modify`)**:
    *   `src/ChonkyBird.WinRack.Core/Orchestration/Routing/PackageDomainClassifier.cs` (`Create`): 匹配运行时的正则与 `app install` 拦截策略（放行 `update`/`uninstall`）。
    *   `src/ChonkyBird.WinRack.Core/Orchestration/Diagnostics/PathConflictAnalyzer.cs` (`Create`): 按系统+用户 `PATH` 顺序定位同名阴影并合并 `vfox doctor --json`。
    *   `src/ChonkyBird.WinRack.Core/Orchestration/Diagnostics/ISupportBundleExporter.cs` (`Create`)
    *   `src/ChonkyBird.WinRack.Core/Orchestration/Diagnostics/SupportBundleExporter.cs` (`Create`): 基于 `ZipArchive` 只读定容（3 天日志 / `10 MB` 原始上限）打包并执行凭据与 `<USERPROFILE>` 双层脱敏。
    *   `src/ChonkyBird.WinRack.Core/Orchestration/Bootstrap/BootstrapOrchestrator.cs` (`Create`): 执行 4 步初始化（支持代理传参、`get.scoop.sh` 单次 `-ExecutionPolicy Bypass` 执行与 30 s 超时重试、前置长路径/开发者模式 UAC、`< v1.1.0`/拒绝降级、基线应用）。
    *   `src/ChonkyBird.WinRack.Core/Orchestration/Security/HeadlessPolicyGuard.cs` (`Create`): `L0`–`L3` 拦截与 `.git/config` 官方三源远端 URL 严格核验。
    *   `src/ChonkyBird.WinRack.Core/Orchestration/Launching/FreshEnvironmentLauncher.cs` (`Create`): `shortcuts.json` 查表 + `IFreshEnvironmentProvider` 新环境拉起 `Executable`，`Directory`/`Url` 交 `ShellExecuteExW`。
    *   `src/ChonkyBird.WinRack.Core/DependencyInjection/CoreServiceCollectionExtensions.cs` (`Modify`)
    *   `src/ChonkyBird.WinRack.Presentation/ViewModels/Onboarding/OnboardingViewModel.cs` (`Create`)
    *   `src/ChonkyBird.WinRack.Presentation/ViewModels/AiCli/AiCliViewModel.cs` (`Create`)
    *   `src/ChonkyBird.WinRack.Presentation/ViewModels/Settings/SettingsViewModel.cs` (`Modify`): 注入 `ISupportBundleExporter` 接入一键导出脱敏诊断包命令与导出前隐私提示。
    *   `src/ChonkyBird.WinRack.Presentation/DependencyInjection/PresentationServiceCollectionExtensions.cs` (`Modify`)
    *   `src/ChonkyBird.WinRack.App/App.xaml.cs` (`Modify`): 启动完成后按 `settings.json` `hasCompletedOnboarding == false` 时弹开冷启动向导。
    *   `src/ChonkyBird.WinRack.App/Services/NavigationService.cs` (`Modify`): `AiCli` 页替换占位。
    *   `src/ChonkyBird.WinRack.App/Views/Windows/OnboardingWindow.xaml` (`Create`)
    *   `src/ChonkyBird.WinRack.App/Views/Windows/OnboardingWindow.xaml.cs` (`Create`)
    *   `src/ChonkyBird.WinRack.App/Views/Pages/AiCliPage.xaml` (`Create`)
    *   `src/ChonkyBird.WinRack.App/Views/Pages/AiCliPage.xaml.cs` (`Create`)
    *   `src/ChonkyBird.WinRack.App/Views/Pages/SettingsPage.xaml` (`Modify`): 诊断区块接入导出脱敏诊断包按钮与提示说明。
    *   `src/ChonkyBird.WinRack.App/Strings/zh-CN/Resources.resw` (`Modify`)
    *   `src/ChonkyBird.WinRack.App/Strings/en-US/Resources.resw` (`Modify`)
    *   `src/ChonkyBird.WinRack.App/Strings/zh-TW/Resources.resw` (`Modify`)

12. **完整 CLI 命令子模块 (`src/ChonkyBird.WinRack.Cli/`, `Create` / `Modify`)**:
    *   `src/ChonkyBird.WinRack.Cli/Commands/SummaryCommand.cs` (`Create`)
    *   `src/ChonkyBird.WinRack.Cli/Commands/FindCommand.cs` (`Create`)
    *   `src/ChonkyBird.WinRack.Cli/Commands/DoctorCommand.cs` (`Create`): 支持 `--export [<zipPath>]` 只读导出脱敏诊断包。
    *   `src/ChonkyBird.WinRack.Cli/Commands/LaunchCommand.cs` (`Create`)
    *   `src/ChonkyBird.WinRack.Cli/Commands/AppCommand.cs` (`Create`)
    *   `src/ChonkyBird.WinRack.Cli/Commands/SdkCommand.cs` (`Create`)
    *   `src/ChonkyBird.WinRack.Cli/Commands/RunCommand.cs` (`Create`)
    *   `src/ChonkyBird.WinRack.Cli/Commands/JournalCommand.cs` (`Create`)
    *   `src/ChonkyBird.WinRack.Cli/CliCommandRouter.cs` (`Modify`)
    *   `src/ChonkyBird.WinRack.Cli/CliExitCodes.cs` (`Modify`)
    *   `src/ChonkyBird.WinRack.Cli/Output/CliJsonContext.cs` (`Modify`): 注册全部子命令载荷 DTO。
    *   `src/ChonkyBird.WinRack.Cli/Output/HumanOutputFormatter.cs` (`Modify`)

13. **Phase 4 编排与 CLI 端到端测试 (`tests/`, `Create`)**:
    *   `tests/ChonkyBird.WinRack.Core.Tests/Orchestration/OrchestrationAndSecurityTests.cs` (`Create`): 覆盖包类拦截、仅拦截 `install` 放行 `uninstall`、`git origin` 伪造 `main` 桶拒拦、`WINRACK_HOME` 恶意覆盖屏蔽、环境变量重建与 `BootstrapOrchestrator` UAC 拒绝/`< v1.1.0` 降级，以及 `SupportBundleExporter` 脱敏（凭据 + `<USERPROFILE>`）、`10 MB` 上限与排除环境变量/`shortcuts.json` 明细断言。
    *   `tests/ChonkyBird.WinRack.Presentation.Tests/OnboardingAndAiCliViewModelTests.cs` (`Create`)
    *   `tests/ChonkyBird.WinRack.Cli.Tests/AllCliCommandsEndToEndTests.cs` (`Create`): 真实启动 `winrack.exe` 验证所有 9 组命令 `--json` 信封、Token 截断、退出码（`0/1/2/3/4/130`）、`doctor` 纯只读不修改文件、`run reconcile` 清理与 `Ctrl+C` 子进程树退出及 `doctor --export` 诊断包结构校验。
    *   `tests/ChonkyBird.WinRack.Architecture.Tests/ArchitectureBoundaryTests.cs` (`Modify`): 覆盖全部 `Orchestration` 与 `Cli` 命令层约束。

14. **打包脚本、Skill 与 CI 流水线 (`Create`)**:
    *   `packaging/WinRack.iss` (`Create`): **Inno Setup 7.1.1**（2026 年 10 月最新稳定版，支持 Windows 11 26H2 深色模式菜单与 64 位 LZMA2 优化）安装包（用户态免提权、`AppPublisherURL=https://winrack.chonkybird.com`、仅卸载分支从注册表解析或默认 `%USERPROFILE%\.winrack\run` 清理经典右键与 `PATH`）。
    *   `packaging/winrack.json` (`Create`): Scoop 分发清单（`homepage: https://winrack.chonkybird.com`、`license: Apache-2.0`、`bin: ["winrack.exe", "WinRack.App.exe"]`、`persist: "data"`，不含会在升级阶段误触发的 `uninstaller` 环境清理）。
    *   `packaging/skill/SKILL.md` (`Create`): 写入产品资源并支持导出至用户的 AI 终端指引用文件。
    *   `scripts/publish.ps1` (`Create`): 分别发布 `App`（`--self-contained true`）与 `Cli`（`--self-contained false`），仅合并 CLI 自身二进制文件并校验运行库不冲突，打包 `.zip` 与 `Setup.exe`。
    *   `.github/workflows/ci.yml` (`Create`): 自动执行 Build 与全部 4 个测试工程及覆盖率门槛。
    *   `.github/workflows/release.yml` (`Create`): 自动化打包并预留 `SignPath Foundation` CI 代码签名钩子。

---

#### Phase 5: 体验架构重构（内嵌 4 步引导、基础终端工具、统一代理中心与更新占锁协调）

**Checkpoint 5（体验重构终验）**：按 7 个单目标短生命周期 PR 切片（`Slice 1`–`Slice 7`）逐个通过三道门禁（GitHub Actions + SonarQube Cloud 0 未决 + CodeRabbit 全解决）合入 `main`；零新增 NuGet 依赖，全仓 0 警告，`Core` 总体及新增/修改非生成类 Cobertura 行覆盖率 `≥ 80%`，三语 `.resx`/`.resw` 键 100% 一致，桌面壳切换至单主窗两态内嵌 4 步向导并移除独立 `OnboardingWindow`。

15. **文档与工程规则同步 (`Slice 1`, `Modify`)**:
    *   `docs/designs/winrack.md` (`Modify`)
    *   `AGENTS.md` (`Modify`)
    *   `.agents/skills/winrack-phase-delivery/SKILL.md` (`Modify`)
    *   `packaging/skill/SKILL.md` (`Modify`)

16. **Core Scoop/vfox 现代化与 P0 防自锁 (`Slice 2`, `Create` / `Modify`)**:
    *   `src/ChonkyBird.WinRack.Core/Scoop/Execution/ScoopCommandBuilder.cs` (`Modify`): P0 系统 `powershell.exe` 路由判定。
    *   `src/ChonkyBird.WinRack.Core/Scoop/Execution/ScoopPowerShellAdapter.cs` (`Modify`): 更新 Scoop 托管 `pwsh` 时自动切换至 `System32\WindowsPowerShell\v1.0\powershell.exe`。
    *   `src/ChonkyBird.WinRack.Core/Scoop/Config/ScoopConfigStore.cs` (`Modify`): 新增 `use_isolated_path`、`use_sqlite_cache`、`show_update_log`、`autostash_on_conflict`、`cat_style` 与只读 `global_path`。
    *   `src/ChonkyBird.WinRack.Core/Scoop/Checkup/Rules/BaselineAria2Rule.cs` (`Modify`): 兼容 `aria2-split` ∈ `{5, 8, 16}` 且默认基线采用 `8`。
    *   `src/ChonkyBird.WinRack.Core/Scoop/Checkup/Rules/BaselineScoopPolishRule.cs` (`Create`)
    *   `src/ChonkyBird.WinRack.Core/Scoop/Checkup/Rules/PowerShellVersionRule.cs` (`Modify`)
    *   `src/ChonkyBird.WinRack.Core/Scoop/Checkup/Rules/WindowsTerminalRule.cs` (`Create`)
    *   `src/ChonkyBird.WinRack.Core/Vfox/Config/VfoxYamlContext.cs` (`Modify`)
    *   `src/ChonkyBird.WinRack.Core/Vfox/Models/VfoxModels.cs` (`Modify`)
    *   `src/ChonkyBird.WinRack.Core/Vfox/Config/VfoxConfigStore.cs` (`Modify`): 新增 `cache.availableHookDuration`、`gitignore.enable`、`diagnostics.onUse`、`github.baseUrl`。
    *   `src/ChonkyBird.WinRack.Core/Vfox/Abstractions/IVfoxService.cs` (`Modify`)
    *   `src/ChonkyBird.WinRack.Core/Vfox/Runner/VfoxService.cs` (`Modify`): 支持 `--use`/`--as`、`MigrateStorageAsync`（`vfox migrate`）与 `GetVersionHomePathAsync`（`vfox info --json`）。
    *   `src/ChonkyBird.WinRack.Core/Vfox/ShellHooks/ShellHookSnippetProvider.cs` (`Modify`): 新增 `Nushell` 与 `CmdClink`。
    *   `src/ChonkyBird.WinRack.Core/DependencyInjection/CoreServiceCollectionExtensions.cs` (`Modify`)
    *   `src/ChonkyBird.WinRack.Core/Foundation/Localization/CoreStrings.zh-CN.resx` (`Modify`)
    *   `src/ChonkyBird.WinRack.Core/Foundation/Localization/CoreStrings.en-US.resx` (`Modify`)
    *   `src/ChonkyBird.WinRack.Core/Foundation/Localization/CoreStrings.zh-TW.resx` (`Modify`)
    *   `tests/ChonkyBird.WinRack.Core.Tests/Foundation/LocalizationResourceParityTests.cs` (`Modify`)
    *   `tests/ChonkyBird.WinRack.Core.Tests/Scoop/CheckupEngineAndBaselineTests.cs` (`Modify`)
    *   `tests/ChonkyBird.WinRack.Core.Tests/Scoop/ScoopScannerAndIndexTests.cs` (`Modify`)
    *   `tests/ChonkyBird.WinRack.Core.Tests/Vfox/VfoxServiceAndConfigTests.cs` (`Modify`)

17. **统一代理中心、DPAPI 与文本快照 (`Slice 3`, `Create` / `Modify`)**:
    *   `src/ChonkyBird.WinRack.Core/Foundation/Interop/Win32DataProtectionInterop.cs` (`Create`)
    *   `src/ChonkyBird.WinRack.Core/Foundation/Persistence/WinRackSettings.cs` (`Modify`)
    *   `src/ChonkyBird.WinRack.Core/Foundation/Persistence/FoundationJsonContext.cs` (`Modify`)
    *   `src/ChonkyBird.WinRack.Core/Foundation/Persistence/ChangeSnapshotModels.cs` (`Modify`)
    *   `src/ChonkyBird.WinRack.Core/Foundation/Persistence/FileChangeJournal.cs` (`Modify`)
    *   `src/ChonkyBird.WinRack.Core/Orchestration/Proxy/UnifiedProxyModels.cs` (`Modify`)
    *   `src/ChonkyBird.WinRack.Core/Orchestration/Proxy/IUnifiedProxyService.cs` (`Modify`)
    *   `src/ChonkyBird.WinRack.Core/Orchestration/Proxy/UnifiedProxyService.cs` (`Modify`)
    *   `src/ChonkyBird.WinRack.Core/Orchestration/Diagnostics/SupportBundleExporter.cs` (`Modify`)
    *   `tests/ChonkyBird.WinRack.Core.Tests/Orchestration/UnifiedProxyServiceTests.cs` (`Modify`)
    *   `tests/ChonkyBird.WinRack.Core.Tests/Foundation/AtomicFileWriterAndJournalTests.cs` (`Modify`)
    *   `tests/ChonkyBird.WinRack.Core.Tests/Orchestration/OrchestrationAndSecurityTests.cs` (`Modify`)

18. **终端编排、`$PROFILE` 围栏写入与 P1/P2 更新协调 (`Slice 4`, `Create` / `Modify`)**:
    *   `src/ChonkyBird.WinRack.Core/Foundation/Interop/Win32ProcessQueryInterop.cs` (`Create`)
    *   `src/ChonkyBird.WinRack.Core/Orchestration/Terminal/TerminalModels.cs` (`Create`)
    *   `src/ChonkyBird.WinRack.Core/Orchestration/Terminal/ITerminalInfraInspector.cs` (`Create`)
    *   `src/ChonkyBird.WinRack.Core/Orchestration/Terminal/TerminalInfraInspector.cs` (`Create`)
    *   `src/ChonkyBird.WinRack.Core/Orchestration/Terminal/CompositeProfileSnippetGenerator.cs` (`Create`)
    *   `src/ChonkyBird.WinRack.Core/Orchestration/Terminal/IManagedProfileWriter.cs` (`Create`)
    *   `src/ChonkyBird.WinRack.Core/Orchestration/Terminal/ManagedProfileWriter.cs` (`Create`)
    *   `src/ChonkyBird.WinRack.Core/Orchestration/Terminal/StarshipPresetApplier.cs` (`Create`)
    *   `src/ChonkyBird.WinRack.Core/Orchestration/Updates/IRunningAppProcessInspector.cs` (`Create`)
    *   `src/ChonkyBird.WinRack.Core/Orchestration/Updates/RunningAppProcessInspector.cs` (`Create`)
    *   `src/ChonkyBird.WinRack.Core/Orchestration/Updates/IAppUpdateCoordinator.cs` (`Create`)
    *   `src/ChonkyBird.WinRack.Core/Orchestration/Updates/AppUpdateCoordinator.cs` (`Create`)
    *   `src/ChonkyBird.WinRack.Core/Orchestration/Updates/IDetachedSelfUpdateLauncher.cs` (`Create`)
    *   `src/ChonkyBird.WinRack.Core/Orchestration/Updates/DetachedSelfUpdateLauncher.cs` (`Create`)
    *   `src/ChonkyBird.WinRack.Core/DependencyInjection/CoreServiceCollectionExtensions.cs` (`Modify`)
    *   `tests/ChonkyBird.WinRack.Architecture.Tests/ArchitectureBoundaryTests.cs` (`Modify`): 新增 `CliShouldNotDependOnGuiOnlyOrchestrationServices`。
    *   `tests/ChonkyBird.WinRack.Core.Tests/Orchestration/TerminalProfileAndUpdateCoordinatorTests.cs` (`Create`)

19. **基础终端工具一级页与工作台全页对齐 (`Slice 5`, `Create` / `Modify`)**:
    *   `src/ChonkyBird.WinRack.Presentation/Services/INavigationService.cs` (`Modify`)
    *   `src/ChonkyBird.WinRack.Presentation/ViewModels/Terminal/TerminalToolsViewModel.cs` (`Create`)
    *   `src/ChonkyBird.WinRack.Presentation/ViewModels/Terminal/ProfileWriteConfirmDialogViewModel.cs` (`Create`)
    *   `src/ChonkyBird.WinRack.Presentation/ViewModels/Sdks/VfoxMigrateDialogViewModel.cs` (`Create`)
    *   `src/ChonkyBird.WinRack.Presentation/ViewModels/Shell/MainShellViewModel.cs` (`Modify`)
    *   `src/ChonkyBird.WinRack.Presentation/ViewModels/Shell/GlobalSearchViewModel.cs` (`Modify`)
    *   `src/ChonkyBird.WinRack.Presentation/ViewModels/Overview/OverviewViewModel.cs` (`Modify`)
    *   `src/ChonkyBird.WinRack.Presentation/ViewModels/Apps/AppsMaintenanceViewModel.cs` (`Modify`)
    *   `src/ChonkyBird.WinRack.Presentation/ViewModels/Sdks/SdkPluginsAndVersionsViewModel.cs` (`Modify`)
    *   `src/ChonkyBird.WinRack.Presentation/ViewModels/Sdks/VfoxSettingsViewModel.cs` (`Modify`)
    *   `src/ChonkyBird.WinRack.Presentation/ViewModels/Settings/SettingsViewModel.cs` (`Modify`)
    *   `src/ChonkyBird.WinRack.Presentation/DependencyInjection/PresentationServiceCollectionExtensions.cs` (`Modify`)
    *   `src/ChonkyBird.WinRack.App/Views/Windows/MainWindow.xaml` (`Modify`)
    *   `src/ChonkyBird.WinRack.App/Views/Windows/MainWindow.xaml.cs` (`Modify`)
    *   `src/ChonkyBird.WinRack.App/Services/NavigationService.cs` (`Modify`)
    *   `src/ChonkyBird.WinRack.App/Services/DialogService.cs` (`Modify`)
    *   `src/ChonkyBird.WinRack.App/App.xaml.cs` (`Modify`)
    *   `src/ChonkyBird.WinRack.App/Views/Pages/TerminalToolsPage.xaml` (`Create`)
    *   `src/ChonkyBird.WinRack.App/Views/Pages/TerminalToolsPage.xaml.cs` (`Create`)
    *   `src/ChonkyBird.WinRack.App/Views/Dialogs/ProfileWriteConfirmDialog.xaml` (`Create`)
    *   `src/ChonkyBird.WinRack.App/Views/Dialogs/ProfileWriteConfirmDialog.xaml.cs` (`Create`)
    *   `src/ChonkyBird.WinRack.App/Views/Dialogs/WtSettingsSnippetDialog.xaml` (`Create`)
    *   `src/ChonkyBird.WinRack.App/Views/Dialogs/WtSettingsSnippetDialog.xaml.cs` (`Create`)
    *   `src/ChonkyBird.WinRack.App/Views/Dialogs/VfoxMigrateDialog.xaml` (`Create`)
    *   `src/ChonkyBird.WinRack.App/Views/Dialogs/VfoxMigrateDialog.xaml.cs` (`Create`)
    *   `src/ChonkyBird.WinRack.App/Views/Pages/AppsMaintenancePage.xaml` (`Modify`)
    *   `src/ChonkyBird.WinRack.App/Views/Pages/AppsMaintenancePage.xaml.cs` (`Modify`)
    *   `src/ChonkyBird.WinRack.App/Views/Pages/SdksPage.xaml` (`Modify`)
    *   `src/ChonkyBird.WinRack.App/Views/Pages/SdksPage.xaml.cs` (`Modify`)
    *   `src/ChonkyBird.WinRack.App/Views/Pages/SettingsPage.xaml` (`Modify`)
    *   `src/ChonkyBird.WinRack.App/Views/Pages/SettingsPage.xaml.cs` (`Modify`)
    *   `src/ChonkyBird.WinRack.App/Views/Pages/OverviewPage.xaml` (`Modify`)
    *   `src/ChonkyBird.WinRack.App/Views/Pages/OverviewPage.xaml.cs` (`Modify`)
    *   `src/ChonkyBird.WinRack.App/Strings/zh-CN/Resources.resw` (`Modify`)
    *   `src/ChonkyBird.WinRack.App/Strings/en-US/Resources.resw` (`Modify`)
    *   `src/ChonkyBird.WinRack.App/Strings/zh-TW/Resources.resw` (`Modify`)
    *   `tests/ChonkyBird.WinRack.Presentation.Tests/TerminalToolsAndProxyViewModelTests.cs` (`Create`)

20. **单主窗内嵌 4 步向导重构 (`Slice 6`, `Create` / `Modify` / `Delete`)**:
    *   `src/ChonkyBird.WinRack.Core/Orchestration/Bootstrap/BootstrapOrchestrator.cs` (`Modify`)
    *   `src/ChonkyBird.WinRack.Presentation/ViewModels/Onboarding/OnboardingViewModel.cs` (`Modify`)
    *   `src/ChonkyBird.WinRack.Presentation/ViewModels/Shell/MainShellViewModel.cs` (`Modify`)
    *   `src/ChonkyBird.WinRack.App/Views/Windows/MainWindow.xaml` (`Modify`)
    *   `src/ChonkyBird.WinRack.App/Views/Windows/MainWindow.xaml.cs` (`Modify`)
    *   `src/ChonkyBird.WinRack.App/App.xaml.cs` (`Modify`)
    *   `src/ChonkyBird.WinRack.App/Services/NavigationService.cs` (`Modify`)
    *   `src/ChonkyBird.WinRack.App/Views/Pages/OnboardingPage.xaml` (`Create`)
    *   `src/ChonkyBird.WinRack.App/Views/Pages/OnboardingPage.xaml.cs` (`Create`)
    *   `src/ChonkyBird.WinRack.App/Views/Windows/OnboardingWindow.xaml` (`Delete`)
    *   `src/ChonkyBird.WinRack.App/Views/Windows/OnboardingWindow.xaml.cs` (`Delete`)
    *   `src/ChonkyBird.WinRack.App/Strings/zh-CN/Resources.resw` (`Modify`)
    *   `src/ChonkyBird.WinRack.App/Strings/en-US/Resources.resw` (`Modify`)
    *   `src/ChonkyBird.WinRack.App/Strings/zh-TW/Resources.resw` (`Modify`)
    *   `tests/ChonkyBird.WinRack.Core.Tests/Orchestration/OrchestrationAndSecurityTests.cs` (`Modify`)
    *   `tests/ChonkyBird.WinRack.Presentation.Tests/OnboardingAndAiCliViewModelTests.cs` (`Modify`)

21. **P1 按需更新占锁协调弹窗与 P2 脱离式自更新 (`Slice 7`, `Create` / `Modify`)**:
    *   `src/ChonkyBird.WinRack.Presentation/ViewModels/Apps/RunningAppsUpdateDialogViewModel.cs` (`Create`)
    *   `src/ChonkyBird.WinRack.Presentation/ViewModels/Settings/SelfUpdateDialogViewModel.cs` (`Create`)
    *   `src/ChonkyBird.WinRack.Presentation/ViewModels/Apps/AppsInstalledViewModel.cs` (`Modify`)
    *   `src/ChonkyBird.WinRack.Presentation/ViewModels/Overview/OverviewViewModel.cs` (`Modify`)
    *   `src/ChonkyBird.WinRack.Presentation/ViewModels/Settings/SettingsViewModel.cs` (`Modify`)
    *   `src/ChonkyBird.WinRack.Presentation/DependencyInjection/PresentationServiceCollectionExtensions.cs` (`Modify`)
    *   `src/ChonkyBird.WinRack.App/Views/Dialogs/RunningAppsUpdateDialog.xaml` (`Create`)
    *   `src/ChonkyBird.WinRack.App/Views/Dialogs/RunningAppsUpdateDialog.xaml.cs` (`Create`)
    *   `src/ChonkyBird.WinRack.App/Views/Dialogs/SelfUpdateDialog.xaml` (`Create`)
    *   `src/ChonkyBird.WinRack.App/Views/Dialogs/SelfUpdateDialog.xaml.cs` (`Create`)
    *   `src/ChonkyBird.WinRack.App/Views/Pages/AppsInstalledPage.xaml` (`Modify`)
    *   `src/ChonkyBird.WinRack.App/Views/Pages/AppsInstalledPage.xaml.cs` (`Modify`)
    *   `src/ChonkyBird.WinRack.App/Views/Pages/OverviewPage.xaml` (`Modify`)
    *   `src/ChonkyBird.WinRack.App/Views/Pages/OverviewPage.xaml.cs` (`Modify`)
    *   `src/ChonkyBird.WinRack.App/Views/Pages/SettingsPage.xaml` (`Modify`)
    *   `src/ChonkyBird.WinRack.App/Views/Pages/SettingsPage.xaml.cs` (`Modify`)
    *   `src/ChonkyBird.WinRack.App/Views/Windows/MainWindow.xaml.cs` (`Modify`)
    *   `src/ChonkyBird.WinRack.App/Services/DialogService.cs` (`Modify`)
    *   `src/ChonkyBird.WinRack.App/Strings/zh-CN/Resources.resw` (`Modify`)
    *   `src/ChonkyBird.WinRack.App/Strings/en-US/Resources.resw` (`Modify`)
    *   `src/ChonkyBird.WinRack.App/Strings/zh-TW/Resources.resw` (`Modify`)
    *   `tests/ChonkyBird.WinRack.Presentation.Tests/AppsWorkbenchRedesignTests.cs` (`Modify`)

---

### Verification Plan

*   **Compilation / Build（0 警告 0 错误，共享运行库合并检查）**:
    *   全解决方案 Release 构建：`dotnet build WinRack.slnx -c Release -p:Platform=x64 -m:1 -nr:false`（0 警告 0 错误）。
    *   共享运行库发布验证：执行 `pwsh -File scripts/publish.ps1 -Version 1.0.0 -Runtime win-x64`（内部以 `--self-contained true` 发布 `App`，以 `--self-contained false` + `PublishReadyToRun=true` 发布 `Cli` 并验证仅合并 `winrack.*` 至输出目录无重复 `hostfxr.dll`）。
*   **Unit Tests（4 个 MTP 测试工程全通过）**:
    *   依次执行以下 4 个测试命令并启用 HangDump / CrashDump 与 Cobertura 覆盖率收集：
        *   `dotnet test --project tests/ChonkyBird.WinRack.Core.Tests/ChonkyBird.WinRack.Core.Tests.csproj -c Release --coverage --coverage-output-format cobertura --hangdump --crashdump`
        *   `dotnet test --project tests/ChonkyBird.WinRack.Presentation.Tests/ChonkyBird.WinRack.Presentation.Tests.csproj -c Release --hangdump --crashdump`
        *   `dotnet test --project tests/ChonkyBird.WinRack.Cli.Tests/ChonkyBird.WinRack.Cli.Tests.csproj -c Release --hangdump --crashdump`
        *   `dotnet test --project tests/ChonkyBird.WinRack.Architecture.Tests/ChonkyBird.WinRack.Architecture.Tests.csproj -c Release`
    *   **替身使用边界**：禁止用 Mock 替代本地文件系统、NTFS 联接、`.lnk` COM 接口、文件锁或 CLI 进程执行；仅测试时钟（`FakeTimeProvider`）与 CI 不可自动交互的 UAC 取消拒绝/外网断网故障边界允许使用受控替身。
*   **Static Analysis & Architecture Guards**:
    *   `TreatWarningsAsErrors=true`、`Microsoft.CodeAnalysis.BannedApiAnalyzers 5.6.0`、`SonarAnalyzer.CSharp 10.38.0.16364` 编译期 0 Blocker/Critical 问题；`NuGetAuditMode=all`（在 `TreatWarningsAsErrors=true` 下默认要求 0 已知安全漏洞告警）；`ChonkyBird.WinRack.Architecture.Tests` 全通过。
*   **Test Coverage & Performance Measurement**:
    *   `ChonkyBird.WinRack.Core` 汇总 Cobertura 行覆盖率 **`≥ 80%`**（由 CI 覆盖率脚本校验）。
    *   在标准 NVMe SSD 验收测试环境（排除 Defender 冷态首次扫描干扰后）测量以下目标预算并记录基线：
        *   `WinRack.App.exe` 冷启动（进程创建至主窗首帧呈现）目标 `< 500 ms`，首页加载完成 Private Working Set 目标 `≤ 95 MB`；
        *   `winrack.exe summary --json`（同目录共享运行库热页态）冷启动目标 `< 200 ms`，峰值工作集目标 `< 35 MB`。
*   **E2E / Integration Verification（严格区分无污染沙箱自动化测试 vs 一次性 VM 系统级测试）**:
    1. **隔离目录/环境变量沙箱测试（CI 可自动化运行，不触碰宿主机配置）**：
       *   通过 `WINRACK_ALLOW_CUSTOM_HOME=1` + 临时 `WINRACK_HOME` / `SCOOP` / `VFOX_HOME` 验证三方默认文件未改动且被改写前必生成 `snapshots/`；
       *   验证 `FileCrossProcessLockManager` 并发争用、`SetLength` 截断、固定加锁序、`audit-*-yyyyMM.jsonl` 分片写与 `winrack journal list` 查询；
       *   验证 `CatalogIndexStore` Git `HEAD → refs/heads/*` 增量刷新与 `WRC1` 损坏自动重建；
       *   验证 `.lnk` 不展开 `current` 联接、根目录 `"D:\"` 参数转义清洗、多 `.exe` 与 MSI/UWP 错误码、`.vfox.toml` 跨语言多选与同语言互斥的保注释增量合并；
       *   验证 `winrack find/summary --json` 合法 Token 截断、`app install` 对官方 `origin` URL 检验与仅拦截运行时 `install`（放行 `uninstall`）、缺失 `WINRACK_ALLOW_CUSTOM_HOME=1` 时忽略环境变量 `WINRACK_HOME`、自我更新拦截、`doctor` 纯只读不删文件与 `reconcile` 清理、以及 `Ctrl+C` 回收子进程树；
       *   验证命令行无 BOM UTF-8 `--json` 输出、顶层异常兜底返回合法错误 JSON 信封与退出码 `1`，以及配置损坏保留 `.corrupt-*.bak` 备份与高 `schemaVersion` 写阻断行为；
       *   验证 `LocalizationResourceParityTests` 三语 `.resx`/`.resw` 键一致门禁，以及 `winrack doctor --export` 诊断 `.zip` 脱敏与白名单结构校验（含剥离 `unifiedProxy.protectedUrlBase64`）；
       *   验证 Phase 5 核心能力：P0 Scoop 托管 `pwsh` 写操作路由至系统 `powershell.exe`、DPAPI 凭据加密往返与 `Settings → Scoop → Vfox` 三态代理同步、`TextFile` 快照写入/去重/一键移除/原不存在文件回滚清理、`vfox migrate` 与 `vfox info --json` `.Home` 解析、真实子进程按需扫描与优雅关闭协调，以及 `ArchitectureBoundaryTests` 校验 `Cli` 零引用 GUI 专属编排类。
    2. **一次性 Windows Sandbox / 干净 VM 集成验收（涉及注册表、UAC 与安装卸载，严禁在开发机宿主机直接全量跑）**：
       *   验证单主窗冷机内嵌 4 步向导（无独立次级窗、NTFS `D:\` 预填与清空走官方默认、在途关闭拦截；按序先 UAC 开启长路径与开发者模式 → 再幂等安装 `git`/`vfox` → 应用勾选基线、5 项可选终端套装与条件 `$PROFILE` 围栏写入）；测试取消 UAC（`1223`）时临时 `.tok` 文件已删除且页面正确降级；测试 `AddDefenderExclusion` 维护页手动确认与 HKLM 回滚确认弹窗；
       *   验证「基础终端工具」页 WT/PowerShell 7 探测与 2-ID WinGet 引导、Starship 预设快照、`$PROFILE` 免管理员 `CurrentUser` `RemoteSigned` + 围栏幂等写/一键移除/快照完整还原；
       *   验证设置页统一代理三态同步与单域覆盖（Scoop/vfox 格式转换、命令行与日志及诊断包零明文/密文凭据）；
       *   验证 P0/P1/P2 更新占锁闭环：平时零被动「运行中」角标，点击更新运行中软件先更空闲项再弹窗优雅关闭→更新→按 `current` 联接自动重开，Scoop 目录内点击 GUI 自更新经短命脱离进程升级重开且退出后零后台进程残留；
       *   验证单选经典右键添加（多选文件时不显示菜单，拖拽多文件正常批量入库）、`Win + R` 不依赖主程序直接呼出 `.lnk`/`.url`（未写入 `HKCU\Environment\PATHEXT` 且终端原有 `.EXE/.CMD` 解析正常）；
       *   验证 `vfox` 全局版本点击切换后发送 `WM_SETTINGCHANGE`、单版本「复制路径」、`vfox migrate` 目录迁移、已有终端重开或激活后生效、`vfox doctor --json` 与 `PATH` 阴影排查；
       *   验证 `WinRack.App.exe` 三语切换（`zh-CN` / `en-US` / `zh-TW`）重启生效与 `PruneUnusedWinUiMuiLocales` 仅留存三语 `.mui` 目录；
       *   分别安装、升级、卸载 `Setup.exe`、`.zip`（配合 `winrack run cleanup-host`）与 Scoop 清单，确认升级 `scoop update winrack` 不误清用户配置，且卸载后 `HKCU` 右键菜单与 `<WinRackHome>\run\` 用户 `PATH` 无残留；
       *   验证多屏超界 `windowPlacement` 启动钳制回主屏与 `960 × 640` 最小尺寸、`Ctrl+F`/`F5`/`Esc` 快捷键响应、启动期零外网请求及设置页手动“检查更新”与“导出诊断包”完整交互。

--------------------------------------------------------------------------------

*Drafted with EGM*
