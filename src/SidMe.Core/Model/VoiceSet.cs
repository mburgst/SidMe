using System.Numerics;

namespace SidMe.Model;

/// <summary>One voice of a tune: chip and voice from 0; voice 3 is the samples played through the volume register.</summary>
public readonly record struct Voice(int Chip, int Number)
{
    public const int PerChip = 4;
    public ulong Bit => Chip is >= 0 and < VoiceSet.MaxChips && Number is >= 0 and < PerChip
        ? 1UL << (Chip * PerChip + Number)
        : throw new ArgumentOutOfRangeException(nameof(Chip), "The SID voice is outside the supported range.");
    public bool IsSamples => Number == PerChip - 1;

    /// <summary>"1" to "3" or "Samples"; with several chips "SID 2 voice 1".</summary>
    public string Name(int chips) => chips > 1
        ? $"SID {Chip + 1} {(IsSamples ? "samples" : $"voice {Number + 1}")}"
        : IsSamples ? "samples" : $"voice {Number + 1}";
}

/// <summary>Which of a tune's voices are muted. The value of every change is a new set.</summary>
public readonly record struct VoiceSet(int Chips, ulong Muted)
{
    public const int MaxChips = 15; // PSID v5

    public IEnumerable<Voice> Voices
    {
        get
        {
            for (int chip = 0; chip < Math.Min(Chips, MaxChips); chip++)
                for (int number = 0; number < Voice.PerChip; number++)
                    yield return new Voice(chip, number);
        }
    }

    private ulong All => Chips <= 0 ? 0 : (1UL << (Math.Min(Chips, MaxChips) * Voice.PerChip)) - 1;

    /// <summary>Keep the remaining mutes, but release a solo whose chip was removed.</summary>
    internal VoiceSet WithChips(int chips)
    {
        var installed = new VoiceSet(chips, 0);
        ulong muted = Muted & installed.All;
        bool lostSolo = muted == installed.All && BitOperations.IsPow2(All & ~Muted);
        return installed with { Muted = lostSolo ? 0 : muted };
    }

    public bool IsMuted(Voice voice) => (Muted & voice.Bit) != 0;

    /// <summary>Whether this voice is the only one heard.</summary>
    public bool IsSolo(Voice voice) => Muted == (All & ~voice.Bit);

    public VoiceSet Toggle(Voice voice) => this with { Muted = Muted ^ voice.Bit };

    /// <summary>This voice alone, or all of them again when it already was alone.</summary>
    public VoiceSet Solo(Voice voice) => this with { Muted = IsSolo(voice) ? 0 : All & ~voice.Bit };

    internal string Status()
    {
        int muted = BitOperations.PopCount(Muted & All);
        int total = BitOperations.PopCount(All);
        return muted > 2 && muted < total - 1 ? $"{muted} of {total} voices muted." : Describe();
    }

    public string Describe()
    {
        if (Muted == 0)
            return "All voices play.";
        ulong heard = All & ~Muted;
        if (heard == 0)
            return "All voices are muted.";
        static Voice First(ulong mask)
        {
            int bit = BitOperations.TrailingZeroCount(mask);
            return new Voice(bit / Voice.PerChip, bit % Voice.PerChip);
        }
        if (BitOperations.IsPow2(heard))
            return $"Only {First(heard).Name(Chips)} plays.";
        if (BitOperations.IsPow2(Muted))
            return $"Muted: {First(Muted).Name(Chips)}.";
        VoiceSet set = this;
        return $"Muted: {string.Join(", ", Voices.Where(set.IsMuted).Select(voice => voice.Name(set.Chips)))}.";
    }
}
