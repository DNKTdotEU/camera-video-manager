using Avalonia.Controls;

namespace CameraVideoManager.App;

public sealed partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        // The pages are only hidden, so a job on one goes on while the other is in use.
        Navigation.SelectionChanged += (_, _) =>
        {
            Copy.IsVisible = Navigation.SelectedIndex == 0;
            Convert.IsVisible = Navigation.SelectedIndex == 1;
            Vhs.IsVisible = Navigation.SelectedIndex == 2;
            if (!Convert.IsVisible) Convert.PausePlayer();
            ShowStatus();
        };
        Copy.Job.Changed += ShowStatus;
        Convert.Job.Changed += ShowStatus;
        Copy.Copied += async _ => await Convert.RefreshCopiesAsync();
        Copy.Job.Next = async files =>
        {
            Navigation.SelectedIndex = 1;
            if (!Convert.Job.IsBusy) await Convert.ShowCopiesAsync(files);
        };
        Closing += (_, e) =>
        {
            if (Copy.Job.IsBusy || Convert.Job.IsBusy) { e.Cancel = true; CloseQuestion.IsVisible = true; }
            else Convert.PausePlayer();
        };
        KeepWorking.Click += (_, _) => CloseQuestion.IsVisible = false;
        CloseAnyway.Click += async (_, _) => { await Task.WhenAll(Copy.Job.CancelAsync(), Convert.Job.CancelAsync()); Close(); };
    }

    /// <summary>Progress is always visible. A result is shown only until its page is opened.</summary>
    private void ShowStatus()
    {
        Show(CopyStatus, Copy.Job, "Kopíruje", Copy.IsVisible);
        Show(ConvertStatus, Convert.Job, "Převádí", Convert.IsVisible);

        static void Show(TextBlock text, JobPanel job, string verb, bool open)
        {
            text.Text = job.IsBusy ? $"{verb}: {job.Status}" : job.Status;
            if (!job.IsBusy && open) job.Seen();
            text.IsVisible = job.Status.Length > 0;
        }
    }
}
