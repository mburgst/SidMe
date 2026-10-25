using System.Runtime.CompilerServices;
using System.Text;
using SidFpNet10Player.Text;

namespace SidFpNet10Player.Interop;

// Fixed-size char buffers inside the structs the bridge fills, one type per size,
// so the length is part of the field's type instead of a literal repeated at every
// place the buffer is decoded.
[InlineArray(32)] internal struct NativeText32 { private byte _first; }
[InlineArray(40)] internal struct NativeText40 { private byte _first; }
[InlineArray(64)] internal struct NativeText64 { private byte _first; }
[InlineArray(128)] internal struct NativeText128 { private byte _first; }
[InlineArray(256)] internal struct NativeText256 { private byte _first; }
[InlineArray(512)] internal struct NativeText512 { private byte _first; }

/// <summary>The one place a NUL-terminated native char buffer becomes a string.</summary>
internal static class NativeText
{
    /// <summary>The bytes before the first NUL, or the whole buffer when there is none.</summary>
    public static ReadOnlySpan<byte> UntilNul(ReadOnlySpan<byte> buffer)
    {
        int end = buffer.IndexOf((byte)0);
        return end < 0 ? buffer : buffer[..end];
    }

    /// <summary>Text the bridge wrote itself (errors, paths): UTF-8, and empty stays empty.</summary>
    public static string Utf8(ReadOnlySpan<byte> buffer)
    {
        ReadOnlySpan<byte> text = UntilNul(buffer);
        return text.IsEmpty ? string.Empty : Encoding.UTF8.GetString(text);
    }

    /// <summary>
    /// Text copied out of a tune: "-" when empty, otherwise decoded as PSID header
    /// text, which libsidplayfp passes through as the raw header bytes.
    /// </summary>
    public static string TuneText(ReadOnlySpan<byte> buffer)
    {
        ReadOnlySpan<byte> text = UntilNul(buffer);
        return text.IsEmpty ? "-" : SidCharset.DecodeTuneText(text);
    }
}
