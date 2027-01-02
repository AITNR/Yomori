using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo("WebObservationHostChecks")]

namespace Yomori.Transport;

// Same-integrity Host <-> Bridge only. No browser-facing DTO, Command, task access,
// display lease, GPU subscription, video credentials or input operations on this pipe.
internal static class WebObservationHostWire
{
    internal const string Role = "web-observation-host-v1";
    internal const byte Recheck = 1, Current = 2;
    internal static string Name(Guid workspace, string server) => LocalPipe.Name(workspace, server) + "." + Role;

    internal static bool ValidChannel(string? value) => value is { Length: > 0 and <= 64 } &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
}

internal sealed record ObservationHostHello(Guid Workspace, Guid Epoch, string Role, string Build, int Pid);
internal sealed record ObservationHostWelcome(ObservationHostHello Host, bool Available);
internal sealed record ObservationHostQuery(string Channel);

// Only the trusted Host projects this identity. Rechecks cannot specify a new target.
internal sealed record ObservationHostWindow(Guid TargetGeneration, string Title, int Width, int Height,
    Guid GraphicsInstance, long Hwnd, int ProcessId, int SessionId, long ProcessCreatedUtcTicks)
{
    internal bool Valid => TargetGeneration != Guid.Empty && GraphicsInstance != Guid.Empty && Hwnd > 0 &&
        ProcessId > 0 && SessionId > 0 && ProcessCreatedUtcTicks > 0 && ProcessCreatedUtcTicks <= DateTime.MaxValue.Ticks &&
        Width is >= 64 and <= 8192 && Height is >= 64 and <= 8192 && (Width & 1) == 0 && (Height & 1) == 0 &&
        !string.IsNullOrWhiteSpace(Title) && Title.Length <= 512 && !Title.Any(c => char.IsControl(c) ||
            char.GetUnicodeCategory(c) is System.Globalization.UnicodeCategory.Format or
                System.Globalization.UnicodeCategory.LineSeparator or System.Globalization.UnicodeCategory.ParagraphSeparator);

    public override string ToString() => nameof(ObservationHostWindow);
}
