[CmdletBinding()]
param(
    [ValidateSet('ultra-16','ultra-32','ultra-64','ultra-128','snapdragon-16','snapdragon-32','snapdragon-64','intel-16','intel-32','intel-64')]
    [string]$Profile,
    [switch]$Rehearsal
)
$ErrorActionPreference = 'Stop'
$runtime = if([Runtime.InteropServices.RuntimeInformation]::OSArchitecture -eq 'Arm64') { 'win-arm64' } else { 'win-x64' }
$exe = Join-Path $PSScriptRoot "native\bin\publish\$runtime\Zava.DiscoveryCoach.exe"
if(-not (Test-Path -LiteralPath $exe)) {
    & (Join-Path $PSScriptRoot 'tools\Build-Coach.ps1') -Runtime $runtime -InstallShortcut
}
$arguments = @()
if($Profile) { $arguments += @('--profile',$Profile) }
if($Rehearsal) { $arguments += '--rehearsal' }
if($arguments.Count) { Start-Process -FilePath $exe -WorkingDirectory (Split-Path $exe -Parent) -ArgumentList $arguments }
else { Start-Process -FilePath $exe -WorkingDirectory (Split-Path $exe -Parent) }
