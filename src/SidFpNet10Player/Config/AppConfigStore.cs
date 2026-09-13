using System.Text.Json;
using SidFpNet10Player.Model;

namespace SidFpNet10Player.Config;

public sealed class AppConfiguration
{
    public SidPlaybackSettings Playback { get; set; } = new();
    public string? LastDirectory { get; set; }
    public string? LastSidFile { get; set; }
    public string? HvscRootFolder { get; set; } = AppConfigStore.DefaultHvscRootFolder;
}

public static class AppConfigStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public static string ConfigDirectory
    {
        get
        {
            string basePath = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            if (string.IsNullOrWhiteSpace(basePath))
                basePath = AppContext.BaseDirectory;

            return Path.Combine(basePath, "SidFpNet10Player");
        }
    }

    public static string ConfigPath => Path.Combine(ConfigDirectory, "settings.json");

    public static string? DefaultHvscRootFolder => OperatingSystem.IsWindows() ? @"C:\C64\C64Music" : null;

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
        string temporaryPath = ConfigPath + ".tmp";
        File.WriteAllText(temporaryPath, json);
        File.Move(temporaryPath, ConfigPath, overwrite: true);
    }
}
