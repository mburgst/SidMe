# SidFpNet10Player

A .NET 10 console/TUI SID player prototype using:

- C#/.NET 10 for the UI and app control
- a native C ABI bridge for interop
- libsidplayfp for SID/RSID loading and C64 playback
- libresidfp through `ReSIDfpBuilder` for high-quality SID emulation
- optional SIDLite/cRSID backend from libsidplayfp
- miniaudio for cross-platform audio output

The C# side never talks to C++ classes directly. It calls `sidfpbridge` through P/Invoke.

## Layout

```text
src/SidFpNet10Player/          .NET 10 TUI app
  App/                           PlayerSession (every command, no console), the main loop
  Tui/                           main, config, file-browser and text screens
  Interop/                       LibraryImport stubs, SafeHandle, struct mirrors
  Hvsc/                          collection lookup, song lengths, STIL, database index
native/sidfpbridge/            C++ bridge using libsidplayfp + miniaudio
  include/sidfp_bridge.h         the C ABI, the only thing the app sees
  src/exports.cpp                the extern "C" shims and the ABI asserts
  src/sid_player.cpp             live engine, render thread, device callback
  src/pcm_cache.cpp              prerendered PCM cache and its worker
  src/engine_setup.cpp           settings, builders, SidConfig, chunk rendering
  src/audio_output.cpp           the miniaudio device; miniaudio_impl.c compiles miniaudio
tests/SidFpNet10Player.Checks/ console check runner, one class per section
scripts/                       Windows/MSYS2 + Unix helper scripts
```

## Library versions

The two native libraries are pinned, and they have to move together:

```text
libresidfp    main    c179138  "Lower the default noise level"     (2026-10-13), 1.3.0a
libsidplayfp  master  6d1da4d  "Run workflows on stable branches"  (2026-10-21), 3.2.0a
miniaudio     0.11.26
```

Both libraries are pinned to commits because the newest reSIDfp has no release
yet. libresidfp `main`, the 1.3 line, has the adjusted 6581 combined waveforms,
330pF "Galway" caps for the 6581 and a background noise level in place of the
dithering, and VICE has bundled it since 2026-09. It replaced
`enableOld6581caps(bool)` with `set6581caps(CapsType)`, which no libsidplayfp
release calls yet, so libsidplayfp comes from `master`, the 3.2 line, too. Its
tip is not used: "Prepare for release" (6236cd9f) committed `configure.ac` with
merge-conflict markers, so it calls itself 3.1.2 despite the 3.2 API, and the
bridge would compile the new settings out. The two commits after it touch only
the authors file and the USBSID-Pico driver. Move both pins to tags once
libresidfp 1.3 and libsidplayfp 3.2 are released; the newest releases today are
libresidfp v1.2.3 and libsidplayfp v3.1.2.

The noise replaces dithering that was shared by every engine in the process
and shifted two renders of a tune against each other by up to a frame. With
1.3, two engines with the same power-on delay render the same samples. The
bridge draws one random delay per load for the live engine and every cache
render, so the PCM cache holds exactly what live playback plays. It also
configures each engine before loading the tune: libsidplayfp's `Player::config`
powers a loaded tune up before it stores the configuration it was given, so an
explicit power-on delay took effect one load late and a cache render, always a
fresh engine, started from a random delay whatever was set.

libsidplayfp only forwards the ReSIDfp tunables a libresidfp actually has, and
that is decided when libsidplayfp itself is built. 3.1 added DAC leakage, 6581
wave offset and DC-blocker resistance, which need libresidfp 1.2; 3.2 added the
330pF caps and the noise level, which need libresidfp 1.3. Against an older
libresidfp they link fine and silently do nothing. That is why libresidfp is
always built and installed first, and why the bootstrap scripts check both
versions before they build anything. The pins, that check and the build steps
live once, in `scripts/lib/sidfp-deps.sh`, which both bootstrap scripts source;
it also stops on a `configure.ac` with merge-conflict markers.

The bridge needs at least libsidplayfp 3.2 and libresidfp 1.3: CMake refuses
older ones, as does the bridge's own source. It used to carry a fallback for
the 3.1 releases that nothing built or checked, while this project follows the
newest of both. The noise level runs from 1 to 8 (5 by default): libresidfp's
0, no noise, shifts by `level - 1` in `Noise::setLevel`, which is undefined for
0, so it is not offered.

## Runtime controls

```text
B/O        browse and load a .sid file; starts on the tune playing, / filters the folder
F or /     find a tune in HVSC by name, any words in any order
PgDn/PgUp  next / previous .sid file (in the shuffle orders PgUp goes back)
Space      play / pause
S          stop and reset to tune start
N/P        next / previous subtune (a tune with one subtune is left playing)
0-9        pick a subtune by number; two digits from subtune 10 on
A          auto-advance on / off
Z          play order: folder, loop folder, shuffle folder, shuffle all of HVSC
+/-        volume, saved with the settings a second after the last change
K          write the tune to a WAV
M          toggle playback source between live emulation and the PCM cache
←/→        seek 5 s within the PCM cache, rendering it again if it was cancelled
↑/↓        seek 30 s within the PCM cache
X          cancel a running cache render or WAV export
I          HVSC info screen (STIL text, song lengths) for the loaded tune
H          pick the HVSC root folder
C          configuration screen for libsidplayfp/libresidfp options
R          re-probe local roms folder
L          message log: everything the status line has shown
F1 or ?    help: every key, and where the settings and WAVs are kept
Q/Esc      quit (while a WAV export is being written, asks first: Y quits)
```

The player reopens the last tune and subtune at startup, paused, so Space carries
on where you left off; `--no-resume` skips that for one start, and
`"ResumeLastTune": false` in `settings.json` for good. On the command line,

```text
SidFpNet10Player [--no-resume] [--subtune N] [file.sid | folder]
```

plays a tune at once (from subtune N) or opens the browser in a folder, which also
makes it work with "Open with" and as a file association.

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
the shuffle orders `PgUp` goes back through the tunes heard.

Messages appear on the status line above the key hints. A window of 21 rows or
more gives the status two lines, so a long message wraps instead of being cut off.

`M` switches to the PCM cache at the very sample being played: the device
callback makes the switch between two blocks, and the cache holds the same
samples as the live stream, so nothing repeats or drops. Going back to live
emulation resumes where the live engine was when the cache took over, because the
emulator cannot seek; the status line says where that is.

## ROMs

ROM lookup is deliberately restricted to the app-local `roms` folder beside the executable:

```text
bin/Debug/net10.0/roms/
```

For development, place the ROMs in the project source folder:

```text
src/SidFpNet10Player/roms/
```

The `.csproj` copies them to the output folder on build.

Recommended VICE filenames:

```text
kernal-901227-03.bin
basic-901226-01.bin
chargen-901225-01.bin
```

The code also accepts common `kernal`, `basic`, `chargen`, `.bin`, and `.rom` variants, but it does not probe VICE/MSYS2/system paths anymore.

Without ROMs libsidplayfp plays PSID tunes on its built-in KERNAL replacement.
Tunes that are C64 BASIC programs, about 400 in HVSC, need the real KERNAL and
BASIC ROMs: without them the load is refused with a message naming the two
files, and whatever was playing carries on.

A PSID v5 tune that asks for an FM OPL chip (an SFX Sound Expander) is refused
with a message saying so, before it touches the tune that is playing:
libsidplayfp does not emulate the chip.

Do not redistribute Commodore ROMs unless you have the rights to do so.

## Windows build prerequisites

Recommended: MSYS2 UCRT64 for the native part and normal .NET SDK for the C# part.

You need:

```text
.NET 10 SDK
MSYS2 UCRT64
cmake
ninja
gcc/g++
pkg-config/pkgconf
autoconf/automake/libtool/make/git
xa or xa65 for libsidplayfp's generated 6502 code
```

## Windows: build libsidplayfp/libresidfp

From an MSYS2 UCRT64 shell:

```bash
./scripts/bootstrap-libsidplayfp-msys2.sh
```

This checks out the pinned commits and installs `libresidfp` and `libsidplayfp`
into `/ucrt64`. It reuses existing checkouts under your MSYS2 home if they are
there, and clones them if they are not. `make distclean` runs before switching
refs, because `autoreconf` on a tree still carrying generated files from a
previous ref fails in confusing ways.

To try other commits (the bridge needs libsidplayfp 3.2 and libresidfp 1.3 or
newer):

```bash
LIBRESIDFP_REF=<commit> LIBSIDPLAYFP_REF=<commit> ./scripts/bootstrap-libsidplayfp-msys2.sh
```

## Windows: build native bridge

From an MSYS2 UCRT64 shell:

```bash
./scripts/build-native-msys2.sh
```

The script copies `sidfpbridge.dll` and common MinGW/libsidplayfp runtime DLLs to:

```text
src/SidFpNet10Player/bin/Debug/net10.0/native
```

## Windows: build and run C# app

From PowerShell:

```powershell
Set-ExecutionPolicy -Scope Process -ExecutionPolicy Bypass
./scripts/build-dotnet.ps1
./scripts/run.ps1
```

Or directly:

```powershell
dotnet run --project src/SidFpNet10Player/SidFpNet10Player.csproj
```

## Linux/macOS build

Yes, the project can be built on Linux and macOS. The managed part is normal .NET. The native bridge must be built on the target platform because it links to the platform's audio stack and native libsidplayfp/libresidfp libraries.

This is tested under WSL. From an Ubuntu shell, with the project on the Windows
drive, the same three scripts work unchanged:

```bash
cd /mnt/c/Projects/SidFpNet10Player
./scripts/bootstrap-libsidplayfp-unix.sh
./scripts/build-native-unix.sh
dotnet run --project tests/SidFpNet10Player.Checks -- /mnt/c/C64/C64Music/<some>.sid
```

You need `build-essential cmake git autoconf automake libtool pkg-config xa65 ninja-build`
and a .NET 10 SDK.
The `xa65` package is what provides `/usr/bin/xa`.

A practical local source-build flow is:

```bash
./scripts/bootstrap-libsidplayfp-unix.sh
./scripts/build-native-unix.sh
dotnet build src/SidFpNet10Player/SidFpNet10Player.csproj
dotnet run --project src/SidFpNet10Player/SidFpNet10Player.csproj
```

The Unix bootstrap pins the same two commits and takes the same
`LIBRESIDFP_REF` / `LIBSIDPLAYFP_REF` overrides as the MSYS2 one.

Default Unix prefix:

```text
$HOME/.local/sidfp
```

You can override it:

```bash
export SIDFP_PREFIX=/opt/sidfp
./scripts/bootstrap-libsidplayfp-unix.sh
./scripts/build-native-unix.sh
```

For local development, if the dynamic loader cannot find copied dependencies, run with:

```bash
LD_LIBRARY_PATH="src/SidFpNet10Player/bin/Debug/net10.0/native:${LD_LIBRARY_PATH:-}" \
  dotnet run --project src/SidFpNet10Player/SidFpNet10Player.csproj
```

On macOS use `DYLD_LIBRARY_PATH` similarly if needed. A polished macOS app bundle would additionally need install-name/RPATH cleanup for copied `.dylib` dependencies.

### Why a copied package still finds its libraries

libtool bakes the absolute install prefix into `libsidplayfp`, and mangles any
`$ORIGIN` rpath passed through `configure`. Worse, `DT_RUNPATH` is not inherited
by a dependency's own dependencies, so even with `$ORIGIN` on the bridge,
`libsidplayfp` could not find `libresidfp` once the build prefix was gone.

The managed library resolver therefore loads `libresidfp` and then `libsidplayfp`
out of the package's own `native/` folder before it loads the bridge. The platform
loader matches a pending dependency against what is already mapped, by soname on
Linux and by install name on macOS, so the sibling copies satisfy the bridge
whatever paths were recorded at link time. No `patchelf` or `install_name_tool`
step is needed.

Verified on Ubuntu 26.04 under WSL. With the build prefix renamed away, `ldd` on
the shipped bridge still reports `libresidfp.so.0 => not found`, and the app loads
it anyway and passes the full check suite. The macOS equivalent is untested;
running the check suite on a Mac would confirm it.

### Building a Linux or macOS package

```bash
./scripts/build-release-unix.sh [--self-contained] [--include-roms] [--zip]
```

Packaging for these platforms has to happen on them: the libraries are a mix of
real files and version symlinks, the executable bit has to survive, and the bridge
links against the local audio stack. `build-release.ps1` covers Windows only and
refuses other runtimes with a pointer here. Both scripts refuse to package a bridge
older than its sources, and both run the check suite against the exact payload
before creating the archive.

Cross-compiling the whole app from Windows to Linux/macOS is not recommended for this project because the native bridge depends on each OS's compiler, dynamic loader, and audio backend. Use a Linux/macOS machine or CI runner for those builds.

## Checks

The managed and native sides share a settings struct passed by raw pointer, so a
one-sided rebuild used to corrupt memory silently. That contract, plus the pieces
that fail quietly rather than loudly, is covered by a console check runner:

```bash
dotnet run --project tests/SidFpNet10Player.Checks
```

Run it after building the native bridge. It picks up the bridge and ROMs from the
app's build output and finds a tune under the HVSC root, or takes one as its first
argument. Nothing else is required: without ROMs libsidplayfp plays PSID tunes on
its built-in KERNAL replacement, and without a tune a synthetic PSID is written, a
held triangle note, so the suite also runs on a bare CI runner. One check renders
it on both engines and requires real signal, so a bridge that outputs only
silence cannot pass. Only the checks that need the
real HVSC, or a real-time audio device (skipped when `CI=true`), are skipped, and
each one says why.

```text
--only <text>       run only the sections whose title contains <text>
--no-roms           pretend there are no ROMs (what CI sees)
--synthetic-tune    use the synthetic PSID even when a real tune exists
--no-realtime       skip the wall-clock timing checks
```

It exits 0 when nothing failed, 1 on a failure, 2 when the bridge cannot be
loaded at all, and 3 when the command line is not understood. Every check prints
how long it took. The checks drive the same
session code as the TUI, which saves `settings.json`, so the runner redirects that
to a temporary folder (`SIDFP_CONFIG_DIR`) and its last check proves the real file
was not touched. It uses no test framework, keeping the zero-dependency property
of the app itself.

`build-release.ps1` runs the same checks against the payload it is about to
package, and refuses to package if the native bridge is older than its sources.
A GitHub Actions workflow runs the Linux build, with compiler warnings as errors
and the export table checked against `sidfp_bridge.h`, and then the checks, on
pushes to main or master, on pull requests, and when started by hand. The job
is limited to 30 minutes and the checks to 15, so a hang fails the run instead
of holding a runner for GitHub's six-hour default.

The screen itself is checked with `scripts/tui-drive.sh`, which runs the real app
in a tmux pty at a chosen size, sends keys to it, and prints what it actually
painted. That is how the layout is verified at awkward sizes without a human
watching. It runs against a copy of your `settings.json` in a temporary folder,
never the file itself:

```bash
./scripts/tui-drive.sh 80 25 C Down Down
```

## NuGet

There are none. The managed project has no `PackageReference` and restores an
empty dependency graph; everything it needs is in the base class library. The
only managed version to keep current is the .NET SDK itself.

## Notes

- The realtime audio callback stays native. In live mode it does no locking, allocation or emulation: a render thread fills a lock-free ring buffer and the callback only copies out of it, so a UI frame can never stall the audio device. In PCM-cache mode it copies from the prerendered buffer under the cache's mutex, which the UI and the render worker only ever hold briefly. Underruns are counted in live mode and shown on the debug line. Once the device has about half a second in hand, the render thread pauses between chunks, so the debug line, which shares its lock, keeps updating while it refills the buffer after a load. The clock never takes the render thread's lock: in live mode it reads, with no lock at all, the count of samples the device has taken from the ring, and in cache mode it reads the cache's cursor under the cache's mutex, one of those brief holds.
- If no audio device can be opened, miniaudio's null backend plays silently in real time, and the Audio row says so; otherwise it names the backend in use (WASAPI, PulseAudio, ALSA, ...). Every start of playback tries the real backends again, and a device that fails to start, for example after the Windows Audio service or the PulseAudio or PipeWire server restarted, is reopened and started once more.
- When live emulation fails, for example on a tune that runs into an illegal opcode, the audio already rendered plays out first, and the status line then says what failed instead of showing a silent pause.
- Loading a file libsidplayfp cannot read leaves the tune that is playing loaded and playing, with its PCM cache. Only a file that parses but then fails to start in the engine unloads it.
- The main TUI uses fixed-position drawing to avoid scroll/flicker. Each row is written in one pass, padded to the window width rather than blanked first, and a row whose text and colours have not changed is not written again, so a key that changes the volume rewrites one row instead of the whole screen.
- A tune starts playing before its HVSC song length and STIL text are looked up. Both database indexes are built in the background at startup and when the HVSC root changes, so the first load from a collection does not wait for them either.
- The configuration screen exposes the current runtime libsidplayfp/ReSIDfp options wired through the native bridge.
- Loading a tune prerenders it into memory so `M` and `←/→` work immediately. `K` additionally writes a WAV and tells you where; nothing is written to disk otherwise. WAVs go to `SidFpNet10Player/WAV` in the local application-data folder, named `<tune>_song<n>_<first 8 MD5 digits>.wav`. When the prerender is already complete, `K` writes it out as it is, without rendering again or interrupting cache playback; while it is still running, `K` has that render write the WAV when it finishes instead of starting over. A WAV is written beside its final name and only replaces an existing file once it is complete, and an export that is cancelled or cannot be written loses only the file: the rendered cache stays complete. Long file names are cut to 64 characters in the WAV name. Loading another tune, changing subtune or applying settings cancels an export in progress, and the status line says so.
- The bridge and the managed app share a settings struct passed by raw pointer, so they must be rebuilt together. `sidfp_abi_version` plus a struct-size check make a mismatch fail at startup with a clear message instead of corrupting memory.
- miniaudio is pinned to tag `0.11.26`. A branch ref made every CMake configure hit the network and fail when offline.
- A `.sid` file is untrusted input. Its header strings reach the screen, so every control character is replaced before anything is drawn; otherwise a crafted tune could clear the terminal, recolour it or rewrite its title. Files larger than 1 MB are refused by length without being read, since libsidplayfp caps a tune at 65662 bytes.
- ROM buffers are only handed to libsidplayfp at exactly the size it copies, 8192/8192/4096. It takes no length, so a shorter buffer would be a heap over-read.
- HVSC text and PSID header strings are ISO-8859-1, not UTF-8. Decoding them as UTF-8 turns every accented character into a replacement character, so the encoding is stated explicitly wherever they are read.
- The second and third SID address options apply only to tunes that do not declare their own bases. A tune that declares one always wins.
- The release archive leaves the ROMs out. Pass `-IncludeRoms` to `build-release.ps1` only if you have the right to redistribute them.
- The default release package is framework-dependent and needs the .NET 10 runtime installed. Use `-SelfContained` for one that does not.
- The bridge builds with `-Wall -Wextra` and is warning-clean. miniaudio is compiled with its decoders, encoders, resource manager, node graph and engine excluded, since the bridge only opens a playback device.
- Pressing `R` re-probes the ROM folder for display only. The emulator receives its ROMs once, when the player is created, so a changed set needs a restart.
- libsidplayfp/libresidfp are GPL-licensed. If you distribute this player linked against them, your distribution needs to comply with GPL terms.
