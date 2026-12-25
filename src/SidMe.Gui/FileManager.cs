using System.Diagnostics;

namespace SidMe.Gui;

internal static class FileManager
{
    /// <summary>Shows a file or folder in the system's file manager, chosen there where that is possible.</summary>
    public static void Show(string path)
    {
        if (!File.Exists(path) && !Directory.Exists(path))
            throw new FileNotFoundException($"{path} is no longer there.");

        ProcessStartInfo start;
        if (OperatingSystem.IsWindows())
        {
            // Explorer reads its command line in its own way: one switch, the path in quotes.
            start = new ProcessStartInfo("explorer.exe") { Arguments = $"/select,\"{path}\"" };
        }
        else if (OperatingSystem.IsMacOS())
        {
            start = new ProcessStartInfo("open") { ArgumentList = { "-R", path } };
        }
        else
        {
            start = new ProcessStartInfo("xdg-open") { ArgumentList = { Directory.Exists(path) ? path : Path.GetDirectoryName(path)! } };
        }
        using Process? process = Process.Start(start);
    }
}
