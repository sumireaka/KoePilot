param([switch]$StartWithWindows, [switch]$NoShortcut)
$ErrorActionPreference = 'Stop'

$source = $PSScriptRoot
if (-not (Test-Path -LiteralPath (Join-Path $source 'AirCue.exe'))) {
    $bin = Join-Path $source 'bin'
    if (Test-Path -LiteralPath (Join-Path $bin 'AirCue.exe')) { $source = $bin }
}
if (-not (Test-Path -LiteralPath (Join-Path $source 'AirCue.exe'))) {
    throw 'AirCue.exe not found next to install.ps1. Extract the portable package first.'
}

$target = Join-Path $env:LOCALAPPDATA 'Programs\AirCue'
New-Item -ItemType Directory -Force -Path $target | Out-Null
$files = @(
    'AirCue.exe', 'cptdive_core.dll', 'Microsoft.Web.WebView2.Core.dll', 'WebView2Loader.dll',
    'camp-zh.onnx', 'sherpa-onnx-c-api.dll', 'onnxruntime.dll', 'README.md',
    'LICENSE-APACHE', 'LICENSE-MIT', 'SayHand-LICENSE.txt', 'Speaker-NOTICES.txt',
    'WebView2-LICENSE.txt', 'WebView2-NOTICE.txt'
)
foreach ($name in $files) {
    $src = Join-Path $source $name
    if (Test-Path -LiteralPath $src) { Copy-Item -LiteralPath $src -Destination (Join-Path $target $name) -Force }
}

if (-not $NoShortcut) {
    $shell = New-Object -ComObject WScript.Shell
    $menu = Join-Path ([Environment]::GetFolderPath('Programs')) 'AirCue.lnk'
    $link = $shell.CreateShortcut($menu)
    $link.TargetPath = Join-Path $target 'AirCue.exe'
    $link.WorkingDirectory = $target
    $link.IconLocation = (Join-Path $target 'AirCue.exe') + ',0'
    $link.Description = 'AirCue 实时语音桌面助手'
    $link.Save()
    Write-Host "Start Menu shortcut: $menu"
    if ($StartWithWindows) {
        $startup = Join-Path ([Environment]::GetFolderPath('Startup')) 'AirCue.lnk'
        $auto = $shell.CreateShortcut($startup)
        $auto.TargetPath = Join-Path $target 'AirCue.exe'
        $auto.WorkingDirectory = $target
        $auto.Description = 'AirCue 实时语音桌面助手'
        $auto.Save()
        Write-Host "Startup shortcut: $startup"
    }
}
Write-Host "Installed AirCue to $target"
Write-Host "Settings, history and logs stay in $env:LOCALAPPDATA\AirCue"
