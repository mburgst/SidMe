namespace SidMe.Measure;

/// <summary>What the processor is connected to.</summary>
internal interface IBus
{
    byte Read(int address);
    void Write(int address, byte value);
}

/// <summary>
/// A 6510 that runs instruction by instruction and counts the cycles each takes,
/// page crossings included. The undocumented instructions are there, because play
/// routines use them; the few whose result depends on the chip's temperature give
/// what they usually give. It measures; the emulation that is heard is libsidplayfp's.
/// </summary>
internal sealed class Cpu6510(IBus bus)
{
    private const int Carry = 1, Zero = 2, NoInterrupt = 4, Decimal = 8, Break = 16, Unused = 32, Overflow = 64, Negative = 128;

    private byte _a, _x, _y, _s = 0xFF;
    private int _p = NoInterrupt | Unused;
    private int _pc;
    private int _cycles;

    public int Pc { get => _pc; set => _pc = value & 0xFFFF; }
    public byte A { get => _a; set => _a = value; }
    public byte X { get => _x; set => _x = value; }
    public byte Y { get => _y; set => _y = value; }
    public byte S { get => _s; set => _s = value; }
    public int P => _p;

    /// <summary>It has met one of the instructions that stop the processor for good.</summary>
    public bool Jammed { get; private set; }

    public bool InterruptsOff
    {
        get => (_p & NoInterrupt) != 0;
        set => _p = value ? _p | NoInterrupt : _p & ~NoInterrupt;
    }

    public void Push(int value)
    {
        bus.Write(0x100 | _s, (byte)value);
        _s--;
    }

    /// <summary>Goes to the routine the vector names; 7 cycles.</summary>
    public int Interrupt(int vector)
    {
        Push(_pc >> 8);
        Push(_pc);
        Push((_p | Unused) & ~Break);
        InterruptsOff = true;
        _pc = Word(vector);
        return 7;
    }

    private byte Read(int address) => bus.Read(address & 0xFFFF);
    private int Word(int address) => Read(address) | Read(address + 1) << 8;
    private byte Pull() => Read(0x100 | ++_s);

    private byte Fetch()
    {
        byte value = bus.Read(_pc);
        _pc = (_pc + 1) & 0xFFFF;
        return value;
    }

    private int FetchWord() => Fetch() | Fetch() << 8;

    // ---- addressing --------------------------------------------------------

    private int ZeroPage() => Fetch();
    private int ZeroPageX() => (Fetch() + _x) & 0xFF;
    private int ZeroPageY() => (Fetch() + _y) & 0xFF;
    private int Indexed(int from, int index, bool crossingCosts)
    {
        int to = from + index;
        if (crossingCosts && (from ^ to) >> 8 != 0)
            _cycles++;
        return to & 0xFFFF;
    }

    private int AbsoluteX(bool crossingCosts) => Indexed(FetchWord(), _x, crossingCosts);
    private int AbsoluteY(bool crossingCosts) => Indexed(FetchWord(), _y, crossingCosts);
    private int Pointer(int at) => Read(at & 0xFF) | Read((at + 1) & 0xFF) << 8;
    private int IndirectX() => Pointer(Fetch() + _x);
    private int IndirectY(bool crossingCosts) => Indexed(Pointer(Fetch()), _y, crossingCosts);

    /// <summary>The operand address for the columns of the opcode table that share their pattern.</summary>
    private int Operand(int opcode, bool crossingCosts) => (opcode & 0x1F) switch
    {
        0x00 or 0x02 or 0x09 or 0x0B => throw new InvalidOperationException(),
        0x01 or 0x03 => IndirectX(),
        0x04 or 0x05 or 0x06 or 0x07 => ZeroPage(),
        0x0C or 0x0D or 0x0E or 0x0F => FetchWord(),
        0x11 or 0x13 => IndirectY(crossingCosts),
        0x14 or 0x15 => ZeroPageX(),
        0x16 or 0x17 => (opcode & 0xC0) == 0x80 ? ZeroPageY() : ZeroPageX(),      // STX, LDX, SAX, LAX
        0x19 or 0x1B => AbsoluteY(crossingCosts),
        0x1C or 0x1D => AbsoluteX(crossingCosts),
        _ => (opcode & 0xC0) == 0x80 ? AbsoluteY(crossingCosts) : AbsoluteX(crossingCosts),
    };

    /// <summary>Cycles of a read or a store by the same columns, without a page crossing.</summary>
    private static int AccessCycles(int opcode) => (opcode & 0x1F) switch
    {
        0x01 or 0x03 => 6,
        0x04 or 0x05 or 0x06 or 0x07 => 3,
        0x11 or 0x13 => 5,
        _ => 4,
    };

    /// <summary>Cycles of an instruction that reads, changes and writes.</summary>
    private static int ModifyCycles(int opcode) => (opcode & 0x1F) switch
    {
        0x06 or 0x07 => 5,
        0x0E or 0x0F or 0x16 or 0x17 => 6,
        0x03 or 0x13 => 8,
        _ => 7,
    };

    // ---- operations --------------------------------------------------------

    private void Flag(int flag, bool on) => _p = on ? _p | flag : _p & ~flag;

    private byte Result(int value)
    {
        byte result = (byte)value;
        _p = (_p & ~(Zero | Negative)) | (result == 0 ? Zero : 0) | (result & Negative);
        return result;
    }

    private void Compare(int register, int value)
    {
        Flag(Carry, register >= value);
        Result(register - value);
    }

    private void Add(int value)
    {
        int carry = _p & Carry;
        int binary = _a + value + carry;
        if ((_p & Decimal) == 0)
        {
            Flag(Overflow, (~(_a ^ value) & (_a ^ binary) & 0x80) != 0);
            Flag(Carry, binary > 0xFF);
            _a = Result(binary);
            return;
        }

        // The NMOS chip takes Z from the binary sum, N and V from the half-corrected one.
        int low = (_a & 0x0F) + (value & 0x0F) + carry;
        if (low > 9)
            low = ((low + 6) & 0x0F) + 0x10;
        int sum = (_a & 0xF0) + (value & 0xF0) + low;
        Flag(Zero, (binary & 0xFF) == 0);
        Flag(Negative, (sum & 0x80) != 0);
        Flag(Overflow, (~(_a ^ value) & (_a ^ sum) & 0x80) != 0);
        if (sum > 0x9F)
            sum += 0x60;
        Flag(Carry, sum > 0xFF);
        _a = (byte)sum;
    }

    private void Subtract(int value)
    {
        int borrow = 1 - (_p & Carry);
        int binary = _a - value - borrow;
        int low = (_a & 0x0F) - (value & 0x0F) - borrow;
        int high = (_a & 0xF0) - (value & 0xF0);
        Flag(Overflow, ((_a ^ value) & (_a ^ binary) & 0x80) != 0);
        Flag(Carry, binary >= 0);
        byte result = Result(binary);
        if ((_p & Decimal) != 0)
        {
            if (low < 0)
            {
                low = (low - 6) & 0x0F;
                high -= 0x10;
            }
            if (high < 0)
                high -= 0x60;
            result = (byte)(high | low);
        }
        _a = result;
    }

    private byte ShiftLeft(byte value)
    {
        Flag(Carry, value >= 0x80);
        return Result(value << 1);
    }

    private byte ShiftRight(byte value)
    {
        Flag(Carry, (value & 1) != 0);
        return Result(value >> 1);
    }

    private byte RotateLeft(byte value)
    {
        int carry = _p & Carry;
        Flag(Carry, value >= 0x80);
        return Result(value << 1 | carry);
    }

    private byte RotateRight(byte value)
    {
        int carry = (_p & Carry) << 7;
        Flag(Carry, (value & 1) != 0);
        return Result(value >> 1 | carry);
    }

    private void Branch(bool taken)
    {
        int offset = (sbyte)Fetch();
        _cycles = 2;
        if (!taken)
            return;
        int target = (_pc + offset) & 0xFFFF;
        _cycles += (target ^ _pc) >> 8 != 0 ? 2 : 1;
        _pc = target;
    }

    /// <summary>One of the eight accumulator operations of the opcodes ending in 01.</summary>
    private void Accumulate(int operation, int value)
    {
        switch (operation)
        {
            case 0: _a = Result(_a | value); break;
            case 1: _a = Result(_a & value); break;
            case 2: _a = Result(_a ^ value); break;
            case 3: Add(value); break;
            case 5: _a = Result(value); break;
            case 6: Compare(_a, value); break;
            case 7: Subtract(value); break;
        }
    }

    /// <summary>Runs one instruction and returns its cycles.</summary>
    public int Step()
    {
        int opcode = Fetch();
        _cycles = 2;
        switch (opcode & 3)
        {
            case 1: StepAccumulator(opcode); break;
            case 2: StepModify(opcode); break;
            case 3: StepUndocumented(opcode); break;
            default: StepControl(opcode); break;
        }
        return _cycles;
    }

    private void StepAccumulator(int opcode)
    {
        int operation = opcode >> 5;
        if ((opcode & 0x1F) == 0x09)
        {
            byte value = Fetch();
            if (operation != 4)       // $89 skips its operand
                Accumulate(operation, value);
            return;
        }

        _cycles = AccessCycles(opcode);
        if (operation == 4)
        {
            int address = Operand(opcode, crossingCosts: false);
            if ((opcode & 0x1F) is 0x11 or 0x19 or 0x1D)
                _cycles++;
            bus.Write(address, _a);
            return;
        }
        Accumulate(operation, Read(Operand(opcode, crossingCosts: true)));
    }

    private void StepModify(int opcode)
    {
        int operation = opcode >> 5;
        switch (opcode & 0x1F)
        {
            case 0x02 when opcode == 0xA2:
                _x = Result(Fetch());
                return;
            case 0x02 when opcode >= 0x80:
                Fetch();
                return;
            case 0x02 or 0x12:
                Jammed = true;
                _pc = (_pc - 1) & 0xFFFF;
                return;
            case 0x1A:
                switch (opcode)
                {
                    case 0x9A: _s = _x; break;             // TXS
                    case 0xBA: _x = Result(_s); break;     // TSX
                }
                return;
            case 0x0A:
                switch (opcode)
                {
                    case 0x8A: _a = Result(_x); break;     // TXA
                    case 0xAA: _x = Result(_a); break;     // TAX
                    case 0xCA: _x = Result(_x - 1); break; // DEX
                    case 0xEA: break;                      // NOP
                    default: _a = Shift(operation, _a); break;
                }
                return;
        }

        if (operation == 4)
        {
            _cycles = AccessCycles(opcode);
            if (opcode == 0x9E)                            // SHX
            {
                StoreHigh(_x, _y);
                return;
            }
            bus.Write(Operand(opcode, crossingCosts: false), _x);
            return;
        }
        if (operation == 5)
        {
            _cycles = AccessCycles(opcode);
            _x = Result(Read(Operand(opcode, crossingCosts: true)));
            return;
        }
        Modify(opcode, operation);
    }

    private byte Shift(int operation, byte value) => operation switch
    {
        0 => ShiftLeft(value),
        1 => RotateLeft(value),
        2 => ShiftRight(value),
        3 => RotateRight(value),
        6 => Result(value - 1),
        _ => Result(value + 1),
    };

    private byte Modify(int opcode, int operation)
    {
        _cycles = ModifyCycles(opcode);
        int address = Operand(opcode, crossingCosts: false);
        byte value = Read(address);
        // The chip writes the old value back first, which is what acknowledges an
        // interrupt with ASL $D019.
        bus.Write(address, value);
        byte result = Shift(operation, value);
        bus.Write(address, result);
        return result;
    }

    /// <summary>SHA, SHX, SHY and TAS store a register ANDed with the address's high byte plus one.</summary>
    private void StoreHigh(int value, int index)
    {
        _cycles = 5;
        int from = FetchWord();
        StoreHigh(value, from, index);
    }

    private void StoreHigh(int value, int from, int index)
    {
        int to = from + index;
        value &= (from >> 8) + 1;
        if ((from ^ to) >> 8 != 0)
            to = (to & 0xFF) | value << 8;
        bus.Write(to & 0xFFFF, (byte)value);
    }

    private void StepUndocumented(int opcode)
    {
        int operation = opcode >> 5;
        if ((opcode & 0x1F) == 0x0B)
        {
            byte value = Fetch();
            switch (operation)
            {
                case 0 or 1:                               // ANC
                    _a = Result(_a & value);
                    Flag(Carry, _a >= 0x80);
                    break;
                case 2:                                    // ALR
                    _a = ShiftRight((byte)(_a & value));
                    break;
                case 3:                                    // ARR
                    Arrange(value);
                    break;
                case 4:                                    // ANE
                    _a = Result((_a | 0xEF) & _x & value);
                    break;
                case 5:                                    // LXA
                    _a = _x = Result((_a | 0xEE) & value);
                    break;
                case 6:                                    // SBX
                    int left = (_a & _x) - value;
                    Flag(Carry, left >= 0);
                    _x = Result(left);
                    break;
                default:
                    Subtract(value);
                    break;
            }
            return;
        }

        switch (opcode)
        {
            case 0x9F:                                     // SHA, absolute
                StoreHigh(_a & _x, _y);
                return;
            case 0x93:                                     // SHA, indirect
                _cycles = 6;
                StoreHigh(_a & _x, Pointer(Fetch()), _y);
                return;
            case 0x9B:                                     // TAS
                _s = (byte)(_a & _x);
                StoreHigh(_s, _y);
                return;
            case 0xBB:                                     // LAS
                _cycles = 4;
                _a = _x = _s = Result(Read(AbsoluteY(crossingCosts: true)) & _s);
                return;
        }

        if (operation == 4)                                // SAX
        {
            _cycles = AccessCycles(opcode);
            bus.Write(Operand(opcode, crossingCosts: false), (byte)(_a & _x));
            return;
        }
        if (operation == 5)                                // LAX
        {
            _cycles = AccessCycles(opcode);
            _a = _x = Result(Read(Operand(opcode, crossingCosts: true)));
            return;
        }

        // SLO, RLA, SRE, RRA, DCP and ISC: a shift or a count, then the accumulator.
        byte changed = Modify(opcode, operation);
        Accumulate(operation, changed);
    }

    private void Arrange(byte value)
    {
        int both = _a & value;
        int result = both >> 1 | (_p & Carry) << 7;
        Result(result);
        Flag(Overflow, ((result ^ result << 1) & 0x40) != 0);
        if ((_p & Decimal) == 0)
        {
            Flag(Carry, (result & 0x40) != 0);
            _a = (byte)result;
            return;
        }

        if ((both & 0x0F) + (both & 1) > 5)
            result = (result & 0xF0) | ((result + 6) & 0x0F);
        bool carry = (both & 0xF0) + (both & 0x10) > 0x50;
        if (carry)
            result += 0x60;
        Flag(Carry, carry);
        _a = (byte)result;
    }

    private void StepControl(int opcode)
    {
        switch (opcode)
        {
            case 0x00:                                     // BRK
                Fetch();
                Push(_pc >> 8);
                Push(_pc);
                Push(_p | Unused | Break);
                InterruptsOff = true;
                _pc = Word(0xFFFE);
                _cycles = 7;
                return;
            case 0x20:                                     // JSR
                int target = Fetch();
                Push(_pc >> 8);
                Push(_pc);
                _pc = target | Read(_pc) << 8;
                _cycles = 6;
                return;
            case 0x40:                                     // RTI
                _p = (Pull() | Unused) & ~Break;
                _pc = Pull() | Pull() << 8;
                _cycles = 6;
                return;
            case 0x60:                                     // RTS
                _pc = ((Pull() | Pull() << 8) + 1) & 0xFFFF;
                _cycles = 6;
                return;
            case 0x4C:
                _pc = FetchWord();
                _cycles = 3;
                return;
            case 0x6C:                                     // JMP (...): the pointer never leaves its page
                int pointer = FetchWord();
                _pc = Read(pointer) | Read((pointer & 0xFF00) | ((pointer + 1) & 0xFF)) << 8;
                _cycles = 5;
                return;

            case 0x08: Push(_p | Unused | Break); _cycles = 3; return;
            case 0x28: _p = (Pull() | Unused) & ~Break; _cycles = 4; return;
            case 0x48: Push(_a); _cycles = 3; return;
            case 0x68: _a = Result(Pull()); _cycles = 4; return;

            case 0x18: Flag(Carry, false); return;
            case 0x38: Flag(Carry, true); return;
            case 0x58: InterruptsOff = false; return;
            case 0x78: InterruptsOff = true; return;
            case 0xB8: Flag(Overflow, false); return;
            case 0xD8: Flag(Decimal, false); return;
            case 0xF8: Flag(Decimal, true); return;

            case 0x88: _y = Result(_y - 1); return;
            case 0xA8: _y = Result(_a); return;
            case 0xC8: _y = Result(_y + 1); return;
            case 0xE8: _x = Result(_x + 1); return;
            case 0x98: _a = Result(_y); return;

            case 0xA0: _y = Result(Fetch()); return;
            case 0xC0: Compare(_y, Fetch()); return;
            case 0xE0: Compare(_x, Fetch()); return;
            case 0x80: Fetch(); return;

            case 0x10: Branch((_p & Negative) == 0); return;
            case 0x30: Branch((_p & Negative) != 0); return;
            case 0x50: Branch((_p & Overflow) == 0); return;
            case 0x70: Branch((_p & Overflow) != 0); return;
            case 0x90: Branch((_p & Carry) == 0); return;
            case 0xB0: Branch((_p & Carry) != 0); return;
            case 0xD0: Branch((_p & Zero) == 0); return;
            case 0xF0: Branch((_p & Zero) != 0); return;

            case 0x9C:                                     // SHY
                StoreHigh(_y, _x);
                return;
        }

        _cycles = AccessCycles(opcode);
        switch (opcode)
        {
            case 0x84 or 0x8C or 0x94:
                bus.Write(Operand(opcode, crossingCosts: false), _y);
                return;
            case 0xA4 or 0xAC or 0xB4 or 0xBC:
                _y = Result(Read(Operand(opcode, crossingCosts: true)));
                return;
            case 0xC4 or 0xCC:
                Compare(_y, Read(Operand(opcode, crossingCosts: false)));
                return;
            case 0xE4 or 0xEC:
                Compare(_x, Read(Operand(opcode, crossingCosts: false)));
                return;
            case 0x24 or 0x2C:                             // BIT
                byte value = Read(Operand(opcode, crossingCosts: false));
                Flag(Zero, (_a & value) == 0);
                _p = (_p & ~(Negative | Overflow)) | (value & (Negative | Overflow));
                return;
            default:                                       // the undocumented NOPs read their operand
                Read(Operand(opcode, crossingCosts: true));
                return;
        }
    }
}
