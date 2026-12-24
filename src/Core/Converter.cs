using System.Globalization;

namespace CameraVideoManager.Core;

public sealed record ConversionProgress(double Fraction, TimeSpan? Remaining, string Step)
{
    /// <summary>True while a copy can be finished from what has been read.</summary>
    public bool CanFinish { get; init; }
    public bool Damaged { get; init; }
}
public sealed record ConversionResult(IReadOnlyList<string> Files, IReadOnlyList<string> Warnings);

/// <summary>Copies recordings from a DVD to the disk and exports the copies as MP4, MKV or MOV files.</summary>
public sealed class Converter(Ffmpeg ffmpeg)
{
    internal Func<DvdSource, DvdTitle, VobReader> OpenDisc { get; init; } = (s, t) => new VobReader(s.VideoTsPath, t.TitleSet, t.Ranges);

    /// <summary>
    /// Copies titles without encoding them again, one MKV file for each.
    /// The data is first collected on the disk, so that nothing is lost when the DVD is damaged or the copy is cancelled.
    /// </summary>
    /// <param name="finish">Ends the reading early and makes the copy from what was read.</param>
    public async Task<ConversionResult> CopyAsync(DvdSource source, IReadOnlyList<DvdTitle> titles, string folder,
        IProgress<ConversionProgress>? progress, CancellationToken ct, CancellationToken finish = default, DamageControl? damage = null, string? copyName = null)
    {
        if (titles.Count == 0) throw new DvdException("Vyber aspoň jeden záznam.");
        damage ??= new DamageControl();
        using var work = new WorkFolder(folder);
        var files = new List<string>();
        var warnings = new List<string>();
        for (int i = 0; i < titles.Count; i++)
        {
            var title = titles[i];
            var label = string.IsNullOrWhiteSpace(copyName) ? source.Name : copyName.Trim();
            var name = SafeName(label);
            if (source.Titles.Count > 1) name += $" - {title.Number:00}";
            var suffix = titles.Count == 1 ? "" : $", záznam {i + 1} z {titles.Count}";
            using var image = DiscImage.Open(folder, name, title);
            CheckSpace(image.MissingSectors * VobReader.Sector + title.Bytes, folder);

            using (var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, finish))
                await Task.Run(() =>
                {
                    using var disc = OpenDisc(source, title);
                    long before = image.Total - image.MissingSectors;
                    var clock = System.Diagnostics.Stopwatch.StartNew();
                    image.Fill(disc, damage, p =>
                    {
                        double speed = (p.Read - before) / Math.Max(0.1, clock.Elapsed.TotalSeconds);
                        long left = p.Total - p.Read - p.Damaged;
                        var damaged = p.Damaged > 0 ? $", poškozeno {Megabytes(p.Damaged):0.0} MB" : "";
                        progress?.Report(new((double)p.Read / p.Total,
                            !p.Returning && clock.Elapsed.TotalSeconds > 5 && speed > 1 ? TimeSpan.FromSeconds(left / speed) : null,
                            (p.Returning ? "Zkouším znovu poškozená místa" : p.Waiting ? "Zkouším poškozené místo" : "Kopíruji z DVD") + suffix + damaged) { CanFinish = p.Read > 0, Damaged = p.Damaged > 0 || p.Waiting });
                    }, stop.Token);
                }, CancellationToken.None);
            ct.ThrowIfCancellationRequested();

            long missing = image.MissingSectors;
            if (missing == image.Total) throw new DvdException("Z tohoto záznamu se nepodařilo přečíst vůbec nic. Zkus disk očistit nebo vložit do jiné mechaniky.");
            string part = work.Temp(name, ".mkv"), metadata = work.Temp(name, ".ini");
            await File.WriteAllTextAsync(metadata, FfmpegArguments.Metadata(label, [(title, title.Duration)]), ct);
            await ffmpeg.RunAsync(FfmpegArguments.Copy(title, metadata, part), new Steps(progress, "Ukládám kopii" + suffix, [title.Duration]).For(0), ct,
                write => image.WriteToAsync(write, ct));
            if (missing == 0) await CheckLengthAsync(part, title.Duration, $"Záznam {title.Number}", warnings, ct);
            files.Add(MoveToFree(part, folder, name, ".mkv"));
            if (missing == 0) image.Delete();
            else
                warnings.Add($"Záznam {title.Number}: chybí {Megabytes(missing):0.0} MB, asi {Clock(title.Duration * ((double)missing / image.Total))} videa. " +
                    "Očisti disk nebo zkus jinou mechaniku a zkopíruj ho znovu, dočtou se jen chybějící místa. " +
                    $"Když už to nechceš zkoušet, smaž soubor {Path.GetFileName(image.DataPath)}.");
        }
        return new(files, warnings);
    }

    private static double Megabytes(long sectors) => sectors * (double)VobReader.Sector / 1e6;

    public async Task<ConversionResult> ExportAsync(IReadOnlyList<Recording> recordings, EncodeOptions options,
        string outputFolder, string fileName, bool join, IProgress<ConversionProgress>? progress, CancellationToken ct)
    {
        if (recordings.Count == 0) throw new DvdException("Vyber aspoň jeden záznam.");
        join &= recordings.Count > 1;
        if (join && !CanJoin(recordings.Select(r => r.Title).ToList(), options))
            throw new DvdException("Záznamy mají různý formát, proto je nejde spojit. Ulož je zvlášť.");
        using var work = new WorkFolder(outputFolder);
        var name = SafeName(fileName);
        var files = new List<string>();
        var warnings = new List<string>();
        var parts = new List<(string File, DvdTitle Title, TimeSpan Duration)>();
        var steps = new Steps(progress, "Převádím", recordings.Select(r => r.Title.Duration).ToList());
        for (int i = 0; i < recordings.Count; i++)
        {
            var recording = recordings[i];
            var part = work.Temp(name, options.Extension);
            await ffmpeg.RunAsync(FfmpegArguments.Convert(recording, options, part), steps.For(i), ct);
            var length = await CheckLengthAsync(part, recording.Title.Duration, recording.Name, warnings, ct);
            if (join) parts.Add((part, recording.Title, length));
            else files.Add(MoveToFree(part, outputFolder, recordings.Count == 1 ? name : SafeName(recording.Name), options.Extension));
        }

        if (join)
        {
            progress?.Report(new(1, null, "Spojuji do jednoho souboru"));
            string list = work.Temp(name, ".txt"), metadata = work.Temp(name, ".ini"), joined = work.Temp(name, options.Extension);
            await File.WriteAllTextAsync(list, FfmpegArguments.JoinList(parts.Select(p => p.File)), ct);
            await File.WriteAllTextAsync(metadata, FfmpegArguments.Metadata(name, parts.Select(p => (p.Title, p.Duration))), ct);
            await ffmpeg.RunAsync(FfmpegArguments.Join(list, metadata, options.Container, joined), null, ct);
            files.Add(MoveToFree(joined, outputFolder, name, options.Extension));
        }
        return new(files, warnings);
    }

    /// <summary>Joining without encoding again needs the same picture format in every part.</summary>
    public static bool CanJoin(IReadOnlyList<DvdTitle> titles, EncodeOptions o) =>
        titles.Select(t => (t.Width, t.Height, Aspect: Math.Round(FilterBuilder.EffectiveAspect(t, o), 2), Rate: Math.Round(t.FrameRate, 2), t.AudioTracks))
            .Distinct().Count() <= 1;

    public static bool IsTooShort(TimeSpan expected, TimeSpan actual) =>
        (expected - actual).TotalSeconds > 2 + expected.TotalSeconds * 0.005;

    public static string SafeName(string name)
    {
        var clean = string.Concat(name.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c)).Trim().TrimEnd('.');
        if (Path.GetExtension(clean).ToLowerInvariant() is ".mp4" or ".mkv" or ".mov") clean = clean[..^4].TrimEnd();
        return clean.Length == 0 ? "DVD" : clean;
    }

    /// <summary>Renames a video on the disk and returns its new path. An existing file is never overwritten.</summary>
    public static string Rename(string path, string name)
    {
        var target = Path.Combine(Path.GetDirectoryName(path)!, SafeName(name) + Path.GetExtension(path));
        if (target == path) return path;
        // On most disks a change of capital letters finds the same file.
        if (File.Exists(target) && !target.Equals(path, StringComparison.OrdinalIgnoreCase)) throw new DvdException("Soubor s tímhle názvem už ve složce je. Zvol jiný.");
        try { File.Move(path, target); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new DvdException("Soubor se nepodařilo přejmenovat. Možná ho používá jiný program."); }
        return target;
    }

    /// <summary>Gives the finished file its name. An existing file is never overwritten.</summary>
    public static string MoveToFree(string from, string folder, string name, string extension)
    {
        for (int n = 1; ; n++)
        {
            var target = Path.Combine(folder, n == 1 ? name + extension : $"{name} ({n}){extension}");
            if (File.Exists(target)) continue;
            try { File.Move(from, target, overwrite: false); return target; }
            catch (IOException) when (File.Exists(target)) { }
        }
    }

    private async Task<TimeSpan> CheckLengthAsync(string file, TimeSpan expected, string label, List<string> warnings, CancellationToken ct)
    {
        var text = await ffmpeg.ProbeAsync(["-v", "error", "-show_entries", "format=duration", "-of", "csv=p=0", file], ct);
        var length = double.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var s) ? TimeSpan.FromSeconds(s) : TimeSpan.Zero;
        if (IsTooShort(expected, length))
            warnings.Add($"{label}: výsledek je kratší, než má být ({Clock(length)} místo {Clock(expected)}). Disk je možná poškrábaný.");
        return length;
    }

    private static void CheckSpace(long needed, string folder)
    {
        try
        {
            // The longest matching mount point, because on macOS every disk is mounted under the same root.
            var drive = DriveInfo.GetDrives().Where(d => folder.StartsWith(d.Name, StringComparison.OrdinalIgnoreCase)).MaxBy(d => d.Name.Length);
            if (drive is null) return; // A network folder.
            long free = drive.AvailableFreeSpace;
            if (free < needed)
                throw new DvdException($"Na disku není dost místa: kopie potřebuje asi {needed / 1e9:0.0} GB a volných je {free / 1e9:0.0} GB.");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private static string Clock(TimeSpan t) => t.ToString(@"h\:mm\:ss", CultureInfo.InvariantCulture);

    /// <summary>Hands out temporary files next to the result and removes what is left of them at the end.</summary>
    private sealed class WorkFolder : IDisposable
    {
        private readonly string _folder;
        private readonly List<string> _files = [];

        public WorkFolder(string folder)
        {
            if (!Path.IsPathFullyQualified(folder)) throw new DvdException("Vyber složku, kam se má video uložit.");
            try { Directory.CreateDirectory(folder); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new DvdException("Do vybrané složky nejde zapisovat."); }
            _folder = folder;
        }

        public string Temp(string name, string extension)
        {
            var path = Path.Combine(_folder, $"{name}.{Guid.NewGuid():N}.part{extension}");
            _files.Add(path);
            return path;
        }

        public void Dispose()
        {
            foreach (var path in _files)
                try { File.Delete(path); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>Turns the progress of single steps into progress of the whole job.</summary>
    private sealed class Steps(IProgress<ConversionProgress>? progress, string verb, IReadOnlyList<TimeSpan> lengths)
    {
        private readonly double _total = Math.Max(1, lengths.Sum(l => l.TotalSeconds));

        public IProgress<EncodeProgress> For(int index)
        {
            double before = lengths.Take(index).Sum(l => l.TotalSeconds), length = lengths[index].TotalSeconds;
            var step = lengths.Count == 1 ? verb : $"{verb}, záznam {index + 1} z {lengths.Count}";
            return new Relay(p =>
            {
                double at = before + Math.Min(p.Position.TotalSeconds, length);
                progress?.Report(new(Math.Min(1, at / _total), p.Speed > 0.01 ? TimeSpan.FromSeconds((_total - at) / p.Speed) : null, step));
            });
        }
    }

    // Progress<T> would post to a captured context and could arrive out of order.
    private sealed class Relay(Action<EncodeProgress> action) : IProgress<EncodeProgress>
    {
        public void Report(EncodeProgress value) => action(value);
    }
}
