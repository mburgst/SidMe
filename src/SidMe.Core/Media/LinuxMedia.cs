using Tmds.DBus.Protocol;

namespace SidMe.Media;

/// <summary>
/// MPRIS, the freedesktop.org interface through which Linux desktops deliver the
/// media keys and show what plays: org.mpris.MediaPlayer2 on the session bus.
/// </summary>
internal sealed class LinuxMedia : ISystemMedia, IPathMethodHandler
{
    private const string Root = "org.mpris.MediaPlayer2", Player = "org.mpris.MediaPlayer2.Player", Properties = "org.freedesktop.DBus.Properties";

    private readonly Action<MediaCommand> _command;
    private readonly Lock _gate = new();
    private DBusConnection? _connection;
    private NowPlaying _now = NowPlaying.Nothing;
    private long _track, _positionUs;
    private bool _connected, _disposed;

    /// <summary>Why the bus was not joined, for the checks.</summary>
    internal string? Failure { get; private set; }

    /// <summary>Two players may run at once, so each has a name of its own.</summary>
    internal static string BusName => $"{Root}.sidme.instance{Environment.ProcessId}";

    public string Path => "/org/mpris/MediaPlayer2";
    public bool HandlesChildPaths => false;

    public LinuxMedia(Action<MediaCommand> command)
    {
        _command = command;
        _ = Task.Run(ConnectAsync);
    }

    private async Task ConnectAsync()
    {
        try
        {
            if (DBusAddress.Session is not string address)
            {
                Failure = "There is no session bus.";
                return;
            }
            var connection = new DBusConnection(address);
            lock (_gate)
            {
                if (_disposed)
                {
                    connection.Dispose();
                    return;
                }
                _connection = connection;
            }
            await connection.ConnectAsync().ConfigureAwait(false);
            connection.AddMethodHandler(this);
            await connection.RequestNameAsync(BusName, RequestNameOptions.None).ConfigureAwait(false);
            lock (_gate)
                _connected = true;
            Announce();
        }
        catch (Exception ex)
        {
            // No bus, as in a bare console or a container: no media keys then.
            Failure = ex.Message;
        }
    }

    public void Show(NowPlaying now)
    {
        lock (_gate)
        {
            if (now.Title != _now.Title || now.Artist != _now.Artist || now.Length != _now.Length)
                _track++;
            _now = now;
        }
        Announce();
    }

    public void At(TimeSpan position) => Volatile.Write(ref _positionUs, (long)position.TotalMicroseconds);

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _connected = false;
            _connection?.Dispose();
        }
    }

    private void Announce()
    {
        lock (_gate)
        {
            if (!_connected || _connection is null)
                return;
            try
            {
                using MessageWriter writer = _connection.GetMessageWriter();
                writer.WriteSignalHeader(destination: null, Path, Properties, "PropertiesChanged", "sa{sv}as");
                writer.WriteString(Player);
                writer.WriteDictionary(PlayerProperties(withPosition: false));
                writer.WriteArray(Array.Empty<string>());
                _connection.TrySendMessage(writer.CreateMessage());
            }
            catch (Exception ex)
            {
                Failure = ex.Message;
            }
        }
    }

    // ---- what the desktop asks for -----------------------------------------

    public ValueTask HandleMethodAsync(MethodContext context)
    {
        Message request = context.Request;
        string? member = request.MemberAsString;
        if (context.IsDBusIntrospectRequest)
            context.ReplyIntrospectXml([Introspection], ReadOnlySpan<string>.Empty);
        else if (request.InterfaceAsString == Properties)
            AnswerProperties(context, member);
        else if (request.InterfaceAsString == Player && CommandOf(member) is MediaCommand command)
        {
            _command(command);
            Done(context);
        }
        else if (member is "Raise" or "Quit" or "Seek" or "SetPosition" or "OpenUri")
            Done(context);   // announced as not available, so nothing is done
        else
            context.ReplyUnknownMethodError();
        return default;
    }

    private static MediaCommand? CommandOf(string? member) => member switch
    {
        "Play" => MediaCommand.Play,
        "Pause" => MediaCommand.Pause,
        "PlayPause" => MediaCommand.Toggle,
        "Stop" => MediaCommand.Stop,
        "Next" => MediaCommand.Next,
        "Previous" => MediaCommand.Previous,
        _ => null,
    };

    private static void Done(MethodContext context)
    {
        if (context.NoReplyExpected)
            return;
        using MessageWriter writer = context.CreateReplyWriter(null!);
        context.Reply(writer.CreateMessage());
    }

    private void AnswerProperties(MethodContext context, string? member)
    {
        Reader body = context.Request.GetBodyReader();
        string of = body.ReadString();
        Dictionary<string, VariantValue> all;
        lock (_gate)
            all = of == Root ? RootProperties() : of == Player ? PlayerProperties(withPosition: true) : [];

        if (member == "GetAll")
        {
            using MessageWriter writer = context.CreateReplyWriter("a{sv}");
            writer.WriteDictionary(all);
            context.Reply(writer.CreateMessage());
        }
        else if (member == "Get" && all.TryGetValue(body.ReadString(), out VariantValue value))
        {
            using MessageWriter writer = context.CreateReplyWriter("v");
            writer.WriteVariant(value);
            context.Reply(writer.CreateMessage());
        }
        else if (member == "Set")
            context.ReplyError("org.freedesktop.DBus.Error.PropertyReadOnly", "SidMe's own controls set this.");
        else
            context.ReplyError("org.freedesktop.DBus.Error.InvalidArgs", "There is no such property.");
    }

    private static Dictionary<string, VariantValue> RootProperties() => new()
    {
        ["Identity"] = "SidMe",
        ["CanQuit"] = false,
        ["CanRaise"] = false,
        ["HasTrackList"] = false,
        ["SupportedUriSchemes"] = VariantValue.Array(Array.Empty<string>()),
        ["SupportedMimeTypes"] = VariantValue.Array(Array.Empty<string>()),
    };

    private Dictionary<string, VariantValue> PlayerProperties(bool withPosition)
    {
        var track = new Dict<string, VariantValue>();
        if (_now.HasTune)
        {
            track.Add("mpris:trackid", new ObjectPath($"/org/sidme/track/{_track}"));
            track.Add("xesam:title", _now.Title);
            track.Add("xesam:artist", VariantValue.Array(new[] { _now.Artist }));
            if (_now.Length > TimeSpan.Zero)
                track.Add("mpris:length", (long)_now.Length.TotalMicroseconds);
        }

        var all = new Dictionary<string, VariantValue>
        {
            ["PlaybackStatus"] = _now.Playing ? "Playing" : _now.HasTune ? "Paused" : "Stopped",
            ["Metadata"] = track.AsVariantValue(),
            ["Rate"] = 1.0,
            ["MinimumRate"] = 1.0,
            ["MaximumRate"] = 1.0,
            ["Volume"] = 1.0,
            ["CanGoNext"] = _now.HasTune,
            ["CanGoPrevious"] = _now.HasTune,
            ["CanPlay"] = _now.HasTune,
            ["CanPause"] = _now.HasTune,
            ["CanSeek"] = false,
            ["CanControl"] = true,
        };
        // The specification keeps Position out of PropertiesChanged.
        if (withPosition)
            all["Position"] = Volatile.Read(ref _positionUs);
        return all;
    }

    private static readonly ReadOnlyMemory<byte> Introspection = """
        <interface name="org.mpris.MediaPlayer2">
          <method name="Raise"/><method name="Quit"/>
          <property name="Identity" type="s" access="read"/>
          <property name="CanQuit" type="b" access="read"/>
          <property name="CanRaise" type="b" access="read"/>
          <property name="HasTrackList" type="b" access="read"/>
          <property name="SupportedUriSchemes" type="as" access="read"/>
          <property name="SupportedMimeTypes" type="as" access="read"/>
        </interface>
        <interface name="org.mpris.MediaPlayer2.Player">
          <method name="Next"/><method name="Previous"/><method name="Pause"/><method name="PlayPause"/><method name="Stop"/><method name="Play"/>
          <method name="Seek"><arg direction="in" name="Offset" type="x"/></method>
          <method name="SetPosition"><arg direction="in" name="TrackId" type="o"/><arg direction="in" name="Position" type="x"/></method>
          <method name="OpenUri"><arg direction="in" name="Uri" type="s"/></method>
          <signal name="Seeked"><arg name="Position" type="x"/></signal>
          <property name="PlaybackStatus" type="s" access="read"/>
          <property name="Rate" type="d" access="read"/>
          <property name="Metadata" type="a{sv}" access="read"/>
          <property name="Volume" type="d" access="read"/>
          <property name="Position" type="x" access="read"/>
          <property name="MinimumRate" type="d" access="read"/>
          <property name="MaximumRate" type="d" access="read"/>
          <property name="CanGoNext" type="b" access="read"/>
          <property name="CanGoPrevious" type="b" access="read"/>
          <property name="CanPlay" type="b" access="read"/>
          <property name="CanPause" type="b" access="read"/>
          <property name="CanSeek" type="b" access="read"/>
          <property name="CanControl" type="b" access="read"/>
        </interface>
        """u8.ToArray();
}
