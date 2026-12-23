using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace CameraVideoManager.App;

/// <summary>The few things that each system does in its own way.</summary>
internal static partial class Desktop
{
    /// <summary>Stops the computer from falling asleep until the result is disposed.</summary>
    public static IDisposable KeepAwake()
    {
        if (OperatingSystem.IsWindows())
        {
            SetThreadExecutionState(0x80000001);
            return new Ending(() => SetThreadExecutionState(0x80000000));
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

    private sealed class Ending(Action action) : IDisposable { public void Dispose() => action(); }

    [LibraryImport("kernel32.dll")]
    private static partial uint SetThreadExecutionState(uint flags);
}

internal sealed record Settings(string Copies, string Output)
{
    public Core.DamageOptions Damage { get; init; } = new();

    private static string File => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "CameraVideoManager", "settings.json");

    public static Settings Load()
    {
        try { if (JsonSerializer.Deserialize<Settings>(System.IO.File.ReadAllText(File)) is { Copies: not null, Output: not null } s) return s.Damage is null ? s with { Damage = new() } : s; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { }
        // Not the Windows video library: it is often inside OneDrive, and these files are too large to sync without asking.
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            OperatingSystem.IsMacOS() ? "Movies" : "Videos", "Camera Video Manager");
        return new(Path.Combine(root, "Kopie DVD"), Path.Combine(root, "Hotová videa"));
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(File)!);
            System.IO.File.WriteAllText(File, JsonSerializer.Serialize(this));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
