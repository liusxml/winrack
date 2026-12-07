---
name: winrack-phase-delivery
description: >-
  Use this skill when implementing a planned WinRack Phase 0-4 feature, service,
  CLI command, WinUI page, or CI workflow update for WinRack, or when running
  the WinRack build, MTP test, coverage, PR review gate (GitHub Actions,
  SonarQube Cloud, CodeRabbit), and Squash-merge lifecycle.
---

# WinRack Phase Delivery Runbook

Execute planned `WinRack` work slices incrementally while keeping `main` releasable and aligned with [winrack.md](../../../docs/designs/winrack.md).

## 1. Scope & Short-Lived Branch
1. Read only the active Phase section, its **Target Files to Create/Modify**, and the relevant **Detailed Technical Contracts** subsection in `docs/designs/winrack.md`.
2. Slice work into single-purpose, independently buildable and testable increments ("one goal, one branch, green checks, fast Squash merge, immediate delete") rather than multi-week monolithic phase branches.
3. Branch off synced `main` using descriptive prefixes: `feat/*`, `fix/*`, `ci/*`, `refactor/*`, `docs/*`, or `chore/*` (e.g., `feat/core-domain-locks`, `fix/lnk-junction-tracking`, `ci/sonarqube-oidc`).

## 2. Pre-Implementation API & Package Checks
1. Verify WinUI 3 / Windows App SDK 2.7 / .NET 11 / Win32 APIs via `microsoft-learn` MCP before writing platform interop or XAML.
2. Activate domain-matched workspace skills only when needed (`dotnet11` for Process/System.Text.Json, `dotnet-pinvoke` for native interop, `winui-design` / `winui-code-review` for XAML).
3. Keep NuGet versions exclusively in `Directory.Packages.props` and verify via `nuget` MCP.

## 3. Implement Against Invariants
1. Enforce all rules in root `AGENTS.md` (domain isolation, `WinRackResult` union, `TimeProvider`, `ICrossProcessLockManager` lock order, `SensitiveDataRedactor`, no-BOM UTF-8 CLI, English code comments, `zh-CN`/`en-US`/`zh-TW` resource parity).
2. Add or update unit/E2E/architecture tests alongside implementation using isolated temp sandboxes and real NTFS/COM/process primitives (`Core` Cobertura line coverage `>= 80%`).

## 4. Local Verification Gate
Run from the `WinRack` repository root (pass `rootFolder` as the active workspace root to `rider_mcp` tools when queried):
1. Check IDE diagnostics via Rider (`get_project_problems` / `post_edit_quality_check`).
2. Run Release x64 build (0 warnings, 0 errors) and verify `src/ChonkyBird.WinRack.App/bin/x64/Release/net11.0-windows10.0.26100.0/resources.pri` exists (and `WinRack.App.pri` does not):
   ```powershell
   $env:DOTNET_CLI_TELEMETRY_OPTOUT = "1"
   dotnet build WinRack.slnx -c Release -p:Platform=x64 -m:1 -nr:false
   ```
3. Run all 4 MTP test projects (retry with `BypassSandbox: true` using the same `toolSummary` if the Windows sandbox blocks MTP named pipes) and verify `Core` Cobertura line coverage `>= 80%`:
   ```powershell
   $env:DOTNET_CLI_TELEMETRY_OPTOUT = "1"
   dotnet test --project tests/ChonkyBird.WinRack.Core.Tests/ChonkyBird.WinRack.Core.Tests.csproj -c Release --results-directory TestResults/Core -- --coverage --coverage-output-format cobertura --coverage-output core-coverage.cobertura.xml --hangdump --crashdump
   dotnet test --project tests/ChonkyBird.WinRack.Presentation.Tests/ChonkyBird.WinRack.Presentation.Tests.csproj -c Release --results-directory TestResults/Presentation -- --hangdump --crashdump
   dotnet test --project tests/ChonkyBird.WinRack.Cli.Tests/ChonkyBird.WinRack.Cli.Tests.csproj -c Release --results-directory TestResults/Cli -- --hangdump --crashdump
   dotnet test --project tests/ChonkyBird.WinRack.Architecture.Tests/ChonkyBird.WinRack.Architecture.Tests.csproj -c Release --results-directory TestResults/Architecture
   ```

## 5. PR Creation & Three-Way Gate Verification
1. Verify zero machine-local paths/ports, secrets, or real emails in tracked files or commit metadata, and commit using English Conventional Commits (`<type>(<scope>): <imperative summary>`).
2. Push the short-lived branch and open a PR targeting `main` with `gh pr create --base main --head <branch> --title "<conventional title>" --body-file <scratch-body-file>` (write multi-line PR descriptions to a scratch file outside the workspace to avoid PowerShell quoting/backtick issues).
3. Inspect all 4 PR checks via `gh pr checks <pr>`:
   - `Build & Test (Windows x64)` (strict `TreatWarningsAsErrors=true`, `resources.pri`, 4 MTP test projects, Core coverage `>= 80%`)
   - `SonarQube Cloud Analysis` (OIDC scan, Cobertura import, `.agents/**,TestResults/**` exclusions)
   - `SonarCloud Code Analysis` (Quality Gate pass; if failed, query `https://sonarcloud.io/api/issues/search?componentKeys=liusxml_winrack&pullRequest=<pr>&issueStatuses=OPEN,CONFIRMED` for exact rule keys and line numbers)
   - `CodeRabbit` (inspect inline comments via `gh api repos/liusxml/winrack/pulls/<pr>/comments`; fix valid findings and push follow-up commits until all checks pass)

## 6. Squash Merge & Branch Cleanup
After all checks are green and the user approves merging:
1. Squash-merge and delete the remote branch:
   ```powershell
   gh pr merge <pr> --squash --delete-branch --subject "<type>(<scope>): <imperative summary> (#<pr>)"
   ```
2. Sync local `main`, prune remote refs, and delete the local merged branch:
   ```powershell
   git checkout main
   git pull --ff-only origin main
   git fetch --prune origin
   git branch -D <branch>
   ```
3. Confirm clean `git status --short` on `main` and verify the post-merge `main` CI run triggered (`gh run list --branch main --limit 2`).

## 7. GitHub Actions CI Editing Checklist
Whenever modifying `.github/workflows/*.yml`:
- Confirm pure LF line endings (`CRLF=0`), zero tabs (`Tabs=0`), and zero trailing whitespace after PowerShell line-continuation backticks (`` ` ``).
- Use verified Node 24 official actions; pin every third-party action to its full 40-character commit SHA (`githubactions:S7637`).
- Pass `${{ ... }}` values into step `env:` rather than interpolating expressions directly inside `run:` scripts.
- Keep `sonarqube` isolated from `build-and-test`, guarded against fork PRs, with `export-env: false`, explicit `/d:sonar.token="$env:SONAR_TOKEN"` on `begin` and `end`, `/d:sonar.scanner.skipJreProvisioning=true`, and `/d:sonar.exclusions=".agents/**,TestResults/**"`.
