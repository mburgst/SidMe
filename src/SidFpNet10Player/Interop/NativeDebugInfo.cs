using System.Runtime.InteropServices;
using System.Text;

namespace SidFpNet10Player.Interop;

// Natural alignment, matching the native SidFpDebugInfo. The old Pack = 1 gave
// the same offsets only because no field in that struct needs padding; it would
// have diverged silently the first time a field was reordered.
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct NativeDebugInfo
{
    public ulong CallbackCount;
    public ulong RenderChunkCount;
    public int LastPlayFrames;
    public int LastMixedSamples;
    public int LastBufferBytes;
    public int LastDeviceStartResult;
    public int Playing;
    public uint InstalledSids;
    public uint QueueSamples;
    public uint Underruns;
    public fixed byte LastError[256];

    public string LastErrorString
    {
        get
        {
            fixed (byte* ptr = LastError)
            {
                int length = 0;
                while (length < 256 && ptr[length] != 0)
                    length++;

                return length == 0 ? string.Empty : Encoding.UTF8.GetString(ptr, length);
            }
        }
    }
}
