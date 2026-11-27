$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path $PSScriptRoot -Parent
$compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
& $compiler /nologo /target:winexe /platform:x64 /optimize+ /utf8output /reference:System.Windows.Forms.dll /reference:System.Drawing.dll /reference:System.Core.dll "/win32manifest:$PSScriptRoot\app.manifest" "/out:$projectRoot\MDFExtractor.exe" "$PSScriptRoot\MDFExtractor.cs"
if ($LASTEXITCODE -ne 0) { throw 'Compilation failed' }
Write-Output "Built: $projectRoot\MDFExtractor.exe"
