using Avalonia.Controls;

namespace CameraVideoManager.App;

public sealed partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        Navigation.SelectionChanged += (_, _) =>
        {
            Dvd.IsVisible = Navigation.SelectedIndex == 0;
            Vhs.IsVisible = Navigation.SelectedIndex == 1;
            if (!Dvd.IsVisible) Dvd.PausePlayer();
        };
        Closing += (_, e) =>
        {
            if (Dvd.IsBusy) { e.Cancel = true; CloseQuestion.IsVisible = true; }
            else Dvd.PausePlayer();
        };
        KeepWorking.Click += (_, _) => CloseQuestion.IsVisible = false;
        CloseAnyway.Click += async (_, _) => { await Dvd.CancelAsync(); Close(); };
    }
}
