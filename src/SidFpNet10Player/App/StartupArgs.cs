using System.Globalization;

namespace SidFpNet10Player.App;

/// <summary>What the player does once its window is up.</summary>
internal abstract record StartRequest
{
    /// <summary>Reopen the last tune, paused, when the settings allow it. The default.</summary>
    public sealed record Resume : StartRequest;

    /// <summary>Start on "No tune": --no-resume without a path.</summary>
    public sealed record Nothing : StartRequest;

    /// <summary>Play a file given on the command line, at a subtune (0 for its start song).</summary>
    public sealed record PlayFile(string Path, int Subtune) : StartRequest;

    /// <summary>Open the SID browser in a folder given on the command line.</summary>
    public sealed record BrowseFolder(string Path) : StartRequest;

    /// <summary>Print the usage instead of starting: --help, or a command line that makes no sense, with why.</summary>
    public sealed record ShowUsage(string? Problem) : StartRequest;
}

/// <summary>
/// The command line. Program.cs never read it: a tune given on the command line,
/// Windows' "Open with", a file association and a .sid dropped on the executable
/// all opened an empty player.
/// </summary>
internal static class StartupArgs
{
    public const string Usage =
        """
        Usage: SidFpNet10Player [--no-resume] [--subtune N] [file.sid | folder]

          file.sid      play this tune, from subtune N with --subtune
          folder        open the SID browser in this folder
          --no-resume   start without reopening the last tune
          --subtune N   the subtune to play, 1 for the first
          --help        show this
        """;

    /// <summary>Parses the arguments; a relative path is taken from <paramref name="currentDirectory"/>.</summary>
    public static StartRequest Parse(IReadOnlyList<string> args, string currentDirectory)
    {
        bool resume = true;
        int subtune = 0;
        string? path = null;

        for (int i = 0; i < args.Count; i++)
        {
            string arg = args[i];
            if (arg is "-h" or "--help" || OperatingSystem.IsWindows() && arg == "/?")
                return new StartRequest.ShowUsage(null);

            if (arg == "--no-resume")
            {
                resume = false;
                continue;
            }

            if (arg == "--subtune")
            {
                if (i + 1 >= args.Count
                    || !int.TryParse(args[++i], NumberStyles.None, CultureInfo.InvariantCulture, out subtune)
                    || subtune < 1)
                {
                    return new StartRequest.ShowUsage("--subtune takes a number from 1.");
                }
                continue;
            }

            if (arg.StartsWith("--", StringComparison.Ordinal))
                return new StartRequest.ShowUsage($"Unknown option {arg}.");

            if (path is not null)
                return new StartRequest.ShowUsage("Give at most one file or folder.");
            path = arg;
        }

        if (path is null)
        {
            if (subtune > 0)
                return new StartRequest.ShowUsage("--subtune needs a file.");
            return resume ? new StartRequest.Resume() : new StartRequest.Nothing();
        }

        string full;
        try
        {
            full = Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(currentDirectory, path));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return new StartRequest.ShowUsage($"Not a usable path: {path}");
        }

        if (Directory.Exists(full))
        {
            return subtune > 0
                ? new StartRequest.ShowUsage("--subtune needs a file, not a folder.")
                : new StartRequest.BrowseFolder(full);
        }

        return File.Exists(full)
            ? new StartRequest.PlayFile(full, subtune)
            : new StartRequest.ShowUsage($"Not found: {path}");
    }
}
