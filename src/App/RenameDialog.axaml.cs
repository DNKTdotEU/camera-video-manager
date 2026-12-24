using Avalonia.Controls;

namespace CameraVideoManager.App;

public sealed partial class RenameDialog : Window
{
    public RenameDialog()
    {
        InitializeComponent();
        NewName.TextChanged += (_, _) => OkButton.IsEnabled = !string.IsNullOrWhiteSpace(NewName.Text);
        OkButton.Click += (_, _) => Close(NewName.Text!.Trim());
        NoButton.Click += (_, _) => Close(null);
        Opened += (_, _) => { NewName.Focus(); NewName.SelectAll(); };
    }

    internal static Task<string?> AskAsync(Window owner, string name)
    {
        var dialog = new RenameDialog();
        dialog.NewName.Text = name;
        return dialog.ShowDialog<string?>(owner);
    }
}
