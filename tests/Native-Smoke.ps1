[CmdletBinding()]
param([Parameter(Mandatory=$true)][int]$AppPid, [int]$ReadySeconds = 90, [switch]$Inspect, [string]$CaptureDirectory, [switch]$DemoOnly)
# Background UI Automation only. No injected input, models loaded, downloads or customer data.
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
$AE = [System.Windows.Automation.AutomationElement]
$scope = [System.Windows.Automation.TreeScope]::Descendants
$handle = (Get-Process -Id $AppPid -ErrorAction Stop).MainWindowHandle
if ($handle -eq [IntPtr]::Zero) { throw "No Discovery Coach window for PID $AppPid" }
$window = $AE::FromHandle($handle)
if ($window.Current.ProcessId -ne $AppPid) { throw 'Unexpected window owner' }
if (-not ('CoachXamlWindow' -as [type])) {
    Add-Type 'using System; using System.Runtime.InteropServices; public static class CoachXamlWindow {
      [DllImport("user32.dll", CharSet=CharSet.Unicode)] public static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string cls, string name);
    }'
}
function Get-ContentRoot {
    # WinUI can expose its UIA fragment on the owned XAML island, not on the top-level window.
    $child = [CoachXamlWindow]::FindWindowEx($handle,[IntPtr]::Zero,'Microsoft.UI.Content.DesktopChildSiteBridge',$null)
    if ($child -eq [IntPtr]::Zero) { return $window }
    $content = $AE::FromHandle($child)
    if ($content.Current.ProcessId -ne $AppPid) { throw 'Unexpected XAML window owner' }
    return $content
}
function Find-Id([string]$Id) {
    (Get-ContentRoot).FindFirst($scope, [System.Windows.Automation.PropertyCondition]::new($AE::AutomationIdProperty, $Id))
}
function Wait-For([scriptblock]$Probe, [string]$Message) {
    $deadline = (Get-Date).AddSeconds($ReadySeconds)
    do {
        $errorBar = Find-Id 'DemoError'
        if ($errorBar -and -not $errorBar.Current.IsOffscreen) {
            $texts = $errorBar.FindAll($scope, [System.Windows.Automation.PropertyCondition]::new($AE::ControlTypeProperty, [System.Windows.Automation.ControlType]::Text))
            throw ("Native error: " + (@($texts | ForEach-Object { $_.Current.Name }) -join ' '))
        }
        $value = & $Probe
        if ($value) { return $value }
        Start-Sleep -Milliseconds 150
    } while ((Get-Date) -lt $deadline)
    throw "Timeout: $Message"
}
function Enabled([string]$Id) { Wait-For { $item=Find-Id $Id; if ($item -and $item.Current.IsEnabled) { $item } } "$Id enabled" }
function Invoke-Id([string]$Id) { (Enabled $Id).GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke() }
function Select-Id([string]$Id) { (Enabled $Id).GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select() }
function Select-Profile([string]$Id) {
    $list = Enabled 'Target.Profile'
    $scroll = $null
    if ($list.TryGetCurrentPattern([System.Windows.Automation.ScrollPattern]::Pattern,[ref]$scroll) -and $scroll.Current.VerticallyScrollable) {
        foreach ($position in @(0,50,100)) {
            $scroll.SetScrollPercent(-1,$position)
            if (Find-Id "Target.Profile.$Id") { break }
        }
    }
    Select-Id "Target.Profile.$Id"
}
function Capture([string]$Name) {
    if (-not $CaptureDirectory) { return }
    Add-Type -AssemblyName System.Drawing
    if (-not ('ZavaCapture' -as [type])) {
        Add-Type 'using System; using System.Runtime.InteropServices; public class ZavaCapture {
          [StructLayout(LayoutKind.Sequential)] public struct Rect { public int Left,Top,Right,Bottom; }
          [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h,out Rect r);
          [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr h,IntPtr dc,uint flags);
          [DllImport("user32.dll")] public static extern IntPtr SetThreadDpiAwarenessContext(IntPtr c);
        }'
    }
    [IO.Directory]::CreateDirectory($CaptureDirectory) | Out-Null
    $handle=(Get-Process -Id $AppPid).MainWindowHandle
    $previous=[ZavaCapture]::SetThreadDpiAwarenessContext([IntPtr](-4))
    try {
        $rect=New-Object 'ZavaCapture+Rect'
        if (-not [ZavaCapture]::GetWindowRect($handle,[ref]$rect)) {throw 'Cannot determine window size'}
        $bitmap=New-Object Drawing.Bitmap(($rect.Right-$rect.Left),($rect.Bottom-$rect.Top))
        try {
            $graphics=[Drawing.Graphics]::FromImage($bitmap)
            try {
                $dc=$graphics.GetHdc()
                try {if (-not [ZavaCapture]::PrintWindow($handle,$dc,2)){throw 'Window capture failed'}}
                finally {$graphics.ReleaseHdc($dc)}
            } finally {$graphics.Dispose()}
            $bitmap.Save((Join-Path $CaptureDirectory $Name),[Drawing.Imaging.ImageFormat]::Png)
        } finally {$bitmap.Dispose()}
    } finally {if($previous -ne [IntPtr]::Zero){[ZavaCapture]::SetThreadDpiAwarenessContext($previous) | Out-Null}}
}
function Wait-Text([string]$Id, [string]$Pattern) {
    Wait-For { $item=Find-Id $Id; if ($item -and $item.Current.Name -match $Pattern) { $item.Current.Name } } "$Id matching $Pattern"
}
function Set-Toggle([string]$Id, [bool]$On) {
    $pattern=(Enabled $Id).GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern)
    if (($pattern.Current.ToggleState -eq [System.Windows.Automation.ToggleState]::On) -ne $On) { $pattern.Toggle() }
}
function Assert-Cleared {
    Wait-Text 'Coach.Progress' '^0 of ' | Out-Null
    foreach ($id in @('Coach.Turn.0','Coach.Caption.0','Coach.Need','Coach.NextQuestion','Coach.Evidence','Coach.Specialist')) {
        if (Find-Id $id) { throw "Previous session output survived: $id" }
    }
    Wait-Text 'Coach.Permission' '^PERMISSION OFF' | Out-Null
    Wait-Text 'Crm.Status' 'Conversation only / 0 MCP' | Out-Null
    if ((Find-Id 'Crm.Brief').Current.Name -match 'ZAC[T]?-') { throw 'CRM context survived reset' }
}
if ($Inspect) {
    (Get-ContentRoot).FindAll($scope,[System.Windows.Automation.Condition]::TrueCondition) |
        ForEach-Object { "$($_.Current.ControlType.ProgrammaticName) | $($_.Current.AutomationId) | $($_.Current.Name)" }
    return
}
Wait-Text 'Hardware.Actual' 'ACTUAL DEVICE.*host RAM' | Out-Null
Wait-Text 'Coach.Mode' 'REHEARSAL.*NOT AI' | Out-Null
$cpu=(Find-Id 'Hardware.Actual').Current.Name
$family=if ($cpu -match 'NVIDIA.*process arm64'){ 'ultra' } elseif ($cpu -match 'Qualcomm|Snapdragon'){ 'snapdragon' } else { 'intel' }
Select-Profile "$family-16"
Wait-Text 'Target.ProfileSummary' '16 GB target.*8-turn bounded window' | Out-Null
Wait-Text 'Target.ProfileSummary' 'configuration, not hardware emulation' | Out-Null
Select-Id 'Coach.Sample.owner-home-move'
Assert-Cleared
Set-Toggle 'Coach.Audio' $false
Set-Toggle 'Coach.Captions' $true
Invoke-Id 'Coach.Next'
Wait-Text 'Coach.Progress' '^1 of ' | Out-Null
Invoke-Id 'Coach.Next'
Wait-Text 'Coach.Progress' '^2 of ' | Out-Null
Wait-Text 'Coach.Metrics' 'AUTHORED / NOT AI' | Out-Null
$original=Wait-Text 'Coach.NextQuestion' 'TURN-02'
Capture '01-conversation-only.png'
Set-Toggle 'Crm.Mock' $true
Wait-Text 'Crm.Status' 'Mock D365 / 1 read-only MCP tool call' | Out-Null
Wait-Text 'Crm.Brief' 'Example Studio.*ZAC-102' | Out-Null
Wait-Text 'Crm.Trace' 'tools/call: d365_read_relationship\(scenarioId=owner-home-move\)' | Out-Null
if ((Find-Id 'Coach.NextQuestion').Current.Name -ne $original) {throw 'Mock lookup changed the discovery question'}
Capture '02-mock-d365.png'
if ($DemoOnly) {Write-Output 'Same two turns: transcript-only and actual mock MCP read.'; return}
Set-Toggle 'Crm.Mock' $false
Wait-Text 'Crm.Brief' 'No account history' | Out-Null
Set-Toggle 'Crm.Mock' $true
Select-Id 'Coach.Sample.personal-consultancy'
Assert-Cleared
Wait-Text 'Coach.SampleSummary' 'PERSONAL TO BUSINESS' | Out-Null
Invoke-Id 'Coach.Next'
Select-Profile "$family-32"
Wait-Text 'Target.ProfileSummary' '32 GB target.*16-turn bounded window' | Out-Null
Assert-Cleared
Start-Sleep -Milliseconds 400
Assert-Cleared
Invoke-Id 'Coach.Next'
Wait-Text 'Coach.Progress' '^1 of ' | Out-Null
Invoke-Id 'Coach.Reset'
Assert-Cleared
Invoke-Id 'Coach.Next'
Wait-Text 'Coach.Progress' '^1 of ' | Out-Null
Invoke-Id 'Coach.Stop'
Assert-Cleared
Select-Id 'Coach.Sample.owner-declines'
Invoke-Id 'Coach.Next'
Wait-Text 'Coach.Progress' '^1 of ' | Out-Null
Invoke-Id 'Coach.Next'
$refused=Wait-Text 'Coach.Permission' 'Introduction: Declined \[TURN-02\]'
Set-Toggle 'Crm.Mock' $true
Wait-Text 'Crm.Brief' 'ZACT-206' | Out-Null
if ((Find-Id 'Coach.Permission').Current.Name -ne $refused) { throw 'Existing CRM activity changed the recorded refusal' }
Invoke-Id 'Coach.Reset'
Assert-Cleared
Set-Toggle 'Models.Rehearsal' $false
Wait-Text 'Coach.Mode' '^LIVE MODE' | Out-Null
# Use the compact tier for this check; a physical 16 GB host must reject the 32 GB live profile.
Select-Profile "$family-16"
Wait-For { $load=Find-Id 'Models.Load'; if ($load -and $load.Current.IsEnabled) { $load } } 'explicit live load available' | Out-Null
if ((Find-Id 'Coach.Next').Current.IsEnabled -or (Find-Id 'Coach.Play').Current.IsEnabled) { throw 'Live inference enabled without explicit model loading' }
Set-Toggle 'Models.Rehearsal' $true
Wait-Text 'Coach.Mode' 'REHEARSAL.*NOT AI' | Out-Null
Assert-Cleared
Write-Output 'PASS: Target transitions, same-turn with/without MCP, cancellation on sample change, reset/replay, explicit live-load boundary and authored labels'
