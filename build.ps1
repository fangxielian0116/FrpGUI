[CmdletBinding(DefaultParameterSetName = 'Release')]
param(
    [string] $FrpArchive,
    [string] $XrayArchive,
    [Parameter(ParameterSetName = 'GuiOnly')][switch] $GuiOnly,
    [Parameter(ParameterSetName = 'Debug')][switch] $RunDebug
)

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$source = Join-Path $root 'src'
$buildRoot = Join-Path $root 'build'
$app = Join-Path $buildRoot $(if ($RunDebug) { 'debug' } else { 'app' })
$dist = Join-Path $root 'dist'
$exe = Join-Path $app 'FrpGUI.exe'
$compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path -LiteralPath $compiler -PathType Leaf)) {
    throw '.NET Framework 4.8 and the x64 C# compiler are required.'
}

New-Item -ItemType Directory -Path $app -Force | Out-Null
$sources = @(Get-ChildItem -LiteralPath $source -Filter '*.cs' -File | ForEach-Object FullName)
$manifest = Join-Path $source 'app.manifest'
$icon = Join-Path $source 'FrpGUI.ico'
$compilerOptions = @(
    '/nologo', '/target:winexe', '/platform:x64', '/langversion:5', '/codepage:65001', '/warn:4',
    "/out:$exe", "/win32manifest:$manifest", "/win32icon:$icon", '/reference:System.dll', '/reference:System.Core.dll',
    '/reference:System.Drawing.dll', '/reference:System.Windows.Forms.dll', '/reference:System.Runtime.Serialization.dll'
    '/reference:System.Web.Extensions.dll'
)
if ($RunDebug) {
    $compilerOptions += @('/debug:full', '/optimize-', '/define:DEBUG,TRACE')
} else {
    $compilerOptions += '/optimize+'
}
& $compiler @compilerOptions @sources
if ($LASTEXITCODE -ne 0) { throw "C# compilation failed ($LASTEXITCODE)." }
Copy-Item -LiteralPath (Join-Path $source 'FrpGUI.exe.config') -Destination $app -Force

$exeSize = (Get-Item -LiteralPath $exe).Length
if ($exeSize -gt 512KB) { throw "GUI exceeds 512 KiB ($exeSize bytes)." }
Write-Output "GUI: $exe ($exeSize bytes)"
if ($GuiOnly) { return }

$version = '0.72.0'
$archiveName = "frp_${version}_windows_amd64.zip"
$sha256 = '5197c1b69564089cdc229fc1260a0e25db1e722b1b7db45fe1542c3c43edf9ae'
if ($FrpArchive) {
    $archivePath = (Resolve-Path -LiteralPath $FrpArchive).Path
} else {
    $archivePath = Join-Path $buildRoot $archiveName
    if (-not (Test-Path -LiteralPath $archivePath -PathType Leaf)) {
        $download = $archivePath + '.download'
        try {
            $url = "https://github.com/fatedier/frp/releases/download/v$version/$archiveName"
            Invoke-WebRequest -UseBasicParsing -TimeoutSec 90 -Uri $url -OutFile $download
            if ((Get-FileHash -Algorithm SHA256 -LiteralPath $download).Hash -ne $sha256) {
                throw 'The downloaded FRP archive fails the official SHA-256 check.'
            }
            Move-Item -LiteralPath $download -Destination $archivePath
        } finally {
            if (Test-Path -LiteralPath $download) { Remove-Item -LiteralPath $download -Force }
        }
    }
}
if ((Get-FileHash -Algorithm SHA256 -LiteralPath $archivePath).Hash -ne $sha256) {
    throw "FRP archive fails the official SHA-256 check: $archivePath"
}

Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem
$core = Join-Path $app 'frp'
New-Item -ItemType Directory -Path $core -Force | Out-Null
$frp = [IO.Compression.ZipFile]::OpenRead($archivePath)
$coreFiles = @('frpc.exe', 'frps.exe', 'LICENSE')
try {
    $prefix = [IO.Path]::GetFileNameWithoutExtension($archiveName)
    foreach ($file in $coreFiles) {
        $entry = $frp.GetEntry("$prefix/$file")
        if ($null -eq $entry) { throw "The official archive is missing $file." }
        [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, (Join-Path $core $file), $true)
    }
    $notice = $frp.GetEntry("$prefix/NOTICE")
    if ($null -ne $notice) {
        [IO.Compression.ZipFileExtensions]::ExtractToFile($notice, (Join-Path $core 'NOTICE'), $true)
        $coreFiles += 'NOTICE'
    }
} finally { $frp.Dispose() }

$xrayVersion = '26.11.9'
$xrayHash = '1262522266337b824f07beb8e1375786b437683b3890105469088f8e17e0a69d'
$xrayPath = if ($XrayArchive) { (Resolve-Path -LiteralPath $XrayArchive).Path } else { Join-Path $buildRoot "Xray-v$xrayVersion-windows-64.zip" }
if (-not (Test-Path -LiteralPath $xrayPath -PathType Leaf)) {
    $download = "$xrayPath.$([Guid]::NewGuid().ToString('N')).download"
    try {
        Invoke-WebRequest -UseBasicParsing -TimeoutSec 120 -Uri "https://github.com/XTLS/Xray-core/releases/download/v$xrayVersion/Xray-windows-64.zip" -OutFile $download
        if ((Get-FileHash -LiteralPath $download -Algorithm SHA256).Hash -ne $xrayHash) { throw 'Xray download checksum mismatch.' }
        Move-Item -LiteralPath $download -Destination $xrayPath
    } finally { if (Test-Path -LiteralPath $download) { Remove-Item -LiteralPath $download -Force } }
}
if ((Get-FileHash -LiteralPath $xrayPath -Algorithm SHA256).Hash -ne $xrayHash) { throw 'Xray archive checksum mismatch.' }
$xrayDir = Join-Path $app 'xray'
New-Item -ItemType Directory -Path $xrayDir -Force | Out-Null
$xray = [IO.Compression.ZipFile]::OpenRead($xrayPath)
$xrayFiles = @('xray.exe', 'LICENSE', 'geoip.dat', 'geosite.dat')
try {
    foreach ($file in $xrayFiles) {
        [IO.Compression.ZipFileExtensions]::ExtractToFile($xray.GetEntry($file), (Join-Path $xrayDir $file), $true)
    }
} finally { $xray.Dispose() }

if ($RunDebug) {
    $running = Start-Process -FilePath $exe -WorkingDirectory $app -WindowStyle Normal -PassThru
    Write-Output "Debug UI started (PID $($running.Id)): $exe"
    return
}

New-Item -ItemType Directory -Path $dist -Force | Out-Null
$zipPath = Join-Path $dist 'FrpGUI-win-x64.zip'
$zipTemp = "$zipPath.$([Guid]::NewGuid().ToString('N')).tmp"
try {
    $zip = [IO.Compression.ZipFile]::Open($zipTemp, [IO.Compression.ZipArchiveMode]::Create)
    try {
        $files = [ordered]@{
            'FrpGUI.exe' = $exe
            'FrpGUI.exe.config' = Join-Path $app 'FrpGUI.exe.config'
            'README.md' = Join-Path $root 'README.md'
            'docs/frpgui-tcp.png' = Join-Path $root 'docs/frpgui-tcp.png'
        }
        foreach ($file in $coreFiles) { $files["frp/$file"] = Join-Path $core $file }
        foreach ($file in $xrayFiles) { $files["xray/$file"] = Join-Path $xrayDir $file }
        foreach ($file in $files.GetEnumerator()) {
            [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, $file.Value, $file.Key, [IO.Compression.CompressionLevel]::Optimal) | Out-Null
        }
    } finally { $zip.Dispose() }
    $zipSize = (Get-Item -LiteralPath $zipTemp).Length
    if ($zipSize -gt 40MB) { throw "Offline ZIP exceeds 40 MiB ($zipSize bytes)." }
    Move-Item -LiteralPath $zipTemp -Destination $zipPath -Force
} finally {
    if (Test-Path -LiteralPath $zipTemp) { Remove-Item -LiteralPath $zipTemp -Force }
}
Write-Output "Offline ZIP: $zipPath ($zipSize bytes)"
