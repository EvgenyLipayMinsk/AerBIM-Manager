$ErrorActionPreference = 'Stop'
$root = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
$msbuild = & $vswhere -latest -requires Microsoft.Component.MSBuild -find 'MSBuild\**\Bin\MSBuild.exe' | Select-Object -First 1
$csc = Join-Path (Split-Path $msbuild) 'Roslyn\csc.exe'
$testOutput = Join-Path $env:TEMP ('AerBIM-SmId-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $testOutput | Out-Null
& $csc /nologo /utf8output /codepage:65001 /target:exe "/out:$testOutput\smoke.exe" (Join-Path $root 'Core\SmId\SmIdRules.cs') (Join-Path $PSScriptRoot 'Smoke.cs')
if ($LASTEXITCODE -ne 0) { throw 'SmId test compilation failed' }
[Console]::OutputEncoding = [Text.Encoding]::UTF8
& "$testOutput\smoke.exe"
if ($LASTEXITCODE -ne 0) { throw 'SmId tests failed' }
