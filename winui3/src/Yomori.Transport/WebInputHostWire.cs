using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;

[assembly: InternalsVisibleTo("WebInputHostChecks")]

namespace Yomori.Transport;

// Private, ordered Bridge <-> Host stream. No generic Command, caller-supplied HWND,
// endpoint, lease or foreground override is accepted on this connection.
internal static class WebInputHostWire
{
    internal const string Role = "web-input-host-v1";
    internal static string Name(Guid workspace, string server) => LocalPipe.Name(workspace, server) + "." + Role;
}

internal sealed record InputHostHello(Guid Workspace, Guid Epoch, string Role, string Build, int Pid);
internal sealed record InputHostWelcome(InputHostHello Host, bool Available);
internal sealed record InputHostSource(Guid DeviceId, Guid ConnectionId, Guid Workspace, Guid Epoch,
    string Channel, Guid TargetGeneration)
{
    internal bool Valid => DeviceId != Guid.Empty && ConnectionId != Guid.Empty && Workspace != Guid.Empty &&
        Epoch != Guid.Empty && WebObservationHostWire.ValidChannel(Channel) && TargetGeneration != Guid.Empty;
    public override string ToString() => nameof(InputHostSource);
}

internal sealed record InputHostFrame(Guid ObservationId, long Sequence, long CapturedAt, long SentAt);
internal sealed record InputHostIntent(int Mode, [property: JsonRequired] int Key, [property: JsonRequired] bool Shift)
{
    internal bool Valid => Mode switch
    {
        1 => Key is 8 or 9 or 13 or 32 or (>= 37 and <= 40) or (>= 48 and <= 57) or (>= 65 and <= 90),
        2 or 3 => Key == 0,
        4 => Key == 0 && !Shift,
        _ => false
    };
    public override string ToString() => nameof(InputHostIntent);
}

// Sequence counts individual signals, including modifier presses/releases.
// X/Y are frame pixels or explicit relative deltas.
internal sealed record InputHostSignal(long Sequence, [property: JsonRequired] int Kind,
    [property: JsonRequired] int X, [property: JsonRequired] int Y)
{
    internal const int ShiftDown = 0, Down = 1, Move = 2, Relative = 3, Up = 4, ShiftUp = 5;
    public override string ToString() => nameof(InputHostSignal);
}

internal sealed record InputHostCall(Guid Id, string Action, InputHostSource Source, Guid Operation = default,
    Guid Proof = default, InputHostIntent? Intent = null, InputHostSignal? Signal = null, InputHostFrame? Frame = null)
{
    internal bool Valid()
    {
        if (Id == Guid.Empty || Source is not { Valid: true }) return false;
        var empty = new InputHostCall(Id, Action, Source);
        if (Action == "inspect") return this == empty;
        if (Operation == Guid.Empty || Proof == Guid.Empty) return false;
        var owner = empty with { Operation = Operation, Proof = Proof };
        return Action switch
        {
            "owns" or "vacate" or "verify" => this == owner,
            "occupy" or "pulse" => Frame != null && this == (owner with { Frame = Frame }),
            "approve" => Intent is { Valid: true } && Frame != null && Signal == null,
            "submit" => Intent is { Valid: true } && Frame != null && Signal is { Sequence: > 0, Kind: >= 0 and <= 3 },
            "release" => Intent is { Valid: true } && Frame == null && Signal is { Sequence: > 0, Kind: 4 or 5 },
            _ => false
        };
    }
    public override string ToString() => nameof(InputHostCall);
}

internal sealed record InputHostReply(Guid Id, bool Ok, InputHostTarget? Target = null);
internal sealed record InputHostTarget(Guid Proof, string ConfigVersion, string Host, string Account,
    int Session, Guid AgentGeneration, int Process, long ProcessStarted, long Window, int ViewerProcess,
    long ViewerWindow, Guid Instance, Guid ViewerLease, Guid Binding, InputHostSurface Surface)
{
    public override string ToString() => nameof(InputHostTarget);
}

// Both rectangles are in physical screen pixels in the selected session. A DWM frame
// may include non-client pixels. Neither DPI nor the browser pixel ratio is a scale here.
internal sealed record InputHostSurface(long Monitor, int Dpi, int Left, int Top, int Width, int Height,
    int ClientLeft, int ClientTop, int ClientWidth, int ClientHeight)
{
    internal bool Valid => Monitor != 0 && Dpi > 0 && Width is >= 1 and <= 8192 && Height is >= 1 and <= 8192 &&
        ClientWidth > 0 && ClientHeight > 0 && ClientLeft >= Left && ClientTop >= Top &&
        (long)ClientLeft + ClientWidth <= (long)Left + Width && (long)ClientTop + ClientHeight <= (long)Top + Height &&
        (long)Left + Width - 1 <= int.MaxValue && (long)Top + Height - 1 <= int.MaxValue;

    internal bool TryClient(int x, int y, out int cx, out int cy)
    {
        cx = cy = 0;
        long px = (long)Left + x - ClientLeft, py = (long)Top + y - ClientTop;
        if (!Valid || px < 0 || py < 0 || px >= ClientWidth || py >= ClientHeight) return false;
        cx = (int)px;
        cy = (int)py;
        return true;
    }
    public override string ToString() => nameof(InputHostSurface);
}
