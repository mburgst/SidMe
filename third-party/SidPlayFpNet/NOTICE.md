# License and attribution

SidPlayFpNet is an independent, modified C# translation of parts of the following projects.
The first translation was made on 2026-12-29. Copyright in the original code remains with
the authors identified in each source file. See [upstream.json](upstream.json) for file mappings.

* [libresidfp v1.3.1](https://github.com/libsidplayfp/libresidfp/tree/v1.3.1),
  including work by Dag Lem, Antti Lankila, Leandro Nini and the VICE Project.
* [libsidplayfp v3.3.0](https://github.com/libsidplayfp/libsidplayfp/tree/v3.3.0),
  including work by Simon White, Antti Lankila, Leandro Nini, LouD, Dag Lem,
  André Fachat and the VICE Project.
  SIDLite is copyright 2025–2026 Leandro Nini, based on cRSID by Hermit (Mihaly Horvath).
  STILview and the HVSC database readers retain their original author notices.
  The exSID builder port in `src/SidPlayFp/Builders/Hardware/ExSidBuilder.cs`
  retains the upstream GPL-2.0-only notice, copyright 2015–2017, 2021 Thibaut
  VARENE, based on work by Jarno Paananen and Simon White. The hardware comparison
  tool and test also use GPL-2.0-only. USBSID builder logic is based on the
  work of LouD (2024–2026).
* The separate `SidPlayFpNet.ExSid` package includes the exSID builder and
  the C# transport derived from [exsid-driver 2.1.0](https://github.com/libsidplayfp/exsid-driver/tree/3749d6a3c9d4a59b552c65f6385daa483cbfc23c),
  copyright 2015–2018, 2021 Thibaut VARENE, GPL-2.0-only.
* The separate `SidPlayFpNet.UsbSid` package includes the USBSID builder and
  the C# transport under `src/UsbSid`, derived from the [USBSID-Pico driver](https://github.com/LouDnl/USBSID-Pico-driver/tree/b6d1ac056ace154ae3367096e14043abd0bd5acb),
  copyright 2024–2026 LouD. The driver uses GPL-3.0-or-later. See
  [GPL version 3](licenses/GPL-3.0.txt) and the [additional permission](licenses/USBSID-EXCEPTION.txt).
  The software player and the shared OS USB layer do not reference either
  hardware package. The combined test executable is for local verification.
* The embedded emu8950 1.2.5 synthesizer and ADPCM decoder are ported from the
  version of Mitsutaka Okazaki's code distributed with libsidplayfp 3.3.0.
  The files under `src/SidPlayFp/Opl` retain the MIT license. Its complete text
  and copyright notice are included in [licenses/emu8950.txt](licenses/emu8950.txt).

The original GPL-licensed 6510 player driver is included as
`src/SidPlayFp/C64/psiddrv.a65`. The converted o65 image and power-on table
are in `PsidDriver.Data.cs`. See [the reproduction notes](docs/UPSTREAM.md).

The Enhanced Sidplayer guest programs are excluded from the repository and
packages. The original headers identify Craig Chamberlain and state Copyright
1986 COMPUTE! Upstream also credits Harry Bratt. The local import utility
accepts user-provided files. Their original terms still apply. The project
license does not grant permission to redistribute them.

The C# sources, tests and comparison tools use the GNU General Public License,
version 2 or later, unless marked otherwise. The software libraries and
shared USB layer can be used under either GPL version 2 or version 3.
The exSID package uses version 2 only. The USBSID package uses version 3
or later. They are separate components with separate dependencies. We do
not distribute a combined hardware binary or the local test runner.
The programs are provided without any warranty, including
the implied warranties of merchantability and fitness for a particular purpose.
See the included [GNU General Public License](LICENSE) for details.

No C64 ROMs, recordings, third-party tunes, HVSC databases, native libraries or code from other C# ports
are included. The optional test oracle is compiled locally against separately built
upstream libraries. When distributing binaries, make the complete corresponding source
for the exact version available under the applicable license terms.
