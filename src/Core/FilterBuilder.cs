using System.Globalization;

namespace CameraVideoManager.Core;

/// <summary>Turns the picture options into an FFmpeg video filter chain.</summary>
public static class FilterBuilder
{
    private const double Wide = 16.0 / 9.0;

    public static string Build(DvdTitle title, EncodeOptions o)
    {
        var filters = new List<string>();
        if (NeedsDeinterlace(title, o))
            filters.Add($"bwdif=mode={(o.Deinterlace == Deinterlace.Smooth ? "send_field" : "send_frame")}:parity=auto:deint=all");

        // Denoise before enlarging, so that the noise is not enlarged with the picture.
        if (o.Denoise != Denoise.Off)
            filters.Add(o.Denoise switch
            {
                Denoise.Light => "hqdn3d=2:1.5:3:2.5",
                Denoise.Medium => "hqdn3d=4:3:6:4.5",
                _ => "hqdn3d=8:6:12:9",
            });

        filters.AddRange(Geometry(title, o));
        filters.Add(OutputHeight(title, o) >= 720 || title.Height >= 720
            ? "setparams=color_primaries=bt709:color_trc=bt709:colorspace=bt709"
            : title.Height == 480 || title.Height == 240
                ? "setparams=color_primaries=smpte170m:color_trc=smpte170m:colorspace=smpte170m"
                : "setparams=color_primaries=bt470bg:color_trc=smpte170m:colorspace=bt470bg");
        filters.Add("format=yuv420p");
        return string.Join(",", filters);
    }

    /// <summary>Old recordings are often interlaced without saying so. Modern and already converted video is not.</summary>
    private static bool NeedsDeinterlace(DvdTitle title, EncodeOptions o) =>
        o.Deinterlace != Deinterlace.Off && (title.Interlaced || title is { Height: <= 576, FrameRate: < 40 });

    public static double EffectiveAspect(DvdTitle title, EncodeOptions o) => o.SourceAspect switch
    {
        SourceAspect.Standard => 4.0 / 3.0,
        SourceAspect.Wide => Wide,
        _ => title.DisplayAspect,
    };

    /// <summary>The size of the result as it is shown, so with square pixels.</summary>
    public static (int Width, int Height) DisplaySize(DvdTitle title, EncodeOptions o)
    {
        int h = OutputHeight(title, o);
        double aspect = EffectiveAspect(title, o);
        return (Even(h * (aspect > 1.6 || o.WideMode == WideMode.Keep ? aspect : Wide)), h);
    }

    public static double OutputRate(DvdTitle title, EncodeOptions o) =>
        o.Deinterlace == Deinterlace.Smooth && NeedsDeinterlace(title, o) ? title.FrameRate * 2 : title.FrameRate;

    private static int OutputHeight(DvdTitle title, EncodeOptions o) => o.Height == 0 ? title.Height : o.Height;

    private static IEnumerable<string> Geometry(DvdTitle title, EncodeOptions o)
    {
        double aspect = EffectiveAspect(title, o);
        int h = OutputHeight(title, o), wide = Even(h * Wide), natural = Even(h * aspect);
        var mode = aspect > 1.6 ? WideMode.Keep : o.WideMode;

        // SD video uses BT.601 colours and HD players expect BT.709, so convert when the result is HD.
        string colours = title.Height >= 720 ? ":in_color_matrix=bt709:out_color_matrix=bt709" : h >= 720 ? ":in_color_matrix=bt601:out_color_matrix=bt709" : "";
        string Scale(int width, int height) => $"scale={width}:{height}:flags=lanczos{colours}";

        switch (mode)
        {
            case WideMode.Keep when o.Height == 0:
                return ["setdar=" + aspect.ToString("0.######", CultureInfo.InvariantCulture)];
            case WideMode.BlackBars:
                return [Scale(natural, h), "setsar=1", $"pad={wide}:{h}:(ow-iw)/2:0:black"];
            case WideMode.Crop:
                return [Scale(wide, Even(wide / aspect)), "setsar=1", $"crop={wide}:{h}"];
            case WideMode.Stretch:
                return [Scale(wide, h), "setsar=1"];
            case WideMode.BlurredBackground:
                // The background is blurred at a quarter of the size, which looks the same and is much faster.
                int bw = Even(wide / 4.0), bh = Even(h / 4.0);
                return
                [
                    "split[bg][fg];" +
                    $"[bg]scale={bw}:{Even(bw / aspect)}{colours},setsar=1,crop={bw}:{bh},gblur=sigma=10,eq=brightness=-0.08,scale={wide}:{h}:flags=bicubic,setsar=1[bgr];" +
                    $"[fg]{Scale(natural, h)},setsar=1[fgr];" +
                    "[bgr][fgr]overlay=(W-w)/2:0",
                ];
            default:
                return [Scale(natural, h), "setsar=1"];
        }
    }

    private static int Even(double value) => (int)Math.Round(value / 2, MidpointRounding.AwayFromZero) * 2;
}
