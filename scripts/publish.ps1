[CmdletBinding()]
param(
    [Parameter()]
    [string]$Version = '1.0.0',

    [Parameter()]
    [ValidateSet('win-x64', 'win-arm64')]
    [string]$Runtime = 'win-x64',

    [Parameter()]
    [string]$OutputRoot = 'artifacts/publish',

    [Parameter()]
    [switch]$SkipInstaller,

    [Parameter()]
    [switch]$SkipSmokeTest,

    [Parameter()]
    [string]$IsccPath = ''
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = 'true'

if ($Version -notmatch '^(\d+)\.(\d+)\.(\d+)(?:-[0-9A-Za-z.-]+)?$') {
    throw "Invalid SemVer '$Version'. Expected format like 1.0.0 or 1.0.0-rc.1."
}
$numericVersion = "$($Matches[1]).$($Matches[2]).$($Matches[3]).0"

$repoRoot = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$resolvedOutputRoot = if ([System.IO.Path]::IsPathRooted($OutputRoot)) {
    [System.IO.Path]::GetFullPath($OutputRoot)
} else {
    [System.IO.Path]::GetFullPath((Join-Path $repoRoot $OutputRoot))
}

$runtimeRoot = Join-Path $resolvedOutputRoot $Runtime
$appPublishDir = Join-Path $runtimeRoot 'app'
$cliPublishDir = Join-Path $runtimeRoot 'cli'
$stageDir = Join-Path $runtimeRoot 'stage'
$packagesDir = Join-Path $resolvedOutputRoot 'packages'

$platform = if ($Runtime -eq 'win-x64') { 'x64' } else { 'ARM64' }
$archAllowed = if ($Runtime -eq 'win-x64') { 'x64compatible' } else { 'arm64' }

$appProject = Join-Path $repoRoot 'src/ChonkyBird.WinRack.App/ChonkyBird.WinRack.App.csproj'
$cliProject = Join-Path $repoRoot 'src/ChonkyBird.WinRack.Cli/ChonkyBird.WinRack.Cli.csproj'
$issScript = Join-Path $repoRoot 'packaging/WinRack.iss'

foreach ($dir in @($appPublishDir, $cliPublishDir, $stageDir)) {
    if (Test-Path $dir) {
        Remove-Item $dir -Recurse -Force
    }
    New-Item -ItemType Directory -Force -Path $dir | Out-Null
}
New-Item -ItemType Directory -Force -Path $packagesDir | Out-Null

Write-Host "Publishing WinRack.App ($Runtime / $platform, Version=$Version)..."
dotnet publish $appProject `
    -c Release `
    -r $Runtime `
    -p:Platform=$platform `
    --self-contained true `
    -p:Version=$Version `
    -p:FileVersion=$numericVersion `
    -p:AssemblyVersion=$numericVersion `
    -m:1 `
    -nr:false `
    -o $appPublishDir

Write-Host "Publishing winrack CLI ($Runtime / ReadyToRun shared runtime)..."
dotnet publish $cliProject `
    -c Release `
    -r $Runtime `
    --self-contained false `
    -p:PublishReadyToRun=true `
    -p:Version=$Version `
    -p:FileVersion=$numericVersion `
    -p:AssemblyVersion=$numericVersion `
    -m:1 `
    -nr:false `
    -o $cliPublishDir

# Verify App publish artifacts & pruning targets
$requiredAppFiles = @(
    'WinRack.App.exe',
    'WinRack.App.runtimeconfig.json',
    'resources.pri',
    'App.xbf',
    'Views/Windows/MainWindow.xbf',
    'hostfxr.dll',
    'coreclr.dll',
    'Assets/SKILL.md',
    'Assets/WinRack.ico'
)
foreach ($rel in $requiredAppFiles) {
    $full = Join-Path $appPublishDir $rel
    if (-not (Test-Path $full)) {
        throw "Missing expected App publish artifact: $full"
    }
}
if (Test-Path (Join-Path $appPublishDir 'WinRack.App.pri')) {
    throw "Unexpected WinRack.App.pri found alongside resources.pri."
}

$forbiddenDiag = Get-ChildItem -Path $appPublishDir -Recurse -File | Where-Object {
    $_.Name -match '^(createdump\.exe|mscordaccore.*\.dll|mscordbi\.dll|clretwrc\.dll|dbgshim\.dll|Microsoft\.DiaSymReader\.Native\..*\.dll)$' -or
    $_.Extension -ieq '.pdb'
}
if ($forbiddenDiag) {
    $names = ($forbiddenDiag | Select-Object -ExpandProperty Name) -join ', '
    throw "Diagnostic/PDB binaries were not pruned cleanly: $names"
}

$allowedLocales = @('en-US', 'zh-CN', 'zh-TW')
$resourceSubDirs = @(Get-ChildItem -Path $appPublishDir -Directory | Where-Object {
    Get-ChildItem -LiteralPath $_.FullName -File -Recurse -ErrorAction SilentlyContinue |
        Where-Object { $_.Name -like '*.mui' -or $_.Name -like '*.resources.dll' } |
        Select-Object -First 1
})
if ($resourceSubDirs.Count -ne $allowedLocales.Count) {
    $foundNames = ($resourceSubDirs | Select-Object -ExpandProperty Name) -join ', '
    throw "Expected $($allowedLocales.Count) trilingual resource directories after pruning, found $($resourceSubDirs.Count): [$foundNames]"
}
foreach ($locDir in $resourceSubDirs) {
    if ($allowedLocales -inotcontains $locDir.Name) {
        throw "Unexpected unpruned WinUI/satellite locale directory: $($locDir.Name)"
    }
}
foreach ($reqLocale in $allowedLocales) {
    if (-not (Test-Path (Join-Path $appPublishDir $reqLocale))) {
        throw "Expected trilingual locale directory missing after publish pruning: $reqLocale"
    }
}

# Verify CLI shared-runtime publish & zero runtime duplication
foreach ($rel in @('winrack.exe', 'winrack.dll', 'winrack.runtimeconfig.json')) {
    $full = Join-Path $cliPublishDir $rel
    if (-not (Test-Path $full)) {
        throw "Missing expected CLI publish artifact: $full"
    }
}
foreach ($forbiddenRuntime in @('hostfxr.dll', 'coreclr.dll')) {
    if (Test-Path (Join-Path $cliPublishDir $forbiddenRuntime)) {
        throw "CLI framework-dependent publish unexpectedly emitted $forbiddenRuntime."
    }
}
$appDllNames = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)
Get-ChildItem -Path $appPublishDir -Filter '*.dll' -File | ForEach-Object { [void]$appDllNames.Add($_.Name) }
$unsharedCliDlls = Get-ChildItem -Path $cliPublishDir -Filter '*.dll' -File | Where-Object {
    $_.Name -ine 'winrack.dll' -and -not $appDllNames.Contains($_.Name)
}
if ($unsharedCliDlls) {
    $extra = ($unsharedCliDlls | Select-Object -ExpandProperty Name) -join ', '
    throw "CLI publish produced managed DLL(s) not present in App shared runtime: $extra"
}

# Merge App + CLI shared runtime cleanly into $stageDir
Copy-Item -Path (Join-Path $appPublishDir '*') -Destination $stageDir -Recurse -Force
foreach ($cliFile in @('winrack.exe', 'winrack.dll', 'winrack.runtimeconfig.json')) {
    Copy-Item -Path (Join-Path $cliPublishDir $cliFile) -Destination (Join-Path $stageDir $cliFile) -Force
}

# Verify winrack.deps.json is absent from stage and bind winrack.runtimeconfig.json to App's non-empty includedFrameworks
$stageCliDeps = Join-Path $stageDir 'winrack.deps.json'
if (Test-Path $stageCliDeps) {
    throw "Unexpected framework-dependent deps file in stage directory: $stageCliDeps"
}
$appRc = Get-Content -Path (Join-Path $stageDir 'WinRack.App.runtimeconfig.json') -Raw | ConvertFrom-Json
$includedFrameworks = @($appRc.runtimeOptions.includedFrameworks | Where-Object { $null -ne $_ })
if ($includedFrameworks.Count -eq 0) {
    throw 'WinRack.App.runtimeconfig.json did not contain any includedFrameworks entries.'
}
$cliRcPath = Join-Path $stageDir 'winrack.runtimeconfig.json'
$cliRc = Get-Content -Path $cliRcPath -Raw | ConvertFrom-Json
if ($null -ne $cliRc.runtimeOptions.PSObject.Properties['framework']) {
    $cliRc.runtimeOptions.PSObject.Properties.Remove('framework')
}
$cliRc.runtimeOptions | Add-Member -NotePropertyName 'includedFrameworks' -NotePropertyValue $includedFrameworks -Force
$utf8NoBom = [System.Text.UTF8Encoding]::new($false)
[System.IO.File]::WriteAllText($cliRcPath, ($cliRc | ConvertTo-Json -Depth 10), $utf8NoBom)

$hostfxrFiles = @(Get-ChildItem -Path $stageDir -Recurse -Filter 'hostfxr.dll' -File)
if ($hostfxrFiles.Count -ne 1) {
    throw "Expected exactly 1 hostfxr.dll in merged stage directory, found $($hostfxrFiles.Count)."
}
Write-Host "Merged stage verified: single hostfxr.dll at $($hostfxrFiles[0].FullName)."

# Isolated zero-global-.NET shared-runtime smoke test when host architecture matches target runtime
$hostArch = [System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString().ToLowerInvariant()
$canExecuteTarget = (($Runtime -eq 'win-x64') -and ($hostArch -eq 'x64')) -or (($Runtime -eq 'win-arm64') -and ($hostArch -eq 'arm64'))
if (-not $SkipSmokeTest -and $canExecuteTarget) {
    $smokeHome = Join-Path ([System.IO.Path]::GetTempPath()) ("winrack-smoke-" + [Guid]::NewGuid().ToString('N'))
    $stdoutFile = Join-Path $smokeHome 'stdout.txt'
    $stderrFile = Join-Path $smokeHome 'stderr.txt'
    $sumOutFile = Join-Path $smokeHome 'sum-stdout.txt'
    $sumErrFile = Join-Path $smokeHome 'sum-stderr.txt'
    New-Item -ItemType Directory -Force -Path $smokeHome | Out-Null
    try {
        $isolatedEnv = @{
            DOTNET_ROOT               = 'C:\winrack-no-global-dotnet'
            DOTNET_MULTILEVEL_LOOKUP  = '0'
            PATH                      = "$env:SystemRoot\System32"
            WINRACK_ALLOW_CUSTOM_HOME = '1'
            WINRACK_HOME              = $smokeHome
        }
        $stageCliExe = Join-Path $stageDir 'winrack.exe'

        $pEnv = Start-Process -FilePath $stageCliExe -ArgumentList 'env-check', '--json' -NoNewWindow -Wait -PassThru `
            -RedirectStandardOutput $stdoutFile -RedirectStandardError $stderrFile -Environment $isolatedEnv
        if ($pEnv.ExitCode -ne 0) {
            $errText = if (Test-Path $stderrFile) { Get-Content $stderrFile -Raw } else { '' }
            throw "Shared-runtime smoke test (env-check --json) exited $($pEnv.ExitCode): $errText"
        }

        $sw = [System.Diagnostics.Stopwatch]::StartNew()
        $pSum = Start-Process -FilePath $stageCliExe -ArgumentList 'summary', '--json' -NoNewWindow -Wait -PassThru `
            -RedirectStandardOutput $sumOutFile -RedirectStandardError $sumErrFile -Environment $isolatedEnv
        $sw.Stop()
        if ($pSum.ExitCode -ne 0) {
            $errText = if (Test-Path $sumErrFile) { Get-Content $sumErrFile -Raw } else { '' }
            throw "Shared-runtime smoke test (summary --json) exited $($pSum.ExitCode): $errText"
        }

        $sumBytes = [System.IO.File]::ReadAllBytes($sumOutFile)
        if ($sumBytes.Length -ge 3 -and $sumBytes[0] -eq 0xEF -and $sumBytes[1] -eq 0xBB -and $sumBytes[2] -eq 0xBF) {
            throw "winrack.exe summary --json emitted forbidden UTF-8 BOM."
        }
        $sumJson = $utf8NoBom.GetString($sumBytes) | ConvertFrom-Json
        if (-not $sumJson.ok -or $sumJson.command -ne 'summary') {
            throw "winrack.exe summary --json returned unexpected envelope."
        }

        $peakMb = 'N/A'
        try {
            if ($pSum.PeakWorkingSet64 -gt 0) {
                $peakMb = [math]::Round($pSum.PeakWorkingSet64 / 1MB, 2)
            }
        } catch {
            $peakMb = 'N/A'
        }
        Write-Host ("Shared-runtime smoke test passed (summary --json: {0} ms, peak WS: {1} MB)." -f [math]::Round($sw.Elapsed.TotalMilliseconds, 1), $peakMb)
    }
    finally {
        Remove-Item $smokeHome -Recurse -Force -ErrorAction SilentlyContinue
    }
}
elseif (-not $SkipSmokeTest) {
    Write-Host "Skipping native CLI smoke test on cross-architecture host ($hostArch host -> $Runtime target)."
}

# Create portable .zip package
$zipName = "WinRack-$Version-$Runtime.zip"
$zipPath = Join-Path $packagesDir $zipName
if (Test-Path $zipPath) {
    Remove-Item $zipPath -Force
}
Add-Type -AssemblyName System.IO.Compression.FileSystem
[System.IO.Compression.ZipFile]::CreateFromDirectory($stageDir, $zipPath, [System.IO.Compression.CompressionLevel]::Optimal, $false)
Write-Host "Created portable archive: $zipPath"

# Create Inno Setup installer unless skipped
$installerPath = $null
if (-not $SkipInstaller) {
    $resolvedIscc = $IsccPath
    if ([string]::IsNullOrWhiteSpace($resolvedIscc)) {
        $cmdIscc = Get-Command iscc -ErrorAction SilentlyContinue
        if ($cmdIscc) {
            $resolvedIscc = $cmdIscc.Source
        }
    }
    if ([string]::IsNullOrWhiteSpace($resolvedIscc) -or -not (Test-Path $resolvedIscc)) {
        $candidates = @(
            "${env:ProgramFiles(x86)}\Inno Setup 7\ISCC.exe",
            "${env:ProgramFiles}\Inno Setup 7\ISCC.exe",
            "${env:LOCALAPPDATA}\Programs\Inno Setup 7\ISCC.exe"
        )
        $resolvedIscc = $candidates | Where-Object { Test-Path $_ } | Select-Object -First 1
    }
    if ([string]::IsNullOrWhiteSpace($resolvedIscc) -or -not (Test-Path $resolvedIscc)) {
        throw "Inno Setup compiler (ISCC.exe) not found. Install Inno Setup 7.1.1 or pass -SkipInstaller / -IsccPath."
    }

    $setupBase = "WinRack-$Version-$Runtime-Setup"
    $installerPath = Join-Path $packagesDir "$setupBase.exe"
    if (Test-Path $installerPath) {
        Remove-Item $installerPath -Force
    }

    Write-Host "Compiling Inno Setup installer ($resolvedIscc)..."
    & $resolvedIscc `
        "/DAppVersion=$Version" `
        "/DAppNumericVersion=$numericVersion" `
        "/DStageDir=$stageDir" `
        "/DOutputDir=$packagesDir" `
        "/DOutputBaseFilename=$setupBase" `
        "/DArchAllowed=$archAllowed" `
        $issScript

    if (-not (Test-Path $installerPath)) {
        throw "Expected installer was not produced: $installerPath"
    }
    Write-Host "Created setup executable: $installerPath"
}

Write-Host 'Package SHA-256 Checksums:'
foreach ($pkg in @($zipPath, $installerPath) | Where-Object { $_ -and (Test-Path $_) }) {
    $hash = (Get-FileHash -Path $pkg -Algorithm SHA256).Hash.ToLowerInvariant()
    Write-Host ("  {0}  {1}" -f $hash, (Split-Path $pkg -Leaf))
}
