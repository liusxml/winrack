# WinRack Engineering Guidelines

Authoritative project guardrails distilled from `docs/designs/winrack.md`. Refer to `docs/designs/winrack.md` for feature specs and activate `winrack-phase-delivery` for PR/CI/merge execution.

## 1. Core Identity & Architecture Boundaries
- **Stack & Packaging**: Open-source (`Apache-2.0`) Unpackaged WinUI 3 desktop workbench (`WinRack.App.exe`, `WindowsPackageType=None`, `ProjectPriFileName=resources.pri`) + shared-runtime ReadyToRun sync CLI (`winrack.exe`) on C# 15 / .NET 11.
- **Non-Residency & Upstream Preservation**: Never register startup auto-run or leave background watchers on exit. Never auto-modify Scoop (`~/.config/scoop/config.json`) or `vfox` (`~/.vfox/config.yaml`) default paths, PowerShell `$PROFILE`, `.bashrc`, CMD `AutoRun`, or `HKCU\Environment\PATHEXT`.
- **Assembly & Domain Isolation (`ArchitectureBoundaryTests`)**:
  - Zero WinUI / `WindowsAppSDK` references in `Core`, `Presentation`, or `Cli`; zero `CommunityToolkit.Mvvm`, `Presentation`, or `App` references in `Core` or `Cli`.
  - `Console.Write*` is allowed only in `ChonkyBird.WinRack.Cli`.
  - `Core.Scoop`, `Core.Vfox`, and `Core.Launcher` must never reference each other; coordinate cross-domain flows solely in `Core.Orchestration`.
  - Resolve page ViewModels directly via DI; avoid multi-parameter view coordinator facades.
- **Zero Telemetry & Secret Hygiene**: Zero telemetry SDKs and zero startup outbound requests. Never expose proxy credentials or UAC tokens in CLI arguments or unredacted logs (`SensitiveDataRedactor`).

## 2. Compiler, C# 15 & Verified Analyzer Traps
- **Strict Build & Localization**: `TreatWarningsAsErrors=true`, `GenerateDocumentationFile=true` on non-test projects (English comments and XML docs required on all public APIs; keep localized UI strings strictly in `.resx`/`.resw`). Keep `JsonSerializerIsReflectionEnabledByDefault=false` (source-generated `System.Text.Json` / `VYaml`, comment-preserving `Tomlyn` CST).
- **`[Union]` & `[LibraryImport]` Rules**:
  - For custom `[Union]` types (`WinRackResult<T>`), keep compiler-bound `TryGetValue`/`HasValue` non-null only and use `TryGetSuccess` for nullable-safe payload reads.
  - Never use `[DllImport]`, `DateTime.Now`/`UtcNow`, `DateTimeOffset.Now`/`UtcNow` (inject `TimeProvider`), or `Type.GetTypeFromProgID` (`BannedSymbols.txt`).
  - Place `[SuppressMessage("ApiDesign", "RS0030:Do not use banned APIs", ...)]` + `[DefaultDllImportSearchPaths(DllImportSearchPath.System32)]` directly on each `[LibraryImport]` partial method (never on classes -> `CS0592`).
- **Code Style & Analyzer Guardrails**:
  - Prefer `sealed` classes, `System.Threading.Lock`, `[LoggerMessage]` (`CA1848`), `ConfigureAwait(false)` in `Core`, and `x:Bind` with unload unsubscription.
  - Keep test/method names free of underscores (`CA1707`); avoid nested ternaries (`S3358`), empty-condition `for (;;)` (`S1994`), duplicate method bodies (`S4144`), empty marker types (`S2094`), constant-returning `Main` (`S3400`), direct `throw` in `ToString()` (`S3877`), and `_`-named lambda parameters discarded inside the body (`CS0029`).
  - For comparer-backed lookup fields (`StringComparer.*`), prefer `FrozenDictionary`/`FrozenSet.ToFrozenSet([...], comparer)` (built from `var`-typed maps if needed) over target-typed `new Dictionary`/`new HashSet` to avoid Roslyn `IDE0028` smells on SonarCloud without relying on C# 15 `[with(...)]` collection syntax.
  - Prefer `static` helpers (`S2325`), comments inside intentional empty overrides (`S1186`), awaiting async I/O inside `async` methods (`S6966`; keep sync I/O tests in sync `[Fact]`s), `async () => await ...` instead of `.AsTask()` on `ValueTask` in `Assert.ThrowsAsync` (`S5034`), `static readonly` fields for constant arrays (`CA1861`), explicit checks on `TryParse*` returns (`CA1806`), and `FirstOrDefault` over single-condition lookup loops (`S3267`).
  - In tests only, pass `TestContext.Current.CancellationToken` (`xUnit1051`) and keep exception test doubles `public` (`S3871`), while production APIs propagate callers' `CancellationToken`. Use `Stopwatch.GetTimestamp()` or short injectable delays instead of frozen `FakeTimeProvider` for real lock/retry waits.
  - Wrap C# 15 `partial` `[ObservableProperty]` constructor assignments in an init guard flag so `OnXxxChanged` never hits `NullReferenceException` (`0xc000027b`).

## 3. Cross-Cutting Invariants
- **Central Package Management**: Manage all package versions solely in `Directory.Packages.props` with versionless `<PackageReference>` items; never add `Microsoft.Extensions.DependencyInjection.Abstractions` directly (`NU1510`).
- **Concurrency & Tri-Lingual Parity**: Acquire cross-process domain locks strictly in order `Settings → Scoop → Vfox → Launcher`; `--elevated-worker` must never acquire domain locks. Keep `zh-CN`, `en-US`, and `zh-TW` keys in `.resx`/`.resw` strictly identical.
- **Safe Local Probing & Bounded Reads**: Before probing user- or environment-supplied paths, enforce local drive-rooted validation (rejecting UNC, `\\?\`/`\\.\`, relative paths, and `DriveType.Network`); enforce file-size caps on the open `Stream` during reading rather than pre-checking `FileInfo.Length`.
- **No Fakes for Real I/O & Coverage Gate**: Never mock the local filesystem, NTFS junctions, registry, COM `.lnk`, cross-process locks, or child processes; use isolated temp sandboxes + `FakeTimeProvider` and maintain `>= 80%` Cobertura line coverage across both overall `Core` and newly added/modified non-generated `Core` classes.

## 4. Tooling & Git Workflow
- **Rider `.run` Configs Primary / CLI Fallback**: When `rider_mcp` is online, prefer `execute_run_configuration` (`Restore Solution`, `Build Release x64`, `Test All (Release)`, `Test Core Coverage (Release)`), which inject `DOTNET_CLI_TELEMETRY_OPTOUT=1` and avoid Windows sandbox MTP pipe failures. When falling back to CLI `dotnet` calls, prefix `$env:DOTNET_CLI_TELEMETRY_OPTOUT = "1"`, pass `--no-restore` after restore, and retry with `BypassSandbox: true` (identical `toolSummary`) if sandbox blocks NuGet, MTP pipes, or Scoop `git`/`gh` shims.
- **PRs & Public Hygiene**: Route changes via single-purpose short-lived PR branches into `main`, using English Conventional Commits, pure LF endings, noreply git author identity, and zero secrets, real emails, or machine-local paths/ports (keep `.agents/plugins/rider/mcp_config.json` gitignored).
