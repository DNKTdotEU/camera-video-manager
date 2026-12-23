using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace CameraVideoManager.Core;

public sealed record EncodeProgress(TimeSpan Position, double Speed);

/// <summary>Finds and runs ffmpeg and ffprobe.</summary>
public sealed class Ffmpeg(string folder)
{
    private const int KeptLogLines = 40;

    private static readonly string Suffix = OperatingSystem.IsWindows() ? ".exe" : "";

    /// <summary>Looks next to the app, then in the project, then where Homebrew and the system keep programs.</summary>
    public static Ffmpeg Locate(string startFolder)
    {
        var places = new List<string> { Path.Combine(startFolder, "ffmpeg") };
        for (var dir = new DirectoryInfo(startFolder); dir is not null; dir = dir.Parent)
        {
            var tools = Path.Combine(dir.FullName, "tools", "ffmpeg");
            if (Directory.Exists(tools)) places.AddRange(Directory.GetDirectories(tools).Select(d => Path.Combine(d, "bin")));
        }
        if (!OperatingSystem.IsWindows()) places.AddRange(["/opt/homebrew/bin", "/usr/local/bin", "/usr/bin"]);
        places.AddRange((Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries));
        return places.FirstOrDefault(HasTools) is { } found ? new(found) : throw new DvdException(OperatingSystem.IsMacOS()
            ? "Chybí FFmpeg. V Terminálu spusť: brew install ffmpeg"
            : "Chybí FFmpeg. Spusť skript scripts\\get-ffmpeg.ps1, který ho stáhne.");
    }

    private static bool HasTools(string dir) =>
        File.Exists(Path.Combine(dir, "ffmpeg" + Suffix)) && File.Exists(Path.Combine(dir, "ffprobe" + Suffix));

    public async Task<string> ProbeAsync(IEnumerable<string> args, CancellationToken ct)
    {
        var output = new StringBuilder();
        await RunAsync("ffprobe", args, line => output.AppendLine(line), ct);
        return output.ToString();
    }

    public Task RunAsync(IEnumerable<string> args, IProgress<EncodeProgress>? progress, CancellationToken ct,
        Func<Func<ReadOnlyMemory<byte>, Task>, Task>? feed = null)
    {
        var position = TimeSpan.Zero;
        double speed = 0;
        return RunAsync("ffmpeg", args, line =>
        {
            int eq = line.IndexOf('=');
            if (eq < 0) return;
            var value = line[(eq + 1)..].Trim();
            switch (line[..eq])
            {
                case "out_time_us" when long.TryParse(value, CultureInfo.InvariantCulture, out var us) && us >= 0:
                    position = TimeSpan.FromMicroseconds(us);
                    break;
                case "speed" when double.TryParse(value.TrimEnd('x'), NumberStyles.Float, CultureInfo.InvariantCulture, out var s):
                    speed = s;
                    break;
                case "progress":
                    progress?.Report(new EncodeProgress(position, speed));
                    break;
            }
        }, ct, feed);
    }

    private static async Task FeedAsync(Process process, Func<Func<ReadOnlyMemory<byte>, Task>, Task> feed, CancellationToken ct)
    {
        try
        {
            await feed(async data => await process.StandardInput.BaseStream.WriteAsync(data, ct));
            process.StandardInput.Close();
        }
        catch (IOException) { } // ffmpeg ended early. Its exit code and log explain why.
    }

    /// <summary>Starts ffmpeg with its output open for reading. The caller owns the process.</summary>
    public Process StartStream(IEnumerable<string> args)
    {
        var process = new Process { StartInfo = Info("ffmpeg", args) };
        process.ErrorDataReceived += (_, _) => { }; // Read and dropped, so that a full pipe cannot block ffmpeg.
        process.Start();
        process.BeginErrorReadLine();
        return process;
    }

    private ProcessStartInfo Info(string tool, IEnumerable<string> args)
    {
        var info = new ProcessStartInfo(Path.Combine(folder, tool + Suffix))
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in args) info.ArgumentList.Add(a);
        return info;
    }

    private async Task RunAsync(string tool, IEnumerable<string> args, Action<string> onOutput, CancellationToken ct,
        Func<Func<ReadOnlyMemory<byte>, Task>, Task>? feed = null)
    {
        ct.ThrowIfCancellationRequested();
        var log = new Queue<string>();
        using var process = new Process { StartInfo = Info(tool, args) };
        process.StartInfo.RedirectStandardInput = feed is not null;
        process.OutputDataReceived += (_, e) => { if (e.Data is not null) onOutput(e.Data); };
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is null) return;
            lock (log)
            {
                log.Enqueue(e.Data);
                if (log.Count > KeptLogLines) log.Dequeue();
            }
        };
        process.Start();
        // Keep the computer usable during a long conversion.
        try { process.PriorityClass = ProcessPriorityClass.BelowNormal; } catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        try
        {
            if (feed is not null) await FeedAsync(process, feed, ct);
            await process.WaitForExitAsync(ct);
        }
        catch
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            await process.WaitForExitAsync(CancellationToken.None);
            throw;
        }
        if (process.ExitCode != 0)
        {
            string text;
            lock (log) text = string.Join("\n", log);
            throw new DvdException(Explain(text));
        }
    }

    private static string Explain(string log)
    {
        if (log.Contains("No space left", StringComparison.OrdinalIgnoreCase)) return "Na cílovém disku došlo místo.";
        if (log.Contains("Permission denied", StringComparison.OrdinalIgnoreCase)) return "Do vybrané složky nejde zapisovat.";
        return "Převod se nepodařil. Podrobnosti:\n" + string.Join("\n", log.Split('\n').TakeLast(6));
    }
}
