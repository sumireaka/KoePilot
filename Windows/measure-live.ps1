[CmdletBinding()]
param(
    [string]$LogDirectory = (Join-Path $env:LOCALAPPDATA 'KoePilot\Logs'),
    [ValidateRange(1,20)][int]$LatestSessions = 2
)
$ErrorActionPreference = 'Stop'
# Read only diagnostic markers; never print general log payloads or upload anything.
if (!(Test-Path -LiteralPath $LogDirectory)) { Write-Host 'No local diagnostic logs yet.'; return }
$files = @(Get-ChildItem -LiteralPath $LogDirectory -Filter 'KoePilot-*.jsonl' -File |
    Sort-Object LastWriteTimeUtc -Descending | Select-Object -First 10)
$rows = @(foreach ($file in $files) {
    foreach ($line in [System.IO.File]::ReadLines($file.FullName)) {
        if ($line -notmatch '"event"\s*:\s*"live.metric"') { continue }
        try {
            $row = $line | ConvertFrom-Json -ErrorAction Stop
            if ($row.event -ne 'live.metric' -or !$row.fields.session -or
                $row.fields.since_start_ms -notmatch '^\d+$') { continue }
            [pscustomobject]@{
                Time = $row.ts; Session = $row.fields.session; Mode = $row.fields.mode
                Model = $row.fields.model; Milliseconds = [long]$row.fields.since_start_ms
                Marker = $row.detail
            }
        } catch { continue }
    }
})
if ($rows.Count -eq 0) { Write-Host 'No live metrics yet. First run a short call and hang up.'; return }
$groups = @($rows | Group-Object Session | Sort-Object { ($_.Group | Sort-Object Time | Select-Object -Last 1).Time } -Descending |
    Select-Object -First $LatestSessions)
Write-Host 'Local event timing only; not a provider latency benchmark or billing statement.'
foreach ($group in $groups) {
    $events = @($group.Group | Sort-Object Milliseconds)
    Write-Host ("Session {0} | {1} | {2}" -f $group.Name, $events[0].Mode, $events[0].Model)
    $events | Select-Object Milliseconds,Marker | Format-Table -AutoSize
    $turn = $null; $local = $null; $interrupt = $null; $text = $false; $audio = $false
    $pairs = @(foreach ($e in $events) {
        switch ($e.Marker) {
            'local_onset' { $local = $null; $turn = $null; $text = $false; $audio = $false }
            'local_end' { $local = $e.Milliseconds }
            'turn_end' {
                $turn = $e.Milliseconds; $text = $false; $audio = $false
                if ($null -ne $local -and $turn -ge $local) {
                    [pscustomobject]@{Metric='local detector end -> service turn end'; Milliseconds=$turn-$local}
                }
                $local = $null
            }
            'first_text' {
                if ($null -ne $turn -and !$text -and $e.Milliseconds -ge $turn) {
                    [pscustomobject]@{Metric='service turn end -> first text'; Milliseconds=$e.Milliseconds-$turn}
                    $text = $true
                }
            }
            'first_audio_packet' {
                if ($null -ne $turn -and !$audio -and $e.Milliseconds -ge $turn) {
                    [pscustomobject]@{Metric='service turn end -> first audio packet'; Milliseconds=$e.Milliseconds-$turn}
                    $audio = $true
                }
            }
            'interrupt_requested' { $interrupt = $e.Milliseconds; $turn = $null }
            'playback_cleared' {
                if ($null -ne $interrupt -and $e.Milliseconds -ge $interrupt) {
                    [pscustomobject]@{Metric='interrupt request -> browser queue cleared'; Milliseconds=$e.Milliseconds-$interrupt}
                    $interrupt = $null
                }
            }
        }
    })
    if ($pairs.Count -gt 0) { $pairs | Format-Table -AutoSize }
    else { Write-Host 'No complete marker pairs; missing data is not zero latency.' }
}
Write-Host 'Audio packet and playback queue timestamps do not measure actual speaker sound. WebRTC may not expose a separate audio packet marker.'
