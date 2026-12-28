param([switch]$PurgeData)
$ErrorActionPreference = 'Stop'

Get-Process -Name KoePilot -ErrorAction SilentlyContinue | ForEach-Object {
    try { Stop-Process -Id $_.Id -Force } catch { }
}
Start-Sleep -Milliseconds 500

$links = @(
    (Join-Path ([Environment]::GetFolderPath('Programs')) 'KoePilot.lnk'),
    (Join-Path ([Environment]::GetFolderPath('Startup')) 'KoePilot.lnk')
)
foreach ($link in $links) {
    if (Test-Path -LiteralPath $link) { Remove-Item -LiteralPath $link -Force; Write-Host "Removed $link" }
}

$target = Join-Path $env:LOCALAPPDATA 'Programs\KoePilot'
if (Test-Path -LiteralPath $target) {
    Remove-Item -LiteralPath $target -Recurse -Force
    Write-Host "Removed program files: $target"
}
if ($PurgeData) {
    $data = Join-Path $env:LOCALAPPDATA 'KoePilot'
    if (Test-Path -LiteralPath $data) { Remove-Item -LiteralPath $data -Recurse -Force; Write-Host "Removed user data: $data" }
    Write-Host 'API keys (.dat), voiceprint, history, memories and logs were removed.'
} else {
    Write-Host "Kept user data in $env:LOCALAPPDATA\KoePilot (use -PurgeData to remove it)."
}
