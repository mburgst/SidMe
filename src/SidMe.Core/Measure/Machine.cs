namespace SidMe.Measure;

/// <summary>What was done with an address.</summary>
[Flags]
internal enum Access : byte
{
    None = 0,
    Read = 1,
    Written = 2,
}

/// <summary>
/// As much of a C64 as a play routine notices: the processor, 64 KB with the bank
/// register, the timers, the raster line, and SID registers that are written down
/// instead of sounding. The KERNAL is a stand-in of a few lines for the interrupt
/// path tunes hook into, so a measurement needs no ROM and is the same everywhere.
/// </summary>
internal sealed class Machine : IBus
{
    /// <summary>Where a routine called with <see cref="Call"/> returns to. Nothing sensible runs there.</summary>
    private const int Idle = 0;

    private const int IrqStart = 0xFF48, IrqDefault = 0xEA31, IrqEnd = 0xEA81, NmiStart = 0xFE43, NmiDefault = 0xFE47;

    private readonly byte[] _ram = new byte[0x10000];
    private readonly byte[] _kernal = new byte[0x2000];
    private readonly byte[] _io = new byte[0x1000];
    private readonly Cia _cia1 = new(), _cia2 = new();
    private readonly int _cyclesPerLine, _lines;
    private int _rasterCompare, _rasterMask, _rasterPending;
    private int _nmisSeen;
    private int _uncounted, _untilTimer;
    private int _line, _lineCycle;
    private uint _noise = 0x7FFFF8;
    private bool _recording;

    /// <summary>The stack pointer before each interrupt still being handled.</summary>
    private readonly Stack<byte> _interrupts = new();

    public Machine(bool ntsc, bool rsid)
    {
        Cpu = new Cpu6510(this);
        (_cyclesPerLine, _lines) = ntsc ? (65, 263) : (63, 312);
        // PSID starts below $100. Writing just $D012 must not inherit a set
        // ninth bit. RSID starts at line $137 with the raster IRQ disabled.
        _rasterCompare = rsid ? 0x137 : 0xFF;

        // RTS wherever a tune calls that is not one of the few below.
        Array.Fill(_kernal, (byte)0x60);
        Kernal(IrqStart, 0x48, 0x8A, 0x48, 0x98, 0x48, 0x6C, 0x14, 0x03);                  // PHA TXA PHA TYA PHA JMP ($0314)
        Kernal(IrqDefault, 0x4C, 0x7E, 0xEA);                                              // JMP $EA7E
        Kernal(0xEA7E, 0xAD, 0x0D, 0xDC, 0x68, 0xA8, 0x68, 0xAA, 0x68, 0x40);              // LDA $DC0D, then $EA81: PLA TAY PLA TAX PLA RTI
        Kernal(NmiStart, 0x78, 0x6C, 0x18, 0x03);                                          // SEI JMP ($0318)
        Kernal(NmiDefault, 0x40);
        Kernal(0xFEBC, 0x68, 0xA8, 0x68, 0xAA, 0x68, 0x40);
        Kernal(0xFFFA, NmiStart & 0xFF, NmiStart >> 8, 0xE2, 0xFC, IrqStart & 0xFF, IrqStart >> 8);

        _ram[0] = 0x2F;
        _ram[1] = 0x37;
        SetWord(0x0314, IrqDefault);
        SetWord(0x0316, IrqEnd);
        SetWord(0x0318, NmiDefault);
        _ram[0x02A6] = (byte)(ntsc ? 0 : 1);
        _cia1.LatchA = ntsc ? 0x4295 : 0x4025;
        _cia1.Write(14, 0x11);
        _io[0x011] = 0x1B;
    }

    public Cpu6510 Cpu { get; }
    public Cia Timer => _cia1;
    public int CyclesPerFrame => _cyclesPerLine * _lines;
    public int CyclesPerLine => _cyclesPerLine;

    /// <summary>Cycles since power-on, and those of them spent in the tune's code.</summary>
    public long Cycles { get; private set; }
    public long Busy { get; private set; }
    public long BusyInInterrupts { get; private set; }

    /// <summary>Whether interrupts of CIA 1 and the raster line reach the processor.</summary>
    public bool TakesIrq { get; set; }

    public int Nmis { get; private set; }
    public int Irqs { get; private set; }

    /// <summary>What the tune has done with each address of the RAM.</summary>
    public Access[] Touched { get; } = new Access[0x10000];

    /// <summary>What the tune has done with each address from $D000 to $DFFF while the chips were there.</summary>
    public Access[] TouchedIo { get; } = new Access[0x1000];

    public byte LowestStack { get; private set; } = 0xFF;

    /// <summary>Hears every write to a chip: the address and the value.</summary>
    public Action<int, byte>? OnIoWrite { get; set; }

    public bool IsIdle => Cpu.Pc == Idle;

    public byte Bank => _ram[1];

    private void Kernal(int address, params ReadOnlySpan<int> code)
    {
        foreach (int value in code)
            _kernal[address++ - 0xE000] = (byte)value;
    }

    private void SetWord(int address, int value)
    {
        _ram[address] = (byte)value;
        _ram[address + 1] = (byte)(value >> 8);
    }

    public void Load(int address, ReadOnlySpan<byte> data) => data[..Math.Min(data.Length, 0x10000 - address)].CopyTo(_ram.AsSpan(address));

    public void SetBank(int value) => _ram[1] = (byte)value;

    /// <summary>Lets the raster line ask for interrupts, as the players of a tune without a play address do.</summary>
    public void EnableRasterInterrupt() => _rasterMask = 1;

    /// <summary>Lets CIA 1 ask for them, as the C64 does from power-on.</summary>
    public void EnableTimerInterrupt() => WriteIo(0xDC0D, 0x81);

    /// <summary>Starts a routine that ends with RTS; <see cref="IsIdle"/> once it has.</summary>
    public void Call(int address, byte a, bool interruptsOff)
    {
        Cpu.S = 0xFF;
        Cpu.Push((Idle - 1) >> 8);
        Cpu.Push(Idle - 1);
        Cpu.A = a;
        Cpu.X = 0;
        Cpu.Y = 0;
        Cpu.InterruptsOff = interruptsOff;
        Cpu.Pc = address;
    }

    /// <summary>One instruction or interrupt, or while nothing runs, the wait for what comes next, up to <paramref name="until"/>.</summary>
    public void Step(long until)
    {
        bool idle = IsIdle;
        int cycles;
        if (_nmisSeen != _cia2.Interrupts)
        {
            _nmisSeen = _cia2.Interrupts;
            Nmis++;
            cycles = Interrupt(0xFFFA);
        }
        else if (TakesIrq && !Cpu.InterruptsOff && (_cia1.Interrupting || (_rasterPending & _rasterMask) != 0))
        {
            Irqs++;
            cycles = Interrupt(0xFFFE);
        }
        else if (idle)
        {
            int wait = Math.Min(_untilTimer - _uncounted, UntilRaster());
            Advance((int)Math.Clamp(until - Cycles, 1, wait));
            return;
        }
        else
        {
            _recording = true;
            cycles = Cpu.Step();
            _recording = false;
        }

        LowestStack = Math.Min(LowestStack, Cpu.S);
        Busy += cycles;
        if (_interrupts.TryPeek(out byte before))
        {
            BusyInInterrupts += cycles;
            if (Cpu.S >= before)
                _interrupts.Pop();
        }
        Advance(cycles);
    }

    private int Interrupt(int vector)
    {
        // It is over once the stack is back where it was. A handler that never comes
        // back that way, some do, is thrown out by the next one further up the stack.
        while (_interrupts.TryPeek(out byte s) && s <= Cpu.S)
            _interrupts.Pop();
        _interrupts.Push(Cpu.S);
        return Cpu.Interrupt(vector);
    }

    private int UntilRaster()
    {
        int line = _rasterCompare < _lines ? _rasterCompare : 0;
        int lines = (line - _line + _lines) % _lines;
        return lines * _cyclesPerLine - _lineCycle is > 0 and int cycles ? cycles : lines * _cyclesPerLine - _lineCycle + CyclesPerFrame;
    }

    private void Advance(int cycles)
    {
        Cycles += cycles;
        _uncounted += cycles;
        if (_uncounted >= _untilTimer)
            CountTimers();
        _lineCycle += cycles;
        while (_lineCycle >= _cyclesPerLine)
        {
            _lineCycle -= _cyclesPerLine;
            if (++_line == _lines)
                _line = 0;
            if (_line == _rasterCompare)
                _rasterPending = 1;
        }
    }

    /// <summary>Brings the timers up to date. Only when one runs out or the tune looks: counting at every instruction took most of the time.</summary>
    private void CountTimers()
    {
        _cia1.Count(_uncounted);
        _cia2.Count(_uncounted);
        _uncounted = 0;
        _untilTimer = Math.Min(_cia1.UntilNext, _cia2.UntilNext);
    }

    // ---- memory ------------------------------------------------------------

    private bool IoVisible => (_ram[1] & 3) != 0 && (_ram[1] & 4) != 0;

    public byte Read(int address)
    {
        if (address >= 0xD000)
        {
            if (address < 0xE000)
            {
                if (IoVisible)
                    return ReadIo(address);
            }
            else if ((_ram[1] & 2) != 0)
            {
                return _kernal[address - 0xE000];
            }
        }
        if (_recording)
            Touched[address] |= Access.Read;
        return _ram[address];
    }

    public void Write(int address, byte value)
    {
        if (address is >= 0xD000 and < 0xE000 && IoVisible)
        {
            WriteIo(address, value);
            return;
        }
        if (_recording)
            Touched[address] |= Access.Written;
        _ram[address] = value;
    }

    private byte ReadIo(int address)
    {
        if (_recording)
            TouchedIo[address - 0xD000] |= Access.Read;
        switch (address >> 8)
        {
            case >= 0xD0 and <= 0xD3:
                return (address & 0x3F) switch
                {
                    0x11 => (byte)((_io[0x11] & 0x7F) | (_line >> 1 & 0x80)),
                    0x12 => (byte)_line,
                    0x19 => (byte)(_rasterPending | ((_rasterPending & _rasterMask) != 0 ? 0xF0 : 0x70)),
                    0x1A => (byte)(_rasterMask | 0xF0),
                    int register => _io[register],
                };
            case >= 0xD4 and <= 0xD7:
                if ((address & 0x1F) is not (0x1B or 0x1C))
                    return 0;
                // Voice 3's output is read as a source of chance; the same one every time.
                _noise = _noise << 1 | ((_noise >> 22 ^ _noise >> 17) & 1);
                return (byte)(_noise >> 8);
            case 0xDC or 0xDD:
                CountTimers();
                return (address < 0xDD00 ? _cia1 : _cia2).Read(address & 15);
            default: return _io[address - 0xD000];
        }
    }

    private void WriteIo(int address, byte value)
    {
        if (_recording)
            TouchedIo[address - 0xD000] |= Access.Written;
        switch (address >> 8)
        {
            case >= 0xD0 and <= 0xD3:
                switch (address & 0x3F)
                {
                    case 0x11: _rasterCompare = (_rasterCompare & 0xFF) | (value & 0x80) << 1; break;
                    case 0x12: _rasterCompare = (_rasterCompare & 0x100) | value; break;
                    case 0x19: _rasterPending &= ~value; break;
                    case 0x1A: _rasterMask = value & 1; break;
                }
                _io[address & 0x3F] = value;
                break;
            case 0xDC or 0xDD:
                CountTimers();
                (address < 0xDD00 ? _cia1 : _cia2).Write(address & 15, value);
                CountTimers();    // the next end may be another one now
                break;
            default: _io[address - 0xD000] = value; break;
        }
        OnIoWrite?.Invoke(address, value);
    }
}
