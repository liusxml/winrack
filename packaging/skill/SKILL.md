---
name: winrack
description: Operate WinRack (`winrack.exe`) synchronously via `--json` to inspect Scoop apps, manage `vfox` SDKs, launch or reconcile `Win + R` shortcuts, export redacted diagnostics, and read rollback snapshots without background daemons or shell profile edits.
---

# WinRack CLI (`winrack.exe`) Agent Skill

Use `winrack.exe` synchronously with `--json`. Never start background daemons or edit PowerShell `$PROFILE`, `.bashrc`, CMD `AutoRun`, `HKCU\Environment\PATHEXT`, or Scoop/vfox default configs directly.

## Response Envelope & Encoding

- Always emit UTF-8 without BOM when parsing or passing data (`--json` writes UTF-8 without BOM to `stdout`).
- Every `--json` response conforms to schema version `1`:
  - Success: `{"schemaVersion":1,"ok":true,"command":"...","data":{...},"error":null,"truncated":false}`
  - Failure: `{"schemaVersion":1,"ok":false,"command":"...","data":null,"error":{"code":"...","message":"...","lockHolder":null},"truncated":false}`
- When `truncated` is `true`, stay within the returned summary or tighten `--limit` / `--scope`.

## Command Reference & Risk Tiers (`L0`–`L3`)

### `L0` Read-Only Commands
- `winrack.exe env-check [--json]` — Probe WinRack `DataRoot`, `settings.json`, `shortcuts.json`, Scoop, and `vfox` readiness without mutating files.
- `winrack.exe summary [--json]` — Compact workspace overview capped at `<= 600 tokens` (`notes` and tail lists trim automatically).
- `winrack.exe find <query> [--scope all|apps|installed|run] [--limit 15] [--no-cache] [--json]` — Search Scoop catalog, installed apps, and registered Run shortcuts (`<= 2,000 tokens`; `limit` max `200`).
- `winrack.exe doctor [--no-cache] [--export [<zipPath>]] [--json]` — Read-only environment, Scoop baseline, `PATH` conflict, `vfox doctor`, and shortcut health report; `--export` writes a sanitized `.zip` bundle (default: `%USERPROFILE%\Downloads`) excluding `shortcuts.json` details, raw environment dumps, proxy secrets, and `<USERPROFILE>` paths.
- `winrack.exe sdk list [--json]` / `winrack.exe sdk current [--json]` / `winrack.exe sdk link-detect [<sdk>] [--json]` — Inspect installed `vfox` SDKs, global versions, and adoptable external runtimes.
- `winrack.exe sdk export-toml [--sdk <sdk>@<versionOrAlias>...] [--json]` — Preview `.vfox.toml` content in `data.toml` without touching disk when `--dir` is omitted.
- `winrack.exe run list [--json]` — List registered `Win + R` aliases and health status.
- `winrack.exe journal list [--limit 20] [--json]` — List available rollback snapshots in `snapshots/` (`limit` max `200`).

### `L1` Safe Launch
- `winrack.exe launch <aliasId> [--json]` — Launch an allowlisted shortcut from `shortcuts.json` (executables inherit a freshly reconstructed registry environment via `CreateEnvironmentBlock`).

### `L2` Guarded Mutations
- `winrack.exe app install <name> [--json]` — Install a Scoop package restricted to verified official `main`, `extras`, or `versions` buckets (validates official `.git` `origin` URL). Developer runtimes (`java`, `openjdk`, `nodejs`, `python`, `go`, `flutter`, `maven`, `gradle`, `dotnet`) are blocked with `SDK_MANAGED_BY_VFOX` (`exit 3`); use `winrack.exe sdk install` instead.
- `winrack.exe app update <name|--all|-a> [--json]` — Update installed Scoop apps (refuses self-update inside WinRack's own directory with `SELF_UPDATE_REQUIRES_EXTERNAL_SHELL`).
- `winrack.exe app uninstall <name> [--json]` — Uninstall a user-scoped Scoop app and remove its bound user-scoped `ScoopManaged` shortcuts.
- `winrack.exe sdk install <sdk>@<exactVersion> [--json]` — Install an exact version from an official `vfox` plugin (rejects `latest` and `*` wildcards).
- `winrack.exe sdk use-global <sdk>@<exactVersion> [--json]` / `winrack.exe sdk unuse-global <sdk> [--json]` — Switch or clear global SDK version and broadcast `WM_SETTINGCHANGE`.
- `winrack.exe sdk export-toml [--sdk <sdk>@<verOrAlias>...] --dir <path> [--merge | --overwrite] [--json]` — Generate or comment-preservingly merge `.vfox.toml` (fails with `VALIDATION_FAILED` if `.vfox.toml` exists and neither `--merge` nor `--overwrite` is passed).
- `winrack.exe run add --scoop <app> --alias <alias> [--exe <relPath>] [--json]` — Bind an alias for an installed Scoop app (returns `AMBIGUOUS_EXECUTABLE_CANDIDATE` when multiple executables exist without `--exe`).
- `winrack.exe run remove <aliasId> [--json]` — Remove a `ScoopManaged` alias (`UserCustom` entries require interactive GUI).
- `winrack.exe run reconcile [--json]` — Prune broken `ScoopManaged` aliases while preserving `UserCustom` entries.
- `winrack.exe run cleanup-host [--json]` — Remove Explorer classic `AddToWinRack` context menu keys and `<WinRackHome>\run\` from user `PATH`.

### `L3` Interactive Desktop Only (Always Blocked Headlessly with Exit `3`)
- Third-party or tampered Scoop buckets, `winrack.exe app bucket ...`, and privileged/unsafe flags (`-g`, `--global`, `-p`, `--purge`, `-s`, `--skip-hash-check`).
- Arbitrary non-Scoop `run add` paths/URLs, removing `UserCustom` shortcuts, `sdk link` external adoption, `journal rollback`, and UAC elevation tasks.
- PowerShell `$PROFILE` managed-block writes or removal, unified WinRack proxy synchronization (`Settings -> Scoop -> Vfox`), allowlisted WinGet terminal bootstrap (`Microsoft.WindowsTerminal` / `Microsoft.PowerShell`), and detached GUI self-update (`SELF_UPDATE_REQUIRES_EXTERNAL_SHELL`).

## Exit Codes & Error Handling

| Exit Code | Error Codes | Agent Action |
| :---: | :--- | :--- |
| `0` | `NONE` | Parse `data` directly. |
| `1` | `GENERAL_ERROR`, `VFOX_NOT_FOUND`, `VFOX_VERSION_TOO_OLD`, `PROCESS_TIMEOUT`, `ALIAS_SHADOWED`, `RESERVED_COMMAND_CONFLICT`, `DEVELOPER_MODE_DISABLED`, `UNSUPPORTED_SHORTCUT_TARGET`, `CONFIG_CORRUPTED`, `UNSUPPORTED_SCHEMA_VERSION`, `SNAPSHOT_CONFLICT`, `NETWORK_ERROR` | Inspect `error.code` and `error.message`; report actionable remediation without bypassing policy or overwriting corrupted configs. |
| `2` | `INVALID_ARGUMENTS`, `VALIDATION_FAILED`, `INVALID_ALIAS`, `AMBIGUOUS_EXECUTABLE_CANDIDATE` | Fix command flags/arguments (for example pass `--exe <relPath>` or `--merge`/`--overwrite`). |
| `3` | `REQUIRES_INTERACTIVE_GUI`, `ELEVATION_DENIED`, `SDK_MANAGED_BY_VFOX`, `SELF_UPDATE_REQUIRES_EXTERNAL_SHELL` | Stop headless retries; ask the user to perform `L3`/self-update steps in `WinRack.App.exe` or an external shell, or switch runtime installs to `sdk install`. |
| `4` | `LOCK_BUSY` | Check `error.lockHolder` (`domain`, `pid`, `role`, `operation`) and wait for the desktop app or competing CLI command to finish before retrying. |
| `130` | `CANCELLED` | Respect user cancellation (`Ctrl+C`). |
