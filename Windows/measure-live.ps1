[CmdletBinding()]
param(
    [string]$LogDirectory = (Join-Path $env:LOCALAPPDATA 'KoePilot\Logs'),
    [ValidateRange(1,20)][int]$LatestSessions = 2,
    [ValidateRange(1,50)][int]$LatestRuns = 10
)
$ErrorActionPreference = 'Stop'

function Get-Percentile([double[]]$Values, [double]$Percent) {
    if ($null -eq $Values -or $Values.Count -eq 0) { return $null }
    $sorted = @($Values | Sort-Object)
    if ($sorted.Count -eq 1) { return [math]::Round($sorted[0], 1) }
    $rank = ($Percent / 100.0) * ($sorted.Count - 1)
    $lo = [int][math]::Floor($rank)
    $hi = [math]::Min($sorted.Count - 1, $lo + 1)
    $frac = $rank - $lo
    return [math]::Round($sorted[$lo] + ($sorted[$hi] - $sorted[$lo]) * $frac, 1)
}

# Read only diagnostic markers and numeric timings; never print general log payloads or upload anything.
if (!(Test-Path -LiteralPath $LogDirectory)) { Write-Host 'No local diagnostic logs yet.'; return }
$files = @(Get-ChildItem -LiteralPath $LogDirectory -Filter 'KoePilot-*.jsonl' -File |
    Sort-Object LastWriteTimeUtc -Descending | Select-Object -First 10)

$liveRows = New-Object System.Collections.Generic.List[object]
$stepRows = New-Object System.Collections.Generic.List[object]
$finishRows = New-Object System.Collections.Generic.List[object]
$captureMs = New-Object System.Collections.Generic.List[double]
$askMs = New-Object System.Collections.Generic.List[double]
$dispatchMs = New-Object System.Collections.Generic.List[double]
$reactionMs = New-Object System.Collections.Generic.List[double]
$gapMs = New-Object System.Collections.Generic.List[double]

foreach ($file in $files) {
    foreach ($line in [System.IO.File]::ReadLines($file.FullName)) {
        if ($line -notmatch '"event"\s*:\s*"(live\.metric|screen\.capture|vision\.ask|action\.dispatch|screen\.reaction|step\.cycle|agent\.finish)"') { continue }
        try {
            $row = $line | ConvertFrom-Json -ErrorAction Stop
        } catch { continue }
        switch ($row.event) {
            'live.metric' {
                if (!$row.fields -or !$row.fields.session -or $row.fields.since_start_ms -notmatch '^\d+$') { continue }
                $liveRows.Add([pscustomobject]@{
                    Time = $row.ts; Session = $row.fields.session; Mode = $row.fields.mode
                    Model = $row.fields.model; Milliseconds = [long]$row.fields.since_start_ms
                    Marker = $row.detail; Value = $row.fields.value
                })
            }
            'screen.capture' {
                if ($null -ne $row.ms) { $captureMs.Add([double]$row.ms) }
            }
            'vision.ask' {
                if ($null -ne $row.ms) { $askMs.Add([double]$row.ms) }
            }
            'action.dispatch' {
                if ($null -ne $row.ms) { $dispatchMs.Add([double]$row.ms) }
            }
            'screen.reaction' {
                if ($null -ne $row.ms) { $reactionMs.Add([double]$row.ms) }
            }
            'step.cycle' {
                if ($null -ne $row.ms) { $gapMs.Add([double]$row.ms) }
                $stepRows.Add($row)
            }
            'agent.finish' {
                $finishRows.Add($row)
            }
        }
    }
}

Write-Host 'Local event timing and task statistics only; not a provider latency benchmark or billing statement.'

$allLivePairs = New-Object System.Collections.Generic.List[object]
if ($liveRows.Count -gt 0) {
    $groups = @($liveRows | Group-Object Session | Sort-Object { ($_.Group | Sort-Object Time | Select-Object -Last 1).Time } -Descending |
        Select-Object -First $LatestSessions)
    foreach ($group in $groups) {
        $events = @($group.Group | Sort-Object Milliseconds)
        Write-Host ("Session {0} | {1} | {2}" -f $group.Name, $events[0].Mode, $events[0].Model)
        $events | Select-Object Milliseconds,Marker,Value | Format-Table -AutoSize
        $onset = $null; $turn = $null; $local = $null; $interrupt = $null; $takeover = $null; $stopReq = $null
        $earlyAction = $null; $text = $false; $audio = $false; $action = $false
        $pairs = @(foreach ($e in $events) {
            switch ($e.Marker) {
                'local_onset' { $onset = $e.Milliseconds; $local = $null; $turn = $null; $earlyAction = $null; $text = $false; $audio = $false; $action = $false }
                'local_end' { $local = $e.Milliseconds }
                'first_action_dispatched' {
                    if (!$action) {
                        $action = $true
                        if ($null -ne $onset -and $e.Milliseconds -ge $onset) {
                            [pscustomobject]@{Metric='local onset -> first action'; Milliseconds=($e.Milliseconds - $onset)}
                        }
                        if ($null -ne $turn -and $e.Milliseconds -ge $turn) {
                            [pscustomobject]@{Metric='service turn end -> first action'; Milliseconds=($e.Milliseconds - $turn)}
                        } elseif ($null -eq $turn) {
                            $earlyAction = $e.Milliseconds
                        }
                    }
                }
                'turn_end' {
                    $turn = $e.Milliseconds; $text = $false; $audio = $false
                    if ($null -ne $local -and $turn -ge $local) {
                        [pscustomobject]@{Metric='local detector end -> service turn end'; Milliseconds=($turn - $local)}
                    }
                    if ($null -ne $earlyAction) {
                        [pscustomobject]@{Metric='service turn end -> first action (early lead < 0)'; Milliseconds=($earlyAction - $turn)}
                        $earlyAction = $null
                    }
                    $local = $null
                }
                'first_text' {
                    if ($null -ne $turn -and !$text -and $e.Milliseconds -ge $turn) {
                        [pscustomobject]@{Metric='service turn end -> first text'; Milliseconds=($e.Milliseconds - $turn)}
                        $text = $true
                    }
                }
                'first_audio_packet' {
                    if ($null -ne $turn -and !$audio -and $e.Milliseconds -ge $turn) {
                        [pscustomobject]@{Metric='service turn end -> first audio packet'; Milliseconds=($e.Milliseconds - $turn)}
                        $audio = $true
                    }
                }
                'interrupt_requested' { $interrupt = $e.Milliseconds; $turn = $null }
                'playback_cleared' {
                    if ($null -ne $interrupt -and $e.Milliseconds -ge $interrupt) {
                        [pscustomobject]@{Metric='interrupt request -> browser queue cleared'; Milliseconds=($e.Milliseconds - $interrupt)}
                        $interrupt = $null
                    }
                }
                'takeover_requested' { $takeover = $e.Milliseconds }
                'takeover_paused' {
                    if ($null -ne $takeover -and $e.Milliseconds -ge $takeover) {
                        [pscustomobject]@{Metric='takeover request -> input paused'; Milliseconds=($e.Milliseconds - $takeover)}
                        $takeover = $null
                    }
                }
                'stop_requested' { $stopReq = $e.Milliseconds }
                'input_stopped' {
                    if ($null -ne $stopReq -and $e.Milliseconds -ge $stopReq) {
                        [pscustomobject]@{Metric='stop request -> input stopped'; Milliseconds=($e.Milliseconds - $stopReq)}
                        $stopReq = $null
                    }
                }
            }
        })
        foreach ($p in $pairs) { $allLivePairs.Add($p) }
        if ($pairs.Count -gt 0) { $pairs | Format-Table -AutoSize }
        else { Write-Host 'No complete marker pairs; missing data is not zero latency.' }
    }

    if ($allLivePairs.Count -gt 0) {
        Write-Host 'Live Latency Summary (P50 / P95 ms):'
        $liveSummary = @($allLivePairs | Group-Object Metric | ForEach-Object {
            $vals = @($_.Group | ForEach-Object { [double]$_.Milliseconds })
            [pscustomobject]@{
                Metric = $_.Name
                Count = $vals.Count
                P50_ms = Get-Percentile $vals 50
                P95_ms = Get-Percentile $vals 95
            }
        })
        $liveSummary | Format-Table -AutoSize
    }
} else {
    Write-Host 'No live voice metrics in inspected logs.'
}

# Desktop action cycle and multi-step run baseline summary
$stageStats = New-Object System.Collections.Generic.List[object]
foreach ($item in @(
    @{ Name='screen.capture'; Vals=$captureMs },
    @{ Name='vision.ask'; Vals=$askMs },
    @{ Name='action.dispatch'; Vals=$dispatchMs },
    @{ Name='screen.reaction'; Vals=$reactionMs },
    @{ Name='step.gap (action->settled->next)'; Vals=$gapMs }
)) {
    if ($item.Vals.Count -gt 0) {
        $arr = $item.Vals.ToArray()
        $stageStats.Add([pscustomobject]@{
            Stage = $item.Name
            Count = $arr.Count
            P50_ms = Get-Percentile $arr 50
            P95_ms = Get-Percentile $arr 95
        })
    }
}
if ($stageStats.Count -gt 0) {
    Write-Host 'Desktop Step Timing Summary (P50 / P95 ms):'
    $stageStats | Format-Table -AutoSize
}

if ($finishRows.Count -gt 0) {
    $recentRuns = @($finishRows | Sort-Object ts -Descending | Select-Object -First $LatestRuns)
    $completed = @($recentRuns | Where-Object { $_.detail -eq 'Completed' }).Count
    $durations = @($recentRuns | Where-Object { $null -ne $_.ms } | ForEach-Object { [double]$_.ms })
    $reusedTotal = 0; $fastPathTotal = 0; $callsTotal = 0; $takeoverTotal = 0
    $failReasons = @{}
    foreach ($r in $recentRuns) {
        if ($r.fields) {
            if ($r.fields.reused_frames -match '^\d+$') { $reusedTotal += [int]$r.fields.reused_frames }
            if ($r.fields.uia_fastpath -match '^\d+$') { $fastPathTotal += [int]$r.fields.uia_fastpath }
            if ($r.fields.model_calls -match '^\d+$') { $callsTotal += [int]$r.fields.model_calls }
            if ($r.fields.takeover_pauses -match '^\d+$') { $takeoverTotal += [int]$r.fields.takeover_pauses }
            if ($r.detail -ne 'Completed') {
                $reason = if ($r.fields.fail_reason) { $r.fields.fail_reason } else { $r.detail }
                $failReasons[$reason] = ([int]$failReasons[$reason]) + 1
            }
        } elseif ($r.detail -ne 'Completed') {
            $failReasons[$r.detail] = ([int]$failReasons[$r.detail]) + 1
        }
    }
    Write-Host ("Task Runs (latest {0}): success={1}/{0} ({2:P0}), duration P50={3}ms P95={4}ms, modelCalls={5}, reusedFrames={6}, uiaFastPath={7}, takeoverPauses={8}" -f `
        $recentRuns.Count, $completed, ($completed / [math]::Max(1, $recentRuns.Count)),
        (Get-Percentile $durations 50), (Get-Percentile $durations 95),
        $callsTotal, $reusedTotal, $fastPathTotal, $takeoverTotal)
    if ($failReasons.Count -gt 0) {
        Write-Host 'Non-completed outcomes:'
        $failReasons.GetEnumerator() | ForEach-Object { [pscustomobject]@{ Reason=$_.Key; Count=$_.Value } } | Format-Table -AutoSize
    }
}

Write-Host 'Audio packet and playback queue timestamps do not measure actual speaker sound. WebRTC may not expose a separate audio packet marker.'
