using Avalonia.Controls;
using Avalonia.Threading;
using CameraVideoManager.Core;

namespace CameraVideoManager.App;

/// <summary>Asks how to go on at places the drive cannot read. Without an answer the copy goes on by itself.</summary>
public sealed partial class DamageDialog : Window
{
    private const int Seconds = 30;

    public DamageDialog() => InitializeComponent();

    /// <summary>At the first damaged place. The reading waits for the answer.</summary>
    internal static Task<DamageOptions?> FoundAsync(Window owner, DamageOptions options, CancellationToken stop) =>
        ShowAsync(owner, options, stop, "DVD má poškozené místo",
            "Mechanika narazila na místo, které nejde přečíst. Můžeš nechat nastavené hodnoty, nebo je změnit. Přeskočená místa se zkusí znovu až nakonec.",
            "Pokračovat", null, "bude kopírování pokračovat samo");

    /// <summary>When the time for repairs is over.</summary>
    internal static Task<DamageOptions?> TryAgainAsync(Window owner, DamageOptions options, TimeSpan missing, CancellationToken stop) =>
        ShowAsync(owner, options, stop, "Část videa pořád chybí",
            $"Chybí asi {missing:h\\:mm\\:ss} videa. Můžeš to zkusit znovu, nebo uložit kopii bez chybějících míst. Zkusit to půjde i později, třeba po očištění disku.",
            "Zkusit znovu", "Uložit, co je", "se kopie sama uloží bez chybějících míst", reading: false);

    /// <summary>Opened by the user during the copy.</summary>
    internal static Task<DamageOptions?> ChangeAsync(Window owner, DamageOptions options, CancellationToken stop) =>
        ShowAsync(owner, options, stop, "Poškozená místa", "Kopírování zatím běží dál. Změna platí od dalšího čtení.", "Použít", "Zavřít", null);

    private static async Task<DamageOptions?> ShowAsync(Window owner, DamageOptions options, CancellationToken stop,
        string title, string message, string ok, string? no, string? silence, bool reading = true)
    {
        if (stop.IsCancellationRequested) return null;
        var dialog = new DamageDialog { Title = title };
        dialog.Message.Text = message;
        dialog.OkButton.Content = ok;
        dialog.NoButton.Content = no;
        dialog.NoButton.IsVisible = no is not null;
        dialog.ReadingOptions.IsVisible = reading;
        dialog.WaitBox.ItemsSource = new Choice<int>[] { new("Jeden pokus (výchozí)", 0), new("1 minutu", 60), new("5 minut", 300), new("15 minut", 900) };
        dialog.SkipBox.ItemsSource = new Choice<int>[] { new("Automaticky, od malého skoku k větším (výchozí)", 0), new("1 sekundu", 1), new("5 sekund", 5), new("15 sekund", 15), new("1 minutu", 60), new("5 minut", 300) };
        dialog.RepairBox.ItemsSource = new Choice<int>[] { new("Vůbec", 0), new("5 minut", 5), new("10 minut (výchozí)", 10), new("30 minut", 30), new("1 hodinu", 60), new("3 hodiny", 180) };
        dialog.Use(options);
        dialog.DefaultsButton.Click += (_, _) => dialog.Use(new());
        dialog.OkButton.Click += (_, _) => dialog.Close(new DamageOptions(Value(dialog.WaitBox), Value(dialog.SkipBox), Value(dialog.RepairBox)));
        dialog.NoButton.Click += (_, _) => dialog.Close(null);

        // Once the user touches a choice there is no hurry any more.
        int left = Seconds;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        void Show() => dialog.Countdown.Text = $"Za {left} s {silence}.";
        timer.Tick += (_, _) => { if (--left <= 0) dialog.Close(null); else Show(); };
        void Hold() { timer.Stop(); dialog.Countdown.IsVisible = false; }
        foreach (var box in new[] { dialog.WaitBox, dialog.SkipBox, dialog.RepairBox })
        {
            box.DropDownOpened += (_, _) => Hold();
            box.SelectionChanged += (_, _) => Hold();
        }
        dialog.Countdown.IsVisible = silence is not null;
        if (silence is not null) { Show(); timer.Start(); }
        using var closing = stop.Register(() => Dispatcher.UIThread.Post(() => dialog.Close(null)));
        try { return await dialog.ShowDialog<DamageOptions?>(owner); }
        finally { timer.Stop(); }
    }

    private void Use(DamageOptions options)
    {
        Select(WaitBox, options.WaitSeconds, 0);
        Select(SkipBox, options.SkipSeconds, 0);
        Select(RepairBox, options.RepairMinutes, 10);
    }

    private static void Select(ComboBox box, int value, int other)
    {
        var items = box.Items.Cast<Choice<int>>().ToList();
        box.SelectedItem = items.FirstOrDefault(c => c.Value == value) ?? items.First(c => c.Value == other);
    }

    private static int Value(ComboBox box) => ((Choice<int>)box.SelectedItem!).Value;
}
