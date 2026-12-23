using System.Diagnostics;
using System.Text.Json;

namespace CameraVideoManager.Core;

/// <param name="Read">Sectors that are safely on the hard disk.</param>
/// <param name="Damaged">Sectors that were tried and are still missing.</param>
/// <param name="Returning">True when the good parts are done and the reader is back at the damaged places.</param>
public sealed record ReadProgress(long Read, long Total, long Damaged, bool Returning);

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
    private readonly FileStream _data;
    private readonly List<SectorRange> _missing;
    private readonly byte[] _buffer = new byte[Chunk * VobReader.Sector];
    private readonly Stopwatch _sinceSave = Stopwatch.StartNew();

    public string DataPath { get; }
    public long Total { get; }
    public IReadOnlyList<SectorRange> Missing => _missing;
    public long MissingSectors => _missing.Sum(m => m.Last - m.First + 1);

    private DiscImage(string dataPath, string mapPath, Map map)
    {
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
                    return new DiscImage(data, path, map);
            }
            catch (JsonException) { }
        }
        for (int n = 1; ; n++)
        {
            var start = Path.Combine(folder, n == 1 ? name : $"{name} ({n})");
            if (!File.Exists(start + ".dvdpart") && !File.Exists(start + ".dvdmap"))
                return new DiscImage(start + ".dvdpart", start + ".dvdmap", new Map(key, total, [new SectorRange(0, total - 1)]));
        }
    }

    /// <summary>
    /// Reads what is missing. The good parts come first: a damaged place is jumped over and tried again at the end,
    /// for no longer than the given time. A stop request ends the reading and keeps everything read so far.
    /// </summary>
    public void Fill(VobReader disc, TimeSpan repairTime, Action<ReadProgress>? report, CancellationToken stop)
    {
        try
        {
            long tried = 0;
            bool returning = false;
            void Report() => report?.Invoke(new(Total - MissingSectors, Total,
                returning ? MissingSectors : _missing.Sum(m => Math.Max(0, Math.Min(m.Last + 1, tried) - m.First)), returning));

            foreach (var gap in _missing.ToList())
            {
                long skip = FirstSkip, good = 0;
                for (long at = gap.First; at <= gap.Last;)
                {
                    if (stop.IsCancellationRequested) return;
                    int count = (int)Math.Min(Chunk, gap.Last - at + 1);
                    if (TryRead(disc, at, count))
                    {
                        at += count;
                        if ((good += count) >= Recovered) skip = FirstSkip;
                    }
                    else
                    {
                        at += skip;
                        skip = Math.Min(skip * 2, LargestSkip);
                        good = 0;
                    }
                    tried = Math.Min(at, gap.Last + 1);
                    Report();
                }
            }

            returning = true;
            var time = Stopwatch.StartNew();
            var queue = new PriorityQueue<SectorRange, long>();
            void Enqueue(long first, long last) { if (last - first + 1 > SmallestGap) queue.Enqueue(new(first, last), first - last); }
            bool Continue() => !stop.IsCancellationRequested && time.Elapsed < repairTime;

            // First cut the gaps from both ends, because the jumps were larger than the damage.
            foreach (var gap in _missing.ToList())
            {
                if (!Continue()) return;
                long first = Forward(disc, gap.First, gap.Last, Continue, Report);
                if (first > gap.Last) continue;
                Enqueue(first, Backward(disc, first, gap.Last, Continue, Report));
            }
            // Then look for good islands, always in the middle of the largest gap.
            while (queue.TryDequeue(out var gap, out _) && Continue())
            {
                long middle = gap.First + (gap.Last - gap.First) / 2;
                long right = Forward(disc, middle, gap.Last, Continue, Report);
                long left = Backward(disc, gap.First, middle - 1, Continue, Report);
                Enqueue(gap.First, left);
                Enqueue(right, gap.Last);
            }
        }
        finally { Save(); }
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

    private bool TryRead(VobReader disc, long first, int count)
    {
        var buffer = _buffer.AsSpan(0, count * VobReader.Sector);
        try { disc.Read(first, buffer); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            if (!disc.DiscIsThere()) throw new DvdException("DVD není v mechanice nebo přestalo být dostupné.");
            return false;
        }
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
                await _data.ReadExactlyAsync(_buffer.AsMemory(0, size), ct);
                await write(_buffer.AsMemory(0, size));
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
