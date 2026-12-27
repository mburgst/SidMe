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
