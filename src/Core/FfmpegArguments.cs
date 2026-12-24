using System.Globalization;
using System.Text;

namespace CameraVideoManager.Core;

/// <summary>Builds the FFmpeg command lines.</summary>
public static class FfmpegArguments
{
    public const int SoundRate = 48000;
    private static readonly string[] Common = ["-hide_banner", "-nostdin", "-y", "-loglevel", "warning", "-nostats", "-progress", "pipe:1"];

    /// <summary>Raw BGRA pictures for the player, with the same filters as the export.</summary>
    public static List<string> PreviewVideo(Recording recording, EncodeOptions o, TimeSpan start, bool single)
    {
        var rate = FilterBuilder.OutputRate(recording.Title, o).ToString("0.#####", CultureInfo.InvariantCulture);
        List<string> args = ["-hide_banner", "-nostdin", "-loglevel", "error", "-ss", Time(start), "-i", recording.Path,
            "-map", "0:v:0", "-vf", $"{FilterBuilder.Build(recording.Title, o)},fps={rate}"];
        if (single) args.AddRange(["-frames:v", "1"]);
        args.AddRange(["-f", "rawvideo", "-pix_fmt", "bgra", "pipe:1"]);
        return args;
    }

    public static List<string> PreviewSound(Recording recording, TimeSpan start) =>
        ["-hide_banner", "-nostdin", "-loglevel", "error", "-ss", Time(start), "-i", recording.Path, "-map", "0:a:0",
            "-af", "aresample=async=1:first_pts=0", "-f", "s16le", "-ar", Number(SoundRate), "-ac", "2", "pipe:1"];

    private static string Time(TimeSpan t) => t.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture);

    /// <summary>Copies a title as it is. Only raw DVD PCM sound is repacked, without loss, because MKV cannot hold that form.</summary>
    public static List<string> Copy(DvdTitle title, string metadataFile, string output)
    {
        // The DVD data arrives on standard input. The long probe finds sound that starts later than the picture.
        List<string> args = ["-hide_banner", "-y", "-loglevel", "warning", "-nostats", "-progress", "pipe:1",
            "-fflags", "+genpts", "-probesize", "60M", "-analyzeduration", "60M", "-f", "mpeg", "-i", "pipe:0", "-f", "ffmetadata", "-i", metadataFile,
            "-map", "0:v:0", "-map", "0:a?", "-map_metadata", "1", "-map_chapters", "1", "-c", "copy",
            "-aspect", title.IsWide ? "16:9" : "4:3"];
        if (title.DvdPcm) args.AddRange(["-c:a", "pcm_s24le"]);
        args.AddRange(["-f", "matroska", output]);
        return args;
    }

    public static List<string> Convert(Recording recording, EncodeOptions o, string output)
    {
        List<string> args = [.. Common, "-i", recording.Path, "-map", "0:v:0", "-map", "0:a?", "-vf", FilterBuilder.Build(recording.Title, o)];
        args.AddRange(o.Codec == VideoCodec.H265
            ? ["-c:v", "libx265", .. o.Container == Container.Mkv ? Array.Empty<string>() : ["-tag:v", "hvc1"], "-x265-params", "log-level=error"]
            : ["-c:v", "libx264", "-profile:v", "high"]);
        args.AddRange(["-preset", o.Speed, "-crf", Number(o.Crf), "-c:a", "aac", "-b:a", o.AudioKbps + "k",
            "-metadata", "title=" + recording.Name, .. Format(o.Container), output]);
        return args;
    }

    /// <summary>Joins finished parts without encoding them again.</summary>
    public static List<string> Join(string listFile, string metadataFile, Container container, string output) =>
        [.. Common, "-f", "concat", "-safe", "0", "-i", listFile, "-f", "ffmetadata", "-i", metadataFile,
            "-map", "0:v:0", "-map", "0:a?", "-map_metadata", "1", "-map_chapters", "1", "-c", "copy", .. Format(container), output];

    private static string[] Format(Container container) => container switch
    {
        Container.Mkv => ["-f", "matroska"],
        Container.Mov => ["-movflags", "+faststart", "-f", "mov"],
        _ => ["-movflags", "+faststart", "-f", "mp4"],
    };

    public static string JoinList(IEnumerable<string> files) =>
        string.Concat(files.Select(f => $"file '{f.Replace("'", "'\\''")}'\n"));

    /// <summary>The name and chapters of one or more parts that follow each other.</summary>
    public static string Metadata(string name, IEnumerable<(DvdTitle Title, TimeSpan Duration)> parts)
    {
        var text = new StringBuilder(";FFMETADATA1\ntitle=").Append(Escape(name)).Append('\n');
        var offset = TimeSpan.Zero;
        int number = 1;
        foreach (var (title, duration) in parts)
        {
            var chapters = title.Chapters.Count > 0 ? title.Chapters : [new Chapter(TimeSpan.Zero, duration)];
            foreach (var c in chapters)
                text.Append("[CHAPTER]\nTIMEBASE=1/1000\n")
                    .Append(CultureInfo.InvariantCulture, $"START={(long)(offset + c.Start).TotalMilliseconds}\nEND={(long)(offset + c.End).TotalMilliseconds}\ntitle=Kapitola {number++}\n");
            offset += duration;
        }
        return text.ToString();
    }

    private static string Escape(string s) =>
        string.Concat(s.Select(c => c is '=' or ';' or '#' or '\\' ? "\\" + c : c.ToString()));

    private static string Number(int n) => n.ToString(CultureInfo.InvariantCulture);
}
