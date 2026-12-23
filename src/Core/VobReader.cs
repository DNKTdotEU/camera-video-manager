namespace CameraVideoManager.Core;

/// <summary>Reads chosen sectors of a title set as one stream of data and steps over places the drive cannot read.</summary>
public sealed class VobReader : IDisposable
{
    private const int Sector = DvdStructure.SectorSize, ChunkSectors = 256, SmallestSkip = 16, MaxFailures = 60;

    private readonly List<(Stream Stream, long First, long Count)> _files = [];
    public long SkippedBytes { get; private set; }

    public VobReader(string videoTs, int titleSet)
    {
        long first = 0;
        for (int i = 1; i <= 9 && DvdStructure.FindFile(videoTs, $"VTS_{titleSet:00}_{i}.VOB") is { } path; i++)
        {
            var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1);
            _files.Add((stream, first, stream.Length / Sector));
            first += stream.Length / Sector;
        }
    }

    internal VobReader(IEnumerable<Stream> streams)
    {
        long first = 0;
        foreach (var s in streams) { _files.Add((s, first, s.Length / Sector)); first += s.Length / Sector; }
    }

    public async Task CopyAsync(IEnumerable<SectorRange> ranges, Func<ReadOnlyMemory<byte>, Task> write, CancellationToken ct)
    {
        var buffer = new byte[ChunkSectors * Sector];
        int failures = 0;
        long skip = SmallestSkip;
        foreach (var range in ranges)
        {
            for (long at = range.First; at <= range.Last;)
            {
                ct.ThrowIfCancellationRequested();
                var file = _files.FirstOrDefault(f => at >= f.First && at < f.First + f.Count);
                if (file.Stream is null) { SkippedBytes += (range.Last - at + 1) * Sector; break; }
                long left = Math.Min(range.Last - at + 1, file.First + file.Count - at);
                // After an error read in small steps, to lose as little as possible around the scratch.
                int count = (int)Math.Min(left, failures > 0 ? SmallestSkip : ChunkSectors);
                try
                {
                    file.Stream.Position = (at - file.First) * Sector;
                    await file.Stream.ReadExactlyAsync(buffer.AsMemory(0, count * Sector), ct);
                }
                catch (IOException)
                {
                    if (++failures > MaxFailures) throw new DvdException("DVD nejde dál číst. Je hodně poškrábané, nebo bylo vyjmuto.");
                    if (count > SmallestSkip) continue; // Try the same place again in small steps.
                    long step = Math.Min(skip, left);
                    SkippedBytes += step * Sector;
                    at += step;
                    skip = Math.Min(skip * 2, 2048);
                    continue;
                }
                failures = 0;
                skip = SmallestSkip;
                await write(buffer.AsMemory(0, count * Sector));
                at += count;
            }
        }
    }

    public void Dispose() { foreach (var f in _files) f.Stream.Dispose(); }
}
