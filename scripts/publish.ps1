# Builds the Windows app into dist/windows, together with FFmpeg. This is the only place for finished builds.
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
& "$PSScriptRoot\get-ffmpeg.ps1"
$out = Join-Path $root 'dist\windows'
if (Get-Process CameraVideoManager -ErrorAction SilentlyContinue | Where-Object { $_.Path -like "$out\*" }) { throw 'Close Camera Video Manager first, then run this again.' }
dotnet publish "$root\src\App" -c Release -r win-x64 --self-contained -o $out --nologo -v q
if ($LASTEXITCODE -ne 0) { throw 'Build failed.' }
New-Item -ItemType Directory -Force "$out\ffmpeg" | Out-Null
$bin = (Get-ChildItem "$root\tools\ffmpeg\*\bin" -Directory | Select-Object -First 1).FullName
Copy-Item "$bin\ffmpeg.exe", "$bin\ffprobe.exe" "$out\ffmpeg"
"Ready: $out\CameraVideoManager.exe"
