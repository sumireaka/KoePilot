[CmdletBinding()]
param([switch]$Test, [switch]$Package, [switch]$Staging)
$ErrorActionPreference = 'Stop'
$framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$csc = Join-Path $framework 'csc.exe'
if (!(Test-Path -LiteralPath $csc)) { throw 'Use 64-bit Windows 10/11 with .NET Framework 4.8.' }

Push-Location $PSScriptRoot
try {
    $bin = Join-Path $PSScriptRoot $(if ($Staging) { 'obj\stage' } else { 'bin' })
    $null = New-Item -ItemType Directory -Force -Path $bin
    $exe = Join-Path $bin 'KoePilot.exe'
    # Only the loader and managed SDK ship with the app. Edge supplies the WebRTC runtime.
    $version = '1.0.4402.50'
    $expected = 'CE932A5FC2E49A050839434EEC3D31F8FF0B7CB8E2FFCC79CB541B256F4B1F2B'
    $null = New-Item -ItemType Directory -Force -Path 'obj'
    $packageFile = Join-Path $PSScriptRoot 'obj\webview2.nupkg'
    if (!(Test-Path -LiteralPath $packageFile) -or (Get-FileHash $packageFile -Algorithm SHA256).Hash -ne $expected) {
        $url = "https://api.nuget.org/v3-flatcontainer/microsoft.web.webview2/$version/microsoft.web.webview2.$version.nupkg"
        Write-Host "Restoring Microsoft.Web.WebView2 $version from NuGet..."
        Invoke-WebRequest -UseBasicParsing -Uri $url -OutFile $packageFile
    }
    if ((Get-FileHash $packageFile -Algorithm SHA256).Hash -ne $expected) { throw 'WebView2 SDK SHA-256 mismatch.' }
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $dependencies = @{
        'lib/net462/Microsoft.Web.WebView2.Core.dll' = 'Microsoft.Web.WebView2.Core.dll'
        'runtimes/win-x64/native/WebView2Loader.dll' = 'WebView2Loader.dll'
        'LICENSE.txt' = 'WebView2-LICENSE.txt'
        'NOTICE.txt' = 'WebView2-NOTICE.txt'
    }
    $archive = [IO.Compression.ZipFile]::OpenRead($packageFile)
    try {
        foreach ($item in $dependencies.GetEnumerator()) {
            $file = Join-Path $bin $item.Value
            [IO.Compression.ZipFileExtensions]::ExtractToFile($archive.GetEntry($item.Key), $file, $true)
        }
    } finally { $archive.Dispose() }
    # Restore the CPU speaker extractor and the Mandarin 16 kHz embedding model.
    function Restore-SpeakerDependency([string]$file,[string]$url,[string]$sha) {
        if ((Test-Path -LiteralPath $file) -and (Get-FileHash -LiteralPath $file).Hash -eq $sha) { return }
        Write-Host "Restoring $file..."
        Invoke-WebRequest -UseBasicParsing -Uri $url -OutFile $file
        if ((Get-FileHash -LiteralPath $file).Hash -ne $sha) { throw "SHA-256 mismatch in $file" }
    }
    $null=New-Item -ItemType Directory -Path 'obj\speaker' -Force
    $runtimePackage=Join-Path $PSScriptRoot 'obj\speaker\runtime.nupkg'
    Restore-SpeakerDependency $runtimePackage 'https://api.nuget.org/v3-flatcontainer/org.k2fsa.sherpa.onnx.runtime.win-x64/1.12.40/org.k2fsa.sherpa.onnx.runtime.win-x64.1.12.40.nupkg' '2AB07F7803DB2CA063A76BAF8988779FEB38A126540C244BBBA38142FC152925'
    Restore-SpeakerDependency 'obj\speaker\camp-zh.onnx' 'https://github.com/k2-fsa/sherpa-onnx/releases/download/speaker-recongition-models/3dspeaker_speech_campplus_sv_zh-cn_16k-common.onnx' 'E6AF4D4C444F3DAB01D991BB9B7D5AF98EB979E329F6C8880A19D5553561ED25'
    $speakerRuntime=@('sherpa-onnx-c-api.dll','onnxruntime.dll')
    $archive=[IO.Compression.ZipFile]::OpenRead($runtimePackage)
    try {
        foreach ($dll in $speakerRuntime) {
            [IO.Compression.ZipFileExtensions]::ExtractToFile($archive.GetEntry("runtimes/win-x64/native/$dll"), (Join-Path $bin $dll), $true)
        }
    } finally { $archive.Dispose() }
    Copy-Item 'obj\speaker\camp-zh.onnx' $bin -Force
    $refs = @('System.Drawing', 'System.Windows.Forms', 'System.Net.Http', 'System.Web.Extensions',
        'System.Security', 'System.Xaml', 'WPF\WindowsBase', 'WPF\PresentationCore',
        'WPF\PresentationFramework', 'WPF\System.Speech', 'WPF\UIAutomationClient', 'WPF\UIAutomationTypes')
    $flags = @('/nologo', '/langversion:5', '/codepage:65001', '/optimize+', '/platform:x64', '/warn:4',
        '/win32manifest:KoePilot.manifest', '/resource:Panel.xaml,Panel.xaml', '/resource:Peer.html,Peer.html',
        '/win32icon:KoePilot.ico', "/r:$bin\Microsoft.Web.WebView2.Core.dll")
    $flags += $refs | ForEach-Object { '/r:' + (Join-Path $framework ($_ + '.dll')) }
    # Project Windows.Media.Control for local playback. No browser extension or SDK.
    $runtime = Join-Path $env:WINDIR 'Microsoft.NET\assembly\GAC_MSIL'
    foreach ($assembly in 'System.Runtime','System.Runtime.WindowsRuntime','System.Runtime.InteropServices.WindowsRuntime') {
        $dll = Get-ChildItem "$runtime\$assembly\*\$assembly.dll" | Select-Object -First 1
        if (!$dll) { throw "Missing .NET projection: $assembly" }
        $flags += '/r:' + $dll.FullName
    }
    foreach ($part in 'Foundation','Globalization','Graphics','Media','Storage') {
        $flags += "/r:$env:WINDIR\System32\WinMetadata\Windows.$part.winmd"
    }
    $core = Join-Path $bin 'cptdive_core.dll'
    $cargo = Get-Command cargo.exe -ErrorAction SilentlyContinue
    if ($cargo) {
        $manifest = Join-Path $PSScriptRoot '..\Core\Cargo.toml'
        $targetDir = if ($env:CARGO_TARGET_DIR) { $env:CARGO_TARGET_DIR } else { Join-Path $PSScriptRoot 'obj\core' }
        if ($Test -or $Package) {
            & $cargo.Source test --lib --locked --manifest-path $manifest --target-dir $targetDir
            if ($LASTEXITCODE) { throw 'Rust core tests failed.' }
        }
        & $cargo.Source rustc --release --locked --lib --crate-type cdylib --manifest-path $manifest --target-dir $targetDir
        if ($LASTEXITCODE) { throw 'Rust core build failed.' }
        Copy-Item -LiteralPath (Join-Path $targetDir 'release\cptdive_core.dll') -Destination $core -Force
        $flags += '/define:AIR_CUE_CORE'
    } elseif ($Package) {
        throw 'Install a 64-bit Windows Rust toolchain (1.85+) before building release packages.'
    } else { Write-Warning 'Development build without Rust core. Windows checks remain active.' }
    $sources = @(Get-ChildItem -LiteralPath . -Filter '*.cs' | Where-Object Name -NotLike '*Tests.cs' | ForEach-Object Name)
    & $csc @flags /target:winexe "/out:$exe" @sources
    if ($LASTEXITCODE -ne 0) { throw 'Build failed.' }
    Write-Host "Built $exe"
    if ($Test -or $Package) {
        $node = Get-Command node.exe -ErrorAction SilentlyContinue
        if ($node) {
            & $node.Source .\MicGateTests.js
            if ($LASTEXITCODE) { throw 'Microphone gate tests failed.' }
        } else { Write-Warning 'Node.js missing. Skipping synthetic microphone tests.' }
        $runner = Join-Path $bin 'KoePilot.Tests.exe'
        & $csc @flags /target:exe /main:KoePilot.Windows.Tests "/out:$runner" *.cs
        if ($LASTEXITCODE -ne 0) { throw 'Test build failed.' }
        & $runner
        if ($LASTEXITCODE -ne 0) { throw 'Tests failed.' }
    }
    if ($Package) {
        $dist = Join-Path $PSScriptRoot 'dist'
        $null = New-Item -ItemType Directory -Force -Path $dist
        $zip = Join-Path $dist 'KoePilot-Windows-x64.zip'
        $licenses = @('..\LICENSE','..\NOTICE','..\LICENSE-MIT','..\LICENSE-APACHE') | Where-Object { Test-Path -LiteralPath $_ }
        if ($licenses.Count -eq 0) { throw 'Missing root LICENSE file.' }
        $payload = @($exe,$core,'README.md','SayHand-LICENSE.txt','install.ps1','uninstall.ps1','measure-live.ps1','..\docs\LIVE-ACCEPTANCE.md') + $licenses
        $payload += @('Speaker-NOTICES.txt',(Join-Path $bin 'camp-zh.onnx'))
        $payload += $speakerRuntime | ForEach-Object { Join-Path $bin $_ }
        $payload += $dependencies.Values | ForEach-Object { Join-Path $bin $_ }
        Compress-Archive -LiteralPath $payload -DestinationPath $zip -Force
        @($zip) + $payload | ForEach-Object {
            (Get-FileHash -LiteralPath $_ -Algorithm SHA256).Hash.ToLowerInvariant() + '  ' + (Split-Path $_ -Leaf)
        } | Set-Content -Encoding Ascii -LiteralPath (Join-Path $dist 'SHA256SUMS.txt')
        Write-Host "Packaged $zip"
    }
} finally {
    Pop-Location
}
