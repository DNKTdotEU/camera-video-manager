using System.Diagnostics;
using CameraVideoManager.Core;
using static SDL.SDL3;

namespace CameraVideoManager.App;

/// <summary>Plays a recording through the same filters as the export, so the picture shows the real result.</summary>
internal static class Playback
{
    private const int PreviewHeight = 540;
    private static readonly TimeSpan SoundAhead = TimeSpan.FromMilliseconds(500);

    public static EncodeOptions ForPreview(EncodeOptions o) => o with { Height = PreviewHeight };

    /// <summary>Shows one picture, or plays from the given time. Returns true when it played to the end.</summary>
    public static Task<bool> RunAsync(Ffmpeg ffmpeg, Recording recording, EncodeOptions options, TimeSpan start, bool play,
        Func<byte[], int, int, TimeSpan, Task> show, CancellationToken ct) => Task.Run(async () =>
    {
        var small = ForPreview(options);
        var (width, height) = FilterBuilder.DisplaySize(recording.Title, small);
        double rate = FilterBuilder.OutputRate(recording.Title, small);
        var frame = new byte[width * height * 4];

        using var video = ffmpeg.StartStream(FfmpegArguments.PreviewVideo(recording, small, start, !play));
        using var stopVideo = ct.Register(() => Kill(video));
        var pictures = video.StandardOutput.BaseStream;
        try
        {
            if (!await ReadFrameAsync(pictures, frame, ct)) return play;
            await show(frame, width, height, start);
            if (!play) return false;

            using var soundEnd = CancellationTokenSource.CreateLinkedTokenSource(ct);
            using var sound = new Sound();
            var feeding = recording.Title.AudioTracks > 0 && sound.Works
                ? FeedSoundAsync(ffmpeg, recording, start, sound, soundEnd.Token) : Task.CompletedTask;
            try
            {
                // Start picture and sound together.
                for (int i = 0; i < 100 && !feeding.IsCompleted && sound.Buffered == TimeSpan.Zero; i++) await Task.Delay(10, ct);
                sound.Start();
                var clock = Stopwatch.StartNew();
                var shift = TimeSpan.Zero;
                int skipped = 0;
                for (long n = 1; await ReadFrameAsync(pictures, frame, ct); n++)
                {
                    var due = TimeSpan.FromSeconds(n / rate);
                    // The sound card runs on its own clock. Follow it, but ignore its small steps.
                    if (sound.Buffered > TimeSpan.Zero)
                    {
                        var difference = sound.Position - (clock.Elapsed + shift);
                        if (Math.Abs(difference.TotalMilliseconds) > 60) shift += difference;
                    }
                    var wait = due - (clock.Elapsed + shift);
                    if (wait > TimeSpan.Zero) SDL_DelayPrecise((ulong)wait.TotalNanoseconds);
                    else if (wait.TotalMilliseconds < -80 && skipped++ < 4) continue;
                    skipped = 0;
                    ct.ThrowIfCancellationRequested();
                    await show(frame, width, height, start + due);
                }
                return true;
            }
            finally
            {
                soundEnd.Cancel();
                try { await feeding; } catch (OperationCanceledException) { }
            }
        }
        finally { Kill(video); }
    }, ct);

    private static async Task FeedSoundAsync(Ffmpeg ffmpeg, Recording recording, TimeSpan start, Sound sound, CancellationToken ct)
    {
        using var process = ffmpeg.StartStream(FfmpegArguments.PreviewSound(recording, start));
        using var stop = ct.Register(() => Kill(process));
        try
        {
            var buffer = new byte[16384];
            int count;
            while ((count = await process.StandardOutput.BaseStream.ReadAtLeastAsync(buffer, buffer.Length, false, ct)) > 0)
            {
                sound.Write(buffer.AsSpan(0, count));
                while (sound.Buffered > SoundAhead) await Task.Delay(40, ct);
            }
        }
        finally { Kill(process); }
    }

    private static async Task<bool> ReadFrameAsync(Stream stream, byte[] frame, CancellationToken ct)
    {
        int read = await stream.ReadAtLeastAsync(frame, frame.Length, throwOnEndOfStream: false, ct);
        ct.ThrowIfCancellationRequested();
        return read == frame.Length;
    }

    private static void Kill(Process process)
    {
        try { process.Kill(); }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { } // It has ended already.
    }
}
