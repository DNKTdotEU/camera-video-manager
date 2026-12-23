using System.Diagnostics;
using System.Text.Json;

namespace CameraVideoManager.Core;

/// <param name="Read">Sectors that are safely on the hard disk.</param>
/// <param name="Damaged">Sectors that were tried and are still missing.</param>
/// <param name="Returning">True when the good parts are done and the reader is back at the damaged places.</param>
/// <param name="Waiting">True while the reader keeps trying a damaged place in the first pass.</param>
public sealed record ReadProgress(long Read, long Total, long Damaged, bool Returning, bool Waiting = false);

/// <summary>How to deal with places the drive cannot read. Values are applied from the next read on.</summary>
/// <param name="WaitSeconds">How long to keep trying one place before going on. 0 means one attempt.</param>
/// <param name="SkipSeconds">How much video to jump over. 0 starts small and doubles the jump while the errors go on.</param>
/// <param name="RepairMinutes">How long to return to the missing places after the rest is done.</param>
public sealed record DamageOptions(int WaitSeconds = 0, int SkipSeconds = 0, int RepairMinutes = 10);

/// <summary>Lets the user decide while the copy is running.</summary>
public sealed class DamageControl
{
    private volatile DamageOptions _options = new();
    internal bool Asked;

    public DamageOptions Options { get => _options; set => _options = value; }

    /// <summary>Called on the reading thread at the first damaged place of a copy. The reading waits for the return.</summary>
    public Action<CancellationToken>? OnDamage { get; init; }

    /// <summary>Called when the time for repairs is over and this many seconds of video are missing. True tries again.</summary>
    public Func<double, CancellationToken, bool>? TryAgain { get; init; }
}

/// <summary>
/// The data of one recording on the hard disk, together with a list of what is still missing.
/// It survives a cancelled or failed copy, so the next attempt reads only the missing places.
/// </summary>
public sealed class DiscImage : IDisposable
{
    private const int Chunk = 256, SmallChunk = 16, FirstSkip = 64, LargestSkip = 8192, Recovered = 2048;
    /// <summary>Half a megabyte is less than a second of video. Smaller gaps are not worth more minutes of grinding.</summary>
    private const int SmallestGap = 256;

    private sealed record Map(string Key, long Total, List<SectorRange> Missing);

    private readonly string _mapPath, _key;
    private readonly double _sectorsPerSecond;
    private readonly FileStream _data;
    private readonly List<SectorRange> _missing;
    private readonly Memory<byte> _buffer = Aligned(Chunk * VobReader.Sector), _probe = Aligned(VobReader.Sector);
    private int _failures;
    private readonly Stopwatch _sinceSave = Stopwatch.StartNew();

    public string DataPath { get; }
    public long Total { get; }
    public IReadOnlyList<SectorRange> Missing => _missing;
    public long MissingSectors => _missing.Sum(m => m.Last - m.First + 1);

    private DiscImage(string dataPath, string mapPath, Map map, DvdTitle title)
    {
        _sectorsPerSecond = Math.Max(1, map.Total / Math.Max(1, title.Duration.TotalSeconds));
        (DataPath, _mapPath, _key, Total, _missing) = (dataPath, mapPath, map.Key, map.Total, map.Missing);
        _data = new FileStream(dataPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read, 1);
    }

    /// <summary>Continues an earlier copy of the same recording, or starts a new one.</summary>
    public static DiscImage Open(string folder, string name, DvdTitle title)
    {
        long total = title.Ranges.Sum(r => r.Last - r.First + 1);
        var key = $"{title.TitleSet}/{title.Number}/{title.Duration.TotalSeconds:0}/{string.Join(",", title.Ranges.Select(r => $"{r.First}-{r.Last}"))}";
        foreach (var path in Directory.GetFiles(folder, "*.dvdmap"))
        {
            try
            {
                var data = Path.ChangeExtension(path, ".dvdpart");
                if (JsonSerializer.Deserialize<Map>(File.ReadAllText(path)) is { Missing: not null } map
                    && map.Key == key && map.Total == total && File.Exists(data))
                    return new DiscImage(data, path, map, title);
            }
            catch (JsonException) { }
        }
        for (int n = 1; ; n++)
        {
            var start = Path.Combine(folder, n == 1 ? name : $"{name} ({n})");
            if (!File.Exists(start + ".dvdpart") && !File.Exists(start + ".dvdmap"))
                return new DiscImage(start + ".dvdpart", start + ".dvdmap", new Map(key, total, [new SectorRange(0, total - 1)]), title);
        }
    }

    /// <summary>
    /// Reads what is missing. The good parts come first: a damaged place is jumped over and tried again at the end,
    /// for no longer than the chosen time. A stop request ends the reading and keeps everything read so far.
    /// </summary>
    public void Fill(VobReader disc, DamageControl damage, Action<ReadProgress>? report, CancellationToken stop)
    {
        try
        {
            long tried = 0;
            bool returning = false;
            void Report(bool waiting = false) => report?.Invoke(new(Total - MissingSectors, Total,
                returning ? MissingSectors : _missing.Sum(m => Math.Max(0, Math.Min(m.Last + 1, tried) - m.First)), returning, waiting));

            foreach (var gap in _missing.ToList())
            {
                long skip = FirstSkip, good = 0;
                Stopwatch? waiting = null;
                for (long at = gap.First; at <= gap.Last;)
                {
                    if (stop.IsCancellationRequested) return;
                    int count = (int)Math.Min(Chunk, gap.Last - at + 1);
                    if (TryRead(disc, at, count))
                    {
                        at += count;
                        waiting = null;
                        if ((good += count) >= Recovered) skip = FirstSkip;
                    }
                    else
                    {
                        if (stop.IsCancellationRequested) return;
                        if (!damage.Asked)
                        {
                            damage.Asked = true;
                            damage.OnDamage?.Invoke(stop);
                            if (stop.IsCancellationRequested) return;
                        }
                        waiting ??= Stopwatch.StartNew();
                        var options = damage.Options;
                        if (waiting.Elapsed.TotalSeconds < options.WaitSeconds)
                        {
                            Report(waiting: true);
                            continue;
                        }
                        waiting = null;
                        at += options.SkipSeconds > 0 ? (long)Math.Ceiling(options.SkipSeconds * _sectorsPerSecond) : skip;
                        skip = Math.Min(skip * 2, LargestSkip);
                        good = 0;
                    }
                    tried = Math.Min(at, gap.Last + 1);
                    Report();
                }
            }

            returning = true;
            while (_missing.Count > 0 && !stop.IsCancellationRequested)
            {
                Repair(disc, damage, () => Report(), stop);
                if (_missing.Count == 0 || stop.IsCancellationRequested
                    || damage.TryAgain?.Invoke(MissingSectors / _sectorsPerSecond, stop) != true) break;
            }
        }
        finally { Save(); }
    }

    private void Repair(VobReader disc, DamageControl damage, Action report, CancellationToken stop)
    {
        var time = Stopwatch.StartNew();
        var queue = new PriorityQueue<SectorRange, long>();
        void Enqueue(long first, long last) { if (last - first + 1 > SmallestGap) queue.Enqueue(new(first, last), first - last); }
        bool Continue() => !stop.IsCancellationRequested && time.Elapsed.TotalMinutes < damage.Options.RepairMinutes;

        // First cut the gaps from both ends, because the jumps were larger than the damage.
        foreach (var gap in _missing.ToList())
        {
            if (!Continue()) return;
            long first = Forward(disc, gap.First, gap.Last, Continue, report);
            if (first > gap.Last) continue;
            Enqueue(first, Backward(disc, first, gap.Last, Continue, report));
        }
        // Then look for good islands, always in the middle of the largest gap.
        while (queue.TryDequeue(out var gap, out _) && Continue())
        {
            long middle = gap.First + (gap.Last - gap.First) / 2;
            long right = Forward(disc, middle, gap.Last, Continue, report);
            long left = Backward(disc, gap.First, middle - 1, Continue, report);
            Enqueue(gap.First, left);
            Enqueue(right, gap.Last);
        }
    }

    // Both start with small reads: every failed read costs several seconds, and the place is likely to be bad.

    /// <summary>Returns the first sector that could not be read.</summary>
    private long Forward(VobReader disc, long first, long last, Func<bool> go, Action report)
    {
        for (int size = SmallChunk; first <= last && go(); report())
        {
            int count = (int)Math.Min(size, last - first + 1);
            if (TryRead(disc, first, count)) { first += count; size = Math.Min(size * 2, Chunk); }
            else if (size == SmallChunk || count <= SmallChunk) break;
            else size = SmallChunk;
        }
        return first;
    }

    /// <summary>Returns the last sector that could not be read.</summary>
    private long Backward(VobReader disc, long first, long last, Func<bool> go, Action report)
    {
        for (int size = SmallChunk; first <= last && go(); report())
        {
            int count = (int)Math.Min(size, last - first + 1);
            if (TryRead(disc, last - count + 1, count)) { last -= count; size = Math.Min(size * 2, Chunk); }
            else if (size == SmallChunk || count <= SmallChunk) break;
            else size = SmallChunk;
        }
        return last;
    }

    /// <summary>Memory that starts at a multiple of 4096 and does not move, as direct reads from a drive need it.</summary>
    private static Memory<byte> Aligned(int size)
    {
        var array = GC.AllocateUninitializedArray<byte>(size + 4096, pinned: true);
        long address = (long)System.Runtime.InteropServices.Marshal.UnsafeAddrOfPinnedArrayElement(array, 0);
        return array.AsMemory((int)((4096 - address % 4096) % 4096), size);
    }

    /// <summary>Tells a damaged place from a drive that stopped reading, by returning to places that were good before.</summary>
    private bool DriveStillReads(VobReader disc)
    {
        long read = Total - MissingSectors;
        if (read == 0) return true;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            long sector = Random.Shared.NextInt64(read);
            foreach (var gap in _missing) { if (gap.First > sector) break; sector += gap.Last - gap.First + 1; }
            try { disc.Read(sector, _probe.Span); return true; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        return false;
    }

    private bool TryRead(VobReader disc, long first, int count)
    {
        var buffer = _buffer.Span[..(count * VobReader.Sector)];
        try { disc.Read(first, buffer); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            if (!disc.DiscIsThere()) throw new DvdException("DVD není v mechanice nebo přestalo být dostupné. Přečtená data zůstala na disku a příště se na ně naváže.");
            if (++_failures % 4 == 0 && !DriveStillReads(disc))
                throw new DvdException("Mechanika přestala číst i místa, která předtím přečetla. Vyndej disk, otři ho a vlož znovu, nebo zkus jinou mechaniku. "
                    + "Přečtená data zůstala na disku, další kopírování na ně naváže.");
            return false;
        }
        _failures = 0;
        _data.Position = first * VobReader.Sector;
        _data.Write(buffer);
        MarkRead(first, first + count - 1);
        if (_sinceSave.Elapsed.TotalSeconds > 5) Save();
        return true;
    }

    private void MarkRead(long first, long last)
    {
        for (int i = 0; i < _missing.Count; i++)
        {
            var m = _missing[i];
            if (m.Last < first || m.First > last) continue;
            _missing.RemoveAt(i--);
            if (last < m.Last) _missing.Insert(i + 1, new(last + 1, m.Last));
            if (m.First < first) _missing.Insert(++i, new(m.First, first - 1));
        }
    }

    /// <summary>The data goes to the disk before the list that says it is there.</summary>
    private void Save()
    {
        _data.Flush(flushToDisk: true);
        var temporary = _mapPath + ".new";
        File.WriteAllText(temporary, JsonSerializer.Serialize(new Map(_key, Total, _missing)));
        File.Move(temporary, _mapPath, overwrite: true);
        _sinceSave.Restart();
    }

    /// <summary>Hands over everything that was read, in order and without the missing places.</summary>
    public async Task WriteToAsync(Func<ReadOnlyMemory<byte>, Task> write, CancellationToken ct)
    {
        long at = 0;
        foreach (var gap in _missing.Append(new SectorRange(Total, Total)).ToList())
        {
            while (at < gap.First)
            {
                ct.ThrowIfCancellationRequested();
                int size = (int)Math.Min(Chunk, gap.First - at) * VobReader.Sector;
                _data.Position = at * VobReader.Sector;
                await _data.ReadExactlyAsync(_buffer[..size], ct);
                await write(_buffer[..size]);
                at += size / VobReader.Sector;
            }
            at = gap.Last + 1;
        }
    }

    public void Delete()
    {
        _data.Dispose();
        foreach (var path in new[] { DataPath, _mapPath })
            try { File.Delete(path); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    public void Dispose() => _data.Dispose();
}
