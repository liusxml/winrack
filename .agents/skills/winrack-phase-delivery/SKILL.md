---
name: winrack-phase-delivery
description: >-
  Use this skill when implementing a planned WinRack Phase 0-5 feature, service,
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
1. Enforce all invariants in root `AGENTS.md`.
2. Add or update unit/E2E/architecture tests alongside implementation using isolated temp sandboxes and real NTFS/COM/process primitives (`Core` Cobertura line coverage `>= 80%`). For child-process tests that leave `WINRACK_ALLOW_CUSTOM_HOME` unset, run a temp `.portable` copy instead of falling back to `%USERPROFILE%\.winrack` (Windows `SpecialFolder.UserProfile` ignores `USERPROFILE` env overrides).

## 4. Local Verification Gate
Run from the `WinRack` repository root (pass `rootFolder` as the active workspace root to `rider_mcp` tools when queried):
1. **Fast inner loop**: During active feature coding, build/test only the affected project (and for non-registry suites, compiled MTP `.exe` runners under `bin\Release\net11.0-windows\` can run directly inside the sandbox), plus check Rider diagnostics (`get_project_problems` / `post_edit_quality_check`).
2. **Primary full gate via Rider `.run/*.run.xml` (recommended when `rider_mcp` is online — injects `DOTNET_CLI_TELEMETRY_OPTOUT=1` and avoids sandbox MTP prompts)**:
   - Run `Restore Solution` only after a fresh checkout or dependency changes (`Directory.Packages.props` / `.csproj`).
   - Run `Build Release x64` via `rider_mcp:execute_run_configuration` (expects `exitCode: 0`, 0 warnings / 0 errors with `-tl:off`), and verify `src/ChonkyBird.WinRack.App/bin/x64/Release/net11.0-windows10.0.26100.0/resources.pri` exists (and `WinRack.App.pri` does not).
   - Run `Test All (Release)` via `execute_run_configuration` (runs all 4 MTP suites cleanly via `dotnet test --solution WinRack.slnx -c Release --no-build --results-directory TestResults`).
   - Run `Test Core Coverage (Release)` via `execute_run_configuration`, then inspect `TestResults/Core/coverage/core-coverage.cobertura.xml` (gitignored under `TestResults/`) to confirm both overall `ChonkyBird.WinRack.Core` line coverage `>= 80%` and newly added/modified non-generated `Core` classes `>= 80%`.
   - When `ChonkyBird.WinRack.Cli` changes, also collect `Cli.Tests` Cobertura (`--results-directory TestResults/Cli -- --coverage --coverage-output-format cobertura --coverage-output cli-coverage.cobertura.xml`) and confirm `winrack` line coverage `>= 80%`.
3. **CLI fallback (when Rider is offline or outside IDE)**:
   ```powershell
   $env:DOTNET_CLI_TELEMETRY_OPTOUT = "1"
   dotnet restore WinRack.slnx
   dotnet build WinRack.slnx --no-restore -c Release -p:Platform=x64 -m:1 -nr:false -tl:off
   ```
   Then run all 4 MTP test projects with `--no-build` (retry with `BypassSandbox: true` using the same `toolSummary` if the Windows sandbox blocks MTP named pipes), placing `--results-directory` and `--coverage-output` under your session `scratch/` directory so `git status` stays clean:
   ```powershell
   $env:DOTNET_CLI_TELEMETRY_OPTOUT = "1"
   dotnet test --project tests/ChonkyBird.WinRack.Core.Tests/ChonkyBird.WinRack.Core.Tests.csproj -c Release --no-build --results-directory <scratchDir>/TestResults/Core -- --coverage --coverage-output-format cobertura --coverage-output <scratchDir>/core-coverage.cobertura.xml
   dotnet test --project tests/ChonkyBird.WinRack.Presentation.Tests/ChonkyBird.WinRack.Presentation.Tests.csproj -c Release --no-build --results-directory <scratchDir>/TestResults/Presentation
   dotnet test --project tests/ChonkyBird.WinRack.Cli.Tests/ChonkyBird.WinRack.Cli.Tests.csproj -c Release --no-build --results-directory <scratchDir>/TestResults/Cli
   dotnet test --project tests/ChonkyBird.WinRack.Architecture.Tests/ChonkyBird.WinRack.Architecture.Tests.csproj -c Release --no-build --results-directory <scratchDir>/TestResults/Architecture
   ```
   When `ChonkyBird.WinRack.Cli` changes, append `-- --coverage --coverage-output-format cobertura --coverage-output <scratchDir>/cli-coverage.cobertura.xml` to the `Cli.Tests` fallback command and verify `winrack` line coverage `>= 80%` (alongside `Core >= 80%`).

## 5. PR Creation & Three-Way Gate Verification
1. Verify zero machine-local paths/ports, secrets, or real emails in tracked files or commit metadata, and commit using English Conventional Commits (`<type>(<scope>): <imperative summary>`).
2. Push the short-lived branch and open a PR targeting `main` with `gh pr create --base main --head <branch> --title "<conventional title>" --body-file <scratch-body-file>` (write multi-line PR descriptions to a scratch file outside the workspace to avoid PowerShell quoting/backtick issues; under repository settings, `PR_TITLE` and `PR_BODY` become the final Squash commit message on `main`).
3. After pushing (especially follow-up fix commits), first verify with `gh pr checks <pr>` that the new head commit's check run is attached (`pending`/`in_progress`), then watch via `gh pr checks <pr> --watch --interval 15` (`NotificationTimeoutSeconds: 1200`, since CodeRabbit typically takes 9–16 minutes per push) and verify `git branch --show-current` before editing if the workspace changed during a wait:
   - `Build & Test (Windows x64)`: strict `TreatWarningsAsErrors=true`, `resources.pri`, 4 MTP test suites, Core coverage `>= 80%`.
   - `SonarQube Cloud Analysis` & `SonarCloud Code Analysis`: required on same-repo PRs; **always** query `https://sonarcloud.io/api/issues/search?componentKeys=liusxml_winrack&pullRequest=<pr>&resolved=false` (even when Quality Gate is `OK`, to catch `INFO`-level Roslyn `IDE*` smells) and confirm `0` open issues. When the PR adds coverable lines, also confirm `new_coverage >= 80%`; when a PR has no new coverable lines (e.g., docs/skill-only changes), record that `new_coverage` is absent rather than failing the gate.
   - `CodeRabbit` (aim for **1–2 push rounds max**): if `CodeRabbit` reports `skipping` / `skipped`, first inspect the check-run output / bot comment (`gh api repos/liusxml/winrack/commits/<sha>/check-runs`) to check the skip reason:
     - When skipped because manual review is required (for example Free OSS `< 10` stars), trigger a review once for the active push via `gh pr comment <pr> --body "@coderabbitai review"` (or `@coderabbitai full review` for a full re-scan) rather than patching the bot's checkbox comment, confirm the check transitions out of `skipped`, and wait for completion.
     - When skipped specifically because the diff has no reviewable files (e.g., only binary/SVG or path-filtered assets), record the skip reason and treat the CodeRabbit check as satisfied rather than waiting for a manual trigger that cannot clear the skip.
     - Once reviewed, inspect **both** review summary bodies (`gh api repos/liusxml/winrack/pulls/<pr>/reviews`) and inline GraphQL `reviewThreads` (`id`, `isResolved`, `isOutdated`, `path`, `line`, `comments`), because CodeRabbit frequently places actionable/architecture findings only in the review summary body. Fix all valid **Major** findings, real concurrency/security/correctness bugs, and convention-aligned nitpicks in one batched pass; thoughtfully evaluate and skip extreme/low-probability Minor architecture hypotheticals that would introduce disproportionate parser/complexity risk.
   - **Resolve review threads**: CodeRabbit does not always auto-resolve outdated addressed threads; when posting a closing technical rationale on a skipped Minor thread before calling `resolveReviewThread`, omit `@coderabbitai` mentions so it does not trigger an extra ~12-minute re-review cycle. Verify `gh pr view <pr> --json mergeStateStatus,mergeable` reports `CLEAN` / `MERGEABLE` before merging.
   - **External fork PR policy**: External fork PRs skip the OIDC `sonarqube` job and are exempt from the pre-merge SonarQube gate; once `Build & Test (Windows x64)` and review pass, a repository admin merges via the ruleset's PR-only bypass, and post-merge `main` CI runs full SonarQube analysis.

## 6. Squash Merge & Branch Cleanup
Require explicit user approval before Squash-merging a PR by default — unless the user has explicitly granted standing autonomous approval for consecutive slice/task execution in the active session. In either case, only merge after all required checks are green, all review threads are resolved, and `gh pr view <pr> --json mergeStateStatus,mergeable` reports `CLEAN` / `MERGEABLE`:
1. Squash-merge and delete the remote branch:
   ```powershell
   gh pr merge <pr> --squash --delete-branch --subject "<type>(<scope>): <imperative summary> (#<pr>)"
   ```
2. Verify whether `gh pr merge --squash --delete-branch` already checked out `main`, fast-forwarded it, and deleted the local branch; if not, sync manually:
   ```powershell
   if ((git branch --show-current) -ne 'main') { git checkout main }
   git pull --ff-only origin main
   git fetch --prune origin
   if (git branch --list <branch>) { git branch -D <branch> }
   ```
3. Confirm clean `git status --short` on `main` and verify the post-merge `main` CI run triggered (`gh run list --branch main --limit 2`).

## 7. GitHub Actions CI Editing Checklist
Whenever modifying `.github/workflows/*.yml`:
- Confirm pure LF line endings (`CRLF=0`), zero tabs (`Tabs=0`), and zero trailing whitespace after PowerShell line-continuation backticks (`` ` ``).
- Use verified Node 24 official actions; pin every third-party action to its full 40-character commit SHA (`githubactions:S7637`).
- Pass `${{ ... }}` values into step `env:` rather than interpolating expressions directly inside `run:` scripts.
- For lockfile-free CPM, cache `~/.nuget/packages` via `actions/cache` instead of `setup-dotnet`'s `cache: true`.
- Keep `sonarqube` isolated from `build-and-test`, guarded against external fork PRs, with `export-env: false`, explicit `/d:sonar.token="$env:SONAR_TOKEN"` on `begin` and `end`, `/d:sonar.scanner.skipJreProvisioning=true`, and `/d:sonar.exclusions=".agents/**,TestResults/**"`.
