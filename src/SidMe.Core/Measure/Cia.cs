namespace SidMe.Measure;

/// <summary>The two timers of a CIA and their interrupts, as far as music uses them.</summary>
internal sealed class Cia
{
    private readonly byte[] _registers = new byte[16];
    private readonly int[] _latch = [0xFFFF, 0xFFFF];
    private readonly int[] _counter = [0xFFFF, 0xFFFF];
    private int _pending;
    private int _mask;

    public int LatchA { get => _latch[0]; set => _latch[0] = value; }

    /// <summary>The tune has set timer A's value itself.</summary>
    public bool TimerASet { get; set; }

    /// <summary>Asks for an interrupt until the register that says why is read.</summary>
    public bool Interrupting { get; private set; }

    /// <summary>Counts up each time timer A or B asks for an interrupt that is let through.</summary>
    public int Interrupts { get; private set; }

    /// <summary>Cycles until a timer next runs out.</summary>
    public int UntilNext => Math.Min(Runs(0) ? _counter[0] + 1 : int.MaxValue, Runs(1) ? _counter[1] + 1 : int.MaxValue);

    // Timer B can also count timer A's ends (bit 6), which Count sees to; bit 5
    // counts pulses on a pin that nothing drives here.
    private bool Runs(int timer) => (_registers[14 + timer] & (timer == 0 ? 0x21 : 0x61)) == 1;

    public void Count(int cycles)
    {
        int ends = CountTimer(0, cycles);
        if (ends > 0 && (_registers[15] & 0x61) == 0x41)
            CountTimer(1, ends, always: true);
        CountTimer(1, cycles);
        if ((_pending & _mask) != 0 && !Interrupting)
        {
            Interrupting = true;
            Interrupts++;
        }
    }

    private int CountTimer(int timer, int cycles, bool always = false)
    {
        if (!always && !Runs(timer))
            return 0;
        int ends = 0;
        while (cycles > _counter[timer])
        {
            cycles -= _counter[timer] + 1;
            _counter[timer] = _latch[timer];
            _pending |= 1 << timer;
            ends++;
            if ((_registers[14 + timer] & 8) != 0)     // once only
            {
                _registers[14 + timer] &= 0xFE;
                return ends;
            }
            // A timer left at 0 runs out every cycle; one end stands for all of them.
            if (_latch[timer] == 0)
                return ends;
        }
        _counter[timer] -= cycles;
        return ends;
    }

    public byte Read(int register)
    {
        switch (register)
        {
            case 0 or 1: return 0xFF;                  // no key, no joystick
            case 4: return (byte)_counter[0];
            case 5: return (byte)(_counter[0] >> 8);
            case 6: return (byte)_counter[1];
            case 7: return (byte)(_counter[1] >> 8);
            case 13:
                int value = _pending | (Interrupting ? 0x80 : 0);
                _pending = 0;
                Interrupting = false;
                return (byte)value;
            default: return _registers[register];
        }
    }

    public void Write(int register, byte value)
    {
        _registers[register] = value;
        switch (register)
        {
            case 4 or 6:
                int low = (register - 4) / 2;
                _latch[low] = (_latch[low] & 0xFF00) | value;
                TimerASet |= register == 4;
                break;
            case 5 or 7:
                int high = (register - 4) / 2;
                _latch[high] = (_latch[high] & 0xFF) | value << 8;
                if ((_registers[14 + high] & 1) == 0)
                    _counter[high] = _latch[high];
                TimerASet |= register == 5;
                break;
            case 13:
                _mask = (value & 0x80) != 0 ? _mask | (value & 0x1F) : _mask & ~value;
                break;
            case 14 or 15:
                if ((value & 0x10) != 0)
                    _counter[register - 14] = _latch[register - 14];
                _registers[register] = (byte)(value & ~0x10);
                break;
        }
    }
}
