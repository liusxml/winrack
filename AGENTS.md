# WinRack Engineering Guidelines

Authoritative architecture, compiler, security, and workflow invariants distilled from `docs/designs/winrack.md` and verified project practices.

## 1. Product Identity & Strict Non-Goals
- **Scope**: Open-source (`Apache-2.0`) Windows 11 (Win10 19041+) desktop workbench (`WinRack.App.exe`, Unpackaged WinUI 3) + shared-runtime ReadyToRun sync CLI (`winrack.exe`) on **C# 15 / .NET 11**.
- **Zero Background Residency**: Never register startup auto-run; exiting `WinRack.App.exe` or `winrack.exe` must leave zero resident processes or watchers.
- **Upstream Preservation**: Keep Scoop (`~/.config/scoop/config.json` / `XDG_CONFIG_HOME`) and `vfox` (`~/.vfox/config.yaml` / `VFOX_HOME`) default paths and filenames untouched; never auto-modify PowerShell `$PROFILE`, `.bashrc`, or CMD `AutoRun`.
- **Forbidden Features (v1)**: No MSIX/Store packaging, no `HKCU\Environment\PATHEXT` writes, no `nTrun` file compat or hotkey overlay, no v1 STDIO MCP / detached async CLI / separate NativeAOT CLI binary, no Win11 modern context menu or multi-select context menu, and no `winget`/`Chocolatey`/`conda` backends.

## 2. Solution & Domain Boundaries (Enforced by `ArchitectureBoundaryTests`)
- **8-Project Topology**: 4 production (`Core`, `Presentation`, `Cli`, `App`) + 4 xUnit v3 + MTP test projects (`Core.Tests`, `Presentation.Tests`, `Cli.Tests`, `Architecture.Tests`).
- **Assembly Isolation**:
  - `Core`, `Presentation`, and `Cli` must have **zero** references to WinUI / `WindowsAppSDK`.
  - `Core` and `Cli` must have **zero** references to `CommunityToolkit.Mvvm`, `Presentation`, or `App`.
  - `Console.Write*` is permitted **only** inside `ChonkyBird.WinRack.Cli`.
- **Core Domain Isolation**: `Core.Scoop`, `Core.Vfox`, and `Core.Launcher` must never reference each other directly; cross-domain coordination lives exclusively in `Core.Orchestration`.
- **View/ViewModel Wiring**: Resolve page ViewModels directly via DI; do not introduce multi-parameter coordinator facades in views.

## 3. Compiler, Analyzer & C# 15 / WinUI 3 Gates
- **Zero-Warning Gate**: `TreatWarningsAsErrors=true`, `LangVersion=15`, `Nullable=enable`, `GenerateDocumentationFile=true` (all public non-test APIs require XML docs; `.Tests.csproj` sets `false`).
- **No Reflection JSON**: `JsonSerializerIsReflectionEnabledByDefault=false`; use `System.Text.Json` source generation, `VYaml` source gen (`config.yaml`), and `Tomlyn` CST (comment-preserving `.vfox.toml`).
- **Result Model**: Use C# 15 `union` (`WinRackResult` / `WinRackResult<T>`) + `UPPER_SNAKE_CASE` `WinRackErrorCode` instead of exception-based control flow or hardcoded Chinese strings.
  - For custom `[Union]` types (`WinRackResult<T>`), keep compiler-bound `TryGetValue`/`HasValue` non-null only and expose `TryGetSuccess` for nullable-safe payload extraction.
- **Banned Symbols (`BannedSymbols.txt`)**: Never use `[DllImport]` (use `[LibraryImport]`), `DateTime.Now`/`UtcNow` or `DateTimeOffset.Now`/`UtcNow` (inject `TimeProvider`), `Type.GetTypeFromProgID` (use `[GeneratedComInterface]` + `CoCreateInstance`), or WPF `System.Windows.Application`.
  - Because `.editorconfig` path rules do not match in-memory `LibraryImportGenerator` trees on CLI builds (`dotnet/roslyn#47384`), keep `BannedSymbols.txt` strict and place `[SuppressMessage("ApiDesign", "RS0030:Do not use banned APIs", ...)]` + `[DefaultDllImportSearchPaths(DllImportSearchPath.System32)]` directly on each `[LibraryImport]` partial method (never on classes, which fails `CS0592`).
- **Code Style & Verified Analyzer Traps**:
  - Prefer `sealed` classes, `System.Threading.Lock`, `[LoggerMessage]`, `ConfigureAwait(false)` in `Core`, and `x:Bind` with unload unsubscription.
  - Write all source code comments (XML documentation comments and inline comments) in clear, concise **English**; keep localized UI strings strictly in `.resx`/`.resw` resource files.
  - Keep test and method names free of underscores (`CA1707`); avoid empty-condition `for (;;)` loops (`S1994`), duplicate method bodies (`S4144`), empty marker types (`S2094`), and constant-returning `Main` methods (`S3400`).
  - In test code as well as production code: prefer `static` helpers (`S2325`), `[LoggerMessage]` (`CA1848`), comments in empty intentional overrides (`S1186`), and no direct `throw` expressions inside `ToString()` (`S3877`); in tests only, pass `TestContext.Current.CancellationToken` (`xUnit1051`) and keep exception test doubles `public` (`S3871`), while production async APIs propagate the caller's `CancellationToken`.
  - Never name a lambda parameter `_` when discarding inside the lambda body (`_ = ...` reassigns the parameter and fails with `CS0029`).
  - Wrap C# 15 `partial` `[ObservableProperty]` constructor assignments in an initialization guard flag (`try { ... } finally { ... }`) so `OnXxxChanged` does not read uninitialized properties (`NullReferenceException` -> `0xc000027b`).

## 4. CPM & Unpackaged WinUI 3 Packaging Invariants
- **Central Package Management**: Keep all versions exclusively in `Directory.Packages.props` (prefer latest stable), keep `<PackageReference>` versionless in `.csproj`, and never add `Microsoft.Extensions.DependencyInjection.Abstractions` directly (`NU1510`).
- **Unpackaged Build Settings**: Keep `<WindowsPackageType>None</WindowsPackageType>` and `<ProjectPriFileName>resources.pri</ProjectPriFileName>` (never emit `WinRack.App.pri`).
- **MSBuild Target Escaping**: In inline MSBuild `WriteLinesToFile` targets (e.g., `_GenerateWinAppSdkBannedApiSuppression`), escape C# semicolons as `%3B` so MSBuild item splitting does not drop `;`.
- **SDK-Style `.resx` Neutral Fallback**: Do not rely on VS-only `PublicResXFileCodeGenerator` or `System.Windows.Forms.Design.dll`; embed `*.en-US.resx` with `<WithCulture>false</WithCulture>` and explicit `<LogicalName>` paired with `[assembly: NeutralResourcesLanguage("en-US")]` and `zh-CN`/`zh-TW` satellites.

## 5. Concurrency, Security, Interop & Localization Invariants
- **Cross-Process Locking**: Always acquire domain locks in strict order **`Settings → Scoop → Vfox → Launcher`** using `FileShare.Read`, `SetLength`, and `Flush(true)`; `--elevated-worker` must never acquire domain locks.
- **Shared Diagnostic & Audit Appends**: Never hold persistent write handles across calls; serialize same-file writers (including rolling logs, `GlobalExceptionRecorder`, and audit pruning) before opening per-write `FileStream`s with `FileShare.Read` (excluding `FileShare.Delete`), repair missing trailing `\n` boundaries before appending, and roll sequence files forward monotonically from the latest shard.
- **Persistence & Rollback**: Write atomically via temp file + 5-step backoff move; snapshot before external edits (`ChangeJournal`), detect external hash drift before rollback, back up invalid configs to `.corrupt-*.bak`, and block overwriting `schemaVersion > 1`.
- **Zero Telemetry & Credential Hygiene**: Zero telemetry SDKs and zero startup outbound network calls; never pass proxy credentials or UAC tokens in CLI args or unredacted logs (`SensitiveDataRedactor`).
- **Headless CLI Guards (`L0`–`L3`)**:
  - Ignore `WINRACK_HOME` unless `WINRACK_ALLOW_CUSTOM_HOME=1`.
  - Verify official Scoop bucket `origin` URLs (`ScoopInstaller`) in `.git/config`; `PackageDomainClassifier` blocks runtime `app install` (`SDK_MANAGED_BY_VFOX`) while allowing `update`/`uninstall`.
  - Force no-BOM UTF-8 `Console` encoding and emit valid `--json` error envelopes even on unhandled top-level exceptions.
- **UAC & Shell Interop**:
  - Never set `PipeOptions.CurrentUserOnly` on UAC named pipes; enforce restricted ACLs, bidirectional PID verification, and immediate deletion of temporary 256-bit `.tok` files.
  - Create `.lnk` files with `SLDF_FORCE_NO_LINKINFO | SLDF_FORCE_NO_LINKTRACK | SLDF_DISABLE_LINK_PATH_TRACKING` to preserve Scoop `current` junctions; set `MultiSelectModel="Single"` directly on the verb registry key (never under `command`); handle trailing `\"` from root drive paths like `"D:\"`.
- **Tri-Lingual Parity**: Keep `zh-CN`, `en-US`, and `zh-TW` keys in `.resx` and `.resw` strictly identical.

## 6. Testing, Sandbox & Open-Source Workflow
- **No Fakes for Real I/O**: Never mock the local filesystem, NTFS junctions, COM `.lnk`, cross-process locks, or CLI processes; use isolated temp sandboxes + `FakeTimeProvider` and maintain `Core` Cobertura line coverage `>= 80%`.
- **Command Environment**: Prefix every `dotnet` CLI invocation with `$env:DOTNET_CLI_TELEMETRY_OPTOUT = "1"`. Pass `--no-restore` to sandboxed `dotnet build` runs once packages are restored (avoids sandbox access errors reading `%APPDATA%\NuGet\NuGet.Config`). On Windows, NuGet restore/audit, `dotnet test` (MTP named-pipe handshake), and network/VCS CLI calls (`git`/`gh`) may be blocked inside the sandbox and require retrying with `BypassSandbox: true` after a sandboxed attempt with the exact same `toolSummary`.
- **CI & Quality Gate Guardrails**: Use Node 24 official GitHub Actions and pin third-party Actions to full 40-char commit SHAs (`githubactions:S7637`). Keep `sonarqube` isolated from `build-and-test` (since `dotnet-sonarscanner` disables `TreatWarningsAsErrors`) using Free-plan OIDC with Automatic Analysis **OFF**; external fork PRs are exempt from the pre-merge SonarQube gate (analyzed on `main` post-merge). Activate `winrack-phase-delivery` for full CI/PR/merge mechanics.
- **Git, PR & Public Repo Hygiene**: Route all code, CI, config, and dependency changes through single-purpose short-lived PR branches (`feat/*`, `fix/*`, `ci/*`, `refactor/*`, `docs/*`, `chore/*`) into `main` (Squash-only, linear history, resolved review threads; release via SemVer tags). Write all commit messages, PR titles, and PR descriptions in **English** using **Conventional Commits** (`<type>(<scope>): <imperative summary>`). Keep the public repo, PRs, CI logs, and SonarQube dashboard free of tokens, real emails (use noreply identity), and machine-local paths/ports (`.agents/plugins/rider/mcp_config.json` remains gitignored).
