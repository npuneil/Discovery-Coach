[CmdletBinding()]
param([string]$ExecutablePath, [int]$ReadySeconds = 90, [string]$CaptureDirectory)
# Own-process rehearsal startup and graceful exit. Never closes another running application.
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
$root=Split-Path $PSScriptRoot -Parent
$rid=if ([System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture -eq 'Arm64') { 'win-arm64' } else { 'win-x64' }
$exe=if ($ExecutablePath) { (Resolve-Path -LiteralPath $ExecutablePath).Path } else { Join-Path $root "native\bin\publish\$rid\Zava.DiscoveryCoach.exe" }
if (-not (Test-Path -LiteralPath $exe)) { throw "Build the standalone native app first: $exe" }
if (Get-Process -Name 'Zava.DiscoveryCoach' -ErrorAction SilentlyContinue | Where-Object MainWindowTitle -like '*(Smoke)*') { throw 'A standalone smoke instance is already running' }
$app=$null
try {
    $runtime=Join-Path $root '.runtime'
    New-Item -ItemType Directory -Path $runtime -Force | Out-Null
    $report=Join-Path $runtime 'native-diagnostics.json'
    $diagnostics=Start-Process -FilePath $exe -ArgumentList '--list-profiles','--output',"`"$report`"" -WorkingDirectory $root -PassThru
    if (-not $diagnostics.WaitForExit($ReadySeconds * 1000)) { Stop-Process -Id $diagnostics.Id -Force; throw 'Headless diagnostics timed out' }
    if ($diagnostics.ExitCode -ne 0) { throw "Headless diagnostics failed; inspect $report" }
    $metadata=Get-Content -LiteralPath $report -Raw | ConvertFrom-Json
    if ($metadata.inference_requested -or @($metadata.profiles).Count -ne 10 -or @($metadata.turns).Count -ne 0 -or $null -ne $metadata.crm) {
        throw 'Headless diagnostics must list ten profiles without inference or MCP'
    }
    Write-Output 'PASS: Headless JSON profile / actual-hardware diagnostics without inference'
    $app=Start-Process -FilePath $exe -ArgumentList '--rehearsal','--smoke' -WorkingDirectory $root -PassThru
    $deadline=(Get-Date).AddSeconds($ReadySeconds); $window=$null
    do {
        $window=[System.Windows.Automation.AutomationElement]::RootElement.FindFirst([System.Windows.Automation.TreeScope]::Children,
            [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::ProcessIdProperty,$app.Id))
        if ($window) { break }
        if ($app.HasExited) { throw "Standalone app exited $($app.ExitCode)" }
        Start-Sleep -Milliseconds 200
    } while ((Get-Date) -lt $deadline)
    if (-not $window) { throw 'Standalone window did not appear' }
    & (Join-Path $PSScriptRoot 'Native-Smoke.ps1') -AppPid $app.Id -ReadySeconds $ReadySeconds -CaptureDirectory $CaptureDirectory
    $children=Get-CimInstance Win32_Process | Where-Object ParentProcessId -eq $app.Id
    if ($children | Where-Object Name -like 'python*') { throw 'Standalone app unexpectedly launched a Python backend' }
    $second=Start-Process -FilePath $exe -ArgumentList '--rehearsal','--smoke' -WorkingDirectory $root -PassThru
    if (-not $second.WaitForExit(15000)) { Stop-Process -Id $second.Id -Force; throw 'Single-instance handoff failed' }
    $window.GetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern).Close()
    if (-not $app.WaitForExit(20000)) { throw 'Standalone app failed graceful shutdown' }
    Write-Output 'PASS: Independent standalone identity, rehearsal startup, single-instance handoff, no Python backend and graceful disposal'
} finally {
    if ($app -and (Get-Process -Id $app.Id -ErrorAction SilentlyContinue)) { Stop-Process -Id $app.Id -Force }
}
