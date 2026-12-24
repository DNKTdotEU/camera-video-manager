# Převod DVD: návrh fáze 1

**Proč:** Daniel má na DVD přepsané VHS kazety a domácí videa ve složkách `VIDEO_TS`/`AUDIO_TS` a chce z nich
jeden běžný soubor, který si uloží nebo nahraje na YouTube.

## Schváleno a zadáno (23. 12. 2026)
- Běžné okno, vlevo panel: **DVD na disk**, **Úpravy a převod** (rozděleno 24. 12. 2026) a později **Import z VHS**. První dvě záložky pracují nezávisle a jejich úlohy mohou běžet zároveň.
- Výstup MP4, MKV nebo MOV: archiv, menší soubor, YouTube. AVI ne.
- Název kopie jde změnit před kopírováním i potom, kdy se přejmenuje soubor na disku. K úpravám jde otevřít i jakékoli jiné video z disku.
- Základní úpravy: odšumění, zvětšení, poměr stran včetně výsledku 16:9 ze zdroje 4:3. Úpravy pomocí AI ne.
- Záznam se nejdřív beze ztráty zkopíruje na disk, náhled i export jdou z kopie.
- Náhled je přehrávač, ve kterém jde skočit na libovolné místo.
- Aplikace musí fungovat i na macOS.
- USB převodník je další fáze.

## Zvažované cesty
1. **C#/.NET, Avalonia a FFmpeg (zvoleno).** Jeden kód pro Windows i macOS s přímým přístupem k mechanice.
2. WPF: první verze, ale jen pro Windows.
3. Webové rozhraní: hůř se dostává k mechanice a souborům.
4. Úprava HandBrake: velký cizí kód kvůli několika funkcím.

## Jak to funguje
- `DvdStructure` čte tabulky IFO (při poškození zálohu BUP) a zjistí, které sektory VOB patří ke kterému záznamu.
  Aplikace to dělá sama, protože FFmpeg z Homebrew nemá podporu DVD.
- `DiscImage` nejdřív uloží sektory na disk (`*.dvdpart`) spolu se seznamem chybějících míst (`*.dvdmap`). FFmpeg z nich pak vytvoří MKV.
- Na prvním poškozeném místě se okno zeptá, jak dlouho ho zkoušet, o kolik skočit dál a jak dlouho se nakonec vracet (výchozí: jeden pokus, automatický skok, 10 minut). Bez odpovědi pokračuje kopírování po 30 s samo. Nastavení jde měnit i během kopírování.
- Z mechaniky se čte mimo mezipaměť Windows, která by poškozený blok zkoušela po 4 kB celé minuty. Když nejdou přečíst ani místa, která už přečtená byla, kopírování skončí s radou zkusit jinou mechaniku.
- Poškozené místo se přeskočí a zkouší se znovu až nakonec. Zrušení ani chyba přečtená data nesmaže a další kopírování čte jen to, co chybí. Po úplné kopii se pomocné soubory smažou.
- Kopie je MKV s původním MPEG-2 obrazem a zvukem. Jen nekomprimovaný zvuk DVD se přebalí, také beze ztráty.
- Přehrávač pouští kopii stejnými filtry jako export, jen v menším rozlišení. Zvuk hraje SDL3.
- Výstup vzniká jako `*.part.*` a přejmenuje se až po úspěchu. Existující soubor se nikdy nepřepíše.
- Délka výsledku se porovná s délkou záznamu a kratší výsledek znamená varování.

## Volby provedené při stavbě
- Prokládání se odstraňuje na 50 snímků/s, aby pohyb zůstal plynulý.
- YouTube: 1080 bodů, 4:3 se doplní černými pruhy na 16:9. Jde změnit na rozmazané pozadí, oříznutí nebo roztažení.
- Archiv drží původní rozlišení i poměr stran a neodšumuje.
- Z DVD se jen čte.
