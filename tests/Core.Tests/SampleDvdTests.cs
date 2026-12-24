using CameraVideoManager.Core;

namespace Core.Tests;

/// <summary>Runs only when CVM_SAMPLE_DVD points at a DVD or a folder with VIDEO_TS. Meant for a short sample.</summary>
public sealed class SampleDvdFactAttribute : FactAttribute
{
    public static string? Sample => Environment.GetEnvironmentVariable("CVM_SAMPLE_DVD");
    public SampleDvdFactAttribute() { if (string.IsNullOrEmpty(Sample)) Skip = "CVM_SAMPLE_DVD is not set."; }
}

public sealed class SampleDvdTests : IAsyncLifetime
{
    private readonly string _dir = Directory.CreateTempSubdirectory("cvm-č-").FullName;
    private readonly Ffmpeg _ffmpeg = Ffmpeg.Locate(AppContext.BaseDirectory);
    private DvdSource _source = null!;
    private Recording _copy = null!;

    public async Task InitializeAsync()
    {
        if (SampleDvdFactAttribute.Sample is not { Length: > 0 } sample) return;
        _source = await DvdScanner.ScanAsync(sample);
        // A short sample holds only the beginning of what its index describes.
        var title = _source.Titles[0];
        long sectors = Enumerable.Range(1, 9).Select(i => DvdStructure.FindFile(_source.VideoTsPath, $"VTS_{title.TitleSet:00}_{i}.VOB"))
            .OfType<string>().Sum(f => new FileInfo(f).Length / DvdStructure.SectorSize);
        title = title with { Ranges = title.Ranges.Where(r => r.First < sectors).Select(r => r with { Last = Math.Min(r.Last, sectors - 1) }).ToList() };
        _source = _source with { Titles = [title, .. _source.Titles.Skip(1)] };
        var result = await new Converter(_ffmpeg).CopyAsync(_source, [_source.Titles[0]], _dir, null, default);
        _copy = (await new DvdScanner(_ffmpeg).OpenCopyAsync(Assert.Single(result.Files)))!;
    }

    public Task DisposeAsync() { Directory.Delete(_dir, true); return Task.CompletedTask; }

    /// <summary>Size and checksum of the stored picture and sound data, without decoding them.</summary>
    private async Task<string[]> Packets(params string[] input)
    {
        using var process = _ffmpeg.StartStream([.. input, "-map", "0:v:0", "-map", "0:a:0", "-c", "copy", "-f", "streamhash", "-hash", "md5", "pipe:1"]);
        var text = await process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync();
        return text.Split('\n').Where(l => l.Length > 0 && l[0] != '#').Select(l => l.Split(", S=")[0].Trim()).ToArray();
    }

    [SampleDvdFact]
    public async Task Copy_holds_exactly_the_same_data()
    {
        var original = await Packets("-f", "mpeg", "-probesize", "60M", "-analyzeduration", "60M", "-i", DvdStructure.FindFile(_source.VideoTsPath, "VTS_01_1.VOB")!);
        Assert.Equal(2, original.Length);
        Assert.Equal(original, await Packets("-i", _copy.Path));
        Assert.Equal(_source.Titles[0].DisplayAspect, _copy.Title.DisplayAspect, 2);
        Assert.True(_copy.Title.Interlaced);
    }

    private sealed class DamagedDisc(DvdSource s, DvdTitle t) : VobReader(s.VideoTsPath, t.TitleSet, t.Ranges)
    {
        public override void Read(long position, Span<byte> buffer)
        {
            if (position <= 4400 && position + buffer.Length / Sector > 4000) throw new IOException("CRC");
            base.Read(position, buffer);
        }
    }

    [SampleDvdFact]
    public async Task Damaged_disc_gives_a_playable_copy_and_can_be_completed_later()
    {
        var output = Path.Combine(_dir, "damaged");
        var damaged = await new Converter(_ffmpeg) { OpenDisc = (s, t) => new DamagedDisc(s, t) }.CopyAsync(_source, [_source.Titles[0]], output, null, default);
        Assert.NotEmpty(damaged.Warnings);
        Assert.Single(Directory.GetFiles(output, "*.dvdpart"));
        var copy = (await new DvdScanner(_ffmpeg).OpenCopyAsync(Assert.Single(damaged.Files)))!;
        Assert.InRange(copy.Title.Duration.TotalSeconds, _copy.Title.Duration.TotalSeconds - 3, _copy.Title.Duration.TotalSeconds + 1);
        var export = await new Converter(_ffmpeg).ExportAsync([copy], EncodeOptions.Archive with { Speed = "ultrafast" }, output, "x", false, null, default);
        Assert.Empty(export.Warnings);

        // The disc is clean now, so the next copy is complete.
        var second = await new Converter(_ffmpeg).CopyAsync(_source, [_source.Titles[0]], output, null, default);
        Assert.Empty(Directory.GetFiles(output, "*.dvdpart"));
        Assert.Equal(await Packets("-i", _copy.Path), await Packets("-i", Assert.Single(second.Files)));
    }

    [SampleDvdFact]
    public async Task Two_recordings_are_joined_into_one_file()
    {
        var output = Path.Combine(_dir, "out");
        var result = await new Converter(_ffmpeg).ExportAsync([_copy, _copy],
            EncodeOptions.Archive with { Speed = "ultrafast" }, output, "Spojené", true, null, default);
        var file = Assert.Single(result.Files);
        Assert.Equal([file], Directory.GetFiles(output)); // no temporary files left
        var joined = (await new DvdScanner(_ffmpeg).OpenCopyAsync(file))!.Title;
        Assert.Equal(_copy.Title.Duration.TotalSeconds * 2, joined.Duration.TotalSeconds, 0.5);
        Assert.Equal(_copy.Title.DisplayAspect, joined.DisplayAspect, 2);
        Assert.Equal(50, joined.FrameRate, 1);
        Assert.True(joined.Chapters.Count >= 2);
        Assert.Equal(1, joined.AudioTracks);
    }

    [SampleDvdFact]
    public async Task Every_format_and_codec_works_while_a_dvd_is_being_copied()
    {
        var output = Path.Combine(_dir, "formats");
        var copying = new Converter(_ffmpeg).CopyAsync(_source, [_source.Titles[0]], output, null, default);
        foreach (var container in Enum.GetValues<Container>())
            foreach (var codec in Enum.GetValues<VideoCodec>())
            {
                var options = EncodeOptions.Small with { Speed = "ultrafast", Codec = codec, Container = container, Deinterlace = Deinterlace.SameRate };
                bool join = codec == VideoCodec.H264;
                var result = await new Converter(_ffmpeg).ExportAsync(join ? [_copy, _copy] : [_copy], options, output, $"{codec}", join, null, default);
                Assert.Empty(result.Warnings);
                var file = Assert.Single(result.Files);
                Assert.Equal($"{codec}{options.Extension}", Path.GetFileName(file));
                var title = (await new DvdScanner(_ffmpeg).OpenCopyAsync(file))!.Title;
                Assert.Equal(_copy.Title.Duration.TotalSeconds * (join ? 2 : 1), title.Duration.TotalSeconds, 0.5);
                Assert.Equal(_copy.Title.DisplayAspect, title.DisplayAspect, 2);
                Assert.Equal(1, title.AudioTracks);
            }
        Assert.Equal(await Packets("-i", _copy.Path), await Packets("-i", Assert.Single((await copying).Files)));
        Assert.Empty(Directory.GetFiles(output, "*.part.*"));
    }

    [SampleDvdFact]
    public async Task Copy_gets_the_chosen_name_and_other_files_can_be_converted()
    {
        var output = Path.Combine(_dir, "names");
        var copy = await new Converter(_ffmpeg).CopyAsync(_source, [_source.Titles[0]], output, null, default, copyName: "Masopust: 2018");
        Assert.Equal("Masopust_ 2018.mkv", Path.GetFileName(Assert.Single(copy.Files)));

        // An AVI, without sound, as from an old camera.
        var avi = Path.Combine(output, "kamera.avi");
        await _ffmpeg.RunAsync(["-v", "error", "-f", "lavfi", "-i", "testsrc2=s=1280x720:r=30:d=3", "-c:v", "mpeg4", "-q:v", "5", "-progress", "pipe:1", avi], null, default);
        var recording = (await new DvdScanner(_ffmpeg).OpenCopyAsync(avi))!;
        var result = await new Converter(_ffmpeg).ExportAsync([recording], EncodeOptions.Small with { Speed = "ultrafast" }, output, "kamera", false, null, default);
        Assert.Empty(result.Warnings);
        var title = (await new DvdScanner(_ffmpeg).OpenCopyAsync(Assert.Single(result.Files)))!.Title;
        Assert.Equal((1280, 720, 30.0, 0), (title.Width, title.Height, title.FrameRate, title.AudioTracks));
    }

    [SampleDvdFact]
    public async Task Preview_picture_has_the_announced_size_in_every_wide_mode()
    {
        foreach (var mode in Enum.GetValues<WideMode>())
        {
            var options = EncodeOptions.YouTube with { SourceAspect = SourceAspect.Standard, WideMode = mode, Height = 540 };
            using var process = _ffmpeg.StartStream(FfmpegArguments.PreviewVideo(_copy, options, TimeSpan.FromSeconds(5), true));
            var data = new MemoryStream();
            await process.StandardOutput.BaseStream.CopyToAsync(data);
            var (w, h) = FilterBuilder.DisplaySize(_copy.Title, options);
            Assert.Equal(w * h * 4, data.Length);
        }
    }

    [SampleDvdFact]
    public async Task Cancelling_leaves_nothing_behind()
    {
        var output = Path.Combine(_dir, "out");
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new Converter(_ffmpeg).ExportAsync([_copy], EncodeOptions.YouTube, output, "x", false, null, cancel.Token));
        Assert.Empty(Directory.GetFiles(output));
    }
}
