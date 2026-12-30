# SidMe

**[Download](https://github.com/mburgst/SidMe/releases/latest)** · [Project page](https://mburgst.github.io/projects/sidme/) · [All projects](https://mburgst.github.io/)

[![CI](https://github.com/mburgst/SidMe/actions/workflows/ci.yml/badge.svg)](https://github.com/mburgst/SidMe/actions/workflows/ci.yml)
[![License: GPL-2.0-or-later](https://img.shields.io/badge/license-GPL--2.0--or--later-blue)](LICENSE)

A Commodore 64 SID player for Windows, Linux and macOS, with a graphical window
or in the terminal. Both are thin front ends to the same core.

![The graphical player](docs/gui.png)

- C64 and SID emulation in C# with [SidPlayFpNet](https://github.com/mburgst/SidPlayFpNet)
  including reSIDfp, SIDLite and the FM OPL expansion
- PSID and RSID up to version 5, several SID chips, FM OPL tunes
- [HVSC](https://www.hvsc.c64.org/): song lengths, STIL texts, and a search over title, author, year, STIL and technical facts (`routine:goattracker size:<4k`); downloaded and kept up to date at the press of a button
- Everything the SID file says, the memory its data occupies, and the music routine it was written with
- A file browser for any folder and one for the HVSC collection, side by side, with title, author, year, length and STIL in the list
- Voices muted or played alone, with one click or key
- Media keys, whichever window has the focus (Windows and Linux)
- Favourites, recently played tunes, and drag and drop
- Auto-advance, folder and HVSC shuffle, seeking, export to WAV
- Every emulation option adjustable: C64 and SID model, filter curves, combined waveforms, DAC, noise
- A/B comparison of two settings at the same position, with their loudness evened out
- A measured data sheet for programmers: raster time, zero page, memory written, SID use, and where the header is wrong

## Quick start

Download the package for your system from the
[releases](https://github.com/mburgst/SidMe/releases), unpack it and start
`SidMe.Gui` (the window) or `SidMe.Tui` (the terminal). Nothing else has to be
installed. The packages are not signed: Windows asks once ("More info", "Run
anyway"), and on macOS the unpacked folder has to be released first:

```bash
xattr -dr com.apple.quarantine SidMe-*-osx-*/
```

Files and folders can be dropped on either player; several become a playlist.

To build it yourself, build the audio device library once, then the players. The
prerequisites are under [Building](#building).

```bash
# Windows (PowerShell)
./scripts/build-native-windows.ps1
# Linux and macOS
./scripts/build-native-unix.sh

# then, everywhere
dotnet run --project src/SidMe.Gui     # the window
dotnet run --project src/SidMe.Tui     # the terminal
```

Both take the same command line and share their settings:

```text
SidMe.Gui | SidMe.Tui  [--no-resume] [--subtune N] [file.sid | folder]
```

## Layout

```text
src/SidMe.Core/                everything but the screen
  App/                           PlayerSession (every command), SessionDriver (status, watch)
  Config/                        settings file, the table of emulation options
  SidEngine.cs                   SidPlayFpNet settings, metadata and rendering
  SidPlayer*.cs                  playback, ring buffer, device callback and A/B
  PcmCache.cs                    background renders, seeking and WAV export
  AudioDevice.cs                 miniaudio device lifetime
  Hvsc/                          collection lookup, song lengths, STIL, search index
  Measure/                       the 6510 and the machine behind the data sheet
src/SidMe.Tui/                 the terminal player: main, config, browser and text screens
src/SidMe.Gui/                 the graphical player, Avalonia
native/sidfpbridge/            miniaudio device library
  include/sidfp_audio.h          the six device functions
third-party/SidPlayFpNet/      local NuGet feed, source archive and licences
third-party/sidid/             signature data for recognising music routines
native/out/<os>/               miniaudio device library copied beside each executable
tests/SidMe.Checks/            console check runner, one class per section
scripts/                       build, packaging and test helpers
```

## Emulation

Both players use [SidPlayFpNet 0.1.0-alpha.10](https://github.com/mburgst/SidPlayFpNet/releases/tag/v0.1.0-alpha.10),
the .NET 10 port of libsidplayfp 3.3.0 and libresidfp 1.3.1. The repository
includes the two verified packages and their corresponding source in
[third-party/SidPlayFpNet](third-party/SidPlayFpNet). The library version
is pinned in `Directory.Build.props`.

Live playback and each background mix have independent engines. Every
render block uses ten calls of 2,000 events with a mixer update after
each call, matching the original player's timing. For a random power-on
delay SidMe draws one value per file and shares it with subsequent renders
and resets. A comparison can request its own fixed delay. The 10 ms fade
between mixes starts at the same interleaved sample in both caches.

### Compared with VICE

Every tunable libresidfp has can be set, for the 6581: filter curve and range,
filter capacitors, combined waveforms, strong pulse+saw, DAC leakage, wave offset,
and for both chips the DC blocker and the noise. Of what VICE offers for its SID,
`SidFilters` is "SID filter", the 8580D model is "DigiBoost on 8580", and the
`SidResid…FilterCurve`, `…FilterRange`, `…CombinedWaveformStrength` and
`…OldCaps` resources have the same names here. VICE's passband, gain and filter
bias belong to the older reSID engine; libresidfp has nothing that corresponds.

## Keys

The window has the same keys as the terminal, listed on its Keys tab. `Q`, `R`
and the digits are the terminal's only.

```text
B/O        browse and load a .sid file; starts on the tune playing, / filters the folder
G          the browser's other view: files or the HVSC collection
F or /     find a tune in HVSC by title, author, year or STIL text
V          make the tune a favourite, or no longer
T          favourites, and the tunes played last
PgDn/PgUp  next / previous .sid file (in the shuffle orders PgUp goes back)
Space      play / pause
S          stop and reset to tune start
N/P        next / previous subtune (a tune with one subtune is left playing)
0-9        pick a subtune by number (up to three digits)
A          auto-advance on / off
Z          play order: folder, loop folder, shuffle folder, shuffle all of HVSC
+/-        volume, saved with the settings a second after the last change
K          write the tune to a WAV
U          voices: mute them or play one alone (in the window: all on again)
M          toggle playback source between live emulation and the PCM cache
←/→        seek 5 s within the PCM cache, rendering it again if it was cancelled
↑/↓        seek 30 s within the PCM cache
X          cancel a pending file selection, end A/B, or cancel a download, WAV or PCM render
I          HVSC info screen (STIL text, song lengths) for the loaded tune
H          pick the HVSC root folder
D          download the HVSC, or update the collection to the current release
C          configuration screen for C64 and SID emulation
E          compare settings A/B, or hear the draft on the Emulation page
Y          keep B during a comparison
W          measured data sheet for the current song
R          re-probe local roms folder
L          message log: everything the status line has shown
F1 or ?    help: every key, and where the settings and WAVs are kept
Q/Esc      quit, with Esc pressed twice (while a WAV export is being written, asks first: Y quits)
```

The player reopens the last tune and subtune at startup, paused, so Space carries
on where you left off; `--no-resume` skips that for one start, and
`"ResumeLastTune": false` in `settings.json` for good. A file on the command line
plays at once and a folder opens in the browser, which also makes both players
work with "Open with" and as a file association.

If the settings file cannot be parsed, including invalid Unicode in a
key or value, SidMe tries to preserve the original bytes as
`settings.json.bad`. If that file already exists or the move fails, the
player uses defaults and leaves the settings untouched for this session.
Keep a copy of both files before repairing the configuration and restarting.

The window and terminal can share the same settings. Each saves only the
values it has changed, keeping the tune and subtune together. If both change
the same value, the last change saved wins. A settings file that becomes
unreadable or invalid while the player is open is left untouched.
Duplicate keys in the settings or in either playback profile are reported
at startup. Resolve the conflicting entries and restart to enable saving.
Selecting a tune again counts as a new choice even if the other player
saved a different one. Reopening at startup leaves the saved selection
alone, even if SidMe has to pick a valid subtune. Pressing Play after
opening or stopping updates the history and resume point. Resuming
after a pause keeps the previous entry.
If a temporary error prevents saving on exit, you can retry, keep the player
open or quit anyway. A session that started with protected settings cannot
write them. Restart the player after repairing the file.
The last profile selected for B is saved as a whole. Applying unchanged
settings keeps the playback position, comparison and any running WAV export.
SIDLite ignores ReSIDfp-only options in a comparison. Edits to those
options are saved for the next switch to ReSIDfp, even when keeping B during
a SIDLite comparison. A third SID address that duplicates the tune's own
second SID can be saved for later tunes without interrupting playback.

The browser has two views, and each remembers its folder: Files shows any folder
of the computer, HVSC the collection from its root down. `G` changes over. Both
list a tune's title, author and year. In a folder inside the collection the
song length and a mark for a STIL entry come with them, in either view.
Going up lands on the folder just left, and the tune playing is marked.
In a playlist each file gets the length and STIL information from its own
folder. The player remembers the byte ranges for each folder in the length
database, so browsing another folder only reads the relevant entries.
When a second collection lacks its own database, a matching file hash
is required before borrowing metadata from another collection. The
search can retry a database that was temporarily locked. Its first load
after upgrading checks old index entries for misread text and unsupported
file versions.

In the terminal's browser Enter plays a tune and closes the browser, Space plays
it and stays, and `V` marks it as a favourite. `/` filters the folder by file
name, title, author or year.

In the window a double click or Enter plays. `J`, or a click on the file name
under the title, goes to the tune playing. Ctrl+F filters the folder and Escape
clears the filter. The path above the list can be typed. A right click on a tune
offers favourites, its place in the browser, the system's file manager and its
path. A click on the song number lists all songs with their lengths. The window
keeps its size and the width of the list.
For PSID v5 the list also shows embedded times for songs you have yet to
select. A known HVSC time takes precedence. The data sheet and song lookup
use the SID data loaded by the player. If you edit a tune on disk, open it
again to hear and inspect the new version. If your settings add SID chips,
the details show the installed addresses alongside those in the file.
Each SID address is used only once.
For effects shorter than a second the clock shows milliseconds. The seek
and render bars span the actual length of the effect.

`U` in the terminal, or the buttons 1, 2, 3 and Digi under the transport in the
window, mute a voice; Digi is the samples played through the volume register.
Shift-click or a right click, `S` in the terminal, plays one voice alone. A voice
falls silent with its next note. The live engine then aims for half a second
of buffered audio at 48 kHz stereo, increasing the reserve if necessary.
If the live buffer runs low, background rendering yields in short intervals
and returns to normal speed after the buffer has recovered.
The previous mix plays until the new one catches up. You can still seek within
the previous range after several changes. Playback may wait at the requested
position while the new mix renders. The next tune starts with all voices.
If you remove a SID whose voice was playing solo, the remaining SID voices
become audible again. In this case the A/B preview plays at its own level
because the two sides no longer use the same voices.
A WAV written with voices muted says so in its name.
Voice controls cover up to 15 SIDs in v5 files. A long list of voices in
a WAV name is abbreviated to the chip count and a hexadecimal mute mask.
If you cancel a mix change before the new mix reaches the cursor, playback
pauses there. Press Space to finish rendering up to that position and resume.

The media keys pause, stop and step through the files, also while another window
has the focus, and the system's media panel shows title and author. On Windows
that is the system's media controls, on Linux MPRIS on the session bus. macOS has
neither here. Pausing just as a tune ends also cancels the pending
automatic advance.

`D`, or Update in the window's HVSC view, asks the HVSC's own site for the current
release and downloads it, about 80 MB; SidMe uses the network at no other time.
Without a collection it asks for a folder and puts `C64Music` there, about 500 MB.
Before updating an existing collection, SidMe checks the announced release
number and matches every SID path and checksum in the archive against the new
Songlengths.md5. A mismatch stops the update before any collection files change.
Use the collection's actual location for updates. Linked targets are refused.
Unpacking needs about 450 MB of memory and a similar amount of temporary disk
space in addition to the download and the installed collection.

An update replaces files that differ from the new release, including local edits
of the same size. Keep your own versions under separate names. Files you added
and tunes you changed that the HVSC has dropped stay. Only unmodified tunes
listed in the previous release and absent from the new one are removed.
The installer checks the song timings before it starts replacing files.
The release marker is written last. If applying an update is interrupted, run it
again to finish. The graphical player's Cancel buttons each stop their own task.

The search takes any words in any order: `hubbard 1985-1986`, `turrican 2` (which
also finds "Turrican II"), `stil:jarre`. `title:`, `author:` and `stil:` look in
that field alone, `year:1987` and a range at the year; words with one typing error
are found when nothing else matches. The first search of a collection reads
every tune in the background, which can take some minutes. Until then file and
folder names are searched. After a download there is nothing left to read.
The first search after upgrading to 1.5.9 checks older indexes against
the song length catalogue and can take as long as a new scan. SidMe
remembers the catalogue fingerprint and avoids rewriting an unchanged index.
The search reports unavailable files. For up to 32 missing or unreadable
files it retries when you reopen the search, at most once every 30 seconds.
To retry a larger set or rescan local edits, choose the current collection folder
again with `H` or the folder picker. The next search rebuilds its index.
Switching or clearing the collection releases the previous search. A download
that finishes later leaves your newer choice in place. If the new collection
changes the song length, both A and B update after any WAV export finishes.
If playback reaches the old end first, it continues into the longer version
unless you pause, stop or select a different tune. A shorter version can
reuse the beginning of a finished PCM cache. The search checks that STIL
comments belong to the same catalogue as the song lengths.
Opening the search checks for replaced catalogues and STIL files.
If you edited a file without changing its size or timestamp, choose
the same collection again with `H` for a full refresh.

Technical words ask about the file, alone or beside others:

| Word | Finds |
| --- | --- |
| `routine:goattracker`, `routine:none` | the play routine, by name or author as the tune's details show it |
| `size:<4k`, `size:2k-4k` | bytes in memory |
| `load:$1000`, `load:$8000-$9fff`, `init:`, `play:` | effective addresses. BASIC RSIDs retain `init:0`. Use `play:0` for tunes without a separate play routine |
| `free:$c000-$cfff` | driver RAM the header promises to leave free, within `$0400–$9FFF` or `$C000–$CFFF` |
| `chip:6581`, `chip:8580`, `chip:both` | the SID model asked for |
| `clock:pal`, `clock:ntsc`, `clock:both` | the video standard asked for |
| `sids:2`, `songs:>9` | how many SID chips, how many songs |
| `format:psid`, `format:rsid`, `format:basic` | the kind of file |
| `speed:vbi`, `speed:cia` | what calls the play routine |

Numbers are decimal, `$` or `0x` for hexadecimal, `k` for 1,024 bytes, and take
`<`, `<=`, `>`, `>=` or a range.

`E` (Compare A/B in the window) plays the tune with other emulation settings, B,
beside your own, A, and changes over between them at the same position. The first
time B is the other SID chip; after that it is what was compared last. `E` or
Compare on the settings page hears the settings being edited there as B. The
louder of the two is turned down to the other, so that the ear judges the sound
and not the volume, and the status names the difference. `Y` keeps B, `X` ends the
comparison. B has to be rendered up to the position first, which takes a moment
late in a song. On a busy machine, press Space to let a pending comparison
catch up at a fixed position, then Space again to resume. If a switch
happens before the first loudness reading, the
volume is matched once both sides have enough signal. Stop rewinds to A and
cancels a pending switch, including a request to replace B. You can still
select B again.

`W` shows the data sheet of the song. It comes from running its code on a small
6510 of SidMe's own, without sound, for the length of the song, or about a minute
of a tune that never rests: average and worst raster time, calls per second, zero
page, memory written outside its own data, stack, the voices, waveforms and
filters used, and what contradicts the header. Bad lines and sprites are not
counted, and a small stand-in takes the KERNAL's place. BASIC tunes are not
measured. The sheet counts writes during initialisation separately from the
running rate. It lists programmed waveforms even when the gate is off.

The browser, the search, the configuration screen and the text screens leave the
player running: a song that reaches its length moves on while one of them is open,
the bottom row shows what is playing, and what happened meanwhile is in the status
when it closes.

The Time row shows the song's length after the clock when there is one: HVSC's,
or the one a PSID v5 file carries itself. With auto-advance on, which is the
default, a song that reaches that length moves on to the next subtune, round
past the last one to those before the song the file started on (its default,
or the one picked with N or P), then to the next file in its folder that loads,
and playback stops after the last one.
Songs without a known length play until they are stopped, and the State row
says so. A WAV export still being written when its song ends is finished before
moving on. `A` turns it off, and the choice is saved.

`Z` changes what comes after the last subtune, for auto-advance and `PgDn` alike:
the next file in the folder (stopping after the last), the folder in a loop, the
folder shuffled (every tune once before any repeats), or all of HVSC shuffled. In
the shuffle orders `PgUp` goes back through the tunes heard, skipping missing
or unreadable files. A tune you select manually counts towards the current
folder or playlist round.
Choosing another favourite in the same list keeps the current shuffle round.
If all other playable tunes in a small HVSC are in the recent history,
shuffle can play the least recently heard one again. Removing the collection
while shuffling HVSC switches to folder order.
A failed manual selection leaves the current playlist and navigation intact.
Both players skip missing files in a multi-file drop. A pending drop
survives a change of playback order or collection folder.
When a drop, shuffle (including `PgUp`) or automatic advance encounters many damaged files,
the player checks up to 20 candidates per pass and continues where it left
off. Press `X` to cancel the selection. Picking a title in a filtered playlist
restores the whole playlist in its original order. Unfinished subtune
numbers and slider gestures expire when the song changes.
The window and terminal pick up favourites saved by the other player.
Add and Remove in the context menu keep their meaning if another player
changes the favourite while the menu is open.
While a selection is pending, Stop cancels it. Shuffle checks a sparse
collection in batches so missing files do not exhaust a single draw.
Before reusing favourites or skipping a repeat entry in the history,
SidMe checks that the saved file still matches the copy in memory.

Messages appear on the status line above the key hints. A window of 21 rows or
more gives the status two lines, so a long message wraps instead of being cut off.

`M` switches to the PCM cache at the very sample being played: the device
callback makes the switch between two blocks, and the cache holds the same
samples as the live stream, so nothing repeats or drops. Going back to live
emulation resumes where the live engine was when the cache took over. The
player fills the live buffer before switching back. The status line names
the position because the emulator cannot seek.
If you start in PCM mode with an empty live buffer, the player prepares
a short live reserve in the background without advancing the live clock.
If live playback has passed the end of the cache, a backward jump that
would still land beyond it leaves live playback running.

The PCM cache grows in blocks of up to 128 KiB as rendering progresses.
After cancelling an unfinished render, seek beyond its current end or request
a WAV to resume rendering. The samples already available and the PCM playback
position are kept. At the end of the available part, Space replays that
part from the start. If you cancel A while listening to B, switching back or
ending the comparison waits for A to reach the same position. Choosing a new
draft for B also waits for A before replacing the mix you are hearing.
When both mixes have finished at the same position, you can end the
comparison there and press Space to play A again.
Switching back to live with `M` cancels any pending A/B handover.
You can still use `E` to return to the comparison. Requesting the same
PCM render again leaves any attached WAV export running. A second request
for a different WAV destination on that same job is rejected while the
original file is being written. If writing fails, the finished PCM cache
remains playable and its status also shows the WAV failure.

WAV exports use the song length down to milliseconds, with whole sample
frames and a maximum of one hour. The filename keeps up to 64 UTF-16 units
of the tune name, shortened further if needed to fit the voice and song
suffixes within 255 UTF-8 bytes.

## ROMs

Put the C64 ROMs into `roms/` in the project folder. The build copies them beside
every executable, and the `roms` folder beside the executable is the only place
the player looks. The folder is not under version control.
The terminal command `R` compares the files with the ROMs used at startup.
If they have changed, restart the player to use the new contents.

Recommended VICE filenames:

```text
kernal-901227-03.bin
basic-901226-01.bin
chargen-901225-01.bin
```

The code also accepts common `kernal`, `basic`, `chargen`, `.bin`, and `.rom` variants, but it does not probe VICE/MSYS2/system paths anymore.

Without ROMs SidPlayFpNet plays PSID tunes on its built-in KERNAL replacement.
Tunes that are C64 BASIC programs need the real KERNAL and
BASIC ROMs: without them the load is refused with a message naming the two
files, and whatever was playing carries on.

A PSID v5 tune that asks for an FM OPL chip (an SFX Sound Expander) is played with
the FM emulator in SidPlayFpNet.

Do not redistribute Commodore ROMs unless you have the rights to do so.

## Building

Use the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0).
The SID engine, file reader, HVSC installer, PCM cache and WAV export run
in managed code. A Core build requires only `dotnet build src/SidMe.Core`
and a NuGet restore. The two SID packages restore from this checkout.

For sound output, rebuild the miniaudio device library once using the
[quick start commands](#quick-start). The old player bridge from 1.5.9 is
incompatible with this version. Device builds need Git, CMake 3.24 or newer and
a C/C++ compiler. On Windows the PowerShell script uses the Visual Studio
C++ build tools and the Windows SDK. MSYS2 is optional. Linux and macOS
use Ninja.

```bash
# Optional Windows alternative in MSYS2 UCRT64
pacman -S --needed git mingw-w64-ucrt-x86_64-{gcc,cmake,ninja}
./scripts/build-native-msys2.sh

# Debian / Ubuntu
sudo apt install build-essential cmake git ninja-build

# macOS with Xcode command line tools
brew install cmake ninja
```

Then run `dotnet build SidMe.slnx -c Release`. Windows users can also run
`scripts/build-dotnet.ps1` and `scripts/run.ps1 [-Gui]`.


`dotnet publish` compiles both players to machine code (Native AOT), which makes
them start two to three times faster than on the .NET runtime and leaves nothing
to install. That needs the platform's linker: the C++ workload of Visual Studio or
its Build Tools on Windows, `clang` on Linux, Xcode's command line tools on macOS.
Building and running from source does not.

### Packages

```powershell
./scripts/build-release.ps1 [-Archive 7z] [-IncludeRoms]
```

```bash
./scripts/build-release-unix.sh [--zip] [--include-roms]
```

A package holds both players and lands in `artifacts/release/`. It
needs nothing installed. Each is built
on its own system: the bridge links against the local audio stack and the
executable bit has to survive. The scripts refuse a bridge older than its sources,
run the checks against the native files they package, and let the finished player
play a tune. The workflow "Packages"
builds them all on GitHub, and publishes them as a release for a tag `v*`.

## Checks

The independent SID checks run without the device library. Their synthetic
programs exercise the original render timings and compare PCM with reference
values from the C++ version. Restart tests reset both engines after the
same number of emulation blocks. The amount already rendered ahead of
playback can change the SID state at reset. For independent runs use
the same fixed power-on delay. Run the full suite after building the device library.

```bash
dotnet run --project tests/SidMe.Checks -c Release -- --only SidPlayFpNet --synthetic-tune --no-roms
```

For the full suite use the following command.

```bash
dotnet run --project tests/SidMe.Checks
```

The full suite picks up the audio device library and ROMs from the
app's build output and finds a tune under the HVSC root, or takes one as its first
argument. Without ROMs SidPlayFpNet plays PSID tunes on
its built-in KERNAL replacement, and without a tune a synthetic PSID is written, a
held triangle note, so the suite also runs on a bare CI runner. One check renders
it on both engines and requires real signal, so an engine that outputs only
silence cannot pass. Only the checks that need the
real HVSC, or a real-time audio device (skipped when `CI=true`), are skipped, and
each one says why.

```text
--only <text>       run only the sections whose title contains <text>
--no-roms           pretend there are no ROMs (what CI sees)
--synthetic-tune    use the synthetic PSID even when a real tune exists
--no-realtime       skip the wall-clock timing checks
```

It exits 0 when nothing failed, 1 on a failure, 2 when the device library cannot be
loaded at all, and 3 when the command line is not understood. Every check prints
how long it took. The checks drive the same
session code as the TUI, which saves `settings.json`, so the runner redirects that
to a temporary folder (`SIDFP_CONFIG_DIR`) and its last check proves the real file
was not touched. The graphical player's window is driven on Avalonia's headless
platform, so it needs no display.

A GitHub Actions workflow builds everything on Linux, Windows and macOS, with
compiler warnings as errors and the export table checked against
`sidfp_audio.h`, and then runs the checks. Set `SIDME_NULL_AUDIO=1` for a silent test device.

The terminal screen is checked with `scripts/tui-drive.sh`, which runs the real app
in a tmux pty at a chosen size, sends keys to it, and prints what it actually
painted. That is how the layout is verified at awkward sizes without a human
watching. It runs against a copy of your `settings.json` in a temporary folder,
never the file itself:

```bash
./scripts/tui-drive.sh 80 25 C Down Down
```

## NuGet

The core uses SidPlayFpNet, SharpCompress for 7z files and `Tmds.DBus.Protocol` for Linux media keys. The terminal player
adds no other packages. The graphical player uses Avalonia 12 (`Avalonia`,
`Avalonia.Desktop`, `Avalonia.Themes.Fluent`, `Avalonia.Fonts.Inter`), and the
checks `Avalonia.Headless`.

## Notes

- The miniaudio callback asks the managed transport for interleaved 16-bit samples. Its live source is a single-producer ring buffer. The render thread yields once enough samples are in reserve. The clock follows samples consumed by the device. Cache playback uses the current cache cursor.
- If no audio device can be opened, miniaudio's null backend plays silently in real time, and the Audio row says so; otherwise it names the backend in use (WASAPI, PulseAudio, ALSA, ...). Every start of playback tries the real backends again, and a device that fails to start, for example after the Windows Audio service or the PulseAudio or PipeWire server restarted, is reopened and started once more.
- When live emulation fails, for example on a tune that runs into an illegal opcode, the audio already rendered plays out first, and the status line then says what failed instead of showing a silent pause.
- Files rejected during parsing or the initial ROM and song checks leave the current tune and its PCM cache playing.
- The main TUI uses fixed-position drawing to avoid scroll/flicker. Each row is written in one pass, padded to the window width rather than blanked first, and a row whose text and colours have not changed is not written again, so a key that changes the volume rewrites one row instead of the whole screen.
- A tune starts playing before its HVSC song length and STIL text are looked up. Both database indexes are built in the background at startup and when the HVSC root changes, so the first load from a collection does not wait for them either.
- The configuration screen and the Emulation tab share all 23 SID and C64 playback settings.
- Loading a tune prerenders it into memory so `M` and `←/→` work immediately. `K` additionally writes a WAV and tells you where; nothing is written to disk otherwise. WAVs go to `SidMe/WAV` in the local application-data folder, named `<tune>_song<n>_<first 8 MD5 digits>.wav`. When the prerender is already complete, `K` writes it out as it is, without rendering again or interrupting cache playback; while it is still running, `K` has that render write the WAV when it finishes instead of starting over. A WAV is written beside its final name and only replaces an existing file once it is complete, and an export that is cancelled or cannot be written loses only the file: the rendered cache stays complete. Long file names are cut to 64 characters in the WAV name. Loading another tune, changing subtune or applying settings cancels an export in progress, and the status line says so.
- The player measures how fast the output device takes audio, and reopens one that takes less than a quarter of what the time calls for over 1.5 s. Core Audio on Apple silicon virtual machines sometimes plays in slow motion, at about 2 % speed, without reporting an error; playback goes on at the same sample. The debug line then shows how often the device was reopened.
- miniaudio is pinned to tag `0.11.26`. A branch ref made every CMake configure hit the network and fail when offline.
- SidMe filters control characters in header text and refuses SID files larger than 1 MiB before reading them.
- SidMe accepts ROMs of exactly 8,192 bytes for KERNAL and BASIC and 4,096 bytes for the character generator.
- HVSC documents use ISO-8859-1. PSID headers use UTF-8 when valid, with a Latin-1 fallback.
- The second and third SID address options apply only to tunes that do not declare their own bases. A tune that declares one always wins.
- Release packages leave the ROMs out. Include them only if you have the right to redistribute them.
- The bridge builds with `-Wall -Wextra` and is warning-clean. miniaudio is compiled with its decoders, encoders, resource manager, node graph and engine excluded, since the bridge only opens a playback device.
- Pressing `R` re-probes the ROM folder for display only. The emulator receives its ROMs once, when the player is created, so a changed set needs a restart.

## License

SidMe is free software under the GNU General Public License, version 2 or (at
your option) any later version. See [LICENSE](LICENSE) and [SidPlayFpNet credits](third-party/SidPlayFpNet/NOTICE.md).
SidPlayFpNet uses the same licence. Miniaudio is public domain or MIT-0.
[SharpCompress](third-party/SharpCompress.txt), Avalonia and Tmds.DBus.Protocol
use the MIT licence. The names of the
music routines come from the signature list of
[SIDId](https://github.com/cadaver/sidid) by Cadaver and its contributors,
used as data under its [licence](third-party/sidid/readme.txt). The Commodore ROMs are not part of this repository or its
packages.

## Related projects

- [SidMixMe](https://github.com/mburgst/SidMixMe) — Mix C64 music, voice by voice.
- [SidPlayFpNet](https://github.com/mburgst/SidPlayFpNet) — Emulate the SID in C#.
