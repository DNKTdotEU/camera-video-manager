# Downloads the FFmpeg build the app uses into tools/ffmpeg and verifies its checksum.
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$version = '9.1'
$sha256 = 'f9a83be8f97b8989a223a15e4af234accd0842bacf7c126af5a3aae759785e48'
$target = Join-Path $PSScriptRoot '..\tools\ffmpeg'
if (Test-Path (Join-Path $target "ffmpeg-$version-full_build\bin\ffmpeg.exe")) { 'FFmpeg is already there.'; return }
New-Item -ItemType Directory -Force $target | Out-Null
$zip = Join-Path $target 'ffmpeg.zip'
Invoke-WebRequest "https://github.com/GyanD/codexffmpeg/releases/download/$version/ffmpeg-$version-full_build.zip" -OutFile $zip -UseBasicParsing
if ((Get-FileHash $zip -Algorithm SHA256).Hash -ne $sha256) { Remove-Item $zip; throw 'FFmpeg checksum does not match.' }
Expand-Archive $zip -DestinationPath $target
Remove-Item $zip
