using Avalonia.Controls;
using Avalonia.Platform.Storage;
using CameraVideoManager.Core;

namespace CameraVideoManager.App;

internal sealed record Choice<T>(string Label, T Value) { public override string ToString() => Label; }

internal sealed record CopyItem(Recording Recording)
{
    public override string ToString() => $"{Recording.Name}  ({Recording.Title.Duration:h\\:mm\\:ss}, {(Recording.Title.IsWide ? "16:9" : "4:3")})";
}

public sealed partial class DvdPage : UserControl
{
    private const int WorstCrf = 30; // The slider shows quality, which runs against the encoder's scale.

    private readonly Ffmpeg? _ffmpeg;
    private Settings _settings = Settings.Load();
    private DvdSource? _source;
    private EncodeOptions _preset = EncodeOptions.YouTube;
    private bool _applying = true;
    private int _loading;
    private string _suggestedName = "";
    private CancellationTokenSource? _work;
    private CancellationTokenSource _finish = new();
    private DamageControl? _damage;
    private Task _job = Task.CompletedTask;
    private string? _result;

    public bool IsBusy => _work is not null;

    public DvdPage()
    {
        InitializeComponent();
        HeightBox.ItemsSource = new Choice<int>[] { new("Původní", 0), new("720 (HD)", 720), new("1080 (Full HD)", 1080), new("1440 (QHD)", 1440) };
        DenoiseBox.ItemsSource = new Choice<Denoise>[] { new("Žádné", Denoise.Off), new("Jemné", Denoise.Light), new("Střední", Denoise.Medium), new("Silné", Denoise.Strong) };
        AspectBox.ItemsSource = new Choice<SourceAspect>[] { new("Podle DVD", SourceAspect.Auto), new("Vždy 4:3", SourceAspect.Standard), new("Vždy 16:9", SourceAspect.Wide) };
        WideBox.ItemsSource = new Choice<WideMode>[] { new("Nechat 4:3", WideMode.Keep), new("Černé pruhy", WideMode.BlackBars), new("Rozmazané pozadí", WideMode.BlurredBackground), new("Oříznout", WideMode.Crop), new("Roztáhnout", WideMode.Stretch) };
        DeinterlaceBox.ItemsSource = new Choice<Deinterlace>[] { new("Ano, plynule", Deinterlace.Smooth), new("Ano, méně snímků", Deinterlace.SameRate), new("Ne", Deinterlace.Off) };
        CodecBox.ItemsSource = new Choice<VideoCodec>[] { new("H.264, jde všude", VideoCodec.H264), new("H.265, úspornější", VideoCodec.H265) };
        CopiesFolder.Text = _settings.Copies;
        Folder.Text = _settings.Output;

        LoadDrive.Click += async (_, _) => { if (Drives.SelectedItem is Choice<string> d) await LoadAsync(d.Value); else await RefreshDrivesAsync(); };
        PickSource.Click += async (_, _) => { if (await PickFolderAsync("Vyber složku s VIDEO_TS", null) is { } f) await LoadAsync(f); };
        PickOutput.Click += async (_, _) => { if (await PickFolderAsync("Kam uložit video", Folder.Text) is { } f) Folder.Text = f; };
        PickCopies.Click += async (_, _) =>
        {
            if (await PickFolderAsync("Složka s kopiemi z DVD", _settings.Copies) is { } f) await UseCopiesFolderAsync(f);
        };
        CopiesFolder.LostFocus += async (_, _) => await UseCopiesFolderAsync(CopiesFolder.Text);
        CopiesFolder.KeyDown += async (_, e) => { if (e.Key == Avalonia.Input.Key.Enter) await UseCopiesFolderAsync(CopiesFolder.Text); };
        CopyButton.Click += (_, _) => Start(CopyAsync, "Zrušeno. Přečtená data zůstala na disku. Když dáš záznam zkopírovat znovu, naváže se na ně.");
        ExportButton.Click += (_, _) => Start(ExportAsync, "Zrušeno.");
        CancelButton.Click += (_, _) =>
        {
            CancelButton.IsEnabled = FinishButton.IsEnabled = false;
            ProgressText.Text = "Ruším…";
            _work?.Cancel();
        };
        FinishButton.Click += (_, _) =>
        {
            FinishButton.IsEnabled = false;
            ProgressText.Text = "Dokončuji. Mechanika může ještě chvíli zkoušet poslední místo…";
            _finish.Cancel();
        };
        DamageButton.Click += async (_, _) =>
        {
            if (_damage is not { } damage || TopLevel.GetTopLevel(this) is not Window owner) return;
            DamageButton.IsEnabled = false;
            if (await DamageDialog.ChangeAsync(owner, damage.Options, _work!.Token) is { } options) UseDamage(damage, options);
            DamageButton.IsEnabled = true;
        };
        ShowButton.Click += (_, _) => { if (_result is not null) Desktop.ShowFile(_result); };
        Drives.DropDownOpened += async (_, _) => await RefreshDrivesAsync();
        Copies.SelectionChanged += (_, _) => OnSelection();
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
            SourceStatus.Text = e.Message;
            LoadDrive.IsEnabled = PickSource.IsEnabled = PickCopies.IsEnabled = false;
            return;
        }
        AttachedToVisualTree += OnFirstShow;
    }

    private async void OnFirstShow(object? sender, Avalonia.VisualTreeAttachmentEventArgs e)
    {
        AttachedToVisualTree -= OnFirstShow;
        await Task.WhenAll(RefreshDrivesAsync(), ReloadCopiesAsync(null));
    }

    public void PausePlayer() => Player.Pause();

    public async Task CancelAsync()
    {
        _work?.Cancel();
        await _job;
    }

    private async Task RefreshDrivesAsync()
    {
        // Asking a drive for its disc can wait for it to spin up.
        var drives = await Task.Run(DvdDrives.List);
        var selected = (Drives.SelectedItem as Choice<string>)?.Value;
        var items = drives.Select(d => new Choice<string>(d.Label, d.Path)).ToList();
        if (Drives.ItemsSource is List<Choice<string>> old && old.SequenceEqual(items)) return;
        Drives.ItemsSource = items;
        Drives.SelectedItem = items.FirstOrDefault(d => d.Value == selected) ?? items.FirstOrDefault();
    }

    private async Task<string?> PickFolderAsync(string title, string? start)
    {
        var storage = TopLevel.GetTopLevel(this)!.StorageProvider;
        var folder = string.IsNullOrWhiteSpace(start) ? null : await storage.TryGetFolderFromPathAsync(start);
        var picked = await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = title, SuggestedStartLocation = folder });
        return picked.Count > 0 ? picked[0].TryGetLocalPath() : null;
    }

    private async Task UseCopiesFolderAsync(string? folder)
    {
        folder = folder?.Trim() ?? "";
        bool valid = Path.IsPathFullyQualified(folder);
        CopiesFolder.Text = valid ? folder : _settings.Copies; // An incomplete path goes back to the last good one.
        if (!valid || folder == _settings.Copies || _ffmpeg is null) return;
        Save(_settings with { Copies = folder });
        await ReloadCopiesAsync(null);
    }

    private void Save(Settings settings)
    {
        if (settings == _settings) return;
        _settings = settings;
        _settings.Save();
    }

    private async Task LoadAsync(string path)
    {
        int turn = ++_loading;
        _source = null;
        Titles.Children.Clear();
        CopyButton.IsVisible = false;
        SourceStatus.Text = "Čtu DVD, může to chvilku trvat…";
        try
        {
            var source = await DvdScanner.ScanAsync(path);
            if (turn != _loading) return;
            _source = source;
            SourceStatus.Text = $"{source.Name}, počet záznamů: {source.Titles.Count}";
            foreach (var t in source.Titles)
            {
                var box = new CheckBox
                {
                    Tag = t, IsChecked = t.Duration.TotalSeconds >= 5, // Skip short leftovers of menus.
                    Content = $"Záznam {t.Number}: {t.Duration:h\\:mm\\:ss}, {(t.IsWide ? "16:9" : "4:3")}, {t.Bytes / 1e9:0.0} GB",
                };
                box.IsCheckedChanged += (_, _) => RefreshButtons();
                Titles.Children.Add(box);
            }
            CopyButton.IsVisible = true;
            RefreshButtons();
        }
        catch (Exception e) when (e is DvdException or IOException or UnauthorizedAccessException)
        {
            if (turn == _loading) SourceStatus.Text = e is DvdException ? e.Message : "DVD se nepodařilo přečíst. Zkontroluj, že je vložené a čisté.";
        }
    }

    private List<DvdTitle> CheckedTitles() =>
        Titles.Children.OfType<CheckBox>().Where(c => c.IsChecked == true).Select(c => (DvdTitle)c.Tag!).ToList();

    private async Task ReloadCopiesAsync(IReadOnlyList<string>? select)
    {
        var scanner = new DvdScanner(_ffmpeg!);
        var folder = _settings.Copies;
        var files = await Task.Run(() => Directory.Exists(folder)
            ? Directory.GetFiles(folder, "*.mkv").Where(f => !f.EndsWith(".part.mkv", StringComparison.OrdinalIgnoreCase)).Order(StringComparer.CurrentCultureIgnoreCase).ToList() : []);
        var items = new List<CopyItem>();
        foreach (var f in files)
            if (await scanner.OpenCopyAsync(f) is { } recording) items.Add(new CopyItem(recording));
        if (folder != _settings.Copies) return;
        Copies.ItemsSource = items;
        CopiesHint.Text = items.Count == 0 ? "V téhle složce zatím žádná kopie není. Zkopíruj DVD, nebo vyber složku, kde už kopie máš."
            : $"Víc záznamů vybereš s klávesou {(OperatingSystem.IsMacOS() ? "Cmd" : "Ctrl")}.";
        foreach (var item in items.Where(i => select?.Contains(i.Recording.Path) == true)) Copies.SelectedItems!.Add(item);
        OnSelection();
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
        Crf = WorstCrf - (int)Quality.Value,
    };

    private void RefreshButtons()
    {
        var titles = SelectedCopies().Select(r => r.Title).ToList();
        var options = Options();
        CopyButton.IsEnabled = CheckedTitles().Count > 0;
        ExportButton.IsEnabled = titles.Count > 0;
        Join.IsVisible = titles.Count > 1;
        Join.IsEnabled = Converter.CanJoin(titles, options);
        Join.Content = Join.IsEnabled ? "Spojit vybrané záznamy do jednoho videa" : "Záznamy mají různý formát, uloží se zvlášť";
        // The choice has no effect on a picture that is wide already.
        WideBox.IsEnabled = titles.Count == 0 || titles.Any(t => FilterBuilder.EffectiveAspect(t, options) < 1.6);
    }

    private async Task<ConversionResult> CopyAsync(IProgress<ConversionProgress> progress, CancellationToken ct)
    {
        DamageControl damage = null!;
        damage = _damage = new DamageControl
        {
            Options = _settings.Damage,
            OnDamage = stop => Ask(owner => DamageDialog.FoundAsync(owner, damage.Options, stop), damage),
            TryAgain = (seconds, stop) => Ask(owner => DamageDialog.TryAgainAsync(owner, damage.Options, TimeSpan.FromSeconds(seconds), stop), damage),
        };
        var result = await new Converter(_ffmpeg!).CopyAsync(_source!, CheckedTitles(), _settings.Copies, progress, ct, _finish.Token, damage);
        await ReloadCopiesAsync(result.Files);
        return result;
    }

    /// <summary>Shows a dialog from the reading thread and waits for it. Returns false when it was left without an answer.</summary>
    private bool Ask(Func<Window, Task<DamageOptions?>> show, DamageControl damage) => Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(async () =>
    {
        if (TopLevel.GetTopLevel(this) is not Window owner || await show(owner) is not { } options) return false;
        UseDamage(damage, options);
        return true;
    }).GetAwaiter().GetResult();

    private void UseDamage(DamageControl damage, DamageOptions options)
    {
        damage.Options = options;
        Save(_settings with { Damage = options });
    }

    private Task<ConversionResult> ExportAsync(IProgress<ConversionProgress> progress, CancellationToken ct)
    {
        var folder = (Folder.Text ?? "").Trim();
        if (Path.IsPathFullyQualified(folder)) Save(_settings with { Output = folder });
        return new Converter(_ffmpeg!).ExportAsync(SelectedCopies(), Options(), folder, FileName.Text ?? "",
            Join is { IsVisible: true, IsEnabled: true, IsChecked: true }, progress, ct);
    }

    private void Start(Func<IProgress<ConversionProgress>, CancellationToken, Task<ConversionResult>> work, string cancelled)
    {
        if (!IsBusy) _job = RunAsync(work, cancelled);
    }

    private async Task RunAsync(Func<IProgress<ConversionProgress>, CancellationToken, Task<ConversionResult>> work, string cancelled)
    {
        using var cancel = _work = new CancellationTokenSource();
        Player.Pause();
        _finish = new CancellationTokenSource();
        CancelButton.IsEnabled = FinishButton.IsEnabled = true;
        FinishButton.IsVisible = DamageButton.IsVisible = false;
        _damage = null;
        Left.IsEnabled = OutputPanel.IsVisible = ResultPanel.IsVisible = false;
        ProgressPanel.IsVisible = true;
        Bar.Value = 0;
        ProgressText.Text = "Začínám…";
        _result = null;
        using var awake = Desktop.KeepAwake();
        try
        {
            var result = await work(new Progress<ConversionProgress>(p => { if (_work == cancel) ShowProgress(p); }), cancel.Token);
            _result = result.Files.FirstOrDefault();
            ResultText.Text = string.Join("\n", result.Files.Select(f => $"Hotovo: {Path.GetFileName(f)} ({new FileInfo(f).Length / 1e6:N0} MB)").Concat(result.Warnings));
        }
        catch (OperationCanceledException) { ResultText.Text = cancelled; }
        catch (Exception e) when (e is DvdException or IOException or UnauthorizedAccessException) { ResultText.Text = e.Message; }
        finally
        {
            _work = null;
            Left.IsEnabled = OutputPanel.IsVisible = ResultPanel.IsVisible = true;
            ProgressPanel.IsVisible = false;
            ShowButton.IsVisible = _result is not null;
            RefreshButtons();
        }
    }

    private void ShowProgress(ConversionProgress p)
    {
        FinishButton.IsVisible = p.CanFinish;
        DamageButton.IsVisible = p.Damaged;
        if (_work!.IsCancellationRequested || (p.CanFinish && _finish.IsCancellationRequested)) return; // Keep the message about ending.
        Bar.Value = p.Fraction;
        var remaining = p.Remaining is { } r ? r.TotalMinutes < 1 ? ", zbývá méně než minuta" : $", zbývá asi {Math.Ceiling(r.TotalMinutes):0} min" : "";
        ProgressText.Text = $"{p.Step}: {Math.Floor(p.Fraction * 100):0} %{remaining}";
    }
}
