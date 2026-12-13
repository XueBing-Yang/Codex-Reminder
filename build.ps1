[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$sdkEntry = dotnet --list-sdks | Select-Object -Last 1
if ($sdkEntry -notmatch '^([^ ]+) \[(.+)\]$') {
    throw 'Install a .NET SDK (8.0 or newer) to build the Windows executable.'
}

$compiler = Join-Path $Matches[2] "$($Matches[1])\Roslyn\bincore\csc.dll"
$output = Join-Path $PSScriptRoot 'dist'
$null = New-Item -ItemType Directory -Path $output -Force
$exe = Join-Path $output 'Codex-Reminder.exe'
$references = 'mscorlib', 'System', 'System.Core', 'System.Drawing', 'System.Windows.Forms',
    'System.Web.Extensions', 'System.Net.Http', 'System.Security'
$referenceArgs = $references | ForEach-Object { "/reference:$framework\$_.dll" }
$source = Get-ChildItem -LiteralPath (Join-Path $PSScriptRoot 'src'),
    (Join-Path $PSScriptRoot 'third_party\QRCoder') -Filter '*.cs' -File

dotnet $compiler /noconfig /nostdlib+ /nologo /nowarn:0612 /target:winexe /platform:anycpu /optimize+ /deterministic+ `
    /codepage:65001 "/out:$exe" "/win32manifest:$PSScriptRoot\src\app.manifest" `
    "/resource:$PSScriptRoot\third_party\QRCoder\LICENSE.txt,QRCoder-LICENSE.txt" `
    @referenceArgs $source.FullName
if ($LASTEXITCODE -ne 0) {
    throw "Compiler exited with code $LASTEXITCODE."
}

Get-Item -LiteralPath $exe

