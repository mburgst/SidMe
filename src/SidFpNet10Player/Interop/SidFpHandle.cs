using System.Runtime.InteropServices;

namespace SidFpNet10Player.Interop;

/// <summary>
/// Owns one native SidFpPlayer.
/// </summary>
/// <remarks>
/// The generated stubs AddRef the handle around every call that takes it, so a
/// Dispose that races a call defers sidfp_destroy until the call has returned,
/// and the player cannot be finalized in the middle of one. A raw IntPtr gave
/// neither guarantee, and the bridge's handle is a bare pointer cast with nothing
/// on the native side to catch a use after free.
/// </remarks>
internal sealed class SidFpHandle : SafeHandle
{
    public SidFpHandle() : base(IntPtr.Zero, ownsHandle: true) { }

    public override bool IsInvalid => handle == IntPtr.Zero;

    protected override bool ReleaseHandle()
    {
        SidFpNative.sidfp_destroy(handle);
        return true;
    }
}
