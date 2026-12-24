using Avalonia.Controls;
using CameraVideoManager.Core;

namespace CameraVideoManager.App;

/// <summary>Runs one long job and shows its progress and result. Each page has its own, so their jobs can run side by side.</summary>
public sealed partial class JobPanel : UserControl
{
    private CancellationTokenSource? _work;
    private CancellationTokenSource _finish = new();
    private Task _job = Task.CompletedTask;
    private IReadOnlyList<string> _files = [];

    public JobPanel()
    {
        InitializeComponent();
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
            if (ChangeDamage is null || _work is null) return;
            DamageButton.IsEnabled = false;
            await ChangeDamage(_work.Token);
            DamageButton.IsEnabled = true;
        };
        ShowButton.Click += (_, _) => { if (_files.Count > 0) Desktop.ShowFile(_files[0]); };
        NextButton.Click += (_, _) => Next?.Invoke(_files);
    }

    public bool IsBusy => _work is not null;

    /// <summary>A few words for the side panel. Empty before the first job.</summary>
    public string Status { get; private set; } = "";

    /// <summary>Clears the status of a finished job.</summary>
    public void Seen() { if (!IsBusy) Status = ""; }

    /// <summary>Raised when a job starts, ends or moves on.</summary>
    public event Action? Changed;

    public Func<CancellationToken, Task>? ChangeDamage { get; set; }

    /// <summary>What can be done with the result. The button is shown when this is set.</summary>
    public Action<IReadOnlyList<string>>? Next { get; set; }

    /// <param name="work">Gets the progress, a token that cancels, and a token that asks to finish with what there is.</param>
    public void Start(Func<IProgress<ConversionProgress>, CancellationToken, CancellationToken, Task<ConversionResult>> work, string cancelled)
    {
        if (!IsBusy) _job = RunAsync(work, cancelled);
    }

    public async Task CancelAsync()
    {
        _work?.Cancel();
        await _job;
    }

    private async Task RunAsync(Func<IProgress<ConversionProgress>, CancellationToken, CancellationToken, Task<ConversionResult>> work, string cancelled)
    {
        using var cancel = _work = new CancellationTokenSource();
        _finish = new CancellationTokenSource();
        _files = [];
        CancelButton.IsEnabled = FinishButton.IsEnabled = true;
        FinishButton.IsVisible = DamageButton.IsVisible = ResultPanel.IsVisible = false;
        ProgressPanel.IsVisible = true;
        Bar.Value = 0;
        ProgressText.Text = "Začínám…";
        Report("0 %");
        using var awake = Desktop.KeepAwake();
        var end = "Nepovedlo se";
        try
        {
            var result = await work(new Progress<ConversionProgress>(p => { if (_work == cancel) ShowProgress(p); }), cancel.Token, _finish.Token);
            _files = result.Files;
            ResultText.Text = string.Join("\n", result.Files.Select(f => $"Hotovo: {Path.GetFileName(f)} ({new FileInfo(f).Length / 1e6:N0} MB)").Concat(result.Warnings));
            end = result.Warnings.Count > 0 ? "Hotovo s upozorněním" : "Hotovo";
        }
        catch (OperationCanceledException) { ResultText.Text = cancelled; end = "Zrušeno"; }
        catch (Exception e) when (e is DvdException or IOException or UnauthorizedAccessException) { ResultText.Text = e.Message; }
        finally
        {
            _work = null;
            ProgressPanel.IsVisible = false;
            ResultPanel.IsVisible = true;
            ShowButton.IsVisible = _files.Count > 0;
            NextButton.IsVisible = _files.Count > 0 && Next is not null;
            Report(end);
        }
    }

    private void Report(string status)
    {
        Status = status;
        Changed?.Invoke();
    }

    private void ShowProgress(ConversionProgress p)
    {
        FinishButton.IsVisible = p.CanFinish;
        DamageButton.IsVisible = p.Damaged;
        var percent = $"{Math.Floor(p.Fraction * 100):0} %";
        if (percent != Status) Report(percent);
        if (_work!.IsCancellationRequested || (p.CanFinish && _finish.IsCancellationRequested)) return; // Keep the message about ending.
        Bar.Value = p.Fraction;
        var remaining = p.Remaining is { } r ? r.TotalMinutes < 1 ? ", zbývá méně než minuta" : $", zbývá asi {Math.Ceiling(r.TotalMinutes):0} min" : "";
        ProgressText.Text = $"{p.Step}: {percent}{remaining}";
    }
}
