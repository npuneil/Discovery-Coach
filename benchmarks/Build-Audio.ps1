[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
$cases = (Get-Content (Join-Path $PSScriptRoot 'cases.json') -Raw | ConvertFrom-Json).cases
$output = Join-Path $PSScriptRoot 'audio'
New-Item -ItemType Directory -Path $output -Force | Out-Null
Add-Type -AssemblyName System.Speech
$synth = New-Object System.Speech.Synthesis.SpeechSynthesizer
$synth.SelectVoice('Microsoft Zira Desktop')
$synth.Rate = 0
$format = New-Object System.Speech.AudioFormat.SpeechAudioFormatInfo(
    16000, [System.Speech.AudioFormat.AudioBitsPerSample]::Sixteen,
    [System.Speech.AudioFormat.AudioChannel]::Mono)
try {
    foreach ($case in $cases) {
        $path = Join-Path $output ($case.id + '.wav')
        $synth.SetOutputToWaveFile($path, $format)
        $synth.Speak($case.text)
        $synth.SetOutputToNull()
        Write-Output $path
    }
} finally {
    $synth.Dispose()
}
