$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$source = Join-Path $root 'src\HyperXMicMonitor.cs'
$bin = Join-Path $root 'bin'
$output = Join-Path $bin 'HyperXMicMonitor.exe'
$compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'

if (-not (Test-Path $compiler)) { throw "System C# compiler not found: $compiler" }
New-Item -ItemType Directory -Path $bin -Force | Out-Null
& $compiler /nologo /target:winexe /optimize+ /platform:x64 /out:$output `
    /reference:System.dll /reference:System.Core.dll /reference:System.Web.Extensions.dll /reference:System.Xml.dll $source
if ($LASTEXITCODE -ne 0 -or -not (Test-Path $output)) { throw 'Monitor compilation failed.' }
Write-Host "Built: $output"
