[CmdletBinding()]
param(
    [string] $OpenSsl = 'C:\Program Files\Git\mingw64\bin\openssl.exe',
    [switch] $ExpectClientBlocked
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$archive = Join-Path $root 'dist\FrpGUI-win-x64.zip'
if (-not (Test-Path -LiteralPath $archive -PathType Leaf)) { throw 'Build the offline ZIP first.' }
if (-not (Test-Path -LiteralPath $OpenSsl -PathType Leaf)) { throw 'Set -OpenSsl to the path to a Windows OpenSSL executable.' }

$trialName = '{0}{1} FrpGUI {2}' -f [char]0x9A8C, [char]0x6536, [Guid]::NewGuid().ToString('N').Substring(0, 8)
$trial = Join-Path (Join-Path $root 'build') $trialName
Expand-Archive -LiteralPath $archive -DestinationPath $trial
Write-Output "Test directory: $trial"
$key = Join-Path $trial 'test.key'
$crt = Join-Path $trial 'test.crt'
$pfx = Join-Path $trial 'test.pfx'
& $OpenSsl req -x509 -newkey rsa:2048 -sha256 -nodes -days 1 -subj '/CN=tls.test' -keyout $key -out $crt
if ($LASTEXITCODE -ne 0) { throw 'Could not generate a loopback TLS fixture.' }
& $OpenSsl pkcs12 -export -inkey $key -in $crt -keypbe PBE-SHA1-3DES -certpbe PBE-SHA1-3DES -macalg sha1 -passout pass:smoke-test -out $pfx
if ($LASTEXITCODE -ne 0) { throw 'Could not export the test certificate.' }

$compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$source = Join-Path $root 'src'
$runner = Join-Path $trial 'Smoke.exe'
$files = @((Get-ChildItem -LiteralPath $source -Filter '*.cs').FullName) + @(Join-Path $PSScriptRoot 'Smoke.cs')
$options = @('/nologo', '/target:exe', '/langversion:5', '/platform:x64', '/codepage:65001',
    '/main:FrpGui.Smoke', "/win32manifest:$(Join-Path $source 'app.manifest')", "/out:$runner",
    "/win32icon:$(Join-Path $source 'FrpGUI.ico')",
    '/reference:System.dll', '/reference:System.Core.dll', '/reference:System.Drawing.dll',
    '/reference:System.Windows.Forms.dll', '/reference:System.Runtime.Serialization.dll', '/reference:System.Web.Extensions.dll')
& $compiler @options @files
if ($LASTEXITCODE -ne 0) { throw 'Could not compile the smoke test.' }
Copy-Item -LiteralPath (Join-Path $source 'FrpGUI.exe.config') -Destination "$runner.config"
$runArguments = @($trial, $pfx)
if ($ExpectClientBlocked) { $runArguments += '--server-only' }
& $runner @runArguments
if ($LASTEXITCODE -ne 0) { throw "Smoke test failed with exit code $LASTEXITCODE. See $trial." }
