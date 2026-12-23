using System.Text;
using CameraVideoManager.Core;

namespace Core.Tests;

public sealed class CoreTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("cvm-").FullName;
    public void Dispose() => Directory.Delete(_dir, true);

    private static DvdTitle Title(double aspect = 4.0 / 3, int number = 1, int height = 576, params Chapter[] chapters) =>
        new(number, TimeSpan.FromMinutes(10), 720, height, aspect, 25, true, 1, chapters);

    private static byte[] Ifo(byte titles)
    {
        var data = new byte[4096];
        Encoding.ASCII.GetBytes("DVDVIDEO-VMG").CopyTo(data, 0);
        data[0xC7] = 1; // title table in sector 1
        data[2049] = titles;
        for (int i = 0; i < titles; i++) { data[2048 + 8 + i * 12 + 6] = 1; data[2048 + 8 + i * 12 + 7] = (byte)(i + 1); }
        return data;
    }

    /// <summary>One title with two programs. The second cell is another angle and must be left out.</summary>
    private static byte[] TitleSet()
    {
        var d = new byte[2048 * 3];
        Encoding.ASCII.GetBytes("DVDVIDEO-VTS").CopyTo(d, 0);
        d[0xCB] = 1; d[0xCF] = 2;                    // chapters in sector 1, chains in sector 2
        d[0x200] = 0x50; d[0x203] = 1; d[0x204] = 0x80; // PAL 4:3 with PCM sound
        int p = 2048;
        d[p + 1] = 1; d[p + 7] = 19; d[p + 11] = 12;
        d[p + 13] = 1; d[p + 15] = 1; d[p + 17] = 1; d[p + 19] = 2;
        int t = 4096;
        d[t + 1] = 1; d[t + 15] = 16;
        int c = t + 16;
        d[c + 2] = 2; d[c + 3] = 3; d[c + 6] = 0x30; d[c + 7] = 0x40;
        d[c + 0xE7] = 0xEC; d[c + 0xE9] = 0xF0;
        d[c + 0xEC] = 1; d[c + 0xED] = 3;
        void Cell(int i, byte kind, byte seconds, byte first, byte last)
        {
            int at = c + 0xF0 + i * 24;
            d[at] = kind; d[at + 6] = seconds; d[at + 7] = 0x40; d[at + 11] = first; d[at + 23] = last;
        }
        Cell(0, 0x50, 0x10, 0, 9);
        Cell(1, 0xD0, 0x10, 10, 19);
        Cell(2, 0x00, 0x20, 20, 39);
        return d;
    }

    [Fact]
    public void Title_list_is_read() => Assert.Equal([(1, 1), (1, 2), (1, 3)], DvdStructure.ParseTitleList(Ifo(3))!);

    [Theory]
    [InlineData(0)]
    [InlineData(100)]
    public void Impossible_title_count_is_rejected(byte count) => Assert.Null(DvdStructure.ParseTitleList(Ifo(count)));

    [Fact]
    public void Foreign_data_is_rejected()
    {
        Assert.Null(DvdStructure.ParseTitleList([]));
        Assert.Null(DvdStructure.ParseTitleList(new byte[4096]));
        Assert.Null(DvdStructure.ParseTitle(new byte[4096], 1, 1, 1));
    }

    [Fact]
    public void Title_gives_ranges_chapters_and_format()
    {
        var t = DvdStructure.ParseTitle(TitleSet(), 1, 1, 1)!;
        Assert.Equal([new SectorRange(0, 9), new SectorRange(20, 39)], t.Ranges);
        Assert.Equal([0.0, 10.0], t.Chapters.Select(c => c.Start.TotalSeconds));
        Assert.Equal(30, t.Duration.TotalSeconds);
        Assert.Equal((720, 576, false, true, 1), (t.Width, t.Height, t.IsWide, t.DvdPcm, t.AudioTracks));
    }

    [Fact]
    public void Damaged_table_falls_back_to_backup()
    {
        File.WriteAllBytes(Path.Combine(_dir, "VIDEO_TS.IFO"), new byte[4096]);
        File.WriteAllBytes(Path.Combine(_dir, "video_ts.bup"), Ifo(1));
        File.WriteAllBytes(Path.Combine(_dir, "VTS_01_0.IFO"), TitleSet().AsSpan(0, 3000).ToArray());
        File.WriteAllBytes(Path.Combine(_dir, "VTS_01_0.BUP"), TitleSet());
        Assert.Single(DvdStructure.Read(_dir));
    }

    [Fact]
    public void Missing_title_list_is_explained() => Assert.Throws<DvdException>(() => DvdStructure.Read(_dir));

    /// <summary>Behaves like a scratched disc: one area always fails.</summary>
    private sealed class Scratched(byte[] data, long from, long to) : MemoryStream(data)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) =>
            Position < to && Position + buffer.Length > from ? throw new IOException("CRC") : base.ReadAsync(buffer, ct);
    }

    [Fact]
    public async Task Reader_joins_files_and_steps_over_a_scratch()
    {
        const int sector = 2048;
        byte[] a = Enumerable.Range(0, 600 * sector).Select(i => (byte)(i / sector)).ToArray(), b = new byte[10 * sector];
        using var reader = new VobReader([new Scratched(a, 300 * sector, 301 * sector), new MemoryStream(b)]);
        var output = new MemoryStream();
        await reader.CopyAsync([new SectorRange(1, 609)], async d => await output.WriteAsync(d), default);
        Assert.Equal(16 * sector, reader.SkippedBytes);
        Assert.Equal((609 - 16) * sector, output.Length);
        Assert.Equal(1, output.ToArray()[0]);
    }

    [Fact]
    public async Task Removed_disc_stops_the_copy()
    {
        using var reader = new VobReader([new Scratched(new byte[300_000 * 2048], 0, long.MaxValue)]);
        await Assert.ThrowsAsync<DvdException>(() => reader.CopyAsync([new SectorRange(0, 299_999)], _ => Task.CompletedTask, default));
    }

    [Fact]
    public void Dvd_folder_is_found_from_parent_or_directly()
    {
        var inner = Directory.CreateDirectory(Path.Combine(_dir, "VIDEO_TS")).FullName;
        File.WriteAllBytes(Path.Combine(inner, "VIDEO_TS.IFO"), Ifo(1));
        Assert.Equal(inner, DvdScanner.FindVideoTs(_dir));
        Assert.Equal(inner, DvdScanner.FindVideoTs(inner));
        Assert.Throws<DvdException>(() => DvdScanner.FindVideoTs(Directory.CreateDirectory(Path.Combine(_dir, "x")).FullName));
    }

    [Fact]
    public void Probe_output_is_parsed()
    {
        var t = DvdScanner.ParseTitle(1, """
            {"streams":[{"codec_type":"video","width":720,"height":576,"display_aspect_ratio":"4:3","r_frame_rate":"25/1","field_order":"tt"},
            {"codec_type":"audio"}],"chapters":[{"start_time":"0.0","end_time":"5.5"}],"format":{"duration":"12.5"}}
            """)!;
        Assert.Equal(4.0 / 3, t.DisplayAspect, 3);
        Assert.False(t.IsWide);
        Assert.True(t.Interlaced);
        Assert.Equal(12.5, t.Duration.TotalSeconds);
        Assert.Equal(5.5, Assert.Single(t.Chapters).End.TotalSeconds);
    }

    [Theory]
    [InlineData(WideMode.Keep, "scale=1440:1080")]
    [InlineData(WideMode.BlackBars, "pad=1920:1080")]
    [InlineData(WideMode.Crop, "scale=1920:1440:flags=lanczos:in_color_matrix=bt601:out_color_matrix=bt709,setsar=1,crop=1920:1080")]
    [InlineData(WideMode.Stretch, "scale=1920:1080")]
    [InlineData(WideMode.BlurredBackground, "overlay=(W-w)/2:0")]
    public void Standard_picture_follows_the_wide_mode(WideMode mode, string expected) =>
        Assert.Contains(expected, FilterBuilder.Build(Title(), EncodeOptions.YouTube with { WideMode = mode }));

    [Fact]
    public void Wide_picture_ignores_the_wide_mode() =>
        Assert.DoesNotContain("pad=", FilterBuilder.Build(Title(16.0 / 9), EncodeOptions.YouTube));

    [Fact]
    public void Source_aspect_can_be_overridden() =>
        Assert.Contains("pad=1920:1080", FilterBuilder.Build(Title(16.0 / 9), EncodeOptions.YouTube with { SourceAspect = SourceAspect.Standard }));

    [Fact]
    public void Archive_keeps_the_original_pixels()
    {
        var f = FilterBuilder.Build(Title(), EncodeOptions.Archive);
        Assert.DoesNotContain("scale=", f);
        Assert.DoesNotContain("hqdn3d", f);
        Assert.Contains("setdar=1.333333", f);
    }

    [Theory]
    [InlineData("a/b:c", "a_b_c")]
    [InlineData("Třeboň mas.mp4", "Třeboň mas")]
    [InlineData(" . ", "DVD")]
    public void File_names_are_made_safe(string input, string expected) => Assert.Equal(expected, Converter.SafeName(input));

    [Fact]
    public void Existing_file_is_never_overwritten()
    {
        File.WriteAllText(Path.Combine(_dir, "a.mp4"), "old");
        File.WriteAllText(Path.Combine(_dir, "new"), "new");
        var path = Converter.MoveToFree(Path.Combine(_dir, "new"), _dir, "a", ".mp4");
        Assert.Equal("a (2).mp4", Path.GetFileName(path));
        Assert.Equal("old", File.ReadAllText(Path.Combine(_dir, "a.mp4")));
    }

    [Fact]
    public void Join_needs_the_same_format()
    {
        Assert.True(Converter.CanJoin([Title(), Title(number: 2)], EncodeOptions.YouTube));
        Assert.False(Converter.CanJoin([Title(), Title(height: 480)], EncodeOptions.YouTube));
        Assert.False(Converter.CanJoin([Title(), Title(16.0 / 9)], EncodeOptions.YouTube));
    }

    [Fact]
    public void Joined_chapters_are_shifted()
    {
        var c = new Chapter(TimeSpan.Zero, TimeSpan.FromSeconds(5));
        var text = FfmpegArguments.Metadata("A=B", [(Title(chapters: c), TimeSpan.FromSeconds(6)), (Title(chapters: c), TimeSpan.FromSeconds(6))]);
        Assert.Contains("title=A\\=B", text);
        Assert.Contains("START=6000\nEND=11000", text);
    }

    [Fact]
    public void Quotes_in_join_list_are_escaped() =>
        Assert.Equal("file 'C:\\it'\\''s.mp4'\n", FfmpegArguments.JoinList(["C:\\it's.mp4"]));

    [Theory]
    [InlineData(WideMode.Keep, 0, 768, 576)]
    [InlineData(WideMode.Crop, 0, 1024, 576)]
    [InlineData(WideMode.BlackBars, 1080, 1920, 1080)]
    public void Display_size_matches_the_options(WideMode mode, int height, int w, int h) =>
        Assert.Equal((w, h), FilterBuilder.DisplaySize(Title(), EncodeOptions.YouTube with { WideMode = mode, Height = height }));

    [Fact]
    public void Dvd_pcm_sound_is_repacked_and_other_sound_is_copied()
    {
        Assert.Contains("pcm_s24le", FfmpegArguments.Copy(Title() with { DvdPcm = true }, "m", "o"));
        Assert.DoesNotContain("pcm_s24le", FfmpegArguments.Copy(Title(), "m", "o"));
    }

    [Fact]
    public void Short_result_is_noticed()
    {
        Assert.True(Converter.IsTooShort(TimeSpan.FromMinutes(44), TimeSpan.FromMinutes(40)));
        Assert.False(Converter.IsTooShort(TimeSpan.FromMinutes(44), TimeSpan.FromMinutes(44) - TimeSpan.FromSeconds(1)));
    }
}
