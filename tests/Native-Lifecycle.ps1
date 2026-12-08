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
$app=$null; $group=$null
if (-not ('SmokeProcessGroup' -as [type])) { Add-Type -Path (Join-Path $PSScriptRoot 'SmokeProcessGroup.cs') }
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
    $group=[SmokeProcessGroup]::new($app)
    $deadline=(Get-Date).AddSeconds($ReadySeconds); $window=$null
    do {
        $app.Refresh()
        if ($app.HasExited) { throw "Standalone app exited $($app.ExitCode)" }
        if ($app.MainWindowHandle -ne [IntPtr]::Zero) {
            $window=[System.Windows.Automation.AutomationElement]::FromHandle($app.MainWindowHandle)
            if ($window.Current.ProcessId -ne $app.Id) { throw 'Unexpected window owner' }
            break
        }
        Start-Sleep -Milliseconds 200
    } while ((Get-Date) -lt $deadline)
    if (-not $window) { throw 'Standalone window did not appear' }
    & (Join-Path $PSScriptRoot 'Native-Smoke.ps1') -AppPid $app.Id -ReadySeconds $ReadySeconds -CaptureDirectory $CaptureDirectory
    $deadline=(Get-Date).AddSeconds(5)
    while ($group.ActiveProcesses -gt 1 -and (Get-Date) -lt $deadline) { Start-Sleep -Milliseconds 100 }
    if ($group.ActiveProcesses -ne 1) { throw 'Unexpected surviving coach child after mock lookup and reset' }
    $second=Start-Process -FilePath $exe -ArgumentList '--rehearsal','--smoke' -WorkingDirectory $root -PassThru
    if (-not $second.WaitForExit(15000)) { Stop-Process -Id $second.Id -Force; throw 'Single-instance handoff failed' }
    $window.GetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern).Close()
    if (-not $app.WaitForExit(20000)) { throw 'Standalone app failed graceful shutdown' }
    if ($group.ActiveProcesses -ne 0) { throw 'A coach child survived window disposal' }
    Write-Output 'PASS: Independent standalone identity, rehearsal startup, single-instance handoff and graceful disposal without surviving children'
} finally {
    if ($app -and (Get-Process -Id $app.Id -ErrorAction SilentlyContinue)) { Stop-Process -Id $app.Id -Force }
    if ($group) { $group.Dispose() }
}
