[CmdletBinding()]
param(
    [ValidateSet('win-arm64','win-x64','all')][string]$Runtime = 'all',
    [switch]$InstallShortcut,
    [switch]$Package,
    [string]$DotnetPath = $env:DISCOVERY_COACH_DOTNET
)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$sdk = if ($DotnetPath) { (Resolve-Path -LiteralPath $DotnetPath).Path }
    elseif (Test-Path -LiteralPath (Join-Path $HOME '.dotnet\dotnet.exe')) { Join-Path $HOME '.dotnet\dotnet.exe' }
    else { (Get-Command dotnet -ErrorAction Stop).Source }
$assets = Join-Path $root 'native\Assets'
New-Item -ItemType Directory -Path $assets -Force | Out-Null
Add-Type -AssemblyName System.Drawing
$sizes = @(16,24,32,48,64,128,256)
$images = @()
foreach ($size in $sizes) {
    $bitmap = New-Object Drawing.Bitmap($size,$size)
    $graphics = [Drawing.Graphics]::FromImage($bitmap)
    $graphics.Clear([Drawing.Color]::FromArgb(52,30,99))
    $graphics.SmoothingMode = [Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $graphics.TextRenderingHint = [Drawing.Text.TextRenderingHint]::AntiAliasGridFit
    $font = New-Object Drawing.Font('Segoe UI',([single]($size*.42)),[Drawing.FontStyle]::Bold,[Drawing.GraphicsUnit]::Pixel)
    $format = New-Object Drawing.StringFormat
    $format.Alignment = [Drawing.StringAlignment]::Center
    $format.LineAlignment = [Drawing.StringAlignment]::Center
    $graphics.DrawString('ZC',$font,[Drawing.Brushes]::White,
        [Drawing.RectangleF]::new(0,-$size*.06,$size,$size),$format)
    $brush = New-Object Drawing.SolidBrush([Drawing.Color]::FromArgb(72,218,203))
    $graphics.FillEllipse($brush,[single]($size*.77),[single]($size*.74),[single]($size*.14),[single]($size*.14))
    $stream = New-Object IO.MemoryStream
    $bitmap.Save($stream,[Drawing.Imaging.ImageFormat]::Png)
    $images += ,$stream.ToArray()
    if ($size -eq 256) { $bitmap.Save((Join-Path $assets 'AppMark.png'),[Drawing.Imaging.ImageFormat]::Png) }
    $stream.Dispose(); $brush.Dispose(); $format.Dispose(); $font.Dispose(); $graphics.Dispose(); $bitmap.Dispose()
}
$stream = New-Object IO.MemoryStream
$writer = New-Object IO.BinaryWriter($stream)
$writer.Write([uint16]0); $writer.Write([uint16]1); $writer.Write([uint16]$sizes.Count)
$offset = 6+16*$sizes.Count
for($index=0;$index -lt $sizes.Count;$index++) {
    $dimension = if($sizes[$index] -eq 256) { 0 } else { $sizes[$index] }
    $writer.Write([byte]$dimension); $writer.Write([byte]$dimension)
    $writer.Write([byte]0); $writer.Write([byte]0)
    $writer.Write([uint16]1); $writer.Write([uint16]32)
    $writer.Write([uint32]$images[$index].Length); $writer.Write([uint32]$offset)
    $offset += $images[$index].Length
}
foreach($image in $images) { $writer.Write([byte[]]$image) }
$writer.Flush()
[IO.File]::WriteAllBytes((Join-Path $assets 'AppIcon.ico'),$stream.ToArray())
$writer.Dispose(); $stream.Dispose()

function Publish-Coach([string]$rid, [string]$output) {
    $platform = if($rid -eq 'win-arm64') { 'ARM64' } else { 'x64' }
    & $sdk publish (Join-Path $root 'native\Zava.DiscoveryCoach.csproj') -c Release -r $rid "-p:PlatformTarget=$platform" -o $output --nologo -v minimal
    if($LASTEXITCODE -ne 0) { throw "Publish failed for $rid." }
    $profiles = if($rid -eq 'win-arm64') {
        @('ultra-16','ultra-32','ultra-64','ultra-128','snapdragon-16','snapdragon-32','snapdragon-64')
    } else { @('intel-16','intel-32','intel-64') }
    foreach($profile in $profiles) {
        $script = "@echo off`r`nstart `"`" `"%~dp0Zava.DiscoveryCoach.exe`" --profile $profile %*`r`n"
        [IO.File]::WriteAllText((Join-Path $output "Start-$profile.cmd"),$script,[Text.Encoding]::ASCII)
    }
    [IO.File]::WriteAllText((Join-Path $output 'DEVICE-PROFILES.txt'),
        "Use the matching device profile launcher. Profiles are memory/configuration targets, not hardware emulation or proof of a retail SKU.`r`nModels are not bundled. In the app, switch out of rehearsal, explicitly allow Prepare/download if needed, then choose Load. Next turn becomes available when ready.`r`nRehearsal uses authored synthetic examples, not AI. Discussion and introduction permission stay separate and default off.`r`nIntel and Snapdragon hardware performance is not measured on the NVIDIA N1X Ultra. See README.md and DEVICE-MODELS.md.`r`n",
        [Text.Encoding]::ASCII)
    foreach($document in @('README.md','DEVICE-MODELS.md','LICENSE')) {
        Copy-Item -LiteralPath (Join-Path $root $document) -Destination (Join-Path $output $document) -Force
    }
    $docs = Join-Path $output 'docs\screenshots'
    New-Item -ItemType Directory -Path $docs -Force | Out-Null
    foreach($screen in @('01-conversation-only.png','02-mock-d365.png')) {
        Copy-Item -LiteralPath (Join-Path $root "docs\screenshots\$screen") -Destination $docs -Force
    }
    $evidence = Join-Path $output 'docs\evidence'
    New-Item -ItemType Directory -Path $evidence -Force | Out-Null
    foreach($name in @('model-comparison.csv','native-runs.csv','device-matrix.csv')) {
        Copy-Item -LiteralPath (Join-Path $root "docs\evidence\$name") -Destination $evidence -Force
    }
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Test-PhysicalDevice.ps1') -Destination $output -Force
}

$runtimes = if($Runtime -eq 'all') { @('win-arm64','win-x64') } else { @($Runtime) }
foreach($rid in $runtimes) {
    $installed = Join-Path $root "native\bin\publish\$rid"
    $running = @(Get-Process -Name 'Zava.DiscoveryCoach' -ErrorAction SilentlyContinue |
        Where-Object { $_.Path -and $_.Path.StartsWith("$installed\",[StringComparison]::OrdinalIgnoreCase) })
    if($running.Count) { throw "Close this published coach before rebuilding (PID $($running.Id -join ', '))." }
    if(-not $Package) { Publish-Coach $rid $installed; continue }
    # Never archive an existing installation: it may contain local diagnostics or stale binaries.
    $stage = New-Item -ItemType Directory -Path (Join-Path $root ('.runtime\release-' + [guid]::NewGuid().ToString('N')))
    try {
        Publish-Coach $rid $stage.FullName
        $assetsFile = Get-Content -LiteralPath (Join-Path $root 'native\obj\project.assets.json') -Raw | ConvertFrom-Json
        $licenses = Join-Path $stage.FullName 'ThirdParty'
        New-Item -ItemType Directory -Path $licenses | Out-Null
        $inventory = foreach($lib in $assetsFile.libraries.PSObject.Properties) {
            if($lib.Value.type -ne 'package') { continue }
            foreach($folder in $assetsFile.packageFolders.PSObject.Properties.Name) {
                $packageDir = Join-Path $folder $lib.Value.path
                if(-not (Test-Path -LiteralPath $packageDir)) { continue }
                $label = $lib.Name.Replace('/','-')
                $nuspec = Get-ChildItem -LiteralPath $packageDir -File -Filter '*.nuspec' | Select-Object -First 1
                if($nuspec) {
                    $meta = ([xml]([IO.File]::ReadAllText($nuspec.FullName))).package.metadata
                    [pscustomobject]@{package=$lib.Name; license=$meta.license.InnerText; license_url=[string]$meta.licenseUrl; copyright=[string]$meta.copyright}
                }
                foreach($notice in Get-ChildItem -LiteralPath $packageDir -File | Where-Object { $_.Name -match '^(LICENSE|LICENCE|NOTICE|Third[-_. ]?Party(?:Notices)?)(\.(txt|md|rst))?$' }) {
                    Copy-Item -LiteralPath $notice.FullName -Destination (Join-Path $licenses "$label-$($notice.Name)")
                }
                break
            }
        }
        if (-not $inventory) { throw "No restored package license metadata found for $rid." }
        $inventory | Export-Csv -LiteralPath (Join-Path $licenses 'package-terms.csv') -NoTypeInformation -Encoding UTF8
        $dist = Join-Path $root 'dist'
        New-Item -ItemType Directory -Path $dist -Force | Out-Null
        $zip = Join-Path $dist "Discovery-Coach-$rid.zip"
        Compress-Archive -Path (Join-Path $stage.FullName '*') -DestinationPath $zip -Force
        New-Item -ItemType Directory -Path $installed -Force | Out-Null
        Get-ChildItem -LiteralPath $stage.FullName | Copy-Item -Destination $installed -Recurse -Force
        Write-Output "Portable app: $zip"
    } finally {
        $stage.Delete($true)
    }
}
if($InstallShortcut) {
    $hostRid = if([Runtime.InteropServices.RuntimeInformation]::OSArchitecture -eq 'Arm64') { 'win-arm64' } else { 'win-x64' }
    $exe = Join-Path $root "native\bin\publish\$hostRid\Zava.DiscoveryCoach.exe"
    if(-not (Test-Path -LiteralPath $exe)) { throw "Build $hostRid before installing its shortcut." }
    $shell = New-Object -ComObject WScript.Shell
    if(-not ('DiscoveryCoachShortcutIdentity' -as [type])) {
        Add-Type -Path (Join-Path $PSScriptRoot 'ShortcutIdentity.cs')
    }
    foreach($directory in @([Environment]::GetFolderPath('Desktop'),(Join-Path ([Environment]::GetFolderPath('StartMenu')) 'Programs'))) {
        $path = Join-Path $directory 'Zava Discovery Coach.lnk'
        $shortcut = $shell.CreateShortcut($path)
        $shortcut.TargetPath = $exe
        $shortcut.WorkingDirectory = Split-Path $exe -Parent
        $shortcut.IconLocation = "$exe,0"
        $shortcut.Description = 'Standalone local Discovery Coach - choose the matching device and memory profile'
        $shortcut.Save()
        [DiscoveryCoachShortcutIdentity]::Set($path,'ReferenceArchitecture.Zava.DiscoveryCoach')
        Write-Output "Shortcut: $path"
    }
}
