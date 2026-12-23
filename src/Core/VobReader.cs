namespace CameraVideoManager.Core;

/// <summary>Gives access to the sectors of one recording as if they followed each other in a single file.</summary>
public class VobReader : IDisposable
{
    public const int Sector = DvdStructure.SectorSize;

    /// <summary>Opened only when its data is needed. Opening alone reads both ends of a file, which on a damaged disc can take a minute.</summary>
    private sealed record Part(Lazy<Stream> Stream, long First, long Count);

    private readonly List<Part> _files = [];
    private readonly IReadOnlyList<SectorRange> _ranges;
    private readonly string? _folder;

    public VobReader(string videoTs, int titleSet, IReadOnlyList<SectorRange> ranges)
    {
        _folder = videoTs;
        _ranges = ranges;
        for (int i = 1; i <= 9 && DvdStructure.FindFile(videoTs, $"VTS_{titleSet:00}_{i}.VOB") is { } path; i++)
            Add(() => new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1, Direct(path)), new FileInfo(path).Length);
    }

    internal VobReader(IEnumerable<Stream> streams, IReadOnlyList<SectorRange> ranges)
    {
        _ranges = ranges;
        foreach (var s in streams) Add(() => s, s.Length);
    }

    /// <summary>
    /// Goes around the Windows file cache on a DVD drive. After an error the cache repeats the read in 4 kB pieces
    /// and each takes seconds, so one bad block could last many minutes. Buffers must then be aligned to a sector.
    /// </summary>
    private static FileOptions Direct(string path) =>
        OperatingSystem.IsWindows() && Path.GetPathRoot(Path.GetFullPath(path)) is { Length: 3 } root && new DriveInfo(root).DriveType == DriveType.CDRom
            ? (FileOptions)0x20000000 : FileOptions.None;

    // PublicationOnly: a failed attempt to open is not remembered.
    private void Add(Func<Stream> open, long length) =>
        _files.Add(new(new(open, LazyThreadSafetyMode.PublicationOnly), _files.Count == 0 ? 0 : _files[^1].First + _files[^1].Count, length / Sector));

    /// <summary>Reads whole sectors. The request may cross files and ranges. Throws IOException when any part fails.</summary>
    public virtual void Read(long position, Span<byte> buffer)
    {
        while (buffer.Length > 0)
        {
            long inRange = position;
            int r = 0;
            while (r < _ranges.Count && inRange > _ranges[r].Last - _ranges[r].First) inRange -= _ranges[r].Last - _ranges[r++].First + 1;
            if (r == _ranges.Count) throw new IOException("Outside the recording.");
            long sector = _ranges[r].First + inRange;
            var file = _files.FirstOrDefault(f => sector >= f.First && sector < f.First + f.Count);
            if (file is null) throw new IOException("Outside the files.");
            int count = (int)Math.Min(buffer.Length / Sector, Math.Min(_ranges[r].Last - sector + 1, file.First + file.Count - sector));
            var stream = file.Stream.Value;
            stream.Position = (sector - file.First) * Sector;
            stream.ReadExactly(buffer[..(count * Sector)]);
            buffer = buffer[(count * Sector)..];
            position += count;
        }
    }

    /// <summary>Tells a scratch from a disc that was taken out.</summary>
    public virtual bool DiscIsThere()
    {
        try { return _folder is null || Directory.EnumerateFiles(_folder).Any(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    public void Dispose() { foreach (var f in _files) if (f.Stream.IsValueCreated) f.Stream.Value.Dispose(); GC.SuppressFinalize(this); }
}
