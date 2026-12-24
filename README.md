# Camera Video Manager

Aplikace pro Windows a macOS, která převede DVD video (složky `VIDEO_TS`/`AUDIO_TS`) na jeden soubor MP4, MKV nebo MOV.
Záložka **DVD na disk** záznam beze ztráty zkopíruje. Záložka **Úpravy a převod** kopii přehraje, upraví a převede. Otevře i jiný videosoubor z disku. Obojí může běžet zároveň.
Import z VHS a kamer přes USB převodník přibude v další fázi.

## Sestavení
Je potřeba .NET 10 SDK.

**Windows** (skript stáhne i FFmpeg, asi 264 MB):
```powershell
powershell -ExecutionPolicy Bypass -File scripts\publish.ps1
```

**macOS** (zatím nevyzkoušeno na skutečném Macu):
```bash
brew install ffmpeg
bash scripts/publish-macos.sh
```

## Testy
```
dotnet test tests/Core.Tests
```
Testy s videem se spustí, jen když proměnná `CVM_SAMPLE_DVD` ukazuje na složku s krátkou ukázkou DVD.

Návrh je v [docs/superpowers/specs](docs/superpowers/specs/2026-12-23-dvd-conversion-design.md).
