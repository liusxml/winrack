---
name: winui-crash-diagnostics
description: >-
  Use this skill when diagnosing WinUI 3 crashes (such as 0xc000027b STATUS_STOWED_EXCEPTION in
  Microsoft.UI.Xaml.dll), inspecting Windows Application Event Logs or Local CrashDumps, resolving
  Unpackaged resources.pri issues, or safely tracing ViewModel initialization NullReferenceExceptions.
---

# WinUI 3 Crash & Stowed Exception Diagnostics

Follow this structured triage workflow whenever **WinRack** terminates unexpectedly (for example, `0xc000027b` fail-fast crashes in `Microsoft.UI.Xaml.dll` or silent exits).

## 1. Collect OS Evidence First (Non-Invasive)

Run read-only inspection (outside sandbox if querying Event Log or `%LOCALAPPDATA%\CrashDumps`):

1. **Windows Application Event Log**:
   - Check `Application Error` (ID `1000`), `.NET Runtime` (ID `1026`), and `Windows Error Reporting` (ID `1001`) filtered for `WinRack.App.exe`.
   - Check the faulting module, exception code (`0xc000027b` = stowed WinRT/XAML exception), and `P7` qualifier (e.g., `80004003` = `E_POINTER`, `80040111` = `CLASS_E_CLASSNOTAVAILABLE`, `80000013` = `RO_E_CLOSED`).
2. **WER & Local Crash Dumps**:
   - Inspect `%LOCALAPPDATA%\CrashDumps\WinRack.App.exe.*.dmp` and `C:\ProgramData\Microsoft\Windows\WER\ReportArchive\*WinRack.App*\Report.wer`.
   - If `STOWED_EXCEPTION_INFORMATION_V2` contains `HR=0x80004003` / `0x80040111` with `XAML` nested blobs, suspect either missing XAML template resources (`.pri`) or a managed `NullReferenceException` thrown across a WinUI/COM callback boundary.

## 2. Check the Two High-Frequency WinRack Failure Modes

1. **Unpackaged `resources.pri` Naming Mismatch**:
   - When `WindowsPackageType=None` and `<AssemblyName>WinRack.App</AssemblyName>`, `MrtCore.PriGen.targets` defaults to `WinRack.App.pri` unless `<ProjectPriFileName>resources.pri</ProjectPriFileName>` is set in `ChonkyBird.WinRack.App.csproj`.
   - Verify `resources.pri` (not `WinRack.App.pri`) sits beside `WinRack.App.exe` and contains `CommunityToolkit.WinUI.Controls.SettingsControls` / `Generic.xbf`.
2. **C# 15 `partial` `[ObservableProperty]` Constructor Callback Trap**:
   - Partial properties cannot use property initializers (`CS9248`), so non-nullable `string` properties stay `null` until assigned in the constructor.
   - Assigning a property inside the constructor runs its generated setter and fires `partial void OnXxxChanged(...)` immediately. If initialization guard flags (such as `_isLoadingForm`) are `false`, callbacks like `HandleConfigFieldEdited()` -> `BuildDraftConfig()` read later uninitialized properties and throw `NullReferenceException` (`0x80004003` -> `0xc000027b`).
   - Fix by wrapping the entire constructor property-initialization block in guard flags (`try { ... } finally { ... }`), adding early returns to `OnXxxChanged`, and defensively null-coalescing strings in draft builders.

## 3. Temporary Managed Diagnostic Instrumentation (When Root Cause Is Unclear)

If dump triage does not reveal the exact managed call site, temporarily hook `App.xaml.cs` right after `InitializeComponent()`:

1. Subscribe to `App.UnhandledException`, `AppDomain.CurrentDomain.FirstChanceException` (using a `[ThreadStatic]` reentrancy guard), `DebugSettings.BindingFailed`, and `DebugSettings.XamlResourceReferenceFailed`.
2. Obey all workspace analyzer rules so the diagnostic build compiles under `TreatWarningsAsErrors=true`:
   - Use `System.Threading.Lock` (never `lock (object)`).
   - Never use `DateTime.Now` / `DateTimeOffset.Now` (`BannedSymbols.txt`).
   - Never hardcode absolute paths (`S1075`): pass the log file path via an environment variable such as `WINRACK_DIAG_LOG` with `Path.Combine(AppContext.BaseDirectory, ...)` fallback.
3. If Visual Studio/Rider holds a `CS2012` write lock on `obj\...\WinRack.App.dll`, build `Debug x64` or pass `-p:UseSharedCompilation=false`.
4. **Always revert** `App.xaml.cs` back to clean state immediately after capturing the log, then fix the root cause and re-verify live.
