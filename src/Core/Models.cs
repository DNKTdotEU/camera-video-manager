namespace CameraVideoManager.Core;

public sealed class DvdException(string message) : Exception(message);

public sealed record Chapter(TimeSpan Start, TimeSpan End);

public sealed record DvdTitle(
    int Number, TimeSpan Duration, int Width, int Height, double DisplayAspect,
    double FrameRate, bool Interlaced, int AudioTracks, IReadOnlyList<Chapter> Chapters)
{
    public bool DvdPcm { get; init; }
    public int TitleSet { get; init; }
    /// <summary>Where the recording lies in the VOB files. Empty for a copy.</summary>
    public IReadOnlyList<SectorRange> Ranges { get; init; } = [];
    public long Bytes => Ranges.Sum(r => (r.Last - r.First + 1) * DvdStructure.SectorSize);
    public bool IsWide => DisplayAspect > 1.6;
}

/// <param name="VideoTsPath">The folder that holds the IFO and VOB files.</param>
public sealed record DvdSource(string VideoTsPath, string Name, IReadOnlyList<DvdTitle> Titles);

/// <summary>A lossless copy of one DVD title on the hard disk. Preview and export work from it.</summary>
public sealed record Recording(string Path, DvdTitle Title)
{
    public string Name => System.IO.Path.GetFileNameWithoutExtension(Path);
}

public enum VideoCodec { H264, H265 }
public enum Container { Mp4, Mkv, Mov }
public enum Deinterlace { Off, Smooth, SameRate }
public enum Denoise { Off, Light, Medium, Strong }
public enum SourceAspect { Auto, Standard, Wide }
/// <summary>What to do with a 4:3 picture. Wide sources are left as they are.</summary>
public enum WideMode { Keep, BlackBars, BlurredBackground, Crop, Stretch }

/// <param name="Height">Output height in pixels, or 0 for the original resolution.</param>
/// <param name="Crf">Quality of the encoder: lower is better and larger.</param>
public sealed record EncodeOptions(
    VideoCodec Codec, int Crf, string Speed, int Height, Deinterlace Deinterlace,
    Denoise Denoise, SourceAspect SourceAspect, WideMode WideMode, int AudioKbps)
{
    public Container Container { get; init; }
    public string Extension => "." + Container.ToString().ToLowerInvariant();

    public static EncodeOptions Archive { get; } = new(VideoCodec.H264, 16, "slow", 0, Deinterlace.Smooth, Denoise.Off, SourceAspect.Auto, WideMode.Keep, 256);
    public static EncodeOptions Small { get; } = new(VideoCodec.H264, 23, "medium", 0, Deinterlace.Smooth, Denoise.Light, SourceAspect.Auto, WideMode.Keep, 160);
    public static EncodeOptions YouTube { get; } = new(VideoCodec.H264, 21, "veryfast", 1080, Deinterlace.Smooth, Denoise.Light, SourceAspect.Auto, WideMode.BlackBars, 192);
}
