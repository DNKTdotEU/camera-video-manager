using Avalonia.Controls;
using CameraVideoManager.Core;

namespace CameraVideoManager.App;

/// <summary>Copies recordings from a DVD to the disk.</summary>
public sealed partial class CopyPage : UserControl
{
    private readonly Ffmpeg? _ffmpeg;
    private DvdSource? _source;
    private DamageControl? _damage;
    private int _loading;

    /// <summary>Raised with the new files after a copy.</summary>
    public event Action<IReadOnlyList<string>>? Copied;

    public CopyPage()
    {
        InitializeComponent();
        LoadDrive.Click += async (_, _) => { if (Drives.SelectedItem is Choice<string> d) await LoadAsync(d.Value); else await RefreshDrivesAsync(); };
        PickSource.Click += async (_, _) => { if (await Desktop.PickFolderAsync(this, "Vyber složku s VIDEO_TS", null) is { } f) await LoadAsync(f); };
        Drives.DropDownOpened += async (_, _) => await RefreshDrivesAsync();
        Desktop.BindCopiesFolder(this, CopiesFolder, PickCopies);
        CopyButton.Click += (_, _) => Job.Start(CopyAsync, "Zrušeno. Přečtená data zůstala na disku. Když dáš záznam zkopírovat znovu, naváže se na ně.");
        Job.ChangeDamage = async stop =>
        {
            if (_damage is not { } damage || TopLevel.GetTopLevel(this) is not Window owner) return;
            if (await DamageDialog.ChangeAsync(owner, damage.Options, stop) is { } options) UseDamage(damage, options);
        };
        Job.Changed += () =>
        {
            JobCard.IsVisible = true;
            SourcePanel.IsEnabled = TargetPanel.IsEnabled = !Job.IsBusy;
        };
        try { _ffmpeg = Ffmpeg.Locate(AppContext.BaseDirectory); }
        catch (DvdException e)
        {
            SourceStatus.Text = e.Message;
            SourcePanel.IsEnabled = TargetPanel.IsEnabled = false;
            return;
        }
        AttachedToVisualTree += OnFirstShow;
    }

    private async void OnFirstShow(object? sender, Avalonia.VisualTreeAttachmentEventArgs e)
    {
        AttachedToVisualTree -= OnFirstShow;
        await RefreshDrivesAsync();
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

    private async Task LoadAsync(string path)
    {
        int turn = ++_loading;
        _source = null;
        Titles.Children.Clear();
        RefreshButton();
        SourceStatus.Text = "Čtu DVD, může to chvilku trvat…";
        try
        {
            var source = await DvdScanner.ScanAsync(path);
            if (turn != _loading) return;
            _source = source;
            CopyName.Text = source.Name;
            SourceStatus.Text = $"{source.Name}, počet záznamů: {source.Titles.Count}";
            foreach (var t in source.Titles)
            {
                var box = new CheckBox
                {
                    Tag = t, IsChecked = t.Duration.TotalSeconds >= 5, // Skip short leftovers of menus.
                    Content = $"Záznam {t.Number}: {t.Duration:h\\:mm\\:ss}, {(t.IsWide ? "16:9" : "4:3")}, {t.Bytes / 1e9:0.0} GB",
                };
                box.IsCheckedChanged += (_, _) => RefreshButton();
                Titles.Children.Add(box);
            }
            RefreshButton();
        }
        catch (Exception e) when (e is DvdException or IOException or UnauthorizedAccessException)
        {
            if (turn == _loading) SourceStatus.Text = e is DvdException ? e.Message : "DVD se nepodařilo přečíst. Zkontroluj, že je vložené a čisté.";
        }
    }

    private List<DvdTitle> CheckedTitles() =>
        Titles.Children.OfType<CheckBox>().Where(c => c.IsChecked == true).Select(c => (DvdTitle)c.Tag!).ToList();

    private void RefreshButton() => CopyButton.IsEnabled = _source is not null && CheckedTitles().Count > 0;

    private async Task<ConversionResult> CopyAsync(IProgress<ConversionProgress> progress, CancellationToken ct, CancellationToken finish)
    {
        DamageControl damage = null!;
        damage = _damage = new DamageControl
        {
            Options = Settings.Current.Damage,
            OnDamage = stop => Ask(owner => DamageDialog.FoundAsync(owner, damage.Options, stop), damage),
            TryAgain = (seconds, stop) => Ask(owner => DamageDialog.TryAgainAsync(owner, damage.Options, TimeSpan.FromSeconds(seconds), stop), damage),
        };
        var result = await new Converter(_ffmpeg!).CopyAsync(_source!, CheckedTitles(), Settings.Current.Copies, progress, ct, finish, damage, CopyName.Text);
        Copied?.Invoke(result.Files);
        return result;
    }

    /// <summary>Shows a dialog from the reading thread and waits for it. Returns false when it was left without an answer.</summary>
    private bool Ask(Func<Window, Task<DamageOptions?>> show, DamageControl damage) => Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(async () =>
    {
        if (TopLevel.GetTopLevel(this) is not Window owner || await show(owner) is not { } options) return false;
        UseDamage(damage, options);
        return true;
    }).GetAwaiter().GetResult();

    private static void UseDamage(DamageControl damage, DamageOptions options)
    {
        damage.Options = options;
        Settings.Update(s => s with { Damage = options });
    }
}
