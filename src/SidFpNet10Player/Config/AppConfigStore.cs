using System.Text.Json;
using SidFpNet10Player.Model;

namespace SidFpNet10Player.Config;

public sealed class AppConfiguration
{
    public SidPlaybackSettings Playback { get; set; } = new();
    public string? LastDirectory { get; set; }
    public string? LastSidFile { get; set; }
    public string? HvscRootFolder { get; set; } = AppConfigStore.DefaultHvscRootFolder;

    /// <summary>
    /// At its HVSC song length a song moves on to the next subtune, then the next
    /// file in its folder. On unless the user turned it off with A; an older
    /// settings.json without the key gets the initializer.
    /// </summary>
    public bool AutoAdvance { get; set; } = true;
}

public static class AppConfigStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    /// <summary>
    /// Overrides where settings.json lives. The check runner points it at a
    /// temporary folder: the checks drive the same session code the TUI uses, and
    /// that saves the configuration, so without it a check run replaced the user's
    /// real settings with defaults.
    /// </summary>
    public const string ConfigDirectoryVariable = "SIDFP_CONFIG_DIR";

    public static string ConfigDirectory
    {
        get
        {
            string? overridden = Environment.GetEnvironmentVariable(ConfigDirectoryVariable);
            if (!string.IsNullOrWhiteSpace(overridden))
                return overridden;

            string basePath = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            if (string.IsNullOrWhiteSpace(basePath))
                basePath = AppContext.BaseDirectory;

            return Path.Combine(basePath, "SidFpNet10Player");
        }
    }

    public static string ConfigPath => Path.Combine(ConfigDirectory, "settings.json");

    /// <summary>
    /// First plausible HVSC location that exists, or null. Non-Windows used to get
    /// nothing at all, so a Linux or macOS user had to set the root by hand before
    /// any song length or STIL text appeared.
    /// </summary>
    public static string? DefaultHvscRootFolder
    {
        get
        {
            foreach (string candidate in DefaultHvscRootCandidates())
            {
                if (!string.IsNullOrWhiteSpace(candidate) && Directory.Exists(candidate))
                    return Path.TrimEndingDirectorySeparator(candidate);
            }

            // Nothing found. Keep the conventional Windows path as the suggestion so
            // the UI has something to show; elsewhere there is no such convention.
            return OperatingSystem.IsWindows() ? @"C:\C64\C64Music" : null;
        }
    }

    private static IEnumerable<string> DefaultHvscRootCandidates()
    {
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        if (OperatingSystem.IsWindows())
        {
            yield return @"C:\C64\C64Music";
            yield return @"C:\HVSC\C64Music";
            if (home.Length > 0)
                yield return Path.Combine(home, "C64Music");
            yield break;
        }

        if (home.Length > 0)
        {
            yield return Path.Combine(home, "C64Music");
            yield return Path.Combine(home, "HVSC", "C64Music");
            yield return Path.Combine(home, ".local", "share", "C64Music");
        }

        yield return "/usr/share/sidplayfp/C64Music";
        yield return "/usr/local/share/C64Music";

        // A Windows HVSC reached through a WSL mount.
        yield return "/mnt/c/C64/C64Music";
    }

    internal static AppConfiguration Normalize(AppConfiguration configuration)
    {
        configuration.Playback = SidPlaybackSettings.Normalize(configuration.Playback);

        if (string.IsNullOrWhiteSpace(configuration.LastDirectory) || !Directory.Exists(configuration.LastDirectory))
            configuration.LastDirectory = null;

        if (string.IsNullOrWhiteSpace(configuration.LastSidFile) || !File.Exists(configuration.LastSidFile))
            configuration.LastSidFile = null;

        if (configuration.LastSidFile is not null)
        {
            string? sidDirectory = Path.GetDirectoryName(configuration.LastSidFile);
            if (!string.IsNullOrWhiteSpace(sidDirectory) && Directory.Exists(sidDirectory))
                configuration.LastDirectory = sidDirectory;
        }

        // Do not restore the default here. Clearing the root is something the UI
        // offers, and rewriting null back to the default made the clear action,
        // the browser's allowClear mode and its [C] entry all dead. A fresh config
        // still gets the default from the property initializer on AppConfiguration.
        configuration.HvscRootFolder = string.IsNullOrWhiteSpace(configuration.HvscRootFolder)
            ? null
            : Path.TrimEndingDirectorySeparator(configuration.HvscRootFolder.Trim());

        return configuration;
    }

    /// <summary>How <see cref="Load"/> ended up with the configuration it returned.</summary>
    public enum ConfigLoadResult
    {
        /// <summary>No settings file yet. Defaults are correct and saving is safe.</summary>
        Missing,
        /// <summary>Read and parsed.</summary>
        Loaded,
        /// <summary>Present but unparseable. The file was moved aside.</summary>
        Corrupt,
        /// <summary>Present but could not be read, so it must not be overwritten.</summary>
        Unreadable
    }

    /// <summary>
    /// Loads the configuration and says what happened. A blanket catch used to make
    /// a locked or malformed file indistinguishable from "no config yet", and the
    /// caller then saved defaults straight over the user's settings.
    /// </summary>
    public static (AppConfiguration Config, ConfigLoadResult Result) Load() => LoadFrom(ConfigPath);

    /// <inheritdoc cref="Load()"/>
    internal static (AppConfiguration Config, ConfigLoadResult Result) LoadFrom(string configPath)
    {
        if (!File.Exists(configPath))
            return (new AppConfiguration(), ConfigLoadResult.Missing);

        string json;
        try
        {
            json = File.ReadAllText(configPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The file is intact, just not readable right now. Leave it alone.
            return (new AppConfiguration(), ConfigLoadResult.Unreadable);
        }

        try
        {
            AppConfiguration? loaded = JsonSerializer.Deserialize<AppConfiguration>(json, JsonOptions);
            if (loaded is not null)
                return (Normalize(loaded), ConfigLoadResult.Loaded);
        }
        catch (JsonException)
        {
            // Fall through to the rescue below.
        }

        try
        {
            File.Move(configPath, configPath + ".bad", overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best effort. Reporting Corrupt still stops the caller overwriting it.
        }

        return (new AppConfiguration(), ConfigLoadResult.Corrupt);
    }

    public static AppConfiguration LoadOrDefault() => Load().Config;

    public static void Save(AppConfiguration configuration)
    {
        configuration = Normalize(configuration);
        Directory.CreateDirectory(ConfigDirectory);
        string json = JsonSerializer.Serialize(configuration, JsonOptions);

        // Write to a sibling file and replace, so an interrupted save cannot leave a
        // truncated settings.json behind. LoadOrDefault swallows a parse failure and
        // silently returns defaults, which would look like the config had vanished.
        // Per process: two instances saving at once used to write the same
        // settings.json.tmp, and one could move the other's half-written file.
        string temporaryPath = $"{ConfigPath}.{Environment.ProcessId}.tmp";
        try
        {
            File.WriteAllText(temporaryPath, json);
            File.Move(temporaryPath, ConfigPath, overwrite: true);
        }
        catch
        {
            // No later save reuses a per-process name, so a file left by a move
            // that failed, onto a read-only or locked settings.json say, stayed for
            // good, one more for every session.
            try { File.Delete(temporaryPath); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            throw;
        }
    }
}
