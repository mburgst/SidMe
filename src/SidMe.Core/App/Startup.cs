using SidMe.Config;
using SidMe.Model;

namespace SidMe.App;

internal static class Startup
{
    /// <summary>The routine first status, which a tune reopened at startup replaces; a warning it does not.</summary>
    internal static string LoadedMessage => $"Config loaded from {AppConfigStore.ConfigPath}.";

    /// <summary>
    /// Loads the configuration, creates the native player and applies the saved
    /// settings, falling back to defaults when the bridge rejects them. Throws only
    /// when the player cannot be created at all, which almost always means the
    /// bridge or its libraries are missing.
    /// </summary>
    public static (PlayerSession Session, string? Status, Exception? Error) Open()
    {
        RomSet roms = RomLocator.Locate();
        (AppConfiguration config, AppConfigStore.ConfigLoadResult load) = AppConfigStore.Load();

        // Only write on first run. Saving unconditionally meant a settings.json that was
        // merely locked by an editor or a scanner got replaced with defaults, losing every
        // tunable and the HVSC root with no message.
        string? warning = load switch
        {
            AppConfigStore.ConfigLoadResult.Ambiguous =>
                "Duplicate keys in settings.json. Resolve them and restart. Defaults are in use and the file is protected.",
            AppConfigStore.ConfigLoadResult.Corrupt =>
                $"settings.json could not be parsed and was moved to {AppConfigStore.ConfigPath}.bad. Defaults are in use.",
            AppConfigStore.ConfigLoadResult.BackupFailed =>
                "Invalid settings.json could not be moved to settings.json.bad. Both files are protected. Settings will not be saved this session.",
            AppConfigStore.ConfigLoadResult.Unreadable =>
                "settings.json could not be read and was left untouched. Defaults are in use for this session.",
            _ => null
        };

        // Before the player exists, so a first run writes its defaults even when the
        // bridge then turns out to be missing.
        if (load == AppConfigStore.ConfigLoadResult.Missing)
        {
            try
            {
                AppConfigStore.Save(config);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                warning = $"Settings cannot be saved to {AppConfigStore.ConfigPath}: {ex.Message}";
            }
        }

        var player = new SidPlayer(roms, sampleRate: 48_000, stereo: true);
        var session = new PlayerSession(player, config, roms,
            configWritable: load is not (AppConfigStore.ConfigLoadResult.Unreadable or AppConfigStore.ConfigLoadResult.BackupFailed
                or AppConfigStore.ConfigLoadResult.Ambiguous));
        if (session.FallBackToFolderOrder())
            warning ??= "The HVSC collection is unavailable. Switched to folder order.";

        try
        {
            player.ApplySettings(config.Playback);
            return (session, warning ?? LoadedMessage, null);
        }
        catch (Exception ex)
        {
            // A stale settings.json from an older build can contain native options
            // that the current libsidplayfp build rejects. Fall back to safe defaults
            // instead of leaving the app unusable. If defaults apply successfully, do
            // not keep showing the old exception as the active status line.
            string originalError = ex.Message;
            config.Playback = new SidPlaybackSettings();
            string? resetSaveWarning = session.TrySaveConfig();

            try
            {
                player.ApplySettings(config.Playback);
                return (session, PlayerSession.WithSaveWarning(
                    $"Invalid saved config was reset to defaults. Previous error: {originalError}", resetSaveWarning), null);
            }
            catch (Exception resetError)
            {
                return (session, null, resetError);
            }
        }
    }
}
