using System.Globalization;
using System.Text.Json;

namespace CameraVideoManager.Core;

/// <summary>Describes the recordings on a DVD, in a folder, or in a copy made earlier.</summary>
public sealed class DvdScanner(Ffmpeg ffmpeg)
{
    public static Task<DvdSource> ScanAsync(string path, CancellationToken ct = default) => Task.Run(() =>
    {
        var folder = FindVideoTs(path);
        var titles = DvdStructure.Read(folder);
        if (titles.Count == 0) throw new DvdException("Na disku jsem nenašel žádný čitelný záznam.");
        return new DvdSource(folder, NameOf(folder), titles);
    }, ct);

    /// <summary>Opens a copy made earlier or any other video file. Returns null when the file is not a readable video.</summary>
    public async Task<Recording?> OpenCopyAsync(string path, CancellationToken ct = default)
    {
        try { return await ProbeAsync(1, ["-i", path], ct) is { Duration.Ticks: > 0 } title ? new Recording(path, title) : null; }
        catch (DvdException) { return null; }
    }

    private async Task<DvdTitle?> ProbeAsync(int number, IEnumerable<string> input, CancellationToken ct) =>
        ParseTitle(number, await ffmpeg.ProbeAsync(
            ["-v", "error", "-print_format", "json", "-show_streams", "-show_format", "-show_chapters", .. input], ct));

    public static string FindVideoTs(string path)
    {
        if (!Directory.Exists(path)) throw new DvdException("Složka nebo disk není dostupný.");
        var inner = Directory.EnumerateDirectories(path, "VIDEO_TS", new EnumerationOptions { MatchCasing = MatchCasing.CaseInsensitive }).FirstOrDefault();
        if (inner is not null) return inner;
        if (DvdStructure.FindFile(path, "VIDEO_TS.IFO") is not null || DvdStructure.FindFile(path, "VIDEO_TS.BUP") is not null)
            return Path.TrimEndingDirectorySeparator(path);
        throw new DvdException("Tady není DVD video. Vyber disk nebo složku, ve které je VIDEO_TS.");
    }

    public static DvdTitle? ParseTitle(int number, string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (!root.TryGetProperty("streams", out var streams)) return null;
        var list = streams.EnumerateArray().ToList();
        var video = list.FirstOrDefault(s => Text(s, "codec_type") == "video");
        if (video.ValueKind != JsonValueKind.Object) return null;
        int width = video.GetProperty("width").GetInt32(), height = video.GetProperty("height").GetInt32();
        if (width == 0 || height == 0) return null;

        var chapters = root.TryGetProperty("chapters", out var ch)
            ? ch.EnumerateArray().Select(c => new Chapter(Seconds(Text(c, "start_time")), Seconds(Text(c, "end_time")))).ToList()
            : [];
        var duration = root.TryGetProperty("format", out var format) ? Seconds(Text(format, "duration")) : TimeSpan.Zero;
        // Files from the DVD era that do not say their shape are 4:3. Others have square pixels.
        double aspect = Ratio(Text(video, "display_aspect_ratio"), ':') ?? (height <= 576 && width is (720 or 704 or 352) ? 4.0 / 3.0 : (double)width / height);
        // Phones store a picture held upright as a wide one with a note to turn it. FFmpeg turns it before the filters.
        if (video.TryGetProperty("side_data_list", out var side)
            && side.EnumerateArray().Any(d => d.TryGetProperty("rotation", out var r) && r.TryGetDouble(out var angle) && Math.Abs(Math.Abs(angle) % 180 - 90) < 1))
            (width, height, aspect) = (height, width, 1 / aspect);
        // Video with a changing rate can announce nonsense such as 90000.
        double rate = Ratio(Text(video, "r_frame_rate"), '/') ?? 25;
        if (rate > 120) rate = Ratio(Text(video, "avg_frame_rate"), '/') ?? 25;
        return new DvdTitle(number, duration, width, height, aspect, rate,
            Text(video, "field_order") is not (null or "progressive" or "unknown"),
            list.Count(s => Text(s, "codec_type") == "audio"), chapters);
    }

    private static string NameOf(string videoTs)
    {
        var parent = Path.GetFileName(videoTs).Equals("VIDEO_TS", StringComparison.OrdinalIgnoreCase)
            ? Path.GetDirectoryName(videoTs)! : videoTs;
        var name = Path.GetFileName(parent);
        if (name.Length == 0)
            try { name = new DriveInfo(parent).VolumeLabel; } catch (IOException) { }
        return string.IsNullOrWhiteSpace(name) ? "DVD" : name.Trim();
    }

    private static string? Text(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) ? v.ToString() : null;

    private static TimeSpan Seconds(string? s) =>
        double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? TimeSpan.FromSeconds(d) : TimeSpan.Zero;

    private static double? Ratio(string? s, char separator)
    {
        var p = s?.Split(separator);
        return p is { Length: 2 } && double.TryParse(p[0], CultureInfo.InvariantCulture, out var a)
            && double.TryParse(p[1], CultureInfo.InvariantCulture, out var b) && a > 0 && b > 0 ? a / b : null;
    }
}
