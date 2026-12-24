using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using System.Runtime.Versioning;

namespace SidMe.Media;

/// <summary>
/// Windows' SystemMediaTransportControls, which deliver the media keys whichever
/// window has the focus. They belong to a window, and the terminal's is not ours,
/// so both user interfaces use a hidden one on a thread of its own. The interfaces
/// are called by their slots, as declared in the Windows SDK's windows.media.h:
/// the projection for .NET would add 25 MB to every package.
/// </summary>
[SupportedOSPlatform("windows10.0.10240")]
internal sealed unsafe partial class WindowsMedia : ISystemMedia
{
    private const uint WmQuit = 0x0012, WmShow = 0x8001;

    private readonly Action<MediaCommand> _command;
    private readonly ManualResetEventSlim _ready = new();
    private readonly Thread _thread;
    private readonly Lock _gate = new();
    private NowPlaying _now = NowPlaying.Nothing;
    private uint _threadId;

    /// <summary>Why the controls are not there, for the checks.</summary>
    internal string? Failure { get; private set; }

    internal bool IsReady => _ready.IsSet;

    public WindowsMedia(Action<MediaCommand> command)
    {
        _command = command;
        _thread = new Thread(Run) { IsBackground = true, Name = "Media keys" };
        _thread.Start();
    }

    public void Show(NowPlaying now)
    {
        lock (_gate)
            _now = now;
        if (_ready.IsSet)
            PostThreadMessageW(_threadId, WmShow, 0, 0);
    }

    public void At(TimeSpan position) { }

    public void Dispose()
    {
        _ready.Wait(TimeSpan.FromSeconds(1));
        if (_ready.IsSet)
            PostThreadMessageW(_threadId, WmQuit, 0, 0);
        _thread.Join(TimeSpan.FromSeconds(1));
    }

    private void Run()
    {
        nint window = 0;
        void* controls = null;
        try
        {
            Marshal.ThrowExceptionForHR(RoInitialize(1));   // multithreaded
            window = CreateWindowExW(0, "Static", "SidMe", 0x80000000, 0, 0, 0, 0, 0, 0, 0, 0);
            if (window == 0)
                throw new InvalidOperationException($"No window: {Marshal.GetLastPInvokeError()}.");

            // Makes the queue before anyone may post to it.
            PeekMessageW(out _, 0, 0, 0, 0);
            _threadId = GetCurrentThreadId();

            controls = ControlsFor(window);
            var handler = new ButtonHandler(_command);
            void* unknown = (void*)new StrategyBasedComWrappers().GetOrCreateComInterfaceForObject(handler, CreateComInterfaceFlags.None);
            try
            {
                Guid iid = typeof(IButtonPressedHandler).GUID;
                void* typed = null;
                Check(Marshal.QueryInterface((nint)unknown, in iid, out nint queried));
                typed = (void*)queried;
                long token;
                Check(((delegate* unmanaged[Stdcall]<void*, void*, long*, int>)Slot(controls, 32))(controls, typed, &token));
                Marshal.Release((nint)typed);
            }
            finally
            {
                Marshal.Release((nint)unknown);
            }
            foreach (int slot in (ReadOnlySpan<int>)[13, 15, 17, 25, 27])   // play, stop, pause, previous, next
                Put(controls, slot, (byte)1);

            _ready.Set();
            Update(controls);
            while (GetMessageW(out Message message, 0, 0, 0) > 0)
            {
                if (message.Id == WmShow && message.Window == 0)
                    Update(controls);
                else
                    DispatchMessageW(in message);
            }
            Put(controls, 11, (byte)0);
            GC.KeepAlive(handler);
        }
        catch (Exception ex)
        {
            Failure = ex.Message;
        }
        finally
        {
            if (controls != null)
                Marshal.Release((nint)controls);
            if (window != 0)
                DestroyWindow(window);
        }
    }

    private static void* ControlsFor(nint window)
    {
        nint name = String("Windows.Media.SystemMediaTransportControls");
        void* factory = null;
        try
        {
            Guid interop = new("ddb0472d-c911-4a1f-86d9-dc3d71a95f5a");
            Check(RoGetActivationFactory(name, in interop, out factory));
            Guid iid = new("99fa3ff4-1742-42a6-902e-087d41f965ec");
            void* controls;
            Check(((delegate* unmanaged[Stdcall]<void*, nint, Guid*, void**, int>)Slot(factory, 6))(factory, window, &iid, &controls));
            return controls;
        }
        finally
        {
            WindowsDeleteString(name);
            if (factory != null)
                Marshal.Release((nint)factory);
        }
    }

    private void Update(void* controls)
    {
        NowPlaying now;
        lock (_gate)
            now = _now;

        void* updater = null, music = null;
        try
        {
            Put(controls, 11, (byte)(now.HasTune ? 1 : 0));                    // IsEnabled
            Put(controls, 7, now.Playing ? 3 : now.HasTune ? 4 : 0);           // playing, paused, closed
            updater = Get(controls, 8);
            Put(updater, 7, 1);                                                // music
            music = Get(updater, 12);
            PutText(music, 7, now.Title);
            PutText(music, 11, now.Artist);
            Check(((delegate* unmanaged[Stdcall]<void*, int>)Slot(updater, 17))(updater));
        }
        catch (COMException ex)
        {
            Failure = ex.Message;
        }
        finally
        {
            if (music != null)
                Marshal.Release((nint)music);
            if (updater != null)
                Marshal.Release((nint)updater);
        }
    }

    // ---- calls by slot -----------------------------------------------------

    private static void* Slot(void* instance, int slot) => (*(void***)instance)[slot];
    private static void Check(int result) => Marshal.ThrowExceptionForHR(result);

    private static void Put(void* instance, int slot, byte value) =>
        Check(((delegate* unmanaged[Stdcall]<void*, byte, int>)Slot(instance, slot))(instance, value));

    private static void Put(void* instance, int slot, int value) =>
        Check(((delegate* unmanaged[Stdcall]<void*, int, int>)Slot(instance, slot))(instance, value));

    private static void* Get(void* instance, int slot)
    {
        void* value;
        Check(((delegate* unmanaged[Stdcall]<void*, void**, int>)Slot(instance, slot))(instance, &value));
        return value;
    }

    private static void PutText(void* instance, int slot, string text)
    {
        nint value = String(text);
        try
        {
            Check(((delegate* unmanaged[Stdcall]<void*, nint, int>)Slot(instance, slot))(instance, value));
        }
        finally
        {
            WindowsDeleteString(value);
        }
    }

    private static nint String(string text)
    {
        Check(WindowsCreateString(text, (uint)text.Length, out nint made));
        return made;
    }

    // ---- the event ---------------------------------------------------------

    /// <summary>TypedEventHandler of SystemMediaTransportControls and its ButtonPressed arguments.</summary>
    [GeneratedComInterface, Guid("0557e996-7b23-5bae-aa81-ea0d671143a4")]
    internal partial interface IButtonPressedHandler
    {
        void Invoke(nint sender, nint args);
    }

    /// <summary>Marks the handler as callable on any thread.</summary>
    [GeneratedComInterface, Guid("94ea2b94-e9cc-49e0-c0ff-ee64ca8f5b90")]
    internal partial interface IAgileObject;

    [GeneratedComClass]
    internal sealed partial class ButtonHandler(Action<MediaCommand> command) : IButtonPressedHandler, IAgileObject
    {
        public void Invoke(nint sender, nint args)
        {
            int button;
            Check(((delegate* unmanaged[Stdcall]<void*, int*, int>)Slot((void*)args, 6))((void*)args, &button));
            // With an application that says it plays, the one key arrives as Pause.
            MediaCommand? pressed = button switch
            {
                0 => MediaCommand.Play,
                1 => MediaCommand.Pause,
                2 => MediaCommand.Stop,
                6 => MediaCommand.Next,
                7 => MediaCommand.Previous,
                _ => null,
            };
            if (pressed is MediaCommand known)
                command(known);
        }
    }

    // ---- Windows -----------------------------------------------------------

    [StructLayout(LayoutKind.Sequential)]
    private struct Message
    {
        public nint Window;
        public uint Id;
        public nint WParam, LParam;
        public uint Time;
        public int X, Y;
    }

    [LibraryImport("combase.dll")] private static partial int RoInitialize(int type);
    [LibraryImport("combase.dll")] private static partial int RoGetActivationFactory(nint name, in Guid iid, out void* factory);
    [LibraryImport("combase.dll", StringMarshalling = StringMarshalling.Utf16)] private static partial int WindowsCreateString(string text, uint length, out nint made);
    [LibraryImport("combase.dll")] private static partial int WindowsDeleteString(nint text);
    [LibraryImport("kernel32.dll")] private static partial uint GetCurrentThreadId();
    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial nint CreateWindowExW(uint exStyle, string className, string name, uint style, int x, int y, int width, int height,
        nint parent, nint menu, nint instance, nint param);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool DestroyWindow(nint window);
    [LibraryImport("user32.dll")] private static partial int GetMessageW(out Message message, nint window, uint first, uint last);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool PeekMessageW(out Message message, nint window, uint first, uint last, uint remove);
    [LibraryImport("user32.dll")] private static partial nint DispatchMessageW(in Message message);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool PostThreadMessageW(uint thread, uint id, nint w, nint l);
}
