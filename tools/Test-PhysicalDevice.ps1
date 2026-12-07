[CmdletBinding()]
param(
    [Parameter(Mandatory=$true)]
    [ValidateSet('ultra-16','ultra-32','ultra-64','ultra-128','snapdragon-16','snapdragon-32','snapdragon-64','intel-16','intel-32','intel-64')]
    [string]$Profile,
    [string]$ExecutablePath,
    [string]$OutputDirectory = (Join-Path ([Environment]::GetFolderPath('MyDocuments')) 'Zava Discovery Coach Results'),
    [string]$ModelCache,
    [ValidatePattern('^[A-Za-z0-9._-]+:[0-9]+$')][string]$ReasoningModel,
    [switch]$Prepare
)
$ErrorActionPreference = 'Stop'
if (-not $ExecutablePath) {
    $ExecutablePath = Join-Path $PSScriptRoot 'Zava.DiscoveryCoach.exe'
    if (-not (Test-Path -LiteralPath $ExecutablePath)) {
        $rid = if ($Profile.StartsWith('intel-')) { 'win-x64' } else { 'win-arm64' }
        $ExecutablePath = Join-Path (Split-Path $PSScriptRoot -Parent) "native\bin\publish\$rid\Zava.DiscoveryCoach.exe"
    }
}
$exe = (Resolve-Path -LiteralPath $ExecutablePath).Path
$folder = Join-Path ([IO.Path]::GetFullPath($OutputDirectory)) ("$Profile-" + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $folder -Force | Out-Null
$rows = @()
foreach ($mode in @('none','mock')) {
    $path = Join-Path $folder "$mode.json"
    $arguments = @('--live-test','--profile',$Profile,'--scenario','owner-home-move','--turns','2','--crm',$mode,
        '--state-dir',"`"$(Join-Path $folder 'state')`"", '--app-data',"`"$(Join-Path $env:LOCALAPPDATA 'ZavaDiscoveryCoach')`"",
        '--output',"`"$path`"")
    if ($ModelCache) { $arguments += @('--model-cache',"`"$((Resolve-Path -LiteralPath $ModelCache).Path)`"") }
    if ($ReasoningModel) { $arguments += @('--reasoning-model', $ReasoningModel) }
    if ($Prepare) { $arguments += '--prepare' }
    $p = Start-Process -FilePath $exe -WorkingDirectory (Split-Path $exe -Parent) -ArgumentList $arguments -PassThru -Wait
    if (-not (Test-Path -LiteralPath $path)) { throw "No live report; exit $($p.ExitCode)." }
    $r = Get-Content -LiteralPath $path -Raw -Encoding UTF8 | ConvertFrom-Json
    $plan = $r.profiles | Where-Object id -eq $Profile
    $selected = if ($ReasoningModel) { $ReasoningModel } else { $plan.reasoning_model_id }
    if ($p.ExitCode -ne 0 -or $r.error) {
        if ($r.error -notmatch '^(Memory guard declined loading:|Partitioned Ultra requires|Available host RAM |This [0-9]+ GB target needs)' -or
            $null -ne $r.crm -or $r.turns.Count -ne 0) { throw "$Profile / $mode did not complete: $($r.error). See $path" }
        $rows += [ordered]@{profile=$Profile; crm=$mode; status='guarded'; tool_calls=0; reason=$r.error
            actual_cpu=$r.actual_hardware.cpu_name; actual_host_gib=$r.actual_hardware.total_ram_gb
            installed_gib=$r.actual_hardware.installed_ram_gb; available_host_gib=$r.actual_hardware.available_ram_gb
            reasoning=$selected; speech=$plan.speech_model_id; context_tokens=$plan.context_limit_tokens}
        continue
    }
    $expectedProvider = ($r.model_options | Where-Object id -ceq $selected).provider
    $turn = $r.turns[1]
    if (-not $r.inference_requested -or $r.turns.Count -ne 2 -or $r.runtime_state.status -ne 'ready' -or
        $r.runtime_state.reasoning_model_id -cne $selected -or $r.runtime_state.speech_model_id -cne $plan.speech_model_id -or
        $r.runtime_state.reasoning_provider -cne $expectedProvider -or $r.runtime_state.speech_provider -cne $plan.required_provider -or
        $r.runtime_state.context_limit_tokens -ne $plan.context_limit_tokens -or
        -not $r.runtime_state.context_configurations.Count -or
        @($r.runtime_state.context_configurations | Where-Object { $_.max_length -ne $plan.context_limit_tokens -or $_.structural_context_length -ne $plan.context_limit_tokens }).Count -gt 0 -or
        $r.runtime_state.sequential -ne $plan.sequential_recommended -or [bool]$turn.caption -ne $plan.captions_default -or
        $turn.source -notlike 'local SDK*' -or $turn.blocked -or -not $turn.next_question -or
        $turn.evidence_ids -notcontains 'TURN-02' -or $turn.introduction_permission -or $turn.bridge_permission) {
        throw "Unexpected model, residency, evidence or permission result. See $path"
    }
    if ($r.crm.mode -ne $mode -or $r.crm.tool_calls -ne [int]($mode -eq 'mock') -or
        (($mode -eq 'mock') -and $r.crm.card.scenario_id -ne 'owner-home-move') -or
        (($mode -eq 'none') -and ($null -ne $r.crm.card -or $r.crm.trace.Count -ne 0))) { throw "Unexpected MCP result. See $path" }
    $rows += [ordered]@{
        profile=$Profile; crm=$mode; status='passed'; tool_calls=$r.crm.tool_calls; mock_lookup_ms=$r.crm.lookup_ms; actual_cpu=$r.actual_hardware.cpu_name
        process_arch=$r.process_architecture; os_arch=$r.os_architecture; actual_host_gib=$r.actual_hardware.total_ram_gb
        installed_gib=$r.actual_hardware.installed_ram_gb; nvidia_memory_gib=$r.actual_hardware.nvidia_memory
        reasoning=$selected; speech=$plan.speech_model_id; context_tokens=$r.runtime_state.context_limit_tokens
        sequential=$r.runtime_state.sequential; captions=[bool]$turn.caption; second_turn_ms=$turn.metrics.elapsed_ms
        stt_ms=$turn.metrics.asr_ms; reasoning_ms=$turn.metrics.reasoning_ms
        process_peak_private_gib=$r.memory.sampled_peak_private_bytes/1GB
        process_peak_working_set_gib=$r.memory.process_peak_working_set_bytes/1GB
        bridge_permission=$turn.bridge_permission; introduction_permission=$turn.introduction_permission
        evidence=$turn.evidence_ids; scope='One two-turn observation on this host. Coach-process RAM excludes the mock child and VRAM. Not a latency comparison between machines.'
    }
}
$summary = Join-Path $folder 'physical.json'
[IO.File]::WriteAllText($summary, (ConvertTo-Json -InputObject $rows -Depth 5), [Text.UTF8Encoding]::new($false))
if (@($rows | Where-Object { $_.status -ne 'passed' }).Count) { throw "At least one live path was declined by a device guard. See $summary" }
Write-Output "Both live paths passed: $summary"
