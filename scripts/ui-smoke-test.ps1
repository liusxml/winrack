<#
.SYNOPSIS
    Read-only end-to-end WinUI 3 UI smoke test, terminology audit, and screenshot capture via winapp ui.
.DESCRIPTION
    Attaches to a running WinRack.App window (or Windows Sandbox target), walks all top-level
    pages, sub-tabs, read-only dialogs, Global Search, and Task Drawer without modifying user
    configuration, Scoop, vfox, $PROFILE, or Windows Registry. Writes structured results and PNG
    screenshots into TestResults/UiSmoke/latest by default.
.EXAMPLE
    pwsh -NoProfile -File scripts/ui-smoke-test.ps1
.EXAMPLE
    powershell -NoProfile -ExecutionPolicy Bypass -File scripts/ui-smoke-test.ps1 -Target local
.EXAMPLE
    pwsh -NoProfile -File scripts/ui-smoke-test.ps1 -Target sandbox -AppPid 1234 -AppScope sandbox
#>
[CmdletBinding()]
param(
    [Parameter()]
    [ValidateSet('local', 'sandbox')]
    [string]$Target = 'local',

    [Parameter()]
    [int]$AppPid = 0,

    [Parameter()]
    [ValidateSet('', 'local', 'sandbox')]
    [string]$AppScope = '',

    [Parameter()]
    [string]$OutputDirectory = 'TestResults/UiSmoke/latest',

    [Parameter()]
    [ValidateRange(100, 5000)]
    [int]$StepDelayMs = 600,

    [Parameter()]
    [switch]$SkipScreenshots,

    [Parameter()]
    [switch]$StrictAutomationIds
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if (Test-Path Variable:PSNativeCommandUseErrorActionPreference) {
    $PSNativeCommandUseErrorActionPreference = $false
}

$utf8NoBom = [System.Text.UTF8Encoding]::new($false)
try {
    [Console]::InputEncoding = $utf8NoBom
    [Console]::OutputEncoding = $utf8NoBom
} catch {
    # Non-console hosts (e.g. redirected IDE runners) may not allow mutating console encodings.
}
$OutputEncoding = $utf8NoBom

$repoRoot = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$resolvedOutputDir = if ([System.IO.Path]::IsPathRooted($OutputDirectory)) {
    [System.IO.Path]::GetFullPath($OutputDirectory)
} else {
    [System.IO.Path]::GetFullPath((Join-Path $repoRoot $OutputDirectory))
}

$scopeArgs = if ($Target -eq 'sandbox') { @('--on', 'sandbox') } else { @() }
$workflowId = [guid]::NewGuid().ToString('N')
$previousWorkflowId = $env:WINAPP_UI_WORKFLOW_ID
$env:WINAPP_UI_WORKFLOW_ID = $workflowId

$results = [System.Collections.Generic.List[object]]::new()
$screenshots = [System.Collections.Generic.List[string]]::new()
$forbiddenHits = [System.Collections.Generic.List[string]]::new()
$missingIdWarnings = [System.Collections.Generic.List[string]]::new()
$uiStarted = $false
$hwnd = ''
$detectedMode = 'Unknown'

# Encoded with ASCII Unicode escapes so the script parses identically under Windows PowerShell 5.1 and PowerShell 7+.
$forbiddenTerms = @(
    'LockDomain.Vfox',
    'CheckupEngine',
    'ChangeJournal',
    'TextFile',
    'HKCU/HKLM',
    'WM_SETTINGCHANGE',
    [regex]::Unescape('\u5173\u95ED\u4EFB\u52A1\u680F'),
    [regex]::Unescape('\u7EB3\u7BA1'),
    [regex]::Unescape('\u56DE\u6267'),
    [regex]::Unescape('\u4F5C\u4E1A\u5BF9\u8C61'),
    [regex]::Unescape('\u5E7F\u544A\u5FEB\u6377\u65B9\u5F0F'),
    [regex]::Unescape('Scoop \u8F6F\u4EF6\u5E93'),
    [regex]::Unescape('\u914D\u7F6E\u4E0E\u8FC1\u79FB'),
    [regex]::Unescape('\u8EDF\u9AD4\u5EAB'),
    [regex]::Unescape('\u8655\u7406\u5E8F'),
    [regex]::Unescape('\u7D0D\u7BA1'),
    [regex]::Unescape('\u56DE\u57F7'),
    [regex]::Unescape('\u4F5C\u696D\u7269\u4EF6'),
    [regex]::Unescape('\u8A2D\u5B9A\u8207\u79FB\u8F49'),
    'Terminal Productivity Kit',
    'Install Missing (',
    [regex]::Unescape('\u57FA\u7840\u7EC8\u7AEF\u5DE5\u5177'),
    [regex]::Unescape('\u7EC8\u7AEF\u6548\u7387\u5957\u88C5'),
    [regex]::Unescape('\u5B89\u88C5\u7F3A\u5931\u9879'),
    [regex]::Unescape('\u5FEB\u6377\u542F\u52A8'),
    [regex]::Unescape('\u57FA\u790E\u7D42\u7AEF\u6A5F\u5DE5\u5177'),
    [regex]::Unescape('\u7D42\u7AEF\u6A5F\u5DE5\u5177\u7D44'),
    [regex]::Unescape('\u7D42\u7AEF\u6A5F\u6548\u7387\u5957\u88DD'),
    [regex]::Unescape('\u5B89\u88DD\u7F3A\u5C11\u9805')
)

$systemChromeNamesRegex = 'Minimize|Maximize|Close|System|Restore|' +
    [regex]::Unescape('\u6700\u5C0F\u5316|\u6700\u5927\u5316|\u5173\u95ED|\u95DC\u9589|\u8FD8\u539F|\u9084\u539F')

function Invoke-WinAppChecked {
    param([Parameter(Mandatory)][string[]]$Arguments)
    $global:LASTEXITCODE = $null
    $output = @(& winapp @Arguments 2>&1 | ForEach-Object { "$_" })
    $code = $global:LASTEXITCODE
    if ($null -eq $code -or $code -ne 0) {
        throw "winapp $($Arguments -join ' ') failed (exit $code). $($output -join [Environment]::NewLine)"
    }
    return $output
}

function Invoke-Ui {
    param(
        [Parameter(Mandatory)][string[]]$Arguments,
        [string]$Window = ''
    )
    $selector = if ($Window) { @('-w', $Window) } else { @('-a', "$AppPid") }
    return Invoke-WinAppChecked (@('ui') + $Arguments + $scopeArgs + $selector)
}

function Get-TreeElements {
    param($Nodes)
    foreach ($node in @($Nodes)) {
        if ($null -ne $node) {
            $node
            if ($node.PSObject.Properties['children'] -and $null -ne $node.children) {
                Get-TreeElements -Nodes $node.children
            }
        }
    }
}

function Get-PropString {
    param($Object, [Parameter(Mandatory)][string]$PropertyName)
    if ($null -ne $Object -and $Object.PSObject.Properties[$PropertyName] -and $null -ne $Object.$PropertyName) {
        return [string]$Object.$PropertyName
    }
    return ''
}

function Get-LiveUiElements {
    param(
        [Parameter(Mandatory)][string]$ContextLabel,
        [int]$Depth = 10
    )
    $raw = (Invoke-Ui -Arguments @('inspect', '--depth', "$Depth", '--json') -Window $hwnd) -join "`n"
    $inspection = $raw | ConvertFrom-Json
    $windowNodes = @($inspection.windows | ForEach-Object { $_.elements })
    $all = @(Get-TreeElements -Nodes $windowNodes)
    if ($all.Count -eq 0) {
        throw "Inspection returned no UIA elements on '$ContextLabel'."
    }
    return $all
}

function Test-ElementInTree {
    param(
        [Parameter(Mandatory)][object[]]$Elements,
        [Parameter(Mandatory)][string]$AutomationId
    )
    return (@($Elements | Where-Object {
        (Get-PropString -Object $_ -PropertyName 'automationId') -eq $AutomationId
    }).Count -gt 0)
}

function Audit-CurrentPage {
    param([Parameter(Mandatory)][string]$PageLabel)
    $all = @(Get-LiveUiElements -ContextLabel $PageLabel -Depth 10)

    foreach ($el in $all) {
        $elName = Get-PropString -Object $el -PropertyName 'name'
        $elValue = Get-PropString -Object $el -PropertyName 'value'
        $elType = Get-PropString -Object $el -PropertyName 'type'
        $textBlob = "$elName $elValue"
        foreach ($term in $forbiddenTerms) {
            if ($textBlob.Contains($term)) {
                $forbiddenHits.Add("[$PageLabel] '$term' in $elType '$elName'")
            }
        }
    }

    $missing = @($all | Where-Object {
        $t = Get-PropString -Object $_ -PropertyName 'type'
        $n = Get-PropString -Object $_ -PropertyName 'name'
        $a = Get-PropString -Object $_ -PropertyName 'automationId'
        ($t -match '^(Button|TextBox|ComboBox|CheckBox|ToggleSwitch|TabItem|Edit)$') -and
        ($n -notmatch $systemChromeNamesRegex) -and
        [string]::IsNullOrWhiteSpace($a)
    })

    if ($missing.Count -gt 0) {
        $sample = ($missing | Select-Object -First 6 | ForEach-Object {
            $mt = Get-PropString -Object $_ -PropertyName 'type'
            $mn = Get-PropString -Object $_ -PropertyName 'name'
            "$mt('$mn')"
        }) -join ', '
        $missingIdWarnings.Add("[$PageLabel] $($missing.Count) control(s) without AutomationId (e.g. $sample)")
    }

    return $all
}

function Save-UiScreenshot {
    param([Parameter(Mandatory)][string]$FileName)
    if ($SkipScreenshots) {
        return
    }
    $path = Join-Path $resolvedOutputDir $FileName
    if (Test-Path -LiteralPath $path) {
        Remove-Item -LiteralPath $path -Force
    }
    Invoke-Ui -Arguments @('screenshot', '--output', $path) -Window $hwnd | Out-Null
    if (-not (Test-Path -LiteralPath $path -PathType Leaf) -or (Get-Item -LiteralPath $path).Length -eq 0) {
        throw "Screenshot was not created or is empty: $path"
    }
    $screenshots.Add($path)
}

function Invoke-LocalizedTab {
    param([Parameter(Mandatory)][string[]]$Candidates)
    $decoded = @($Candidates | ForEach-Object { [regex]::Unescape($_) })
    $raw = (Invoke-Ui -Arguments @('inspect', '--depth', '8', '--json') -Window $hwnd) -join "`n"
    $tree = $raw | ConvertFrom-Json
    $windowNodes = @($tree.windows | ForEach-Object { $_.elements })
    $all = @(Get-TreeElements -Nodes $windowNodes)

    $match = $all | Where-Object {
        $n = Get-PropString -Object $_ -PropertyName 'name'
        $t = Get-PropString -Object $_ -PropertyName 'type'
        ($t -match 'ListItem|TabItem|SelectorBarItem|Button') -and ($decoded -contains $n)
    } | Select-Object -First 1

    if ($null -eq $match) {
        $match = $all | Where-Object {
            $n = Get-PropString -Object $_ -PropertyName 'name'
            $decoded -contains $n
        } | Select-Object -First 1
    }

    if ($null -eq $match) {
        throw "Could not find tab matching any of: $($decoded -join ' | ')"
    }

    $sel = Get-PropString -Object $match -PropertyName 'slug'
    if ([string]::IsNullOrWhiteSpace($sel)) {
        $sel = Get-PropString -Object $match -PropertyName 'automationId'
    }
    if ([string]::IsNullOrWhiteSpace($sel)) {
        $sel = Get-PropString -Object $match -PropertyName 'name'
    }

    Invoke-Ui -Arguments @('invoke', $sel) -Window $hwnd | Out-Null
    Start-Sleep -Milliseconds $StepDelayMs
}

function Find-ContentDialogCloseButton {
    $closeNames = @('Close', [regex]::Unescape('\u5173\u95ED'), [regex]::Unescape('\u95DC\u9589'))
    $windowCaptionIds = @('Close', 'Minimize', 'Maximize', 'Restore')

    $raw = (Invoke-Ui -Arguments @('inspect', '--depth', '12', '--json') -Window $hwnd) -join "`n"
    $tree = $raw | ConvertFrom-Json
    $windowNodes = @($tree.windows | ForEach-Object { $_.elements })
    $all = @(Get-TreeElements -Nodes $windowNodes)

    $closeBtn = @($all | Where-Object {
        $t = Get-PropString -Object $_ -PropertyName 'type'
        $a = Get-PropString -Object $_ -PropertyName 'automationId'
        ($t -eq 'Button') -and ($a -eq 'CloseButton')
    }) | Select-Object -Last 1

    if ($null -eq $closeBtn) {
        $closeBtn = @($all | Where-Object {
            $t = Get-PropString -Object $_ -PropertyName 'type'
            $a = Get-PropString -Object $_ -PropertyName 'automationId'
            $n = Get-PropString -Object $_ -PropertyName 'name'
            ($t -eq 'Button') -and ($windowCaptionIds -notcontains $a) -and ($closeNames -contains $n)
        }) | Select-Object -Last 1
    }

    return $closeBtn
}

function Wait-ContentDialogOpen {
    param(
        [string]$ReadySelector = '',
        [int]$TimeoutMs = 4000
    )
    if (-not [string]::IsNullOrWhiteSpace($ReadySelector)) {
        Invoke-Ui -Arguments @('wait-for', $ReadySelector, '-t', "$TimeoutMs") -Window $hwnd | Out-Null
        return
    }

    $deadline = [System.DateTime]::UtcNow.AddMilliseconds($TimeoutMs)
    while ([System.DateTime]::UtcNow -lt $deadline) {
        $btn = Find-ContentDialogCloseButton
        if ($null -ne $btn) {
            return
        }
        Start-Sleep -Milliseconds 200
    }

    throw "Expected ContentDialog did not open within ${TimeoutMs}ms."
}

function Dismiss-ContentDialog {
    $closeBtn = Find-ContentDialogCloseButton
    if ($null -eq $closeBtn) {
        throw 'Could not locate ContentDialog CloseButton in UIA tree to dismiss modal.'
    }

    $sel = Get-PropString -Object $closeBtn -PropertyName 'slug'
    if ([string]::IsNullOrWhiteSpace($sel)) {
        $sel = Get-PropString -Object $closeBtn -PropertyName 'automationId'
    }
    if ([string]::IsNullOrWhiteSpace($sel)) {
        $sel = Get-PropString -Object $closeBtn -PropertyName 'name'
    }

    Invoke-Ui -Arguments @('invoke', $sel) -Window $hwnd | Out-Null
    Start-Sleep -Milliseconds 400
}

function Invoke-DialogAuditAndCapture {
    param(
        [Parameter(Mandatory)][string]$PageLabel,
        [Parameter(Mandatory)][string]$FileName,
        [string]$ReadySelector = ''
    )
    Wait-ContentDialogOpen -ReadySelector $ReadySelector -TimeoutMs 4000
    $bodyFailed = $false
    try {
        Start-Sleep -Milliseconds 300
        Audit-CurrentPage -PageLabel $PageLabel | Out-Null
        Save-UiScreenshot -FileName $FileName
    } catch {
        $bodyFailed = $true
        throw
    } finally {
        if ($bodyFailed) {
            try {
                Dismiss-ContentDialog
            } catch {
                Write-Host "   [WARN] Cleanup dialog dismissal failed: $_" -ForegroundColor Yellow
            }
        } else {
            Dismiss-ContentDialog
        }
    }
}

function Test-ElementExists {
    param(
        [Parameter(Mandatory)][string]$Selector,
        [int]$Depth = 12
    )
    $elements = @(Get-LiveUiElements -ContextLabel "Probe:$Selector" -Depth $Depth)
    return Test-ElementInTree -Elements $elements -AutomationId $Selector
}

function Test-UiStep {
    param(
        [Parameter(Mandatory)][string]$Name,
        [Parameter(Mandatory)][scriptblock]$Action
    )
    Write-Host ">> $Name"
    try {
        & $Action
        $results.Add([ordered]@{ name = $Name; status = 'PASS' })
        Write-Host '   [PASS]' -ForegroundColor Green
    } catch {
        $detail = "$_"
        $results.Add([ordered]@{ name = $Name; status = 'FAIL'; detail = $detail })
        Write-Host "   [FAIL] $detail" -ForegroundColor Red
    }
}

try {
    if ($null -eq (Get-Command 'winapp' -ErrorAction SilentlyContinue)) {
        throw 'winapp CLI not found on PATH. Install Windows App CLI (winapp 0.7+) before running UI smoke tests.'
    }

    New-Item -ItemType Directory -Force -Path $resolvedOutputDir | Out-Null

    if ($AppPid -lt 0) {
        throw 'AppPid must be a positive integer (or 0 to auto-discover local WinRack.App).'
    }

    $popupTitles = @(
        'PopupHost',
        [regex]::Unescape('\u4E3B\u673A\u5F39\u51FA\u7A97\u53E3'),
        [regex]::Unescape('\u4E3B\u6A5F\u5F48\u51FA\u8996\u7A97')
    )

    if ($AppPid -gt 0) {
        if (-not [string]::IsNullOrWhiteSpace($AppScope) -and $AppScope -ne $Target) {
            throw "AppScope '$AppScope' does not match Target '$Target'."
        }
    } elseif ($Target -eq 'local') {
        $proc = Get-Process -Name 'WinRack.App' -ErrorAction SilentlyContinue | Select-Object -First 1
        if ($null -eq $proc) {
            throw 'No running WinRack.App process found. Launch WinRack.App from Rider first, then rerun this configuration.'
        }
        $AppPid = [int]$proc.Id
    } else {
        $allSandboxWindowsRaw = (Invoke-WinAppChecked (@('ui', 'list-windows', '--json') + $scopeArgs)) -join "`n"
        $sandboxWindows = if ([string]::IsNullOrWhiteSpace($allSandboxWindowsRaw)) { @() } else { @($allSandboxWindowsRaw | ConvertFrom-Json) }
        $sandboxMatch = $sandboxWindows | Where-Object {
            $wHwnd = Get-PropString -Object $_ -PropertyName 'hwnd'
            $wTitle = Get-PropString -Object $_ -PropertyName 'title'
            $wClass = Get-PropString -Object $_ -PropertyName 'className'
            ($wHwnd -and $wHwnd -ne '0') -and
            ($wTitle -match 'WinRack') -and
            ($popupTitles -notcontains $wTitle) -and
            ($wClass -notmatch 'Popup')
        } | Select-Object -First 1
        if ($null -eq $sandboxMatch) {
            throw 'No WinRack window found in Windows Sandbox. Launch WinRack in Sandbox or pass -AppPid and -AppScope sandbox.'
        }
        $AppPid = [int]$sandboxMatch.processId
    }

    $uiStarted = $true
    $windowsRaw = (Invoke-Ui -Arguments @('list-windows', '--json')) -join "`n"
    $windows = if ([string]::IsNullOrWhiteSpace($windowsRaw)) { @() } else { @($windowsRaw | ConvertFrom-Json) }
    $candidates = @($windows | Where-Object {
        $wHwnd = Get-PropString -Object $_ -PropertyName 'hwnd'
        $wTitle = Get-PropString -Object $_ -PropertyName 'title'
        $wClass = Get-PropString -Object $_ -PropertyName 'className'
        ($wHwnd -and $wHwnd -ne '0') -and
        ($popupTitles -notcontains $wTitle) -and
        ($wClass -notmatch 'Popup')
    })

    $main = $candidates | Where-Object {
        (Get-PropString -Object $_ -PropertyName 'title') -match 'WinRack'
    } | Select-Object -First 1

    if ($null -eq $main) {
        $main = $candidates | Sort-Object -Property {
            $w = if ($_.PSObject.Properties['width'] -and $null -ne $_.width) { [int]$_.width } else { 0 }
            $h = if ($_.PSObject.Properties['height'] -and $null -ne $_.height) { [int]$_.height } else { 0 }
            $w * $h
        } -Descending | Select-Object -First 1
    }

    if ($null -eq $main) {
        throw "No visible main window found for WinRack.App (PID $AppPid, Target=$Target). Ensure the window is visible and not minimized."
    }

    $hwnd = [string]$main.hwnd
    Write-Host "Attached to WinRack.App (PID=$AppPid, HWND=$hwnd, Target=$Target, Title='$($main.title)')"

    if (Test-ElementExists -Selector 'NavOverviewItem') {
        $detectedMode = 'Workbench'

        Test-UiStep '01 Overview cockpit page' {
            Invoke-Ui -Arguments @('invoke', 'NavOverviewItem') -Window $hwnd | Out-Null
            Start-Sleep -Milliseconds 500
            Invoke-Ui -Arguments @('wait-for', 'OverviewRefreshButton', '-p', 'IsEnabled', '--value', 'True', '-t', '10000') -Window $hwnd | Out-Null
            Start-Sleep -Milliseconds $StepDelayMs
            $overviewElements = @(Audit-CurrentPage -PageLabel 'Overview')
            foreach ($expectedId in @('OverviewSyncBucketsButton', 'OverviewKpiAppsButton', 'OverviewTerminalManageButton')) {
                if (-not (Test-ElementInTree -Elements $overviewElements -AutomationId $expectedId)) {
                    throw "Expected Overview control '$expectedId' not found in live UIA tree."
                }
            }
            Save-UiScreenshot -FileName '01-overview.png'
        }

        Test-UiStep '02 Apps - Installed / Explore / Buckets / Maintenance' {
            Invoke-Ui -Arguments @('invoke', 'NavAppsItem') -Window $hwnd | Out-Null
            Invoke-Ui -Arguments @('wait-for', 'AppsInstalledSearchBox', '-t', '6000') -Window $hwnd | Out-Null
            Start-Sleep -Milliseconds $StepDelayMs

            Invoke-LocalizedTab -Candidates @('Installed', '\u5DF2\u5B89\u88C5', '\u5DF2\u5B89\u88DD')
            Audit-CurrentPage -PageLabel 'Apps.Installed' | Out-Null
            Save-UiScreenshot -FileName '02-apps-installed.png'

            Invoke-LocalizedTab -Candidates @('Explore', '\u63A2\u7D22\u5B89\u88C5', '\u63A2\u7D22\u5B89\u88DD')
            Audit-CurrentPage -PageLabel 'Apps.Explore' | Out-Null
            Save-UiScreenshot -FileName '03-apps-explore.png'

            Invoke-LocalizedTab -Candidates @('Buckets', '\u8F6F\u4EF6\u6E90', '\u8EDF\u9AD4\u4F86\u6E90')
            Audit-CurrentPage -PageLabel 'Apps.Buckets' | Out-Null
            Save-UiScreenshot -FileName '04-apps-buckets.png'

            Invoke-LocalizedTab -Candidates @('Maintenance & checkup', 'Maintenance & Checkup', '\u7EF4\u62A4\u4E0E\u4F53\u68C0', '\u7DAD\u8B77\u8207\u5065\u6AA2')
            Start-Sleep -Milliseconds $StepDelayMs
            Audit-CurrentPage -PageLabel 'Apps.Maintenance' | Out-Null
            Save-UiScreenshot -FileName '05-apps-maintenance.png'
        }

        Test-UiStep '03 SDKs - Workbench / Diagnostics / Settings & vfox Shell Hooks' {
            Invoke-Ui -Arguments @('invoke', 'NavSdksItem') -Window $hwnd | Out-Null
            Invoke-Ui -Arguments @('wait-for', 'WorkbenchSearchBox', '-t', '6000') -Window $hwnd | Out-Null
            Start-Sleep -Milliseconds $StepDelayMs

            Invoke-LocalizedTab -Candidates @('SDK workbench', 'SDK Workbench', 'SDK \u5DE5\u4F5C\u53F0')
            Audit-CurrentPage -PageLabel 'Sdks.Workbench' | Out-Null
            Save-UiScreenshot -FileName '06-sdks-workbench.png'

            Invoke-LocalizedTab -Candidates @('Diagnostics & PATH conflicts', 'Diagnostics & PATH Conflicts', '\u8BCA\u65AD\u4E0E PATH \u51B2\u7A81', '\u8A3A\u65B7\u8207 PATH \u885D\u7A81')
            Audit-CurrentPage -PageLabel 'Sdks.Diagnostics' | Out-Null
            Save-UiScreenshot -FileName '07-sdks-diagnostics.png'

            Invoke-LocalizedTab -Candidates @('Settings & shell hooks', 'Settings & Shell Hooks', '\u914D\u7F6E\u4E0E Shell \u7247\u6BB5', '\u8A2D\u5B9A\u8207 Shell \u7247\u6BB5')
            $sdksSettingsElements = @(Audit-CurrentPage -PageLabel 'Sdks.Settings')
            if (-not (Test-ElementInTree -Elements $sdksSettingsElements -AutomationId 'SdksProfileCopyButton')) {
                throw "Expected migrated vfox shell hook button 'SdksProfileCopyButton' not found on SDKs Settings tab."
            }
            Save-UiScreenshot -FileName '08-sdks-settings.png'
        }

        Test-UiStep '04 Quick Launch (Win+R) page' {
            Invoke-Ui -Arguments @('invoke', 'NavRunItem') -Window $hwnd | Out-Null
            Start-Sleep -Milliseconds $StepDelayMs
            Audit-CurrentPage -PageLabel 'Run' | Out-Null
            Save-UiScreenshot -FileName '09-run.png'
        }

        Test-UiStep '05 Terminal Tools page + Recommended settings.json modal' {
            Invoke-Ui -Arguments @('invoke', 'NavTerminalItem') -Window $hwnd | Out-Null
            Invoke-Ui -Arguments @('wait-for', 'TerminalRefreshButton', '-p', 'IsEnabled', '--value', 'True', '-t', '10000') -Window $hwnd | Out-Null
            Start-Sleep -Milliseconds $StepDelayMs
            Audit-CurrentPage -PageLabel 'TerminalTools' | Out-Null
            Save-UiScreenshot -FileName '10-terminal.png'

            Invoke-Ui -Arguments @('invoke', 'TerminalWtSnippetButton') -Window $hwnd | Out-Null
            Invoke-DialogAuditAndCapture -PageLabel 'Dialog.WtSettingsSnippet' -FileName '11-terminal-wt-dialog.png'
        }

        Test-UiStep '06 WinRackMcp (Beta) - Reference / Audit Log' {
            Invoke-Ui -Arguments @('invoke', 'NavAiCliItem') -Window $hwnd | Out-Null
            Start-Sleep -Milliseconds $StepDelayMs

            Invoke-LocalizedTab -Candidates @('CLI & SKILL.md', 'CLI \u4E0E SKILL.md', 'CLI \u8207 SKILL.md')
            Audit-CurrentPage -PageLabel 'WinRackMcp.Reference' | Out-Null
            Save-UiScreenshot -FileName '12-winrackmcp-ref.png'

            Invoke-LocalizedTab -Candidates @('Cross-role audit log', 'Cross-Role Audit Log', '\u8DE8\u89D2\u8272\u5BA1\u8BA1\u65E5\u5FD7', '\u8DE8\u89D2\u8272\u7A3D\u6838\u8A18\u9304')
            Audit-CurrentPage -PageLabel 'WinRackMcp.AuditLog' | Out-Null
            Save-UiScreenshot -FileName '13-winrackmcp-audit.png'
        }

        Test-UiStep '07 Settings page' {
            Invoke-Ui -Arguments @('invoke', 'SettingsItem') -Window $hwnd | Out-Null
            Invoke-Ui -Arguments @('wait-for', 'LanguageComboBox', '-t', '6000') -Window $hwnd | Out-Null
            Start-Sleep -Milliseconds $StepDelayMs
            Audit-CurrentPage -PageLabel 'Settings' | Out-Null
            Save-UiScreenshot -FileName '14-settings.png'
        }

        Test-UiStep '08 Global Search & Task Drawer chrome' {
            Invoke-Ui -Arguments @('invoke', 'NavOverviewItem') -Window $hwnd | Out-Null
            Start-Sleep -Milliseconds $StepDelayMs

            Invoke-Ui -Arguments @('invoke', 'GlobalSearchTriggerButton') -Window $hwnd | Out-Null
            Invoke-DialogAuditAndCapture -PageLabel 'Dialog.GlobalSearch' -FileName '15-global-search.png' -ReadySelector 'GlobalSearchInputBox'

            Invoke-Ui -Arguments @('invoke', 'TitleBarConsoleButton') -Window $hwnd | Out-Null
            Start-Sleep -Milliseconds $StepDelayMs
            Audit-CurrentPage -PageLabel 'TaskDrawer' | Out-Null
            Save-UiScreenshot -FileName '16-task-drawer.png'
            Invoke-Ui -Arguments @('invoke', 'TitleBarConsoleButton') -Window $hwnd | Out-Null
        }
    } elseif (Test-ElementExists -Selector 'OnboardingStep1Pill') {
        $detectedMode = 'Onboarding'

        Test-UiStep '01 Onboarding Step 1 (Scoop Apps & Proxy)' {
            Invoke-Ui -Arguments @('invoke', 'OnboardingStep1Pill') -Window $hwnd | Out-Null
            Invoke-Ui -Arguments @('wait-for', 'OnboardingStep1ScoopDirBox', '-t', '4000') -Window $hwnd | Out-Null
            Start-Sleep -Milliseconds $StepDelayMs
            Audit-CurrentPage -PageLabel 'Onboarding.Step1' | Out-Null
            Save-UiScreenshot -FileName '01-onboarding-step1.png'
        }

        Test-UiStep '02 Onboarding Step 2 (vfox Runtimes)' {
            Invoke-Ui -Arguments @('invoke', 'OnboardingStep1NextButton') -Window $hwnd | Out-Null
            Invoke-Ui -Arguments @('wait-for', 'OnboardingStep2EnableVfoxToggle', '-t', '4000') -Window $hwnd | Out-Null
            Start-Sleep -Milliseconds $StepDelayMs
            Audit-CurrentPage -PageLabel 'Onboarding.Step2' | Out-Null
            Save-UiScreenshot -FileName '02-onboarding-step2.png'
        }

        Test-UiStep '03 Onboarding Step 3 (Terminal Tools) + optional WT Snippet modal' {
            Invoke-Ui -Arguments @('invoke', 'OnboardingStep2NextButton') -Window $hwnd | Out-Null
            Invoke-Ui -Arguments @('wait-for', 'OnboardingStep3RefreshButton', '-t', '4000') -Window $hwnd | Out-Null
            Start-Sleep -Milliseconds $StepDelayMs
            $step3Elements = @(Audit-CurrentPage -PageLabel 'Onboarding.Step3')
            Save-UiScreenshot -FileName '03-onboarding-step3.png'

            if (Test-ElementInTree -Elements $step3Elements -AutomationId 'OnboardingStep3WtSnippetButton') {
                Invoke-Ui -Arguments @('invoke', 'OnboardingStep3WtSnippetButton') -Window $hwnd | Out-Null
                Invoke-DialogAuditAndCapture -PageLabel 'Dialog.OnboardingWtSettingsSnippet' -FileName '04-onboarding-wt-dialog.png'
            } elseif (Test-ElementInTree -Elements $step3Elements -AutomationId 'OnboardingStep3WtWinGetButton') {
                $staleWtDialogShot = Join-Path $resolvedOutputDir '04-onboarding-wt-dialog.png'
                if (Test-Path -LiteralPath $staleWtDialogShot) {
                    Remove-Item -LiteralPath $staleWtDialogShot -Force
                }
                Write-Host '   [INFO] Windows Terminal not installed in target; skipping optional WT snippet modal.' -ForegroundColor DarkGray
            } else {
                throw 'Could not determine Windows Terminal state on Onboarding Step 3: neither OnboardingStep3WtSnippetButton nor OnboardingStep3WtWinGetButton was present in the UIA tree.'
            }
        }

        Test-UiStep '04 Onboarding Step 4 (Quick Launch & Finish)' {
            Invoke-Ui -Arguments @('invoke', 'OnboardingStep3NextButton') -Window $hwnd | Out-Null
            Invoke-Ui -Arguments @('wait-for', 'OnboardingRunSetupButton', '-t', '4000') -Window $hwnd | Out-Null
            Start-Sleep -Milliseconds $StepDelayMs
            Audit-CurrentPage -PageLabel 'Onboarding.Step4' | Out-Null
            Save-UiScreenshot -FileName '05-onboarding-step4.png'

            # Return cleanly to Step 1 without triggering installation writes.
            Invoke-Ui -Arguments @('invoke', 'OnboardingStep1Pill') -Window $hwnd | Out-Null
        }
    } else {
        throw 'Neither Workbench (NavOverviewItem) nor Onboarding (OnboardingStep1Pill) was detected in the active window.'
    }

    Test-UiStep 'Terminology audit (zero legacy jargon in live UI tree)' {
        if ($forbiddenHits.Count -gt 0) {
            throw "Forbidden legacy terms detected: $($forbiddenHits -join '; ')"
        }
    }

    if ($StrictAutomationIds) {
        Test-UiStep 'Accessibility audit (strict AutomationId coverage)' {
            if ($missingIdWarnings.Count -gt 0) {
                throw "Controls missing AutomationId: $($missingIdWarnings -join '; ')"
            }
        }
    }
} catch {
    $results.Add([ordered]@{ name = 'Setup / Runner'; status = 'FAIL'; detail = "$_" })
    Write-Host "ERROR: $_" -ForegroundColor Red
} finally {
    try {
        if ($uiStarted) {
            Invoke-WinAppChecked (@('ui', 'yield') + $scopeArgs) | Out-Null
        }
    } catch {
        # Best-effort release of UI workflow turn.
    } finally {
        $env:WINAPP_UI_WORKFLOW_ID = $previousWorkflowId
    }
}

New-Item -ItemType Directory -Force -Path $resolvedOutputDir | Out-Null
$failed = @($results | Where-Object { $_.status -eq 'FAIL' }).Count
$reportPath = Join-Path $resolvedOutputDir 'test-results.json'
$report = [ordered]@{
    target                        = $Target
    mode                          = $detectedMode
    appPid                        = $AppPid
    workflowId                    = $workflowId
    passed                        = $results.Count - $failed
    failed                        = $failed
    forbiddenHits                 = @($forbiddenHits.ToArray())
    missingAutomationIdAdvisories = @($missingIdWarnings.ToArray())
    results                       = @($results.ToArray())
    screenshots                   = @($screenshots.ToArray())
}

$jsonText = ($report | ConvertTo-Json -Depth 6) -replace "`r`n", "`n"
if (-not $jsonText.EndsWith("`n")) {
    $jsonText += "`n"
}
[System.IO.File]::WriteAllText($reportPath, $jsonText, $utf8NoBom)

Write-Host ''
Write-Host "UI Smoke Summary ($detectedMode): Passed=$($report.passed) | Failed=$failed | Screenshots=$($screenshots.Count)"
Write-Host "Report: $reportPath"
if ($missingIdWarnings.Count -gt 0) {
    Write-Host "AutomationId advisories: $($missingIdWarnings.Count) page(s) noted in test-results.json." -ForegroundColor Yellow
}

if ($failed -gt 0) {
    exit 1
}
exit 0
