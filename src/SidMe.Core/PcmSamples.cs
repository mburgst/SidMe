namespace SidMe;

/// <summary>
/// Append-only interleaved PCM. The sole writer fills the next chunk before
/// publishing it under the cache lock. Readers only see the published prefix.
/// </summary>
internal sealed class PcmSamples(ulong target = 0)
{
    public const int BlockSamples = 65_536;
    private readonly short[][] _blocks = new short[checked((int)((target + BlockSamples - 1) / BlockSamples))][];
    private ulong _staged;

    public ulong Size { get; private set; }
    public ulong Capacity { get; private set; }
    public short this[ulong position]
    {
        get
        {
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(position, Size);
            return _blocks[position / BlockSamples][position % BlockSamples];
        }
    }

    public void Stage(ReadOnlySpan<short> input)
    {
        if ((ulong)input.Length > target - Size)
            throw new InvalidOperationException("PCM render exceeds cache target.");

        ulong position = Size;
        while (!input.IsEmpty)
        {
            int offset = (int)(position % BlockSamples);
            ref short[] block = ref _blocks[position / BlockSamples];
            if (block is null)
            {
                int length = (int)Math.Min(BlockSamples, target - position);
                block = GC.AllocateUninitializedArray<short>(length);
                Capacity += (uint)length;
            }
            int count = Math.Min(input.Length, block.Length - offset);
            input[..count].CopyTo(block.AsSpan(offset));
            input = input[count..];
            position += (uint)count;
        }
        _staged = position;
    }

    public void Publish() => Size = _staged;

    // A shortened complete mix can share all its blocks, including the last
    // partial one. The writer has already stopped and neither mix will grow.
    public PcmSamples Prefix(ulong length)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(length, Size);
        var prefix = new PcmSamples(length) { Size = length, Capacity = length, _staged = length };
        Array.Copy(_blocks, prefix._blocks, prefix._blocks.Length);
        return prefix;
    }

    // One contiguous run, stopping at the current block or the visible end.
    public ReadOnlySpan<short> Read(ulong position, int count = BlockSamples)
    {
        if (position >= Size)
            return [];
        int offset = (int)(position % BlockSamples);
        int run = (int)Math.Min((ulong)Math.Min(count, BlockSamples - offset), Size - position);
        return _blocks[position / BlockSamples].AsSpan(offset, run);
    }
}
