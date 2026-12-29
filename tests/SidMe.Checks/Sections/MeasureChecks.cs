using System.Buffers.Binary;
using SidMe.App;
using SidMe.Checks.Harness;
using SidMe.Config;
using SidMe.Hvsc;
using SidMe.Measure;
using SidMe.Model;

namespace SidMe.Checks.Sections;

/// <summary>The measuring run behind the data sheet, and the search by technical facts.</summary>
internal static class MeasureChecks
{
    private sealed class Memory : IBus
    {
        public readonly byte[] Bytes = new byte[0x10000];
        public byte Read(int address) => Bytes[address];
        public void Write(int address, byte value) => Bytes[address] = value;
    }

    public static void Run(CheckRunner r, TestEnv env)
    {
        if (!r.Section("Data sheet and technical search"))
            return;

        r.Check("the measuring 6510 gives the results and the cycles of the real one", () =>
        {
            // Code at $1000, up to a JAM; then A, the carry, and all cycles.
            (string Name, byte[] Code, int A, bool Carry, int Cycles)[] cases =
            [
                ("ADC", [0x18, 0xA9, 0x7F, 0x69, 0x01, 0x02], 0x80, false, 6),
                ("ADC decimal", [0xF8, 0x38, 0xA9, 0x58, 0x69, 0x46, 0x02], 0x05, true, 8),
                ("SBC decimal", [0xF8, 0x38, 0xA9, 0x12, 0xE9, 0x21, 0x02], 0x91, false, 8),
                ("LDA abs,X in the page", [0xA2, 0x01, 0xBD, 0x00, 0x10, 0x02], 0x01, false, 6),
                ("LDA abs,X across it", [0xA2, 0x10, 0xBD, 0xF5, 0x0F, 0x02], 0x02, false, 7),
                ("STA abs,X", [0xA9, 0x05, 0xA2, 0x00, 0x9D, 0x00, 0x20, 0x02], 0x05, false, 9),
                ("STA and LDA (zp),Y", [0xA9, 0x20, 0x85, 0xFC, 0xA0, 0xFF, 0x91, 0xFB, 0xB1, 0xFB, 0x02], 0x20, false, 2 + 3 + 2 + 6 + 5),
                ("INC zp, INC abs,X", [0xE6, 0x10, 0xFE, 0x10, 0x00, 0xA5, 0x10, 0x02], 0x02, false, 5 + 7 + 3),
                ("JSR and RTS", [0x20, 0x06, 0x10, 0x02, 0x00, 0x00, 0xA9, 0x07, 0x60], 0x07, false, 6 + 2 + 6),
                ("a loop of three", [0xA2, 0x03, 0xCA, 0xD0, 0xFD, 0x8A, 0x02], 0x00, false, 2 + 3 * 2 + 2 * 3 + 2 + 2),
                ("ROL and ROR", [0x38, 0xA9, 0x80, 0x2A, 0x2A, 0x6A, 0x02], 0x01, true, 10),
                ("LAX and SAX", [0xA9, 0x3C, 0x85, 0x20, 0xA9, 0x00, 0xA7, 0x20, 0x87, 0x21, 0xA5, 0x21, 0x02], 0x3C, false, 2 + 3 + 2 + 3 + 3 + 3),
                ("SLO", [0xA9, 0x81, 0x85, 0x20, 0xA9, 0x01, 0x07, 0x20, 0x02], 0x03, true, 2 + 3 + 2 + 5),
                ("DCP", [0xA9, 0x05, 0x85, 0x20, 0xA9, 0x04, 0xC7, 0x20, 0x02], 0x04, true, 2 + 3 + 2 + 5),
                ("ISC", [0x38, 0xA9, 0x05, 0x85, 0x20, 0xA9, 0x10, 0xE7, 0x20, 0x02], 0x0A, true, 2 + 2 + 3 + 2 + 5),
                ("ANC, ALR", [0xA9, 0xFF, 0x0B, 0x81, 0x4B, 0x03, 0x02], 0x00, true, 6),
                ("SBX", [0xA9, 0x0F, 0xA2, 0xF7, 0xCB, 0x02, 0x8A, 0x02], 0x05, true, 8),
                ("PHP and PLP", [0x38, 0x08, 0x18, 0x28, 0xA9, 0x00, 0x02], 0x00, true, 2 + 3 + 2 + 4 + 2),
                ("JMP (...) inside its page", [0xA9, 0x10, 0x8D, 0x00, 0x20, 0xA9, 0x0F, 0x8D, 0xFF, 0x20, 0x6C, 0xFF, 0x20, 0x00, 0x00, 0x02], 0x0F, false, 2 + 4 + 2 + 4 + 5),
            ];
            bool ok = true;
            foreach ((string name, byte[] code, int a, bool carry, int cycles) in cases)
            {
                var memory = new Memory();
                code.CopyTo(memory.Bytes, 0x1000);
                var cpu = new Cpu6510(memory) { Pc = 0x1000 };
                int taken = 0;
                for (int i = 0; i < 100 && memory.Bytes[cpu.Pc] != 0x02; i++)
                    taken += cpu.Step();
                if (cpu.A == a && (cpu.P & 1) != 0 == carry && taken == cycles)
                    continue;
                ok = false;
                Console.WriteLine($"          {name}: A ${cpu.A:X2}, carry {cpu.P & 1}, {taken} cycles; not ${a:X2}, {(carry ? 1 : 0)}, {cycles}");
            }
            return ok;
        }, "all programs end with the right A and carry after the right number of cycles");

        r.Check("a jam during init cannot be described as a running main program", () =>
        {
            var jam = TuneMeter.Measure(Fixtures.JamAtInitPsid(), 1, TimeSpan.FromSeconds(1));
            var rows = jam.Rows();
            return jam is { Jammed: true, InitJammed: true, InitReturns: false, CallsPerSecond: 0 }
                && rows.Single(row => row.Key == "Init").Value.Contains("stopped", StringComparison.Ordinal)
                && !rows.Any(row => row.Value.Contains("main program", StringComparison.Ordinal));
        }, "init, timing and processor rows agree about the stopped CPU");

        r.Check("a jam during play only counts complete play periods", () =>
        {
            byte[] sid = Fixtures.SilentPsid();
            sid[0x7f] = 0x02;
            var first = TuneMeter.Measure(sid, 1, TimeSpan.FromSeconds(1));
            var later = TuneMeter.Measure(Fixtures.JamPsid(), 1, TimeSpan.FromSeconds(3));
            return first is { InitReturns: true, Jammed: true, PlayInterrupted: true, CallsPerSecond: 0, AverageCycles: 0, MostCycles: 0 }
                && first.Rows().Single(row => row.Key == "Play calls").Value == "first play call did not return"
                && later is { Jammed: true, PlayInterrupted: true, CallsPerSecond: > 50 and < 50.2 }
                && later.AverageCycles == later.MostCycles && later.MostCycles > 0
                && later.Rows().Single(row => row.Key == "Play calls").Value.Contains("before play stopped", StringComparison.Ordinal);
        }, "no rate for the first failed call, about 50.1 Hz when 63 PAL calls succeeded");

        r.Check("the sheet includes gate-off waveforms and separates init writes from the playback rate", () =>
        {
            byte[] sid = Fixtures.SilentPsid();
            byte[] play = [0xA9, 0x11, 0x8D, 0x04, 0xD4, 0xA9, 0x20, 0x8D, 0x04, 0xD4, 0x60];
            play.CopyTo(sid, 0x7F);
            var m = TuneMeter.Measure(sid, 1, TimeSpan.FromSeconds(1));
            var writes = m.Sids[0];
            var init = TuneMeter.Measure(Fixtures.AudiblePsid(), 1, TimeSpan.FromSeconds(10));
            var setup = init.Sids[0];
            return writes.Describe(m.Length).Contains("triangle, sawtooth", StringComparison.Ordinal)
                && writes.Voices.SequenceEqual([1]) && writes.InitWrites == 0
                && setup.InitWrites == setup.Writes && setup.Writes > 0
                && setup.Describe(init.Length).Contains("no further writes", StringComparison.Ordinal);
        }, "a waveform change during release is recorded and an init-only tune has no recurring writes");

        r.Check("the data sheet of a called tune counts cycles, zero page, foreign memory and voices", () =>
        {
            byte[] tune = Fixtures.Psid(songs: 2, startSong: 1, load: 0x1000, payload: 64);
            byte[] code =
            [
                0x4C, 0x20, 0x10,               // $1000 init: JMP $1020
                0xA9, 0x41,                     // $1003 play: LDA #$41     2
                0x8D, 0x0B, 0xD4,               //       STA $D40B          4   voice 2, pulse
                0x85, 0xFB,                     //       STA $FB            3
                0xEE, 0x00, 0x20,               //       INC $2000          6
                0x60,                           //       RTS                6
            ];
            code.CopyTo(tune, 0x7c);
            tune[0x7c + 0x20] = 0x60;
            TuneMeasurement m = TuneMeter.Measure(tune, 1, TimeSpan.FromSeconds(10));
            foreach ((string key, string value) in m.Rows())
                Console.WriteLine($"          {key,-15} {value}");
            return m is { IsCalled: true, AverageCycles: 21, MostCycles: 21, InitCycles: 9, InitReturns: true, StackBytes: 2, DataBytes: 64 }
                && Math.Abs(m.CallsPerSecond - 50.12) < 0.1
                && m.ZeroPage.SequenceEqual([(0xFB, 0xFB)]) && m.Written.SequenceEqual([(0x2000, 0x2000)])
                && !TechnicalTerm.Parse("free:$fb")!.Matches!(TuneFacts.Parse(tune)!)
                && m.DataUsed == 3 + 11 + 1 && m.Sids is [SidUse { Voices.Count: 1, Filtered.Count: 0 }]
                && m.Deviations is [string outside] && outside.Contains("$2000", StringComparison.Ordinal);
        }, "21 cycles a call at 50.1 Hz, $FB, $2000 against a header that says nothing outside, voice 2 without a filter");

        r.Check("a tune with an interrupt of its own is measured by its interrupts, at the rate of its timer", () =>
        {
            byte[] tune = Fixtures.Psid(songs: 1, startSong: 1, load: 0, payload: 66, magic: "RSID");
            BinaryPrimitives.WriteUInt16BigEndian(tune.AsSpan(0x0A), 0x1000);
            BinaryPrimitives.WriteUInt16BigEndian(tune.AsSpan(0x0C), 0);
            byte[] code =
            [
                0x00, 0x10,
                0xA9, 0x1B, 0x8D, 0x14, 0x03, 0xA9, 0x10, 0x8D, 0x15, 0x03,   // $1000 the interrupt goes to $101B
                0xA9, 0x0F, 0x8D, 0x04, 0xDC, 0xA9, 0x27, 0x8D, 0x05, 0xDC,   // $100A timer A: 10,000 cycles
                0x60, 0, 0, 0, 0, 0, 0,                                      // $1014
                0xEE, 0x20, 0xD0, 0x4C, 0x31, 0xEA,                           // $101B INC $D020, JMP $EA31
            ];
            code.CopyTo(tune, 0x7c);
            TuneMeasurement m = TuneMeter.Measure(tune, 1, TimeSpan.FromSeconds(10));
            foreach ((string key, string value) in m.Rows())
                Console.WriteLine($"          {key,-15} {value}");
            return !m.IsCalled && m.InitReturns && Math.Abs(m.CallsPerSecond - 98.5) < 0.3 && m.OtherChips.SequenceEqual(["VIC", "CIA 1"])
                && m.AverageCycles is > 100 and < 200 && m.Written.SequenceEqual([(0x314, 0x315)]);
        }, "98.5 interrupts a second from a timer of 10,000 cycles, VIC and CIA 1 written, only the vector at $0314 outside");

        r.Check("the default raster interrupt runs on both PAL and NTSC when a PSID has no play address", () =>
        {
            byte[] tune = Fixtures.SilentPsid();
            tune[0x0C] = tune[0x0D] = 0;
            byte[] code =
            [
                0xA9, 0x0B, 0x8D, 0x14, 0x03, 0xA9, 0x10, 0x8D, 0x15, 0x03, 0x60, // vector to $100B, RTS
                0xA9, 0x11, 0x8D, 0x04, 0xD4,                                      // start voice 1
                0x0E, 0x19, 0xD0, 0x4C, 0x31, 0xEA,                                // ASL $D019, JMP $EA31
            ];
            code.CopyTo(tune, 0x7C);
            tune[0x77] = 4;
            TuneMeasurement pal = TuneMeter.Measure(tune, 1, TimeSpan.FromSeconds(2));
            tune[0x77] = 8;
            TuneMeasurement ntsc = TuneMeter.Measure(tune, 1, TimeSpan.FromSeconds(2));
            // An explicitly programmed line 311 is still unreachable on NTSC.
            TuneMeasurement off = TuneMeter.Measure(tune, 1, TimeSpan.FromSeconds(2), onFrame: machine =>
            {
                machine.Write(0xD011, 0x9B);
                machine.Write(0xD012, 0x37);
            });
            Console.WriteLine($"          PAL {pal.CallsPerSecond:0.00}, NTSC {ntsc.CallsPerSecond:0.00}, line 311 on NTSC {off.CallsPerSecond:0.00}");
            return Math.Abs(pal.CallsPerSecond - 50.12) < 0.1 && Math.Abs(ntsc.CallsPerSecond - 59.83) < 0.1
                && pal.MostCycles > 0 && ntsc.MostCycles > 0 && pal.Sids[0].Writes > 0 && ntsc.Sids[0].Writes > 0
                && off.CallsPerSecond == 0 && off.Sids[0].Writes == 0;
        }, "one call per frame with SID writes on both standards until the tune chooses an unreachable line");

        r.Check("a low-byte raster change starts with the correct ninth bit for the file format", () =>
        {
            foreach (byte clock in new byte[] { 4, 8 })
            {
                byte[] tune = Fixtures.SilentPsid();
                tune[0x0C] = tune[0x0D] = 0;
                tune[0x77] = clock;
                byte[] code =
                [
                    0xA9, 0x10, 0x8D, 0x14, 0x03, 0xA9, 0x10, 0x8D, 0x15, 0x03,  // IRQ at $1010
                    0xA9, 100, 0x8D, 0x12, 0xD0, 0x60,                             // write only $D012, RTS
                    0xA9, 0x11, 0x8D, 0x04, 0xD4, 0x0E, 0x19, 0xD0, 0x4C, 0x31, 0xEA,
                ];
                code.CopyTo(tune, 0x7C);
                TimeSpan length = TimeSpan.FromSeconds(2);
                TuneMeasurement low = TuneMeter.Measure(tune, 1, length);
                TuneMeasurement high = TuneMeter.Measure(tune, 1, length, onFrame: m => m.Write(0xD011, 0x9B));
                if (Math.Abs(low.CallsPerSecond - (clock == 4 ? 50.12 : 59.83)) > 0.1 || low.Sids[0].Writes < 100
                    || high.CallsPerSecond != 0 || high.Sids[0].Writes != 0)
                    return false;
            }

            var rsid = new Machine(ntsc: false, rsid: true);
            if ((rsid.Read(0xD01A) & 1) != 0)
                return false;
            rsid.EnableRasterInterrupt();
            rsid.Call(0x1000, 0, interruptsOff: true);
            rsid.Write(0x1000, 0x60);
            long compare = 0x137 * rsid.CyclesPerLine;
            while (rsid.Cycles < compare - 1)
                rsid.Step(compare - 1);
            bool quiet = (rsid.Read(0xD019) & 1) == 0;
            rsid.Step(compare);
            return quiet && (rsid.Read(0xD019) & 1) == 1;
        }, "line 100 on PAL and NTSC, no IRQ at line 356, RSID initially disabled at line 311");

        r.Check("the speed word repeats only for PSID v1 and PlaySID-specific tunes", () =>
        {
            foreach ((int version, bool playSid) in new[] { (1, false), (2, true), (5, true), (2, false), (5, false) })
            {
                byte[] tune = Fixtures.Psid(65, 1, 0x1000, payload: 64, version: (ushort)version);
                tune[0x15] = 1;   // CIA on the first song
                tune[0x7C] = tune[0x7F] = 0x60;
                if (version == 1)
                {
                    tune[7] = 0x76;
                    tune = [.. tune[..0x76], .. tune[0x7C..]];
                }
                else
                    tune[0x77] = (byte)(playSid ? 6 : 4);
                bool repeats = version == 1 || playSid;
                SidHeader header = SidHeader.Parse(tune)!;
                string timing = header.DescribeTiming(65);
                TuneMeasurement m = TuneMeter.Measure(tune, 33, TimeSpan.FromSeconds(2));
                if (!timing.StartsWith(repeats ? "CIA timer: 1, 33, 65;" : "CIA timer: 1;", StringComparison.Ordinal)
                    || Math.Abs(m.CallsPerSecond - (repeats ? 60 : 50.12)) > 0.1)
                    return false;
                tune[0x15] = 0;
                tune[0x12] = 0x80;    // CIA on the 32nd song
                header = SidHeader.Parse(tune)!;
                if (!header.UsesTimer(32) || header.UsesTimer(33) == repeats || !header.UsesTimer(64))
                    return false;
            }
            return true;
        }, "song 33 takes bit zero for PlaySID and bit 31 for ordinary PSIDs in both the text and the meter");

        r.Check("the data sheet does not allocate on every register write", () =>
        {
            byte[] tune = Fixtures.ThreeVoicePsid();
            TimeSpan length = TimeSpan.FromMinutes(3);
            TuneMeasurement warm = TuneMeter.Measure(tune, 1, length);
            long before = GC.GetAllocatedBytesForCurrentThread();
            TuneMeasurement measured = TuneMeter.Measure(tune, 1, length);
            long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
            Console.WriteLine($"          {measured.Sids[0].Writes:N0} writes, {bytes:N0} bytes");
            return bytes < 256 * 1024 && measured.Sids[0].Writes > 27_000 && measured.Rows().SequenceEqual(warm.Rows());
        }, "the same rows for three minutes with over 27,000 writes in less than 256 KiB");

        r.Check("a cancelled measurement stops before init or during a non-returning routine", () =>
        {
            // Cancel on the first I/O write. Verify the cycle count rather than relying on wall time.
            foreach (int offset in new[] { -1, 0, 3 })
            {
                using var cancel = new CancellationTokenSource();
                byte[] tune = Fixtures.SilentPsid();
                if (offset < 0)
                    cancel.Cancel();
                else
                {
                    byte[] loop = [0x8D, 0x18, 0xD4, 0x4C, (byte)offset, 0x10]; // STA $D418, JMP back
                    loop.CopyTo(tune, 0x7C + offset);
                }
                Machine? seen = null;
                try
                {
                    TuneMeter.Measure(tune, 1, TimeSpan.FromSeconds(1), cancel.Token, m =>
                    {
                        seen = m;
                        m.OnIoWrite = (_, _) => cancel.Cancel();
                    });
                    return false;
                }
                catch (OperationCanceledException ex) when (ex.CancellationToken == cancel.Token)
                {
                    if (offset < 0 ? seen is not null : seen is not { Cycles: > 0 and < 32_768 })
                        return false;
                }
            }
            return true;
        }, "an already cancelled job never starts and a loop in init or play stops within 32,768 cycles");

        r.Check("the technical words of the search find by address, size, chip, clock, free memory and routine", () =>
        {
            static byte[] Tune(ushort load, int size, byte flags, byte freeStart = 0, byte freePages = 0)
            {
                byte[] tune = Fixtures.Psid(songs: load == 0x1000 ? 12 : 1, startSong: 1, load, payload: size);
                (tune[0x77], tune[0x78], tune[0x79]) = (flags, freeStart, freePages);
                return tune;
            }
            (string root, _) = Fixtures.ShortTuneCollection(env.Scratch, "technical", ["Aa.sid", "Bb.sid", "Cc.sid"], songs: 1, length: "0:30", i => i switch
            {
                0 => Tune(0x1000, 0x0800, 0x14),               // 6581, PAL, stays inside its range
                1 => Tune(0xC000, 0x2000, 0x28, 0x04, 0x10),   // 8580, NTSC, $0400-$13FF free
                _ => Tune(0x8000, 0x1000, 0x3C, 0xFF),         // both, both, nothing free
            });
            string database = Path.Combine(root, "DOCUMENTS", "Songlengths.md5"), cache = Path.Combine(root, "index.bin");
            (string Query, string Expected)[] cases =
            [
                ("load:$1000", "a"), ("load:$8000-$cfff", "bc"), ("load:>=0xc000", "b"), ("size:<4k", "a"), ("size:<=4k", "ac"), ("size:$1000", "c"), ("size:>1.5k", "abc"),
                ("chip:6581", "a"), ("chip:8580", "b"), ("CHIP:both", "c"), ("clock:pal", "a"), ("clock:ntsc", "b"),
                ("free:$0400-$0fff", "ab"), ("free:$1000-$13ff", "b"), ("free:$2000-$2fff", "a"), ("songs:>9", "a"), ("sids:2", ""), ("format:psid", "abc"), ("format:rsid", ""),
                ("free:$03ff-$0400", ""), ("free:$9fff", "a"), ("free:$9fff-$c000", ""), ("free:$a000", ""), ("free:$c000-$cfff", "a"),
                ("free:$cfff-$d000", ""), ("free:$d400", ""), ("free:$ffff", ""),
                ("speed:vbi", "abc"), ("routine:none", "abc"), ("routine:goattracker", ""), ("size:<8k chip:8580", ""), ("bb size:>4k", "b"),
                ("size:", "abc"), ("size:<", "abc"), ("load:$zz", "abc"),
            ];
            bool ok = true;
            for (int round = 0; round < 2; round++)
            {
                TuneIndex index = TuneIndex.Load(root, database, null, null, CancellationToken.None, cache);
                foreach ((string query, string expected) in cases)
                {
                    string found = string.Concat(index.Find(query, 10).Shown.Select(tune => tune.Path[^5]).Order());
                    if (found == expected)
                        continue;
                    ok = false;
                    Console.WriteLine($"          round {round}, \"{query}\": found \"{found}\", not \"{expected}\"");
                }
            }
            string note = TechnicalTerm.NoteOn("commando size:<"), none = TechnicalTerm.NoteOn("size:<4k");
            bool help = TechnicalTerm.Help.Split(' ', StringSplitOptions.RemoveEmptyEntries).All(word => TechnicalTerm.Parse(word)?.Matches is not null);
            Console.WriteLine($"          {note}");
            return ok && help && note.StartsWith("size: takes", StringComparison.Ordinal) && none.Length == 0;
        }, "every query finds its tunes, from the files and from the cache; an unfinished word is passed over with a note; the examples in the help are valid");

        r.Check("a PSID relocation range crossing BASIC ROM leaves usable RAM on both sides", () =>
        {
            byte[] tune = Fixtures.Psid(1, 1, 0x1000, payload: 0x1BC7);
            tune[0x78] = 0x2C;
            tune[0x79] = 0xA4;    // $2C00-$CFFF
            SidHeader header = SidHeader.Parse(tune)!;
            TuneFacts facts = TuneFacts.Parse(tune)!;
            bool Matches(string query) => TechnicalTerm.Parse(query)!.Matches!(facts);
            return header.FreeRange is (0x2C00, 0xCFFF)
                && header.DescribeFree().Contains("$2C00-$9FFF and $C000-$CFFF", StringComparison.Ordinal)
                && Matches("free:$2c00-$9fff") && Matches("free:$c000-$cfff")
                && !Matches("free:$2bff-$2c00") && !Matches("free:$a000") && !Matches("free:$bfff")
                && !Matches("free:$9fff-$c000") && !Matches("free:$2c00-$cfff") && !Matches("free:$cfff-$d000");
        }, "both driver ranges match individually, the ROM and requests that cross it do not");

        r.Check("BASIC keeps init zero, including in the old search cache", () =>
        {
            byte[] psid = Fixtures.SilentPsid();
            psid[0x0A] = psid[0x0B] = 0;
            (string root, _) = Fixtures.ShortTuneCollection(env.Scratch, "basic-init", ["Basic.sid", "Asm.sid"], 1, "0:30",
                i => i == 0 ? [.. Fixtures.BasicRsid(), .. new byte[32]] : psid);
            string db = Path.Combine(root, "DOCUMENTS", "Songlengths.md5"), cache = Path.Combine(root, "index.bin");
            static bool Correct(TuneIndex index) =>
                index.Find("format:basic init:0", 2).Shown is [{ Facts: { Load: 0x0801, Init: 0 } }]
                && index.Find("format:basic init:$0801", 2).Total == 0 && index.Find("format:psid init:$1000", 2).Total == 1;
            TuneIndex index = TuneIndex.Load(root, db, null, null, default, cache);
            if (!Correct(index))
                return false;

            // Write the erroneous value recorded by 1.5.2. The title proves
            // the next load actually reads that entry rather than rebuilding.
            Dictionary<string, FoundTune> known = index.Find("", 2).Shown.ToDictionary(t => t.Path);
            FoundTune basic = known.Values.Single(t => t.Facts!.IsBasic);
            known[basic.Path] = basic with { Title = "Cached", Facts = basic.Facts! with { Init = 0x0801 } };
            TuneIndex.Save(root, db, known, cache);
            TuneIndex loaded = TuneIndex.Load(root, db, null, null, default, cache);
            return Correct(loaded) && loaded.Find("format:basic", 1).Shown[0].Title == "Cached";
        }, "BASIC runs without an init routine and a PSID with init zero starts at its load address");

        r.Check("a real play routine is found by the name on its info page", () =>
        {
            if (Fixtures.FindTune() is not string file || Players.MusicRoutines.IdentifyFile(file) is not Players.MusicRoutine routine)
            {
                Console.WriteLine("          no tune with a known routine here");
                return true;
            }
            TuneFacts facts = TuneFacts.Parse(File.ReadAllBytes(file))!;
            Console.WriteLine($"          {Path.GetFileName(file)}: {facts.Describe()}");
            return facts.Routine == routine.Id
                && TechnicalTerm.Parse("routine:" + routine.Id.ToLowerInvariant())!.Matches!(facts) && !TechnicalTerm.Parse("routine:none")!.Matches!(facts);
        }, "routine: with its id matches, routine:none does not");

        if (!r.Section("Data sheet in the player", Needs.Player))
            return;

        r.Check("technical facts use libsidplayfp's effective song count and play address", () =>
        {
            using var player = new SidPlayer(env.Roms);
            foreach (int songs in new[] { 0, 1, 257 })
            {
                byte[] tune = Fixtures.SilentPsid(songs);
                tune[0x15] = 1;
                if (songs == 1)
                    tune[0x0C] = tune[0x0D] = 0xFF;    // historical sentinel for no play routine
                string path = Path.Combine(env.Scratch, $"effective-{songs}.sid");
                File.WriteAllBytes(path, tune);
                player.LoadSidFile(path, 1);
                SidTuneInfo info = player.CurrentInfo;
                TuneFacts facts = TuneFacts.Parse(tune)!;
                if (facts.Songs != info.Songs || facts.Play != info.PlayAddress || facts.Init != info.InitAddress
                    || !TechnicalTerm.Parse($"songs:{info.Songs}")!.Matches!(facts))
                    return false;
                if (songs == 1 && (!TechnicalTerm.Parse("play:0")!.Matches!(facts) || TuneMeter.Measure(tune, 1, TimeSpan.Zero).IsCalled))
                    return false;
                if (songs == 0 && (!TechnicalTerm.Parse("speed:vbi")!.Matches!(facts) || SidHeader.Parse(tune)!.UsesTimer(1)))
                    return false;
            }
            // In v5 the physical length table still has one slot per declared song.
            byte[] oversized = Fixtures.SilentPsid(257);
            oversized[5] = 5;
            oversized[0x76] = 4;
            return TuneFacts.Parse([.. oversized, .. new byte[257 * 4]]) is { Songs: 256, Size: 64 };
        }, "0 and 257 become 1 and 256, $FFFF means play address zero, and v5 lengths stay outside the program");

        r.Check("the search and data sheet load the same v5 program as libsidplayfp with either form of load address", () =>
        {
            using var player = new SidPlayer(env.Roms);
            byte[] direct = Fixtures.PsidV5WithSongLengths();
            byte[] embedded = [.. direct[..0x7C], 0x00, 0x10, .. direct[0x7C..]];
            embedded[8] = embedded[9] = 0;
            foreach (byte[] tune in new[] { direct, embedded })
            {
                string path = Path.Combine(env.Scratch, $"sheet-v5-{tune.Length}.sid");
                File.WriteAllBytes(path, tune);
                player.LoadSidFile(path);
                SidTuneInfo info = player.CurrentInfo;
                TuneMeasurement sheet = TuneMeter.Measure(tune, 1, TimeSpan.FromSeconds(1));
                if (TuneFacts.Parse(tune) is not TuneFacts facts || info.C64DataLength != 64 || facts.Size != info.C64DataLength
                    || facts.Load != info.LoadAddress || facts.End != 0x103F || !TechnicalTerm.Parse("size:64")!.Matches!(facts)
                    || !TechnicalTerm.Parse("free:$1040-$1047")!.Matches!(facts)
                    || sheet is not { DataBytes: 64, InitCycles: 6, AverageCycles: 6, InitReturns: true })
                    return false;
            }
            // No flag means all bytes are data. A claimed table must fit after the address.
            byte[] plain = [.. direct];
            plain[0x76] = 0;
            return TuneFacts.Parse(plain)?.Size == 72 && TuneFacts.Parse(direct.AsSpan(0, 0x7C + 7)) is null
                && TuneFacts.Parse(embedded.AsSpan(0, 0x7C + 2 + 8)) is null;
        }, "64 bytes at $1000, both RTS instructions still execute in six cycles, no table bytes counted as code");

        r.Check("v5 chip counts and base addresses agree with libsidplayfp and writes reach every declared chip", () =>
        {
            using var player = new SidPlayer(env.Roms);
            (byte Layout, byte Start, ushort[] Bases)[] cases =
            [
                (0x03, 0, [0xD400, 0xD420, 0xD440]),
                (0x42, 0x50, [0xD400, 0xD500]),
                (0x43, 0, [0xD400, 0xD420, 0xD480]),
                (0x43, 0x7E, [0xD400, 0xD7E0, 0xDE00]),
            ];
            foreach ((byte layout, byte start, ushort[] bases) in cases)
            {
                byte[] tune = Fixtures.Psid(1, 1, 0x1000, payload: 32, version: 5);
                (tune[0x7A], tune[0x7B]) = (layout, start);
                tune[0x7C] = 0x60;   // init returns
                int p = 0x7F;
                tune[p++] = 0xA9;
                tune[p++] = 0x11;
                foreach (ushort address in bases)
                {
                    tune[p++] = 0x8D;
                    BinaryPrimitives.WriteUInt16LittleEndian(tune.AsSpan(p), (ushort)(address + 4));
                    p += 2;
                }
                tune[p] = 0x60;

                string path = Path.Combine(env.Scratch, $"sheet-v5-{layout}-{start}.sid");
                File.WriteAllBytes(path, tune);
                player.LoadSidFile(path);
                SidTuneInfo info = player.CurrentInfo;
                ushort[] native = [info.SidBase1, info.SidBase2, info.SidBase3];
                TuneMeasurement sheet = TuneMeter.Measure(tune, 1, TimeSpan.FromSeconds(1));
                if (TuneFacts.Parse(tune)?.Sids != info.SidChips || info.SidChips != bases.Length
                    || !native.Take(info.SidChips).SequenceEqual(bases) || !sheet.Sids.Select(sid => (ushort)sid.Base).SequenceEqual(bases)
                    || sheet.Sids.Any(sid => sid.Writes == 0) || sheet.Deviations.Count != 0)
                    return false;
            }
            return true;
        }, "regular and alternating spacing, an explicit second SID and a step across the colour RAM and CIA area");

        r.Check("the sheet and song length describe the loaded bytes until a successful reload", () =>
        {
            string file = Path.Combine(env.Scratch, "replaced-on-disk.sid");
            byte[] original = Fixtures.ThreeVoicePsid();
            File.WriteAllBytes(file, original);
            var (root, files) = Fixtures.ShortTuneCollection(env.Scratch, "replacement-db", ["B.sid"], 2, "0:17");
            using var session = new PlayerSession(new SidPlayer(env.Roms),
                new AppConfiguration { AutoAdvance = false, HvscRootFolder = null }, env.Roms);
            session.Reopen(file, 1);
            session.CancelCacheRender();
            File.Copy(files[0], file, overwrite: true);
            try { session.LoadTune(file + ".missing"); }
            catch (FileNotFoundException) { }
            session.SetHvscRoot(root);
            var expected = TuneMeter.Measure(original, 1, CacheFiles.DefaultTargetLength).Rows();
            bool Ready() => SpinWait.SpinUntil(() => session.DataSheet().Count > 1, TimeSpan.FromSeconds(30));
            if (session.CurrentSongLength is not null || !Ready() || !session.DataSheet().SequenceEqual(expected))
                return false;
            session.Reopen(file, 1);
            session.CancelCacheRender();
            File.Delete(file);
            return session.CurrentSongLength == TimeSpan.FromSeconds(17) && Ready()
                && session.DataSheet().SequenceEqual(TuneMeter.Measure(File.ReadAllBytes(files[0]), 1, TimeSpan.FromSeconds(17)).Rows());
        }, "replacement, failed load, HVSC change, deliberate reload and deletion never mix the two files");

        r.Check("the time row and both detail views agree on embedded times and prefer HVSC", () =>
        {
            var (root, files) = Fixtures.ShortTuneCollection(env.Scratch, "embedded-or-hvsc", ["A.sid"], 2, "0:17",
                _ => Fixtures.PsidV5WithSongLengths());
            string file = Path.Combine(env.Scratch, "embedded-outside.sid");
            File.Copy(files[0], file);
            using var session = new PlayerSession(new SidPlayer(env.Roms),
                new AppConfiguration { HvscRootFolder = null }, env.Roms);
            session.Reopen(file, 1);
            string Detail() => PlayerText.TuneRows(session.Player.CurrentInfo, session.Hvsc).Single(row => row.Key == "Song length").Value;
            bool Embedded() => session.Hvsc.DescribeFor(session.Player.CurrentInfo).Any(line => line.Contains("from SID file", StringComparison.Ordinal));
            if (!Embedded() || !Detail().Contains("0:07.5 (SID file)", StringComparison.Ordinal))
                return false;
            session.SelectSubtune(2);
            if (!Detail().StartsWith("1:02", StringComparison.Ordinal))
                return false;
            session.SetHvscRoot(root);
            return !Embedded() && Detail().StartsWith("0:17", StringComparison.Ordinal) && session.CurrentSongLength == TimeSpan.FromSeconds(17);
        }, "7.5 s then 62 s from the file, 17 s with a matching database");

        r.Check("the player shows the extra addresses actually installed and keeps large mixes readable", () =>
        {
            using var player = new SidPlayer(env.Roms);
            string path = Path.Combine(env.Scratch, "config-bases.sid");
            File.WriteAllBytes(path, Fixtures.SilentPsid());
            player.LoadSidFile(path);
            player.ApplySettings(player.Settings with { SecondSidAddress = 0xD420, ThirdSidAddress = 0xD440 });
            string Bases() => PlayerText.TuneRows(player.CurrentInfo, HvscTuneMetadata.Empty).Single(row => row.Key == "SID base(s)").Value;
            if (Bases() != "$D400, $D420, $D440 (file: $D400)" || player.CurrentInfo.SidBase2 != 0)
                return false;
            player.ApplySettings(player.Settings with { SecondSidAddress = 0 });
            if (Bases() != "$D400, $D440 (file: $D400)")
                return false;
            player.ApplySettings(player.Settings with { SecondSidAddress = 0xD440 });
            var voices = new VoiceSet(15, 0xaaaaaaaaaaaaaaaUL);
            string status = PlayerText.State(true, true, player.CurrentInfo, true, true, voices: voices);
            return player.Settings.ThirdSidAddress == 0 && player.CurrentInfo.InstalledSids == 2
                && status.Length < 80 && status.Contains("30 of 60 voices muted", StringComparison.Ordinal)
                && voices.Describe().Contains("SID 15 samples", StringComparison.Ordinal);
        }, "configured SIDs are separate from header fields, duplicate addresses collapse and full voice details remain available");

        r.Check("the subtune picker knows all PSID v5 times before the first change", () =>
        {
            string file = Path.Combine(env.Scratch, "picker-times.sid");
            File.WriteAllBytes(file, Fixtures.PsidV5WithSongLengths());
            using var session = new PlayerSession(new SidPlayer(env.Roms),
                new AppConfiguration { AutoAdvance = false, HvscRootFolder = null }, env.Roms);
            session.Reopen(file, 1);
            bool Correct() => session.LengthOf(1) == TimeSpan.FromMilliseconds(7500)
                && session.LengthOf(2) == TimeSpan.FromSeconds(62)
                && session.LengthOf(0) is null && session.LengthOf(3) is null;
            if (!Correct())
                return false;
            session.SelectSubtune(2);
            return Correct();
        }, "both times agree with the bridge across the subtune change");

        r.Check("the player's data sheet is measured in the background for the song being played", () =>
        {
            string tune = Path.Combine(env.Scratch, "sheet.sid");
            File.WriteAllBytes(tune, Fixtures.ThreeVoicePsid());
            using var session = new PlayerSession(new SidPlayer(env.Roms), new AppConfiguration { AutoAdvance = false }, env.Roms);
            bool empty = session.DataSheet().Count == 0;
            session.LoadTune(tune);

            string Measured()
            {
                DateTime deadline = DateTime.UtcNow.AddSeconds(60);
                while (session.DataSheet().Count < 2 && DateTime.UtcNow < deadline)
                    Thread.Sleep(10);
                return session.DataSheet()[^1].Value;
            }
            string first = Measured();
            session.StepSubtune(1);
            string second = Measured();
            Console.WriteLine($"          {first} / {second}");
            return empty && first.StartsWith("song 1, 3:00", StringComparison.Ordinal) && second.StartsWith("song 2,", StringComparison.Ordinal);
        }, "nothing without a tune, then song 1 for three minutes, then song 2");
    }
}
