namespace MobileUI.Api.Services;

/// <summary>
/// Archives a log file's previous contents the first time this process writes to
/// it, so each restart starts from a clean file instead of appending forever,
/// while history is kept (renamed with a UTC timestamp) rather than discarded.
/// </summary>
public static class LogFileRotator
{
    private static readonly HashSet<string> RotatedThisProcess = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object Lock = new();

    public static void RotateOnFirstUse(string path)
    {
        lock (Lock)
        {
            if (!RotatedThisProcess.Add(path))
                return;

            if (!File.Exists(path))
                return;

            var directory = Path.GetDirectoryName(path);
            var stem = Path.GetFileNameWithoutExtension(path);
            var ext = Path.GetExtension(path);
            var archivePath = Path.Combine(
                string.IsNullOrEmpty(directory) ? "." : directory,
                $"{stem}.{DateTimeOffset.UtcNow:yyyyMMdd_HHmmss}{ext}");

            try
            {
                File.Move(path, archivePath);
            }
            catch
            {
                // Best effort — if rotation fails, carry on appending to the existing file.
            }
        }
    }
}
