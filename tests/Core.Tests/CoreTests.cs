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

    /// <summary>A disc where sector n is filled with a value made from n, and some sectors cannot be read.</summary>
    private sealed class TestDisc(params (long First, long Last)[] bad) : VobReader([], [])
    {
        public int Failures, Reads;
        public bool Removed, Healed, Stuck;
        public Action? OnRead;

        public override void Read(long position, Span<byte> buffer)
        {
            Reads++;
            OnRead?.Invoke();
            long last = position + buffer.Length / Sector - 1;
            if (Removed || Stuck || !Healed && bad.Any(b => b.First <= last && b.Last >= position)) { Failures++; throw new IOException("CRC"); }
            for (int i = 0; i < buffer.Length; i += Sector) buffer.Slice(i, Sector).Fill(Value(position + i / Sector));
        }

        public override bool DiscIsThere() => !Removed;
        public static byte Value(long sector) => (byte)(sector * 7 + sector / 256 + 1);
    }

    private const long Sectors = 60_000;
    private static DvdTitle DiscTitle(long first = 0) => Title() with { TitleSet = 1, Ranges = [new(first, first + Sectors - 1)] };
    private static DamageControl Long => new();

    private static async Task<List<byte>> Content(DiscImage image)
    {
        var sectors = new List<byte>();
        await image.WriteToAsync(d => { for (int i = 0; i < d.Length; i += 2048) { Assert.Equal(d.Span[i], d.Span[i + 2047]); sectors.Add(d.Span[i]); } return Task.CompletedTask; }, default);
        return sectors;
    }

    [Fact]
    public async Task Good_disc_is_read_completely()
    {
        using var image = DiscImage.Open(_dir, "a", DiscTitle());
        image.Fill(new TestDisc(), Long, null, default);
        Assert.Empty(image.Missing);
        Assert.Equal(Enumerable.Range(0, (int)Sectors).Select(n => TestDisc.Value(n)), await Content(image));
        image.Delete();
        Assert.Empty(Directory.GetFiles(_dir));
    }

    [Fact]
    public async Task Damage_costs_little_data_and_few_failed_reads()
    {
        var disc = new TestDisc((10_000, 10_003), (30_000, 33_999), (59_990, 59_999));
        using var image = DiscImage.Open(_dir, "a", DiscTitle());
        image.Fill(disc, Long, null, default);
        Assert.InRange(image.MissingSectors, 4014, 4014 + 3 * 32);
        Assert.True(disc.Failures < 55, $"{disc.Failures} failed reads");
        var missing = image.Missing.SelectMany(m => Enumerable.Range((int)m.First, (int)(m.Last - m.First + 1))).ToHashSet();
        Assert.Equal(Enumerable.Range(0, (int)Sectors).Where(n => !missing.Contains(n)).Select(n => TestDisc.Value(n)), await Content(image));
    }

    [Fact]
    public void Good_parts_come_before_repairs()
    {
        var disc = new TestDisc((10_000, 13_999));
        using var image = DiscImage.Open(_dir, "a", DiscTitle());
        var states = new List<ReadProgress>();
        image.Fill(disc, new DamageControl { Options = new(RepairMinutes: 0) }, states.Add, default); // no time for repairs
        Assert.True(image.Missing.All(m => m.First >= 9_900 && m.Last < 30_000));
        Assert.DoesNotContain(states, s => s.Returning);
        Assert.Equal(image.MissingSectors, states[^1].Damaged);
    }

    [Fact]
    public async Task Next_attempt_reads_only_what_is_missing()
    {
        using (var image = DiscImage.Open(_dir, "a", DiscTitle())) image.Fill(new TestDisc((30_000, 33_999)), Long, null, default);
        using (var other = DiscImage.Open(_dir, "a", DiscTitle(5))) Assert.Equal(Sectors, other.MissingSectors); // another disc of the same name
        using var again = DiscImage.Open(_dir, "whatever", DiscTitle());
        Assert.InRange(again.MissingSectors, 4000, 4032);
        var cleaned = new TestDisc();
        again.Fill(cleaned, Long, null, default);
        Assert.Empty(again.Missing);
        Assert.True(cleaned.Reads < 40);
        Assert.Equal(Enumerable.Range(0, (int)Sectors).Select(n => TestDisc.Value(n)), await Content(again));
    }

    [Fact]
    public void Stopping_or_removing_the_disc_keeps_the_data()
    {
        using var stop = new CancellationTokenSource();
        var disc = new TestDisc();
        disc.OnRead = () => { if (disc.Reads == 50) stop.Cancel(); };
        using (var image = DiscImage.Open(_dir, "a", DiscTitle())) image.Fill(disc, Long, null, stop.Token);
        using (var image = DiscImage.Open(_dir, "a", DiscTitle()))
        {
            Assert.Equal(Sectors - 50 * 256, image.MissingSectors);
            disc.OnRead = () => disc.Removed = disc.Reads >= 60;
            Assert.Throws<DvdException>(() => image.Fill(disc, Long, null, default));
        }
        using var last = DiscImage.Open(_dir, "a", DiscTitle());
        Assert.Equal(Sectors - 59 * 256, last.MissingSectors);
    }

    [Fact]
    public void User_chooses_the_jump_and_is_asked_once()
    {
        int asked = 0;
        DamageControl control = null!;
        control = new DamageControl { OnDamage = _ => { asked++; control.Options = new(SkipSeconds: 10, RepairMinutes: 0); } };
        using var image = DiscImage.Open(_dir, "a", DiscTitle() with { Duration = TimeSpan.FromSeconds(600) }); // 100 sectors a second
        image.Fill(new TestDisc((10_000, 10_003), (30_000, 30_003)), control, null, default);
        Assert.Equal(1, asked);
        Assert.Equal([new SectorRange(9_984, 10_983), new SectorRange(29_928, 30_927)], image.Missing);
    }

    [Fact]
    public void Waiting_gives_a_bad_place_more_attempts()
    {
        var disc = new TestDisc((0, 3));
        using var stop = new CancellationTokenSource();
        disc.OnRead = () => { if (disc.Reads == 20) stop.Cancel(); };
        using var image = DiscImage.Open(_dir, "a", DiscTitle());
        var states = new List<ReadProgress>();
        image.Fill(disc, new DamageControl { Options = new(WaitSeconds: 60) }, states.Add, stop.Token);
        Assert.All(states, s => Assert.True(s.Waiting));
        Assert.NotEmpty(states);
        Assert.Equal(20, disc.Failures); // all at the same place, without a jump
    }

    [Fact]
    public void Drive_that_stopped_reading_is_not_taken_for_damage()
    {
        var disc = new TestDisc((20_000, Sectors));
        disc.OnRead = () => { if (disc.Failures > 0) disc.Stuck = true; };
        using (var image = DiscImage.Open(_dir, "a", DiscTitle()))
            Assert.Contains("přestala číst", Assert.Throws<DvdException>(() => image.Fill(disc, Long, null, default)).Message);
        Assert.True(disc.Failures < 10);
        using var kept = DiscImage.Open(_dir, "a", DiscTitle());
        Assert.InRange(kept.MissingSectors, 40_000, 40_256);
    }

    [Fact]
    public void Missing_places_are_tried_again_on_request()
    {
        var bad = new TestDisc((30_000, 33_999));
        int asked = 0;
        var control = new DamageControl { TryAgain = (seconds, _) => { Assert.InRange(seconds, 1, 1000); bad.Healed = ++asked == 2; return asked < 5; } };
        using var image = DiscImage.Open(_dir, "a", DiscTitle());
        image.Fill(bad, control, null, default);
        Assert.Equal(2, asked);
        Assert.Empty(image.Missing);
    }

    [Fact]
    public void Renaming_keeps_the_type_and_never_overwrites()
    {
        string a = Path.Combine(_dir, "a.mkv"), b = Path.Combine(_dir, "b.mkv");
        File.WriteAllText(a, "a"); File.WriteAllText(b, "b");
        Assert.Throws<DvdException>(() => Converter.Rename(a, "b"));
        Assert.Equal("b", File.ReadAllText(b));
        var renamed = Converter.Rename(a, "Masopust: 2018.mkv");
        Assert.Equal("Masopust_ 2018.mkv", Path.GetFileName(renamed));
        Assert.Equal("a", File.ReadAllText(renamed));
        Assert.Equal("MASOPUST_ 2018.mkv", Path.GetFileName(Converter.Rename(renamed, "MASOPUST: 2018")));
    }

    [Fact]
    public void Phone_video_is_turned_and_not_deinterlaced()
    {
        var title = DvdScanner.ParseTitle(1, """
            {"streams":[{"codec_type":"video","width":1920,"height":1080,"r_frame_rate":"90000/1","avg_frame_rate":"30/1","field_order":"progressive",
            "side_data_list":[{"side_data_type":"Display Matrix","rotation":-90}]}],"format":{"duration":"12.5"}}
            """)!;
        Assert.Equal((1080, 1920, 30.0), (title.Width, title.Height, title.FrameRate));
        Assert.Equal(9.0 / 16, title.DisplayAspect, 3);
        Assert.DoesNotContain("bwdif", FilterBuilder.Build(title, EncodeOptions.YouTube));
        Assert.DoesNotContain("bt601", FilterBuilder.Build(title, EncodeOptions.YouTube));
        Assert.Equal(30, FilterBuilder.OutputRate(title, EncodeOptions.YouTube));
    }

    [Fact]
    public void Reader_joins_files_and_ranges()
    {
        byte[] Data(int from, int count) => Enumerable.Range(0, count * 2048).Select(i => (byte)(from + i / 2048)).ToArray();
        using var reader = new VobReader([new MemoryStream(Data(0, 10)), new MemoryStream(Data(10, 10))], [new(2, 11), new(15, 19)]);
        var buffer = new byte[15 * 2048];
        reader.Read(0, buffer);
        Assert.Equal([2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 15, 16, 17, 18, 19], Enumerable.Range(0, 15).Select(i => buffer[i * 2048]));
        Assert.Throws<IOException>(() => reader.Read(1, buffer));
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
    [InlineData("Třeboň mas.MOV", "Třeboň mas")]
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
