using SidMe.Model;

namespace SidMe.Measure;

/// <summary>Runs a song without sound and watches what its code does.</summary>
internal static class TuneMeter
{
    private static readonly TimeSpan Longest = TimeSpan.FromMinutes(10);
    private const int InitSeconds = 20;

    /// <summary>A tune that never rests is measured for about a minute, one that is called for all of the song.</summary>
    private const long MostWork = 60_000_000;

    /// <summary>
    /// Measures <paramref name="length"/> of a song. Throws <see cref="NotSupportedException"/>
    /// for a file that cannot be measured, with the reason.
    /// </summary>
    /// <param name="onFrame">Is handed the machine before init and at the start of each call or frame; for checks.</param>
    public static TuneMeasurement Measure(ReadOnlySpan<byte> file, int song, TimeSpan length, CancellationToken cancel = default, Action<Machine>? onFrame = null)
    {
        cancel.ThrowIfCancellationRequested();
        if (SidHeader.Parse(file) is not SidHeader header ||
            TuneFacts.Parse(file, header, out ReadOnlySpan<byte> data, out ReadOnlySpan<ushort> sidBases, identifyRoutine: false) is not TuneFacts facts)
            throw new NotSupportedException("Only PSID and RSID files can be measured.");
        if (facts.IsBasic)
            throw new NotSupportedException("A BASIC tune needs the C64's BASIC, which the measurement does without.");

        bool ntsc = facts.Clock == 2;
        bool called = !facts.IsRsid && facts.Play != 0;
        bool timed = header.UsesTimer(song);
        double clock = TuneMeasurement.Clock(ntsc);
        var machine = new Machine(ntsc, facts.IsRsid);
        machine.Load(facts.Load, data);

        var sids = new List<SidUse>(sidBases.Length);
        foreach (ushort address in sidBases)
            sids.Add(new SidUse(address));
        var undeclared = new SortedSet<int>();
        machine.OnIoWrite = (address, value) =>
        {
            if (address is < 0xD400 or (>= 0xD800 and < 0xDE00))
                return;
            int register = address & 0x1F, at = address & 0xFFE0;
            // Avoid capturing the address in a fresh predicate for every write.
            foreach (SidUse declared in sids)
            {
                if (declared.Base != at)
                    continue;
                declared.Write(register, value);
                return;
            }
            // The chip answers up to $D7FF again and again; only a note says that a
            // second one was meant.
            if (register is 4 or 11 or 18 && (value & 1) != 0 && (value & 0xF0) != 0)
                undeclared.Add(at);
            if (at < 0xD800)
                sids[0].Write(register, value);
        };

        machine.TakesIrq = !called;
        if (!called)
        {
            if (facts.IsRsid || timed)
                machine.EnableTimerInterrupt();
            else
                machine.EnableRasterInterrupt();
        }

        machine.SetBank(facts.IsRsid ? 0x37 : BankFor(facts.Init));
        onFrame?.Invoke(machine);
        RunRoutine(machine, facts.Init, (byte)(song - 1), (long)(InitSeconds * clock), cancel);
        bool initReturns = machine.IsIdle;
        bool initJammed = machine.Cpu.Jammed;
        foreach (SidUse sid in sids)
            sid.EndInit();
        long initCycles = machine.Cycles;
        if (initReturns)
        {
            machine.Cpu.InterruptsOff = false;
            if (!facts.IsRsid && !called)
                machine.SetBank(0x37);
        }

        // From here on the song.
        if (length > Longest)
            length = Longest;
        long start = machine.Cycles, end = start + (long)(length.TotalSeconds * clock);
        long busyBefore = machine.Busy, handledBefore = machine.BusyInInterrupts;
        int irqsBefore = machine.Irqs, nmisBefore = machine.Nmis;
        long calls = 0, most = 0, next = start, completedUntil = start, completedWork = 0;
        bool playReturns = true;
        if (called && initReturns)
        {
            byte bank = (byte)BankFor(facts.Play);
            while (next < end && playReturns && machine.Busy - busyBefore < MostWork)
            {
                cancel.ThrowIfCancellationRequested();
                onFrame?.Invoke(machine);
                long busy = machine.Busy;
                machine.SetBank(bank);
                RunRoutine(machine, facts.Play, 0, (long)(2 * clock), cancel);
                playReturns = machine.IsIdle;
                // A failed call has no full period. Dividing one JAM by its
                // two cycles used to report nearly half a million calls/s.
                if (!playReturns)
                    break;
                long cost = machine.Busy - busy;
                most = Math.Max(most, cost);
                completedWork += cost;
                calls++;
                next = Math.Max(machine.Cycles, next + (timed && machine.Timer.LatchA > 0 ? machine.Timer.LatchA + 1 : machine.CyclesPerFrame));
                while (machine.Cycles < next && !machine.Cpu.Jammed)
                    machine.Step(next);
                completedUntil = machine.Cycles;
            }
        }
        else
        {
            while (next < end && !machine.Cpu.Jammed && machine.Busy - busyBefore < MostWork)
            {
                cancel.ThrowIfCancellationRequested();
                onFrame?.Invoke(machine);
                long busy = machine.BusyInInterrupts;
                next += machine.CyclesPerFrame;
                while (machine.Cycles < next && !machine.Cpu.Jammed)
                    machine.Step(next);
                most = Math.Max(most, machine.BusyInInterrupts - busy);
            }
        }

        cancel.ThrowIfCancellationRequested();
        double cycles = Math.Max(1, machine.Cycles - start), seconds = cycles / clock;
        long work = called ? machine.Busy - busyBefore : machine.BusyInInterrupts - handledBefore;
        List<(int First, int Last)> written = Ranges(machine.Touched, 0x200, 0x10000, Access.Written, (facts.Load, facts.End));
        Span<Access> own = machine.Touched.AsSpan(facts.Load, facts.End - facts.Load + 1);

        return new TuneMeasurement
        {
            Song = song,
            Length = TimeSpan.FromSeconds(seconds),
            Ntsc = ntsc,
            CyclesPerLine = machine.CyclesPerLine,
            CyclesPerFrame = machine.CyclesPerFrame,
            IsCalled = called,
            CallsPerSecond = called ? calls * clock / Math.Max(1, completedUntil - start) : (machine.Irqs - irqsBefore) / seconds,
            PlayInterrupted = !playReturns,
            NmisPerSecond = (machine.Nmis - nmisBefore) / seconds,
            AverageCycles = called ? completedWork / (double)Math.Max(1, calls) : work / (cycles / machine.CyclesPerFrame),
            MostCycles = most,
            Load = work / cycles,
            InitCycles = initCycles,
            InitReturns = initReturns,
            InitJammed = initJammed,
            Jammed = machine.Cpu.Jammed,
            ZeroPage = Ranges(machine.Touched, 2, 0x100, Access.Read | Access.Written, null),
            Written = written,
            StackBytes = 0xFF - machine.LowestStack,
            DataBytes = own.Length,
            DataUsed = own.Length - own.Count(Access.None) - own.Count(Access.Written),
            DataWritten = own.Count(Access.Written) + own.Count(Access.Read | Access.Written),
            Sids = sids,
            OtherChips = OtherChips(machine.TouchedIo),
            Deviations = Deviations(facts, header, machine, written, sids, undeclared, called && !timed, initReturns, playReturns),
        };
    }

    // Init and play can each keep the CPU busy for millions of instructions
    // without returning to the cancellation check at the start of a frame.
    private static void RunRoutine(Machine machine, int address, byte a, long budget, CancellationToken cancel)
    {
        long limit = machine.Cycles + budget;
        machine.Call(address, a, interruptsOff: true);
        int steps = 0;
        while (!machine.IsIdle && !machine.Cpu.Jammed && machine.Cycles < limit)
        {
            if ((steps++ & 4095) == 0)
                cancel.ThrowIfCancellationRequested();
            machine.Step(limit);
        }
    }

    /// <summary>What the PSID format has a player switch in for a routine at an address.</summary>
    private static int BankFor(int address) => address switch { < 0xA000 => 0x37, < 0xD000 => 0x36, < 0xE000 => 0x34, _ => 0x35 };

    private static List<(int First, int Last)> Ranges(Access[] touched, int from, int to, Access wanted, (int First, int Last)? without)
    {
        List<(int First, int Last)> ranges = [];
        for (int address = from; address < to; address++)
        {
            if ((touched[address] & wanted) == 0 || (without is (int first, int last) && address >= first && address <= last))
                continue;
            if (ranges.Count > 0 && ranges[^1].Last == address - 1)
                ranges[^1] = (ranges[^1].First, address);
            else
                ranges.Add((address, address));
        }
        return ranges;
    }

    private static List<string> OtherChips(Access[] io)
    {
        bool Written(int from, int to) => io.AsSpan(from - 0xD000, to - from + 1).ContainsAny(Access.Written, Access.Read | Access.Written);

        List<string> chips = [];
        if (Written(0xD000, 0xD3FF))
            chips.Add("VIC");
        if (Written(0xD800, 0xDBFF))
            chips.Add("colour RAM");
        if (Written(0xDC00, 0xDCFF))
            chips.Add("CIA 1");
        if (Written(0xDD00, 0xDDFF))
            chips.Add("CIA 2");
        return chips;
    }

    private static List<string> Deviations(TuneFacts facts, SidHeader header, Machine machine, List<(int First, int Last)> written, List<SidUse> sids,
        SortedSet<int> undeclared, bool calledByScreen, bool initReturns, bool playReturns)
    {
        List<string> found = [];
        // Intersect the actual writes with the same driver RAM as the free: filter.
        List<(int First, int Last)> outside = [];
        foreach (var range in written)
            foreach (var ram in SidHeader.DriverRanges)
                if (range.First <= ram.Last && range.Last >= ram.First)
                    outside.Add((Math.Max(range.First, ram.First), Math.Min(range.Last, ram.Last)));
        if (facts.Version >= 2 && facts.FreeStart == 0 && outside.Count > 0)
            found.Add($"the header promises free driver RAM, but the tune writes {TuneMeasurement.Ranges(outside)}");
        if (header.FreeRange is (int first, int last)
            && outside.Where(range => range.First <= last && range.Last >= first).Select(range => (Math.Max(range.First, first), Math.Min(range.Last, last))).ToList() is { Count: > 0 } taken)
            found.Add($"it writes {TuneMeasurement.Ranges(taken)}, which the header calls free");
        if (calledByScreen && machine.Timer.TimerASet)
            found.Add($"it sets the CIA timer to {machine.Timer.LatchA + 1:N0} cycles, but the header says it is called by the screen refresh");
        if (undeclared.Count > 0)
            found.Add($"it plays notes on a SID at {string.Join(", ", undeclared.Select(at => $"${at:X4}"))}, which the header does not declare");
        foreach (SidUse sid in sids.Skip(1).Where(sid => sid.Writes == 0))
            found.Add($"this song never writes to the SID at ${sid.Base:X4} it declares");
        if (machine.Cpu.Jammed)
            found.Add($"the processor stops at ${machine.Cpu.Pc:X4}, on an instruction that jams it");
        else if (!playReturns)
            found.Add("the play routine does not return");
        else if (!initReturns && !facts.IsRsid)
            found.Add("the init routine does not return");
        return found;
    }
}
