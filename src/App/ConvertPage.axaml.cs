using Avalonia.Controls;
using CameraVideoManager.Core;

namespace CameraVideoManager.App;

internal sealed record CopyItem(Recording Recording, bool IsCopy)
{
    public override string ToString() => $"{(IsCopy ? Recording.Name : Path.GetFileName(Recording.Path))}  ({Recording.Title.Duration:h\\:mm\\:ss}, {(Recording.Title.IsWide ? "16:9" : "4:3")})";
}

/// <summary>Plays, adjusts and exports recordings that are on the disk.</summary>
public sealed partial class ConvertPage : UserControl
{
    private const int WorstCrf = 30; // The slider shows quality, which runs against the encoder's scale.

    private readonly Ffmpeg? _ffmpeg;
    private readonly Dictionary<(string, long, DateTime), Recording> _opened = [];
    private readonly List<string> _files = []; // Opened one by one, from any folder.
    private EncodeOptions _preset = EncodeOptions.YouTube;
    private bool _applying = true;
    private int _loading;
    private bool _reloading;
    private string _suggestedName = "";

    public ConvertPage()
    {
        InitializeComponent();
        HeightBox.ItemsSource = new Choice<int>[] { new("Původní", 0), new("720 (HD)", 720), new("1080 (Full HD)", 1080), new("1440 (QHD)", 1440) };
        DenoiseBox.ItemsSource = new Choice<Denoise>[] { new("Žádné", Denoise.Off), new("Jemné", Denoise.Light), new("Střední", Denoise.Medium), new("Silné", Denoise.Strong) };
        AspectBox.ItemsSource = new Choice<SourceAspect>[] { new("Podle záznamu", SourceAspect.Auto), new("Vždy 4:3", SourceAspect.Standard), new("Vždy 16:9", SourceAspect.Wide) };
        WideBox.ItemsSource = new Choice<WideMode>[] { new("Nechat 4:3", WideMode.Keep), new("Černé pruhy", WideMode.BlackBars), new("Rozmazané pozadí", WideMode.BlurredBackground), new("Oříznout", WideMode.Crop), new("Roztáhnout", WideMode.Stretch) };
        DeinterlaceBox.ItemsSource = new Choice<Deinterlace>[] { new("Ano, plynule", Deinterlace.Smooth), new("Ano, méně snímků", Deinterlace.SameRate), new("Ne", Deinterlace.Off) };
        CodecBox.ItemsSource = new Choice<VideoCodec>[] { new("H.264, jde všude", VideoCodec.H264), new("H.265, úspornější", VideoCodec.H265) };
        FormatBox.ItemsSource = new Choice<Container>[] { new("MP4, jde všude", Container.Mp4), new("MKV", Container.Mkv), new("MOV, pro střih a Mac", Container.Mov) };
        FormatBox.SelectedIndex = 0;
        Folder.Text = Settings.Current.Output;

        PickOutput.Click += async (_, _) => { if (await Desktop.PickFolderAsync(this, "Kam uložit video", Folder.Text) is { } f) Folder.Text = f; };
        Desktop.BindCopiesFolder(this, CopiesFolder, PickCopies);
        string copies = Settings.Current.Copies;
        Settings.Changed += async () =>
        {
            if (copies == Settings.Current.Copies || _ffmpeg is null) return;
            copies = Settings.Current.Copies;
            await ReloadCopiesAsync();
        };
        OpenFile.Click += async (_, _) => await OpenFilesAsync();
        RenameButton.Click += async (_, _) => await RenameAsync();
        ExportButton.Click += (_, _) => { Player.Pause(); Job.Start(ExportAsync, "Zrušeno."); };
        Job.Changed += () => { Left.IsEnabled = OutputPanel.IsVisible = !Job.IsBusy; };
        Copies.SelectionChanged += (_, _) => { if (!_reloading) OnSelection(); };
        foreach (var preset in new[] { PresetArchive, PresetSmall, PresetYouTube })
            preset.IsCheckedChanged += (_, _) => { if (preset.IsChecked == true) ApplyPreset(); };
        foreach (var box in new[] { HeightBox, DenoiseBox, AspectBox, WideBox, DeinterlaceBox, CodecBox })
            box.SelectionChanged += (_, _) => OnOption();
        Quality.ValueChanged += (_, _) => OnOption();
        _applying = false;
        PresetYouTube.IsChecked = true;

        try
        {
            _ffmpeg = Ffmpeg.Locate(AppContext.BaseDirectory);
            Player.Use(_ffmpeg);
        }
        catch (DvdException e)
        {
            CopiesHint.Text = e.Message;
            Left.IsEnabled = false;
            return;
        }
        AttachedToVisualTree += OnFirstShow;
    }

    private async void OnFirstShow(object? sender, Avalonia.VisualTreeAttachmentEventArgs e)
    {
        AttachedToVisualTree -= OnFirstShow;
        await ReloadCopiesAsync();
    }

    public void PausePlayer() => Player.Pause();

    /// <summary>Selects these copies, for example right after they were made.</summary>
    public async Task ShowCopiesAsync(IReadOnlyList<string> files)
    {
        if (_ffmpeg is null || files.Count == 0) return;
        Settings.Update(s => s with { Copies = Path.GetDirectoryName(files[0])! });
        await ReloadCopiesAsync(files);
    }

    /// <summary>Lists a new copy without touching what the user is working on.</summary>
    public Task RefreshCopiesAsync() => _ffmpeg is null ? Task.CompletedTask : ReloadCopiesAsync();

    private async Task ReloadCopiesAsync(IReadOnlyList<string>? select = null)
    {
        int turn = ++_loading;
        var scanner = new DvdScanner(_ffmpeg!);
        var folder = Settings.Current.Copies;
        var files = await Task.Run(() => Directory.Exists(folder)
            ? new DirectoryInfo(folder).GetFiles("*.mkv").Where(f => !f.Name.EndsWith(".part.mkv", StringComparison.OrdinalIgnoreCase)).OrderBy(f => f.Name, StringComparer.CurrentCultureIgnoreCase).ToList() : []);
        files.AddRange(_files.Where(f => File.Exists(f) && files.All(c => c.FullName != f)).Select(f => new FileInfo(f)));
        var items = new List<CopyItem>();
        foreach (var f in files)
        {
            var key = (f.FullName, f.Length, f.LastWriteTimeUtc);
            if (!_opened.TryGetValue(key, out var recording))
            {
                if (await scanner.OpenCopyAsync(f.FullName) is not { } opened) continue;
                _opened[key] = recording = opened;
            }
            items.Add(new CopyItem(recording, !_files.Contains(f.FullName)));
        }
        if (turn != _loading) return;
        var wanted = select ?? SelectedCopies().Select(r => r.Path).ToList();
        _reloading = true;
        Copies.ItemsSource = items;
        foreach (var item in items.Where(i => wanted.Contains(i.Recording.Path))) Copies.SelectedItems!.Add(item);
        _reloading = false;
        CopiesHint.Text = items.Count == 0 ? "V téhle složce zatím žádná kopie není. Zkopíruj DVD v záložce „DVD na disk“, nebo vyber jinou složku."
            : $"Víc záznamů vybereš s klávesou {(OperatingSystem.IsMacOS() ? "Cmd" : "Ctrl")}.";
        OnSelection();
    }

    private async Task OpenFilesAsync()
    {
        var picked = await Desktop.PickVideosAsync(this, Settings.Current.Copies);
        if (picked.Count == 0) return;
        var known = (Copies.ItemsSource as List<CopyItem> ?? []).Select(i => i.Recording.Path).ToHashSet();
        _files.AddRange(picked.Where(f => !known.Contains(f) && !_files.Contains(f)));
        await ReloadCopiesAsync(picked);
        var bad = picked.Except((Copies.ItemsSource as List<CopyItem> ?? []).Select(i => i.Recording.Path)).ToList();
        _files.RemoveAll(bad.Contains);
        if (bad.Count > 0) Tell($"Tohle nejde otevřít jako video: {string.Join(", ", bad.Select(Path.GetFileName))}");
    }

    private async Task RenameAsync()
    {
        if (SelectedCopies() is not [var recording] || TopLevel.GetTopLevel(this) is not Window owner) return;
        if (await RenameDialog.AskAsync(owner, recording.Name) is not { } name) return;
        try
        {
            await Player.CloseAsync(); // Windows does not rename a file that is being read.
            var renamed = Converter.Rename(recording.Path, name);
            int opened = _files.IndexOf(recording.Path);
            if (opened >= 0) _files[opened] = renamed;
            await ReloadCopiesAsync([renamed]);
        }
        catch (DvdException e)
        {
            Player.Open(recording);
            Tell(e.Message);
        }
    }

    private void Tell(string message)
    {
        FileMessage.Text = message;
        FileMessage.IsVisible = true;
    }

    private List<Recording> SelectedCopies()
    {
        // In the order of the list, not in the order of clicking.
        var selected = Copies.SelectedItems?.Cast<CopyItem>().ToHashSet() ?? [];
        return (Copies.ItemsSource as List<CopyItem> ?? []).Where(selected.Contains).Select(i => i.Recording).ToList();
    }

    private void OnSelection()
    {
        var first = SelectedCopies().FirstOrDefault();
        Player.Open(first);
        // Follow the selection until the person writes a name of their own.
        FileMessage.IsVisible = false;
        if (first is not null && (string.IsNullOrWhiteSpace(FileName.Text) || FileName.Text == _suggestedName)) FileName.Text = _suggestedName = first.Name;
        RefreshButtons();
    }

    private void ApplyPreset()
    {
        if (_applying) return;
        _preset = PresetArchive.IsChecked == true ? EncodeOptions.Archive : PresetSmall.IsChecked == true ? EncodeOptions.Small : EncodeOptions.YouTube;
        _applying = true;
        Select(HeightBox, _preset.Height);
        Select(DenoiseBox, _preset.Denoise);
        Select(AspectBox, _preset.SourceAspect);
        Select(WideBox, _preset.WideMode);
        Select(DeinterlaceBox, _preset.Deinterlace);
        Select(CodecBox, _preset.Codec);
        Quality.Value = WorstCrf - _preset.Crf;
        _applying = false;
        OnOption();
    }

    private void OnOption()
    {
        if (_applying) return;
        var options = Options();
        QualityLabel.Text = "Kvalita: " + options.Crf switch { <= 17 => "výborná", <= 21 => "vysoká", <= 24 => "dobrá", _ => "úsporná" };
        Player.SetOptions(options);
        RefreshButtons();
    }

    private static void Select<T>(ComboBox box, T value) =>
        box.SelectedItem = box.Items.Cast<Choice<T>>().First(c => EqualityComparer<T>.Default.Equals(c.Value, value));

    private static T Value<T>(ComboBox box) => ((Choice<T>)box.SelectedItem!).Value;

    private EncodeOptions Options() => _preset with
    {
        Height = Value<int>(HeightBox), Denoise = Value<Denoise>(DenoiseBox), SourceAspect = Value<SourceAspect>(AspectBox),
        WideMode = Value<WideMode>(WideBox), Deinterlace = Value<Deinterlace>(DeinterlaceBox), Codec = Value<VideoCodec>(CodecBox),
        Crf = WorstCrf - (int)Quality.Value, Container = Value<Container>(FormatBox),
    };

    private void RefreshButtons()
    {
        var titles = SelectedCopies().Select(r => r.Title).ToList();
        var options = Options();
        ExportButton.IsEnabled = titles.Count > 0;
        RenameButton.IsEnabled = titles.Count == 1;
        Join.IsVisible = titles.Count > 1;
        Join.IsEnabled = Converter.CanJoin(titles, options);
        Join.Content = Join.IsEnabled ? "Spojit vybrané záznamy do jednoho videa" : "Záznamy mají různý formát, uloží se zvlášť";
        // The choice has no effect on a picture that is wide already.
        WideBox.IsEnabled = titles.Count == 0 || titles.Any(t => FilterBuilder.EffectiveAspect(t, options) < 1.6);
    }

    private Task<ConversionResult> ExportAsync(IProgress<ConversionProgress> progress, CancellationToken ct, CancellationToken finish)
    {
        var folder = (Folder.Text ?? "").Trim();
        if (Path.IsPathFullyQualified(folder)) Settings.Update(s => s with { Output = folder });
        return new Converter(_ffmpeg!).ExportAsync(SelectedCopies(), Options(), folder, FileName.Text ?? "",
            Join is { IsVisible: true, IsEnabled: true, IsChecked: true }, progress, ct);
    }
}
