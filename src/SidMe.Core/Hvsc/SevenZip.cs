using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using SidMe.Interop;

namespace SidMe.Hvsc;

/// <summary>Reads .7z archives, through the bridge's decoder.</summary>
internal static unsafe class SevenZip
{
    /// <param name="path">The file's path in the archive, with forward slashes.</param>
    /// <param name="data">Its contents, only valid during the call.</param>
    public delegate void FileFound(string path, ReadOnlySpan<byte> data);

    private sealed class Job(FileFound file, Action<long> position, CancellationToken cancel)
    {
        public Exception? Failure { get; private set; }

        public bool Hear(ushort* name, int nameLength, byte* data, ulong size)
        {
            // An exception must not cross the native frames below.
            try
            {
                cancel.ThrowIfCancellationRequested();
                if (name is null)
                    position((long)size);
                else
                    file(new string((char*)name, 0, nameLength).Replace('\\', '/'), new ReadOnlySpan<byte>(data, checked((int)size)));
                return true;
            }
            catch (Exception ex)
            {
                Failure = ex;
                return false;
            }
        }
    }

    /// <summary>
    /// Hands every file of the archive to <paramref name="file"/>. The decoder unpacks
    /// a whole block before its first file, so <paramref name="position"/> hears how
    /// far it has read. Whatever either throws ends the unpacking and is thrown again.
    /// </summary>
    public static void Unpack(string archive, FileFound file, Action<long> position, CancellationToken cancel)
    {
        var job = new Job(file, position, cancel);
        GCHandle handle = GCHandle.Alloc(job);
        int result;
        try
        {
            result = SidFpNative.Unpack7z(archive, &Hear, GCHandle.ToIntPtr(handle));
        }
        finally
        {
            handle.Free();
        }

        if (job.Failure is Exception failure)
            ExceptionDispatchInfo.Throw(failure);
        if (result != 0)
        {
            throw new InvalidDataException(result switch
            {
                -1 => "The archive could not be read.",
                -3 => "The archive is packed in a way SidMe cannot read.",
                -4 => "There is not enough memory to unpack the archive.",
                _ => "The archive is damaged.",
            });
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Hear(IntPtr context, ushort* name, int nameLength, byte* data, ulong size) =>
        ((Job)GCHandle.FromIntPtr(context).Target!).Hear(name, nameLength, data, size) ? 0 : 1;
}
