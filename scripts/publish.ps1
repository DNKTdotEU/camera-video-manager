# Builds the Windows app into dist/windows, together with FFmpeg. Close the app first, or give another folder.
param([string]$Name = 'windows')
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
& "$PSScriptRoot\get-ffmpeg.ps1"
$out = Join-Path $root "dist\$Name"
dotnet publish "$root\src\App" -c Release -r win-x64 --self-contained -o $out --nologo -v q
if ($LASTEXITCODE -ne 0) { throw 'Build failed.' }
New-Item -ItemType Directory -Force "$out\ffmpeg" | Out-Null
$bin = (Get-ChildItem "$root\tools\ffmpeg\*\bin" -Directory | Select-Object -First 1).FullName
Copy-Item "$bin\ffmpeg.exe", "$bin\ffprobe.exe" "$out\ffmpeg"
"Ready: $out\CameraVideoManager.exe"
