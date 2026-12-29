using Avalonia.Controls;
using Avalonia;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.Media;
using SidMe.App;
using SidMe.Config;

namespace SidMe.Gui;

/// <summary>A key of the main window, as it runs and as the Keys tab lists it.</summary>
internal sealed record Shortcut(string Label, string Help, Key[] Keys, Action<Key> Run);

internal sealed partial class MainWindow : Window
{
    private readonly PlayerViewModel _player = null!;
    private readonly StartRequest _start = new StartRequest.Nothing();
    /// <summary>Where the data sheet stands among the detail pages; it is measured while it is open.</summary>
    private const int SheetPage = 2;
    private const int SettingsPage = 3;

    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private readonly Shortcut[] _shortcuts = [];
    private bool _quitConfirmed;

    /// <summary>For the XAML previewer only.</summary>
    public MainWindow() => InitializeComponent();

    public MainWindow(PlayerViewModel player, StartRequest start) : this()
    {
        _player = player;
        _start = start;
        DataContext = player;

        // The terminal UI's keys, so the messages that name one hold here too.
        _shortcuts =
        [
            new("Space", "play / pause", [Key.Space], _ => player.TogglePlay()),
            new("S", "stop and rewind to the start of the song", [Key.S], _ => player.Stop()),
            new("N / P", "next / previous subtune", [Key.N, Key.P], key => { if (key == Key.N) player.NextSubtune(); else player.PreviousSubtune(); }),
            new("PgDn / PgUp", "next / previous file", [Key.PageDown, Key.PageUp], key => { if (key == Key.PageDown) player.NextFile(); else player.PreviousFile(); }),
            new("← / →", "seek 5 seconds in the PCM cache", [Key.Left, Key.Right], key => player.SeekBy(key == Key.Right ? 5 : -5)),
            new("↑ / ↓", "seek 30 seconds in the PCM cache", [Key.Up, Key.Down], key => player.SeekBy(key == Key.Up ? 30 : -30)),
            new("+ / −", "volume", [Key.Add, Key.OemPlus, Key.Subtract, Key.OemMinus], key => { if (key is Key.Add or Key.OemPlus) player.VolumeUp(); else player.VolumeDown(); }),
            new("A", "auto-advance on / off", [Key.A], _ => player.ToggleAutoAdvance()),
            new("Z", "next play order", [Key.Z], _ => player.CyclePlayOrder()),
            new("M", "play from the live emulation or the PCM cache", [Key.M], _ => player.ToggleSource()),
            new("E", "compare A/B, using the draft on the Emulation tab", [Key.E], _ =>
            {
                if (DetailTabs.SelectedIndex == SettingsPage)
                    player.Settings.Compare();
                else
                    player.ToggleCompare();
            }),
            new("Y", "keep the settings of B", [Key.Y], _ => player.KeepCompared()),
            new("U", "every voice on again; the buttons mute them", [Key.U], _ => player.AllVoices()),
            new("K", "write the song to a WAV file", [Key.K], _ => player.ExportWav()),
            new("X", "cancel file selection, end A/B, or cancel HVSC download, WAV or PCM render", [Key.X], _ => player.CancelRender()),
            new("B / O", "choose a folder of tunes", [Key.B, Key.O], _ => OnOpenFolder(null, new RoutedEventArgs())),
            new("G", "browse files / browse HVSC", [Key.G], _ => { LibraryTabs.SelectedIndex = 0; ShowView(!player.Library.IsHvsc); }),
            new("J", "show the playing tune in the browser", [Key.J], _ => ShowPlaying()),
            new("Ctrl+F", "filter the folder; Escape clears the filter", [], _ => { }),
            new("F or /", "find a tune in HVSC", [Key.F, Key.Divide, Key.OemQuestion], _ => FocusSearch()),
            new("V", "make the tune a favourite, or no longer", [Key.V], _ => player.ToggleFavourite()),
            new("T", "favourites, and the tunes played last beside them", [Key.T], _ => LibraryTabs.SelectedIndex = LibraryTabs.SelectedIndex == 2 ? 3 : 2),
            new("H", "choose the HVSC folder", [Key.H], _ => OnHvscRoot(null, new RoutedEventArgs())),
            new("D", "download the HVSC, or update the collection", [Key.D], _ => OnUpdateHvsc(null, new RoutedEventArgs())),
            new("I", "the tune's HVSC song lengths and STIL text", [Key.I], _ => DetailTabs.SelectedIndex = 1),
            new("W", "data sheet for programmers: raster time, zero page, memory written, SID use", [Key.W], _ => DetailTabs.SelectedIndex = SheetPage),
            new("C", "emulation settings", [Key.C], _ => DetailTabs.SelectedIndex = SettingsPage),
            new("L", "messages", [Key.L], _ => DetailTabs.SelectedIndex = 4),
            new("F1", "these keys", [Key.F1], _ => DetailTabs.SelectedIndex = 5),
            new("Enter", "in a list: play the tune or open the folder", [], _ => { }),
            new("Backspace", "in the folder list: the folder above", [], _ => { }),
            new("Right click", "on a tune or folder: more to do with it", [], _ => { }),
        ];
        KeyList.ItemsSource = _shortcuts;

        // Before the focused control: a list would take the arrows' and letters'
        // keys. Text boxes and the lists keep what they need, see OnShortcut.
        AddHandler(KeyDownEvent, OnShortcut, RoutingStrategies.Tunnel);
        PositionSlider.AddHandler(PointerPressedEvent, OnScrubStart, RoutingStrategies.Tunnel);
        PositionSlider.AddHandler(PointerReleasedEvent, OnScrubEnd, RoutingStrategies.Tunnel, handledEventsToo: true);
        PositionSlider.AddHandler(PointerCaptureLostEvent, (_, _) => player.IsScrubbing = false, RoutingStrategies.Direct | RoutingStrategies.Bubble, handledEventsToo: true);
        AddHandler(PointerPressedEvent, (_, e) => _soloClick = (e.KeyModifiers & KeyModifiers.Shift) != 0, RoutingStrategies.Tunnel);
        AddHandler(DragDrop.DragOverEvent, (_, e) => e.DragEffects = e.DataTransfer.Contains(DataFormat.File) ? DragDropEffects.Copy : DragDropEffects.None);
        AddHandler(DragDrop.DropEvent, OnDrop);

        // A long path shows its end, the folder itself.
        PathBox.TextChanged += (_, _) => { if (!PathBox.IsFocused) PathBox.CaretIndex = PathBox.Text?.Length ?? 0; };

        AddHandler(ContextRequestedEvent, OnEntryMenu);
        RestoreSize();
        // Another folder starts at its top; the list kept the last one's offset.
        player.Library.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(LibraryViewModel.Folder))
                Dispatcher.UIThread.Post(() => { if (_player.Library.Selected is null && FolderList.ItemCount > 0) FolderList.ScrollIntoView(0); }, DispatcherPriority.Loaded);
        };

        _timer.Tick += (_, _) =>
        {
            long drops = player.Session.DropGeneration;
            player.Tick();
            if (player.Session.DropGeneration != drops)
                ShowDroppedFiles();
            if (DetailTabs.SelectedIndex == SheetPage)
                player.RefreshSheet();
        };
        Opened += (_, _) =>
        {
            player.RunStart(_start);
            _timer.Start();
        };
    }

    // ---- keys --------------------------------------------------------------

    private void OnShortcut(object? sender, KeyEventArgs e)
    {
        if (QuitQuestion.IsVisible || HvscQuestion.IsVisible)
        {
            if (e.Key == Key.Escape)
            {
                QuitQuestion.IsVisible = HvscQuestion.IsVisible = false;
                e.Handled = true;
            }
            return;
        }

        var source = e.Source as Control;
        bool inText = source is TextBox;
        ListBox? list = (source as ListBox) ?? source?.FindLogicalAncestorOfType<ListBox>();

        if (e.Key == Key.Enter && list?.SelectedItem is LibraryEntry chosen)
        {
            _player.Library.Activate(chosen);
            if (chosen.IsFolder)
                FocusFolderList();
            e.Handled = true;
            return;
        }

        if (e.Key == Key.F && e.KeyModifiers is KeyModifiers.Control or KeyModifiers.Meta)
        {
            LibraryTabs.SelectedIndex = 0;
            Dispatcher.UIThread.Post(() => { FilterBox.Focus(); FilterBox.SelectAll(); }, DispatcherPriority.Loaded);
            e.Handled = true;
            return;
        }

        if (inText)
        {
            if (e.Key == Key.Escape && ReferenceEquals(source, FilterBox))
            {
                _player.Library.Filter = "";
                FocusFolderList();
                e.Handled = true;
                return;
            }

            if (ReferenceEquals(source, PathBox))
            {
                if (e.Key == Key.Enter)
                {
                    _player.Library.OpenTyped();
                    e.Handled = true;
                }
                return;
            }

            // Down goes from a filter to its results.
            ListBox results = ReferenceEquals(source, SearchBox) ? SearchList : FolderList;
            if (e.Key is Key.Down or Key.Enter && results.ItemCount > 0)
            {
                if (results.SelectedIndex < 0)
                    results.SelectedIndex = 0;
                results.ContainerFromIndex(results.SelectedIndex)?.Focus();
                e.Handled = true;
            }
            return;
        }

        if (list is not null)
        {
            if (e.Key == Key.Back && ReferenceEquals(list, FolderList))
            {
                _player.Library.Up();
                FocusFolderList();
                e.Handled = true;
                return;
            }

            // A list moves its own selection.
            if (e.Key is Key.Up or Key.Down)
                return;
        }

        // Shift is how some layouts type + and /; Ctrl, Alt and Cmd are not ours.
        // Tabbed-to buttons and tabs keep Space and the arrows.
        bool ownKeys = (source is Button or TabItem) && (e.Key is Key.Space or Key.Left or Key.Right);
        if (ownKeys || (e.KeyModifiers & ~KeyModifiers.Shift) != 0)
            return;

        if (_shortcuts.FirstOrDefault(shortcut => shortcut.Keys.Contains(e.Key)) is Shortcut found)
        {
            found.Run(e.Key);
            e.Handled = true;
        }
    }

    /// <summary>
    /// The keys go on in the list: opening a folder has replaced the entry that had
    /// them, and they went nowhere until the next click.
    /// </summary>
    private void FocusFolderList() => Dispatcher.UIThread.Post(() =>
    {
        if (FolderList.ItemCount == 0)
        {
            FolderList.Focus();
            return;
        }
        if (FolderList.SelectedIndex < 0)
            FolderList.SelectedIndex = 0;
        FolderList.ScrollIntoView(FolderList.SelectedIndex);
        FolderList.UpdateLayout();
        FolderList.ContainerFromIndex(FolderList.SelectedIndex)?.Focus();
    }, DispatcherPriority.Loaded);

    private void ShowPlaying()
    {
        if (_player.Session.CurrentFile is string file)
            ShowInFolder(file);
    }

    private void ShowInFolder(string file)
    {
        LibraryTabs.SelectedIndex = 0;
        _player.Library.ShowInFolder(file);
        FocusFolderList();
    }

    private void OnShowPlaying(object? sender, TappedEventArgs e) => ShowPlaying();

    // ---- what a right click offers -----------------------------------------

    private void OnEntryMenu(object? sender, ContextRequestedEventArgs e)
    {
        if (e.Source is not Control control || control.DataContext is not LibraryEntry entry)
            return;

        var menu = new MenuFlyout();
        void Add(string header, Action run)
        {
            var item = new MenuItem { Header = header };
            item.Click += (_, _) => run();
            menu.Items.Add(item);
        }

        Add(entry.IsFolder ? "Open" : "Play", () => _player.Library.Activate(entry));
        if (!entry.IsFolder)
        {
            bool add = !_player.Session.Library.IsFavourite(entry.Path);
            Add(add ? "Add to favourites" : "Remove from favourites", () => _player.SetFavourite(entry.Path, add));
            if (LibraryTabs.SelectedIndex != 0 || Path.GetDirectoryName(entry.Path) != _player.Library.Folder)
                Add("Show in the browser", () => ShowInFolder(entry.Path));
        }
        Add(OperatingSystem.IsWindows() ? "Show in Explorer" : OperatingSystem.IsMacOS() ? "Show in Finder" : "Show in the file manager",
            () => _player.Run(() => { FileManager.Show(entry.Path); return null; }));
        Add("Copy path", () => _ = Clipboard?.SetTextAsync(entry.Path));
        menu.ShowAt(control, showAtPointer: true);
        e.Handled = true;
    }

    // ---- the list of songs -------------------------------------------------

    private void OnPickSong(object? sender, RoutedEventArgs e)
    {
        long generation = _player.Session.SongGeneration;
        var songs = new ListBox { ItemsSource = _player.SongList(), MaxHeight = 380, MinWidth = 130, Background = null, FontFeatures = FontFeatureCollection.Parse("tnum") };
        songs.SelectedIndex = _player.Session.Player.CurrentInfo.CurrentSong - 1;
        var flyout = new Flyout { Content = songs, Placement = PlacementMode.Bottom };
        // Auto-advance and media keys can replace the tune underneath the
        // open list. A selection event may arrive even after it has closed.
        _player.SongChanged += flyout.Hide;
        flyout.Closed += (_, _) => _player.SongChanged -= flyout.Hide;
        songs.SelectionChanged += (_, _) =>
        {
            flyout.Hide();
            if (generation == _player.Session.SongGeneration && songs.SelectedIndex >= 0)
                _player.SelectSubtune(songs.SelectedIndex + 1);
        };
        flyout.ShowAt(SongButton);
    }

    private void OnVolumeWheel(object? sender, PointerWheelEventArgs e)
    {
        if (e.Delta.Y > 0)
            _player.VolumeUp();
        else if (e.Delta.Y < 0)
            _player.VolumeDown();
        e.Handled = true;
    }

    // ---- the window's size -------------------------------------------------

    private void RestoreSize()
    {
        AppConfiguration config = _player.Session.Config;
        if (config.WindowWidth > 0 && config.WindowHeight > 0)
        {
            // Left on a larger screen, it must still fit on this one.
            Size screen = Screens.Primary is { } primary ? primary.WorkingArea.Size.ToSize(primary.Scaling) : new Size(double.MaxValue, double.MaxValue);
            Width = Math.Clamp(config.WindowWidth, MinWidth, Math.Max(MinWidth, screen.Width));
            Height = Math.Clamp(config.WindowHeight, MinHeight, Math.Max(MinHeight, screen.Height));
        }
        if (config.LibraryWidth > 0)
            Columns.ColumnDefinitions[0].Width = new GridLength(Math.Clamp(config.LibraryWidth, 220, Math.Max(220, Width - 480)));
        if (config.WindowMaximized)
            WindowState = WindowState.Maximized;
    }

    private string? SaveBeforeClose()
    {
        AppConfiguration config = _player.Session.Config;
        var before = (config.WindowWidth, config.WindowHeight, config.LibraryWidth, config.WindowMaximized);
        if (WindowState == WindowState.Normal)
            (config.WindowWidth, config.WindowHeight) = ((int)Bounds.Width, (int)Bounds.Height);
        config.LibraryWidth = (int)Columns.ColumnDefinitions[0].ActualWidth;
        config.WindowMaximized = WindowState == WindowState.Maximized;
        return before != (config.WindowWidth, config.WindowHeight, config.LibraryWidth, config.WindowMaximized)
            ? _player.Session.TrySaveConfig()
            : _player.Session.SavePendingSettings();
    }

    private void FocusSearch()
    {
        LibraryTabs.SelectedIndex = 1;
        Dispatcher.UIThread.Post(() => SearchBox.Focus(), DispatcherPriority.Loaded);
    }

    // ---- the position slider -----------------------------------------------

    private void OnScrubStart(object? sender, PointerPressedEventArgs e) => _player.IsScrubbing = true;

    private void OnScrubEnd(object? sender, PointerReleasedEventArgs e)
    {
        if (!_player.IsScrubbing)
            return;
        _player.IsScrubbing = false;
        _player.SeekTo(PositionSlider.Value);
    }

    // ---- files -------------------------------------------------------------

    private void OnEntryActivated(object? sender, TappedEventArgs e)
    {
        if ((sender as ListBox)?.SelectedItem is LibraryEntry entry)
            _player.Library.Activate(entry);
    }

    private void OnShowFiles(object? sender, RoutedEventArgs e) => ShowView(hvsc: false);
    private void OnShowHvsc(object? sender, RoutedEventArgs e) => ShowView(hvsc: true);

    private void ShowView(bool hvsc)
    {
        if (!_player.Library.Show(hvsc))
        {
            if (!_player.Session.HvscDownload.Running)
                AskForHvsc();
        }
        _player.Library.ViewShown();
    }

    // ---- the collection ----------------------------------------------------

    private void AskForHvsc()
    {
        HvscQuestion.IsVisible = true;
        DownloadHvsc.Focus();
    }

    private void OnHvscNotNow(object? sender, RoutedEventArgs e) => HvscQuestion.IsVisible = false;

    private async void OnHvscChoose(object? sender, RoutedEventArgs e)
    {
        HvscQuestion.IsVisible = false;
        await ChooseHvscRoot();
        _player.Library.Show(hvsc: true);
        _player.Library.ViewShown();
    }

    private async void OnHvscDownload(object? sender, RoutedEventArgs e)
    {
        HvscQuestion.IsVisible = false;
        if (await PickFolder("Choose where the HVSC goes; it gets a folder C64Music there", Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)) is string folder)
            _player.UpdateHvsc(folder);
    }

    private void OnUpdateHvsc(object? sender, RoutedEventArgs e)
    {
        if (_player.Session.NeedsHvscFolder)
            AskForHvsc();
        else
            _player.UpdateHvsc();
    }

    private void OnCancelHvsc(object? sender, RoutedEventArgs e) => _player.CancelHvsc();

    private void OnUp(object? sender, RoutedEventArgs e) => _player.Library.Up();

    private async void OnOpenFolder(object? sender, RoutedEventArgs e)
    {
        if (await PickFolder("Choose a folder of .sid files", _player.Library.Folder) is not string folder)
            return;
        LibraryTabs.SelectedIndex = 0;
        _player.Library.Open(folder);
    }

    private async void OnHvscRoot(object? sender, RoutedEventArgs e)
    {
        if (_player.Session.NeedsHvscFolder)
            AskForHvsc();
        else
            await ChooseHvscRoot();
    }

    private async Task ChooseHvscRoot()
    {
        if (await PickFolder("Choose the HVSC folder, usually C64Music", _player.Session.HvscBrowserStart) is string folder)
            _player.SetHvscRoot(folder);
    }

    private async Task<string?> PickFolder(string title, string start)
    {
        try
        {
            IReadOnlyList<IStorageFolder> picked = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = title,
                SuggestedStartLocation = await StorageProvider.TryGetFolderFromPathAsync(start),
            });
            return picked.Count > 0 ? picked[0].TryGetLocalPath() : null;
        }
        catch (Exception ex)
        {
            // An async void handler's exception would end the program.
            _player.Run(() => throw new InvalidOperationException($"The folder dialog failed: {ex.Message}", ex));
            return null;
        }
    }

    private void OnDrop(object? sender, DragEventArgs e)
    {
        string[] paths = [.. (e.DataTransfer.TryGetFiles() ?? []).Select(item => item.TryGetLocalPath()).OfType<string>()];
        OpenDropped(paths);
    }

    /// <summary>A rejected drop leaves the current tab, selection and filter alone.</summary>
    internal void OpenDropped(IReadOnlyList<string> paths)
    {
        if (paths.Count == 0 || !_player.PlayDropped(paths))
            return;
        ShowDroppedFiles();
    }

    private void ShowDroppedFiles()
    {
        LibraryTabs.SelectedIndex = 0;
        if (_player.Session.Playlist.Count > 0)
            _player.Library.ShowPlaylist(_player.Session.Playlist);
        else
            _player.Library.Open(_player.Session.SidBrowserStart);
    }

    // ---- buttons -----------------------------------------------------------

    private void OnTogglePlay(object? sender, RoutedEventArgs e) => _player.TogglePlay();
    private void OnToggleFavourite(object? sender, RoutedEventArgs e) => _player.ToggleFavourite();
    private bool _soloClick;

    // The button has flipped by itself; the session's answer brings new buttons.
    private void OnVoice(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is VoiceButton button)
        {
            if (_soloClick)
                _player.SoloVoice(button.Voice);
            else
                _player.ToggleVoice(button.Voice);
        }
        _soloClick = false;
    }

    private void OnVoicePressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsRightButtonPressed && (sender as Control)?.DataContext is VoiceButton button)
        {
            _player.SoloVoice(button.Voice);
            e.Handled = true;
        }
    }

    private void OnAllVoices(object? sender, RoutedEventArgs e) => _player.AllVoices();
    private void OnStop(object? sender, RoutedEventArgs e) => _player.Stop();
    private void OnNextFile(object? sender, RoutedEventArgs e) => _player.NextFile();
    private void OnPreviousFile(object? sender, RoutedEventArgs e) => _player.PreviousFile();
    private void OnNextSubtune(object? sender, RoutedEventArgs e) => _player.NextSubtune();
    private void OnPreviousSubtune(object? sender, RoutedEventArgs e) => _player.PreviousSubtune();
    private void OnToggleSource(object? sender, RoutedEventArgs e) => _player.ToggleSource();
    private void OnExportWav(object? sender, RoutedEventArgs e) => _player.ExportWav();
    private void OnCancelRender(object? sender, RoutedEventArgs e) => _player.CancelCacheRender();
    private void OnSettingsApply(object? sender, RoutedEventArgs e) => _player.Settings.Apply();
    private void OnToggleCompare(object? sender, RoutedEventArgs e) => _player.ToggleCompare();
    private void OnKeepCompared(object? sender, RoutedEventArgs e) => _player.KeepCompared();
    private void OnEndCompare(object? sender, RoutedEventArgs e) => _player.EndCompare();
    private void OnSettingsCompare(object? sender, RoutedEventArgs e) => _player.Settings.Compare();
    private void OnSettingsRevert(object? sender, RoutedEventArgs e) => _player.Settings.Revert();
    private void OnSettingsDefaults(object? sender, RoutedEventArgs e) => _player.Settings.Defaults();
    private void OnSettingNext(object? sender, RoutedEventArgs e) => ((sender as Control)?.DataContext as SettingRow)?.Next();
    private void OnSettingPrevious(object? sender, RoutedEventArgs e) => ((sender as Control)?.DataContext as SettingRow)?.Previous();

    // ---- closing -----------------------------------------------------------

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);
        if (_player is null || e.Cancel)
            return;

        // A shutdown of the system does not wait for an answer.
        string? failure = SaveBeforeClose();
        if (!_quitConfirmed && e.CloseReason != WindowCloseReason.OSShutdown)
        {
            string? wav = _player.Session.ExportInProgress;
            if (failure is not null || wav is not null)
            {
                e.Cancel = true;
                QuitTitle.Text = failure is null ? "A WAV file is still being written" : "Settings could not be saved";
                QuitFile.Text = failure;
                if (wav is not null)
                    QuitFile.Text = $"Closing SidMe now discards {wav}. {failure}".TrimEnd();
                RetrySave.IsVisible = failure is not null && _player.Session.ConfigWritable;
                QuitAnyway.Content = failure is null ? "Discard it and quit" : "Quit anyway";
                QuitQuestion.IsVisible = true;
                KeepRunning.Focus();
                return;
            }
        }

        _timer.Stop();
    }

    private void OnKeepRunning(object? sender, RoutedEventArgs e) => QuitQuestion.IsVisible = false;
    private void OnRetrySave(object? sender, RoutedEventArgs e) => Close();

    private void OnQuitAnyway(object? sender, RoutedEventArgs e)
    {
        _quitConfirmed = true;
        Close();
    }
}
