using System.Buffers.Binary;
using System.Text;

namespace CameraVideoManager.Core;

/// <summary>A run of sectors inside the joined VOB files of one title set. Both ends are included.</summary>
public readonly record struct SectorRange(long First, long Last);

/// <summary>
/// Reads the DVD-Video tables that say which parts of the VOB files belong to which recording.
/// The app does this itself because common FFmpeg builds for macOS come without DVD support.
/// </summary>
public static class DvdStructure
{
    public const int SectorSize = 2048;

    private sealed record Cell(TimeSpan Duration, SectorRange Range, bool Extra);
    private sealed record Program(TimeSpan Duration, int[] FirstCells, List<Cell> Cells);

    public static List<DvdTitle> Read(string videoTs)
    {
        var titles = ReadTable(videoTs, "VIDEO_TS", ParseTitleList)
            ?? throw new DvdException("Na disku chybí čitelný seznam záznamů (VIDEO_TS.IFO). Disk je možná poškozený nebo nebyl při vypalování uzavřený.");
        var result = new List<DvdTitle>();
        for (int i = 0; i < titles.Count; i++)
        {
            var (set, inner) = titles[i];
            // One unreadable recording must not hide the others.
            if (ReadTable(videoTs, $"VTS_{set:00}_0", data => ParseTitle(data, i + 1, set, inner)) is { } title) result.Add(title);
        }
        return result;
    }

    /// <summary>Every table has a backup copy that sits elsewhere on the disc.</summary>
    private static T? ReadTable<T>(string videoTs, string name, Func<byte[], T?> parse) where T : class
    {
        foreach (var extension in new[] { ".IFO", ".BUP" })
        {
            try
            {
                if (FindFile(videoTs, name + extension) is { } path && parse(File.ReadAllBytes(path)) is { } result) return result;
            }
            catch (Exception e) when (e is IOException or ArgumentOutOfRangeException or IndexOutOfRangeException or OverflowException) { }
        }
        return null;
    }

    /// <summary>macOS can use a case sensitive disk, and some programs write the names in lower case.</summary>
    public static string? FindFile(string folder, string name) =>
        Directory.EnumerateFiles(folder, name, new EnumerationOptions { MatchCasing = MatchCasing.CaseInsensitive }).FirstOrDefault();

    public static List<(int Set, int Inner)>? ParseTitleList(byte[] d)
    {
        if (!HasMark(d, "DVDVIDEO-VMG")) return null;
        int table = Offset(d, 0xC4), count = U16(d, table);
        if (table == 0 || count is < 1 or > 99) return null;
        return Enumerable.Range(0, count).Select(i => ((int)d[table + 8 + i * 12 + 6], (int)d[table + 8 + i * 12 + 7])).ToList();
    }

    public static DvdTitle? ParseTitle(byte[] d, int number, int set, int inner)
    {
        if (!HasMark(d, "DVDVIDEO-VTS")) return null;

        // Chapters of the title: pairs of program chain and program.
        int parts = Offset(d, 0xC8), count = U16(d, parts);
        if (inner < 1 || inner > count) return null;
        int from = parts + (int)U32(d, parts + 8 + (inner - 1) * 4);
        int to = inner < count ? parts + (int)U32(d, parts + 8 + inner * 4) : parts + (int)U32(d, parts + 4) + 1;
        var marks = new List<(int Chain, int Program)>();
        for (int p = from; p + 4 <= to; p += 4) marks.Add((U16(d, p), U16(d, p + 2)));

        var starts = new List<TimeSpan>();
        var ranges = new List<SectorRange>();
        var position = TimeSpan.Zero;
        foreach (int chainNumber in marks.Select(m => m.Chain).Distinct())
        {
            var chain = ParseChain(d, chainNumber);
            var cellStart = new List<TimeSpan>();
            var at = position;
            foreach (var cell in chain.Cells)
            {
                cellStart.Add(at);
                if (cell.Extra) continue; // Another camera angle of the same moment.
                at += cell.Duration;
                ranges.Add(cell.Range);
            }
            foreach (var (_, program) in marks.Where(m => m.Chain == chainNumber))
                if (program >= 1 && program <= chain.FirstCells.Length && chain.FirstCells[program - 1] is var c && c >= 1 && c <= cellStart.Count)
                    starts.Add(cellStart[c - 1]);
            position += chain.Duration;
        }
        if (ranges.Count == 0) return null;

        starts = starts.Distinct().Order().Where(s => s < position).ToList();
        var chapters = starts.Select((s, i) => new Chapter(s, i + 1 < starts.Count ? starts[i + 1] : position)).ToList();

        bool pal = ((d[0x200] >> 4) & 3) == 1, wide = ((d[0x200] >> 2) & 3) == 3;
        int size = (d[0x201] >> 2) & 3, sound = U16(d, 0x202);
        int height = (pal ? 576 : 480) / (size == 3 ? 2 : 1), width = size switch { 0 => 720, 1 => 704, _ => 352 };
        bool pcm = Enumerable.Range(0, Math.Min(sound, 8)).Any(i => d[0x204 + i * 8] >> 5 == 4);
        return new DvdTitle(number, position, width, height, wide ? 16.0 / 9 : 4.0 / 3, pal ? 25 : 30000.0 / 1001, true, sound, chapters)
        {
            DvdPcm = pcm, TitleSet = set, Ranges = ranges,
        };
    }

    private static Program ParseChain(byte[] d, int number)
    {
        int table = Offset(d, 0xCC);
        if (number < 1 || number > U16(d, table)) throw new ArgumentOutOfRangeException(nameof(number));
        int chain = table + (int)U32(d, table + 8 + (number - 1) * 8 + 4);
        int programs = d[chain + 2], cells = d[chain + 3], map = chain + U16(d, chain + 0xE6), play = chain + U16(d, chain + 0xE8);
        var list = new List<Cell>();
        for (int i = 0; i < cells; i++)
        {
            int c = play + i * 24;
            int block = d[c] >> 6, type = (d[c] >> 4) & 3;
            list.Add(new Cell(Time(d, c + 4), new SectorRange(U32(d, c + 8), U32(d, c + 20)), type == 1 && block > 1));
        }
        return new Program(Time(d, chain + 4), Enumerable.Range(0, programs).Select(i => (int)d[map + i]).ToArray(), list);
    }

    private static TimeSpan Time(byte[] d, int at)
    {
        static int Bcd(int b) => (b >> 4) * 10 + (b & 15);
        double rate = d[at + 3] >> 6 == 3 ? 30000.0 / 1001 : 25;
        return new TimeSpan(Bcd(d[at]), Bcd(d[at + 1]), Bcd(d[at + 2])) + TimeSpan.FromSeconds(Bcd(d[at + 3] & 0x3F) / rate);
    }

    private static bool HasMark(byte[] d, string mark) => d.Length > 0x300 && d.AsSpan(0, 12).SequenceEqual(Encoding.ASCII.GetBytes(mark));
    private static int Offset(byte[] d, int at) => checked((int)(U32(d, at) * (long)SectorSize));
    private static uint U32(byte[] d, int at) => BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(at, 4));
    private static int U16(byte[] d, int at) => BinaryPrimitives.ReadUInt16BigEndian(d.AsSpan(at, 2));
}
