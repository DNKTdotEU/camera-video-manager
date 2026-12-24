using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Platform.Storage;

namespace CameraVideoManager.App;

internal sealed record Choice<T>(string Label, T Value) { public override string ToString() => Label; }

/// <summary>The few things that each system does in its own way.</summary>
internal static partial class Desktop
{
    private static int _awake;

    /// <summary>Stops the computer from falling asleep until every result is disposed. Called on the main thread only.</summary>
    public static IDisposable KeepAwake()
    {
        if (OperatingSystem.IsWindows())
        {
            _awake++;
            SetThreadExecutionState(0x80000001);
            return new Ending(() => { if (--_awake == 0) SetThreadExecutionState(0x80000000); });
        }
        if (OperatingSystem.IsMacOS())
            try
            {
                var process = Process.Start("/usr/bin/caffeinate", ["-i", "-w", Environment.ProcessId.ToString()]);
                return new Ending(() => { try { process.Kill(); } catch (InvalidOperationException) { } process.Dispose(); });
            }
            catch (System.ComponentModel.Win32Exception) { }
        return new Ending(() => { });
    }

    public static void ShowFile(string path)
    {
        if (OperatingSystem.IsWindows()) Process.Start("explorer.exe", $"/select,\"{path}\"")?.Dispose();
        else if (OperatingSystem.IsMacOS()) Process.Start("/usr/bin/open", ["-R", path]).Dispose();
        else Process.Start("xdg-open", [Path.GetDirectoryName(path)!]).Dispose();
    }

    public static async Task<string?> PickFolderAsync(Control near, string title, string? start)
    {
        var storage = TopLevel.GetTopLevel(near)!.StorageProvider;
        var folder = string.IsNullOrWhiteSpace(start) ? null : await storage.TryGetFolderFromPathAsync(start);
        var picked = await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = title, SuggestedStartLocation = folder });
        return picked.Count > 0 ? picked[0].TryGetLocalPath() : null;
    }

    public static async Task<List<string>> PickVideosAsync(Control near, string start)
    {
        var storage = TopLevel.GetTopLevel(near)!.StorageProvider;
        var picked = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Otevřít video", AllowMultiple = true, SuggestedStartLocation = await storage.TryGetFolderFromPathAsync(start),
            FileTypeFilter =
            [
                new("Video") { Patterns = ["*.mkv", "*.mp4", "*.mov", "*.m4v", "*.avi", "*.mpg", "*.mpeg", "*.vob", "*.ts", "*.mts", "*.m2ts", "*.wmv", "*.webm", "*.dv", "*.3gp"], AppleUniformTypeIdentifiers = ["public.movie"] },
                FilePickerFileTypes.All,
            ],
        });
        return picked.Select(f => f.TryGetLocalPath()).OfType<string>().ToList();
    }

    /// <summary>Both pages show the folder with copies. A change in one appears in the other.</summary>
    public static void BindCopiesFolder(Control page, TextBox box, Button pick)
    {
        void Use(string? folder)
        {
            folder = folder?.Trim() ?? "";
            if (Path.IsPathFullyQualified(folder)) Settings.Update(s => s with { Copies = folder });
            box.Text = Settings.Current.Copies; // An incomplete path goes back to the last good one.
        }
        box.Text = Settings.Current.Copies;
        Settings.Changed += () => box.Text = Settings.Current.Copies;
        box.LostFocus += (_, _) => Use(box.Text);
        box.KeyDown += (_, e) => { if (e.Key == Avalonia.Input.Key.Enter) Use(box.Text); };
        pick.Click += async (_, _) => { if (await PickFolderAsync(page, "Složka s kopiemi z DVD", Settings.Current.Copies) is { } f) Use(f); };
    }

    private sealed class Ending(Action action) : IDisposable { public void Dispose() => action(); }

    [LibraryImport("kernel32.dll")]
    private static partial uint SetThreadExecutionState(uint flags);
}

internal sealed record Settings(string Copies, string Output)
{
    public Core.DamageOptions Damage { get; init; } = new();

    private static string File => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "CameraVideoManager", "settings.json");

    public static Settings Current { get; private set; } = Load();
    public static event Action? Changed;

    public static void Update(Func<Settings, Settings> change)
    {
        var next = change(Current);
        if (next == Current) return;
        Current = next;
        next.Save();
        Changed?.Invoke();
    }

    private static Settings Load()
    {
        try { if (JsonSerializer.Deserialize<Settings>(System.IO.File.ReadAllText(File)) is { Copies: not null, Output: not null } s) return s.Damage is null ? s with { Damage = new() } : s; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { }
        // Not the Windows video library: it is often inside OneDrive, and these files are too large to sync without asking.
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            OperatingSystem.IsMacOS() ? "Movies" : "Videos", "Camera Video Manager");
        return new(Path.Combine(root, "Kopie DVD"), Path.Combine(root, "Hotová videa"));
    }

    private void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(File)!);
            System.IO.File.WriteAllText(File, JsonSerializer.Serialize(this));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
