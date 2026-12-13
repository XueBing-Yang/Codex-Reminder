[CmdletBinding()]
param(
    [string]$OutputPath = (Join-Path $PSScriptRoot 'dist\Codex-Reminder.exe')
)

$ErrorActionPreference = 'Stop'
$framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$sdkEntry = dotnet --list-sdks | Select-Object -Last 1
if ($sdkEntry -notmatch '^([^ ]+) \[(.+)\]$') {
    throw 'Install a .NET SDK (8.0 or newer) to build the Windows executable.'
}

$compiler = Join-Path $Matches[2] "$($Matches[1])\Roslyn\bincore\csc.dll"
$exe = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputPath)
$outputDirectory = Split-Path -Parent $exe
$buildDirectory = Join-Path $outputDirectory ('.build-' + [guid]::NewGuid().ToString('N'))
$stagedExe = Join-Path $buildDirectory (Split-Path -Leaf $exe)
$null = New-Item -ItemType Directory -Path $buildDirectory -Force
$references = 'mscorlib', 'System', 'System.Core', 'System.Drawing', 'System.Windows.Forms',
    'System.Web.Extensions', 'System.Net.Http', 'System.Security'
$referenceArgs = $references | ForEach-Object { "/reference:$framework\$_.dll" }
$source = Get-ChildItem -LiteralPath (Join-Path $PSScriptRoot 'src'),
    (Join-Path $PSScriptRoot 'third_party\QRCoder') -Filter '*.cs' -File

try {
    dotnet $compiler /noconfig /nostdlib+ /nologo /nowarn:0612 /target:winexe /platform:anycpu /optimize+ /deterministic+ `
        /codepage:65001 "/out:$stagedExe" "/win32manifest:$PSScriptRoot\src\app.manifest" `
        "/resource:$PSScriptRoot\third_party\QRCoder\LICENSE.txt,QRCoder-LICENSE.txt" `
        @referenceArgs $source.FullName
    if ($LASTEXITCODE -ne 0) {
        throw "Compiler exited with code $LASTEXITCODE."
    }

    if (Test-Path -LiteralPath $exe) {
        [System.IO.File]::Replace($stagedExe, $exe, [NullString]::Value)
    } else {
        [System.IO.File]::Move($stagedExe, $exe)
    }
} finally {
    if (Test-Path -LiteralPath $stagedExe) {
        Remove-Item -LiteralPath $stagedExe -Force
    }
    Remove-Item -LiteralPath $buildDirectory -Force
}

Get-Item -LiteralPath $exe

