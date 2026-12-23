namespace CameraVideoManager.Core;

public sealed record DvdDrive(string Path, string Label);

public static class DvdDrives
{
    /// <summary>Lists DVD drives. macOS shows no empty drives, so there the list holds inserted DVD videos.</summary>
    public static List<DvdDrive> List()
    {
        if (OperatingSystem.IsWindows())
            return DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.CDRom).Select(d =>
            {
                string label;
                try { label = !d.IsReady ? "(prázdná)" : string.IsNullOrWhiteSpace(d.VolumeLabel) ? "DVD" : d.VolumeLabel; }
                catch (IOException) { label = "(nečitelný disk)"; }
                return new DvdDrive(d.Name, $"{d.Name.TrimEnd('\\')} {label}");
            }).ToList();

        var root = OperatingSystem.IsMacOS() ? "/Volumes" : "/media";
        if (!Directory.Exists(root)) return [];
        return Directory.EnumerateDirectories(root, "*", new EnumerationOptions { RecurseSubdirectories = !OperatingSystem.IsMacOS(), MaxRecursionDepth = 1 })
            .Where(IsDvd).Select(d => new DvdDrive(d, Path.GetFileName(d))).ToList();
    }

    private static bool IsDvd(string folder)
    {
        try { DvdScanner.FindVideoTs(folder); return true; }
        catch (Exception e) when (e is DvdException or IOException or UnauthorizedAccessException) { return false; }
    }
}
