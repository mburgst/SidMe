using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using SidMe.App;
using SidMe.Hvsc;
using SidMe.Model;

namespace SidMe.Config;

public sealed class AppConfiguration
{
    // Kept apart from the mutable settings, including their nested playback options.
    internal JsonObject? SavedValues { get; set; }
    // Choosing B again is a new selection even when this player last chose
    // the same profile. A concurrent player may have chosen another one.
    internal bool ComparedSelected { get; set; }
    // Choosing the same song again can be newer than the other player's last save.
    internal bool ResumeSelected { get; set; }
    // Clearing an already empty view is still a deliberate action. A
    // refresh of the current folder must leave a newer choice alone.
    internal bool ClearCollectionRequested { get; set; }
    internal bool CollectionDiffersOnDisk { get; set; }
    internal bool PlayOrderSelected { get; set; }
    // A missing catalogue can force this session into Folder without the
    // user choosing that order for the collection saved by another player.
    internal bool PlayOrderFellBack { get; set; }
    internal bool PlayOrderDiffersOnDisk { get; set; }

    public SidPlaybackSettings Playback { get; set; } = new();

    /// <summary>The other settings of the last comparison, null before the first one.</summary>
    public SidPlaybackSettings? Compared { get; set; }

    public string? LastDirectory { get; set; }
    public string? LastSidFile { get; set; }
    public string? HvscRootFolder { get; set; } = AppConfigStore.DefaultHvscRootFolder;

    /// <summary>Whether the browser shows the collection, from its root down, rather than any folder.</summary>
    public bool BrowseHvsc { get; set; }

    /// <summary>Where each of the browser's two views was last.</summary>
    public string? FilesFolder { get; set; }
    public string? HvscFolder { get; set; }

    /// <summary>
    /// At its HVSC song length a song moves on to the next subtune, then the next
    /// file in its folder. On unless the user turned it off with A; an older
    /// settings.json without the key gets the initializer.
    /// </summary>
    public bool AutoAdvance { get; set; } = true;

    /// <summary>The playback volume, 0 to 1.5. An older settings.json without it starts at 100%.</summary>
    public float Volume { get; set; } = 1.0f;

    /// <summary>
    /// What auto-advance and PgDn play next: one of <see cref="PlayOrders"/>. A
    /// string rather than an enum: System.Text.Json refuses an unknown enum name,
    /// and the whole settings.json would then be moved to .bad.
    /// </summary>
    public string PlayOrder { get; set; } = PlayOrders.Folder;

    /// <summary>The subtune of <see cref="LastSidFile"/> last played; 0 for its start song.</summary>
    public int LastSubtune { get; set; }

    /// <summary>
    /// Reopens <see cref="LastSidFile"/> at <see cref="LastSubtune"/> at startup,
    /// paused. The player used to open on "No tune" although every load is saved.
    /// </summary>
    public bool ResumeLastTune { get; set; } = true;

    /// <summary>The graphical player's window and its library's width as they were left; 0 for the built-in size.</summary>
    public int WindowWidth { get; set; }
    public int WindowHeight { get; set; }
    public int LibraryWidth { get; set; }
    public bool WindowMaximized { get; set; }
}

/// <summary>The orders tunes follow one another in, and what each one is called.</summary>
public static class PlayOrders
{
    public const string Folder = "Folder";
    public const string FolderLoop = "FolderLoop";
    public const string ShuffleFolder = "ShuffleFolder";
    public const string ShuffleHvsc = "ShuffleHvsc";

    public static bool IsShuffle(string order) => order is ShuffleFolder or ShuffleHvsc;

    /// <summary>A value from settings.json, anything unknown read as <see cref="Folder"/>.</summary>
    public static string Normalize(string? order) =>
        order is Folder or FolderLoop or ShuffleFolder or ShuffleHvsc ? order : Folder;

    /// <summary>What the State row adds; nothing for the default.</summary>
    public static string StateSuffix(string order) => order switch
    {
        FolderLoop => ", loop folder",
        ShuffleFolder => ", shuffle folder",
        ShuffleHvsc => ", shuffle HVSC",
        _ => string.Empty,
    };

    public static string Describe(string order) => order switch
    {
        FolderLoop => "Play order: loop the folder.",
        ShuffleFolder => "Play order: shuffle the folder. PgUp goes back.",
        ShuffleHvsc => "Play order: shuffle all of HVSC. PgUp goes back.",
        _ => "Play order: through the folder, stopping after its last tune.",
    };
}

public static partial class AppConfigStore
{
    /// <summary>Written at build time, so that reading the settings needs no reflection.</summary>
    [JsonSourceGenerationOptions(WriteIndented = true, PropertyNameCaseInsensitive = true)]
    [JsonSerializable(typeof(AppConfiguration))]
    [JsonSerializable(typeof(JsonObject))]
    private sealed partial class SettingsJson : JsonSerializerContext;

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

            return Path.Combine(basePath, "SidMe");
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

    internal static AppConfiguration Normalize(AppConfiguration configuration, bool validateResume = true)
    {
        configuration.Playback = SidPlaybackSettings.Normalize(configuration.Playback);
        if (configuration.Compared is SidPlaybackSettings compared)
            configuration.Compared = SidPlaybackSettings.Normalize(compared);
        configuration.Volume = float.IsFinite(configuration.Volume) ? Math.Clamp(configuration.Volume, 0.0f, 1.5f) : 1.0f;

        configuration.PlayOrder = PlayOrders.Normalize(configuration.PlayOrder);
        if (validateResume)
        {
            if (string.IsNullOrWhiteSpace(configuration.LastDirectory) || !Directory.Exists(configuration.LastDirectory))
                configuration.LastDirectory = null;

            if (string.IsNullOrWhiteSpace(configuration.LastSidFile) || !File.Exists(configuration.LastSidFile))
                configuration.LastSidFile = null;

            if (configuration.LastSidFile is null || configuration.LastSubtune < 0)
                configuration.LastSubtune = 0;

            if (configuration.LastSidFile is not null)
            {
                string? sidDirectory = Path.GetDirectoryName(configuration.LastSidFile);
                if (!string.IsNullOrWhiteSpace(sidDirectory) && Directory.Exists(sidDirectory))
                    configuration.LastDirectory = sidDirectory;
            }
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
        Unreadable,
        /// <summary>Invalid input that could not be preserved in a separate file.</summary>
        BackupFailed,
        /// <summary>Conflicting keys in a settings group. Leave the original available for repair.</summary>
        Ambiguous
    }

    /// <summary>
    /// Loads the configuration and says what happened. A blanket catch used to make
    /// a locked or malformed file indistinguishable from "no config yet", and the
    /// caller then saved defaults straight over the user's settings.
    /// </summary>
    public static (AppConfiguration Config, ConfigLoadResult Result) Load()
    {
        // An overridden folder is a sandbox and takes nothing from the user's own.
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(ConfigDirectoryVariable)))
            ImportFormerSettings(FormerConfigPath, ConfigPath);
        return LoadFrom(ConfigPath);
    }

    /// <summary>Where the player kept its settings while it was called SidFpNet10Player.</summary>
    private static string FormerConfigPath =>
        Path.Combine(Path.GetDirectoryName(ConfigDirectory) ?? string.Empty, "SidFpNet10Player", "settings.json");

    /// <summary>
    /// Copies the settings saved under the former name on the first start as SidMe.
    /// The old file stays. When it cannot be copied, the start goes on with defaults.
    /// </summary>
    internal static void ImportFormerSettings(string formerPath, string path)
    {
        try
        {
            if (File.Exists(path) || File.Exists(path + ".bad") || !File.Exists(formerPath))
                return;

            // A rescue can move settings.json to .bad between starts, or
            // while a second instance is checking whether to import it.
            using var guard = LockSettings(path);
            if (!File.Exists(path) && !File.Exists(path + ".bad"))
                File.Copy(formerPath, path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Optional.
        }
    }

    /// <inheritdoc cref="Load()"/>
    internal static (AppConfiguration Config, ConfigLoadResult Result) LoadFrom(string configPath)
    {
        var (config, result) = Read(configPath);
        config.SavedValues = Snapshot(config);
        return (config, result);
    }

    // Keep the BOM formats accepted by ReadAllText, but never silently
    // replace damaged input and save the replacement characters later.
    private static string ReadSettings(string path)
    {
        ReadOnlySpan<byte> bytes = File.ReadAllBytes(path);
        Encoding encoding = bytes switch
        {
            [0xff, 0xfe, 0, 0, ..] => new UTF32Encoding(false, true, true),
            [0, 0, 0xfe, 0xff, ..] => new UTF32Encoding(true, true, true),
            [0xff, 0xfe, ..] => new UnicodeEncoding(false, true, true),
            [0xfe, 0xff, ..] => new UnicodeEncoding(true, true, true),
            _ => new UTF8Encoding(true, true)
        };
        if (bytes.StartsWith(encoding.Preamble))
            bytes = bytes[encoding.Preamble.Length..];
        try { return encoding.GetString(bytes); }
        catch (DecoderFallbackException ex) { throw new JsonException("Invalid settings text encoding.", ex); }
    }

    // Validate escaped Unicode even in extensions we preserve on write.
    // Only the groups edited by the merger require case-insensitive keys.
    private static AppConfiguration? Decode(string json, out bool ambiguous)
    {
        static bool Conflicting(JsonElement group, bool root, bool checkKeys)
        {
            if (group.ValueKind == JsonValueKind.String)
                _ = group.GetString();
            if (group.ValueKind == JsonValueKind.Array)
                foreach (JsonElement element in group.EnumerateArray())
                    Conflicting(element, false, false);
            if (group.ValueKind != JsonValueKind.Object)
                return false;
            HashSet<string>? names = checkKeys ? new(StringComparer.OrdinalIgnoreCase) : null;
            foreach (JsonProperty property in group.EnumerateObject())
            {
                string key = property.Name;
                bool profile = root && (key.Equals(nameof(AppConfiguration.Playback), StringComparison.OrdinalIgnoreCase)
                        || key.Equals(nameof(AppConfiguration.Compared), StringComparison.OrdinalIgnoreCase));
                if (names?.Add(key) == false || Conflicting(property.Value, false, profile))
                    return true;
            }
            return false;
        }

        using var document = JsonDocument.Parse(json);
        // JsonDocument defers decoding escaped surrogate pairs until a name
        // or value is accessed, even if Parse itself succeeded.
        try { ambiguous = Conflicting(document.RootElement, true, true); }
        catch (InvalidOperationException ex) { throw new JsonException("Invalid Unicode in settings.", ex); }
        return ambiguous ? null : document.RootElement.Deserialize(SettingsJson.Default.AppConfiguration);
    }

    private static (AppConfiguration Config, ConfigLoadResult Result) Read(string configPath, bool locked = false)
    {
        if (!File.Exists(configPath))
            return (new AppConfiguration(), ConfigLoadResult.Missing);

        try
        {
            AppConfiguration? loaded = Decode(ReadSettings(configPath), out bool ambiguous);
            if (ambiguous)
                return (new AppConfiguration(), ConfigLoadResult.Ambiguous);
            if (loaded is not null)
                return (Normalize(loaded), ConfigLoadResult.Loaded);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The file is intact, just not readable right now. Leave it alone.
            return (new AppConfiguration(), ConfigLoadResult.Unreadable);
        }

        catch (JsonException)
        {
            // Fall through to the rescue below.
        }

        try
        {
            if (!locked)
            {
                // Another player may have replaced or rescued it while we read.
                using var guard = LockSettings(configPath);
                return Read(configPath, locked: true);
            }
            File.Move(configPath, configPath + ".bad");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Both the original and a previous backup may be the only copy.
            return (new AppConfiguration(), ConfigLoadResult.BackupFailed);
        }

        return (new AppConfiguration(), ConfigLoadResult.Corrupt);
    }

    private static FileStream LockSettings(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        // Keep this file in place. Unlinking it can split the lock on Unix.
        for (int attempt = 0; ; attempt++)
        {
            try { return new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) when (attempt < 50) { Thread.Sleep(10); }
        }
    }

    private static JsonObject Snapshot(AppConfiguration config) =>
        JsonSerializer.SerializeToNode(config, SettingsJson.Default.AppConfiguration)!.AsObject();

    public static void Save(AppConfiguration configuration) => SaveTo(ConfigPath, configuration);

    internal static void SaveTo(string path, AppConfiguration configuration)
    {
        // Check the user's selection before probing the filesystem. If an old
        // file has moved, clearing it here would look like an explicit edit and
        // erase a newer resume point saved by the other player.
        bool validateResume = configuration.SavedValues is not { } saved
            || saved[nameof(AppConfiguration.LastSidFile)]?.GetValue<string>() != configuration.LastSidFile
            || saved[nameof(AppConfiguration.LastSubtune)]?.GetValue<int>() != configuration.LastSubtune
            || saved[nameof(AppConfiguration.LastDirectory)]?.GetValue<string>() != configuration.LastDirectory;
        var selection = (configuration.LastSidFile, configuration.LastSubtune, configuration.LastDirectory);
        JsonObject local = Snapshot(Normalize(configuration, validateResume || configuration.ResumeSelected));
        bool detached = !string.IsNullOrWhiteSpace(selection.LastSidFile) && configuration.LastSidFile is null;
        try
        {
            WriteSnapshot(path, configuration, local, detached);
        }
        catch when (detached)
        {
            // A retry must still recognize the missing path, not see an explicit clear.
            (configuration.LastSidFile, configuration.LastSubtune, configuration.LastDirectory) = selection;
            throw;
        }
    }

    private static void WriteSnapshot(string path, AppConfiguration configuration, JsonObject local, bool detached)
    {
        using var guard = LockSettings(path);
        JsonObject result = local;
        bool write = true;
        try
        {
            string json = ReadSettings(path);
            // Validate types as well as syntax. Only startup may rescue a bad file.
            AppConfiguration disk = Decode(json, out bool ambiguous) ?? throw new JsonException(
                ambiguous ? "Duplicate keys in settings.json." : "Missing settings.");
            if (configuration.SavedValues is { } before)
            {
                if (!configuration.ComparedSelected && !configuration.ResumeSelected && !configuration.ClearCollectionRequested
                    && !configuration.PlayOrderSelected
                    && JsonNode.DeepEquals(before, local)
                    && !HasDuplicateAddress(disk.Playback) && !HasDuplicateAddress(disk.Compared)
                    && !MissingCollection(disk.PlayOrder, disk.HvscRootFolder))
                {
                    configuration.CollectionDiffersOnDisk = disk.HvscRootFolder != configuration.HvscRootFolder;
                    configuration.PlayOrderDiffersOnDisk = PlayOrders.Normalize(disk.PlayOrder) != configuration.PlayOrder;
                    return;
                }

                // Patch only fields this player changed. Keep unknown settings and
                // the other player's latest changes, even inside Playback.
                result = JsonNode.Parse(json, new JsonNodeOptions { PropertyNameCaseInsensitive = true })!.AsObject();
                // Discard a hidden duplicate before changing the other address,
                // otherwise clearing SID 2 could bring SID 3 back on restart.
                write = RemoveDuplicates(result);
                bool foreignCollection = !configuration.ClearCollectionRequested
                    && JsonNode.DeepEquals(before[nameof(AppConfiguration.HvscRootFolder)], local[nameof(AppConfiguration.HvscRootFolder)])
                    && disk.HvscRootFolder != configuration.HvscRootFolder;
                write |= MergeChanges(result, before, local, configuration, detached,
                    foreignCollection ? disk : null);
                // A stale shuffle choice can previously have been saved as
                // Folder. Honour an explicit re-selection on a usable root.
                if (configuration.PlayOrderSelected
                    && result[nameof(AppConfiguration.PlayOrder)]?.GetValue<string>() != configuration.PlayOrder)
                {
                    result[nameof(AppConfiguration.PlayOrder)] = configuration.PlayOrder;
                    write = true;
                }
                if (configuration.ClearCollectionRequested && configuration.HvscRootFolder is null
                    && (!result.TryGetPropertyValue(nameof(AppConfiguration.HvscRootFolder), out var savedRoot) || savedRoot is not null))
                {
                    result[nameof(AppConfiguration.HvscRootFolder)] = null;
                    write = true;
                }
                write |= RemoveDuplicates(result);
            }
        }
        catch (FileNotFoundException) { } // First save, or the file was removed.
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            throw new IOException("settings.json is no longer valid. The existing file was left untouched.", ex);
        }

        string? root = result.TryGetPropertyValue(nameof(AppConfiguration.HvscRootFolder), out var node)
            ? node?.GetValue<string>() : DefaultHvscRootFolder;
        if (result[nameof(AppConfiguration.PlayOrder)]?.GetValue<string>() == PlayOrders.ShuffleHvsc)
        {
            if (MissingCollection(PlayOrders.ShuffleHvsc, root))
            {
                result[nameof(AppConfiguration.PlayOrder)] = PlayOrders.Folder;
                write = true;
            }
        }
        if (write)
        {
            string json;
            try { json = JsonSerializer.Serialize(result, SettingsJson.Default.JsonObject); }
            catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException)
            {
                throw new IOException("settings.json could not be serialized. The existing file was left untouched.", ex);
            }
            AtomicFile.WriteText(path, json);
        }
        // The baseline is what this player sees. Adopting foreign values here
        // would make its next save undo those changes.
        configuration.SavedValues = local;
        configuration.ComparedSelected = false;
        configuration.ResumeSelected = false;
        configuration.ClearCollectionRequested = false;
        configuration.PlayOrderSelected = false;
        configuration.PlayOrderFellBack = false;
        configuration.PlayOrderDiffersOnDisk = PlayOrders.Normalize(result[nameof(AppConfiguration.PlayOrder)]?.GetValue<string>())
            != configuration.PlayOrder;
        configuration.CollectionDiffersOnDisk = root != configuration.HvscRootFolder;
    }

    internal static string? SongLengthsForShuffle(string? folder) =>
        HvscDatabaseLocator.NormalizeExistingDirectory(folder) is string root
            ? HvscCollection.ConfiguredDatabases(root).SongLengthsPath : null;

    private static bool MissingCollection(string order, string? root) =>
        order == PlayOrders.ShuffleHvsc && SongLengthsForShuffle(root) is null;

    private static bool HasDuplicateAddress(SidPlaybackSettings? s) =>
        s is { SecondSidAddress: > 0 } && s.SecondSidAddress == s.ThirdSidAddress;

    private static bool RemoveDuplicates(JsonObject configuration)
    {
        static bool Repair(JsonNode? settings)
        {
            const string second = nameof(SidPlaybackSettings.SecondSidAddress), third = nameof(SidPlaybackSettings.ThirdSidAddress);
            if (settings is not JsonObject fields || fields[second]?.GetValue<ushort>() is not > 0
                || !JsonNode.DeepEquals(fields[second], fields[third]))
                return false;
            fields[third] = (ushort)0;
            return true;
        }
        return Repair(configuration[nameof(AppConfiguration.Playback)]) | Repair(configuration[nameof(AppConfiguration.Compared)]);
    }

    private static bool MergeChanges(JsonObject disk, JsonObject before, JsonObject local, AppConfiguration? edits = null,
        bool detached = false, AppConfiguration? foreignCollection = null)
    {
        bool changed = false;
        bool newSong = edits?.ResumeSelected == true || !JsonNode.DeepEquals(before[nameof(AppConfiguration.LastSidFile)], local[nameof(AppConfiguration.LastSidFile)])
            || !JsonNode.DeepEquals(before[nameof(AppConfiguration.LastSubtune)], local[nameof(AppConfiguration.LastSubtune)]);
        foreach (var (key, value) in local)
        {
            bool resume = key is nameof(AppConfiguration.LastSidFile) or nameof(AppConfiguration.LastSubtune) or nameof(AppConfiguration.LastDirectory);
            if (resume && detached)
                continue; // Changing a subtune on an unplugged drive is not an explicit clear.
            bool compared = key == nameof(AppConfiguration.Compared);
            if (!(resume && newSong) && !(compared && edits?.ComparedSelected == true) && JsonNode.DeepEquals(before[key], value))
                continue;
            // Validate shuffle against the final root in WriteSnapshot. A
            // fallback in this player does not change a usable order on disk.
            if (key == nameof(AppConfiguration.PlayOrder) && edits is { PlayOrderFellBack: true, PlayOrderSelected: false })
                continue;
            // A position in the old collection must not displace the other
            // player's remembered folder. Resolve aliases only on a conflict.
            if (key == nameof(AppConfiguration.HvscFolder) && foreignCollection is not null &&
                !(HvscDatabaseLocator.NormalizeExistingDirectory(foreignCollection.HvscRootFolder) is string saved &&
                  HvscDatabaseLocator.NormalizeExistingDirectory(edits?.HvscRootFolder) is string active &&
                  Paths.SameFile(saved, active)))
                continue;
            if (value is JsonObject options)
            {
                // B is a single choice. Replace all its known options together.
                // An externally reset Playback group gets only the local edits.
                JsonObject original = !compared && before[key] is JsonObject old ? old : new JsonObject();
                if (disk[key] is not JsonObject current)
                    disk[key] = current = new JsonObject();
                changed |= MergeChanges(current, original, options);
            }
            else if (!JsonNode.DeepEquals(disk[key], value) || !disk.ContainsKey(key))
            {
                disk[key] = value?.DeepClone();
                changed = true;
            }
            if (key == nameof(SidPlaybackSettings.Caps6581))
                changed |= disk.Remove("EnableOld6581Caps");
        }
        return changed;
    }
}
