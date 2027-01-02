// The storage source reports migration conflicts using an exception from the migration CLI.
global using MigrationConflict = System.InvalidOperationException;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Yomori.Backend.Windows;
using Yomori.Contracts;

namespace Yomori.Host;

// This test assembly links the production approval state machine. It has no UI identity,
// transport listener, task runner, or general-purpose program selection interface.
internal sealed partial class HostState
{
    private readonly Workspace _workspace;
    private readonly WorkspaceConfiguration _config;
    private readonly LocalCalendar _calendar;
    private readonly TimeProvider _clock = TimeProvider.System;
    private Cursor Position { get; } = new(Guid.NewGuid(), 0);
    private string? _warning;

    internal HostState(Workspace workspace)
    {
        _workspace = workspace;
        _config = new(workspace, null);
        _calendar = new(workspace, false, null, _config, static _ => false, static _ => null);
    }

    internal Guid Review(bool local, bool agent, Func<ProgramOffer, int[]> select)
    {
        if (MigrationStorage.Exists(ProgramManifestPath) || MigrationStorage.Exists(Path.Combine(_workspace.Root, "recovery-hold.json")))
            throw new InvalidOperationException();
        using var pin = _config.PinCurrent();
        var revision = _calendar.Revision;
        var version = _config.Version;
        // Do not let a stray imported task cause the picker to inspect external executables.
        var prefix = _workspace.Scripts + Path.DirectorySeparatorChar;
        if (CandidatePrograms().Any(path => !string.IsNullOrWhiteSpace(path) && Path.IsPathFullyQualified(path) &&
            !Path.GetFullPath(path).StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException();
        using var process = Process.GetCurrentProcess();
        long started = process.StartTime.ToFileTimeUtc();
        var result = OfferPrograms(Guid.NewGuid(), process.Id, started, CancellationToken.None);
        var offer = JsonSerializer.Deserialize<ProgramOffer>(result.ObjectId!) ?? throw new InvalidDataException();
        var indices = select(offer);
        _config.CheckCurrent();
        if (indices.Length == 0 || offer.Ticket == Guid.Empty || _calendar.Revision != revision || _config.Version != version)
            throw new InvalidOperationException();
        var command = new Command("settings-credential", Revision: revision, Version: version, Target: "programs",
            Enabled: true, Instance: offer.Ticket, Name: JsonSerializer.Serialize(new ProgramSelection(local, agent, indices)));
        var confirmed = ConfirmPrograms(Guid.NewGuid(), command, process.Id, started, CancellationToken.None);
        if (confirmed.Error != null || confirmed.ObjectId != offer.Ticket.ToString("N")) throw new InvalidDataException();
        return Guid.ParseExact(confirmed.ObjectId, "N");
    }
}

internal static class Program
{
    [DllImport("kernel32.dll")]
    private static extern IntPtr GetStdHandle(int handle);
    [DllImport("kernel32.dll")]
    private static extern uint GetFileType(IntPtr handle);

    private static bool Allowed(string name) => name is "HostWorker.exe" or "FirstStep.exe" or "SecondStep.exe"
        or "CleanupLauncher.exe" or "CleanupGame.exe" or "WireGame.exe";

    private static void PinWorker(MigrationLease pins, string path, string resource)
    {
        var image = MigrationStorage.Open(path);
        pins.Add(image);
        using var expected = typeof(Program).Assembly.GetManifestResourceStream(resource) ?? throw new InvalidDataException();
        if (image.Length != expected.Length || !SHA256.HashData(image).SequenceEqual(SHA256.HashData(expected)))
            throw new InvalidDataException();
    }

    private static Guid Run(Guid id, string scope, string[] names)
    {
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Yomori", "HostWorkspaces", id.ToString("N"));
        var scripts = MigrationStorage.Root(Path.Combine(root, "scripts"));
        using var marker = MigrationStorage.Open(Path.Combine(scripts, "fixture.flag"));
        if (marker.Length != 0) throw new InvalidDataException();
        using var pins = new MigrationLease();
        foreach (string file in new[] { "HostWorker.dll", "HostWorker.deps.json", "HostWorker.runtimeconfig.json" })
            PinWorker(pins, Path.Combine(scripts, file), file);
        var paths = names.Select(name => Path.Combine(scripts, name)).ToArray();
        foreach (var path in paths) PinWorker(pins, path, "HostWorker.exe");

        using var workspace = new Workspace(id);
        var images = paths.Select(Workspace.InspectProgram).ToArray();
        // A missing, ambiguous, or replaced selection fails the whole request. Ignore unrelated offers.
        return new HostState(workspace).Review(scope != "agent", scope != "local", offer => images.Select(image =>
            Enumerable.Range(0, offer.Programs.Length).Single(i => offer.Programs[i] == image)).ToArray());
    }

    public static int Main(string[] args)
    {
        const uint FileTypePipe = 3;
        if (!Console.IsOutputRedirected || GetFileType(GetStdHandle(-11)) != FileTypePipe || args.Length is < 3 or > 8 ||
            !Guid.TryParseExact(args[0], "N", out var id) || id == Guid.Empty ||
            args[1] is not ("local" or "agent" or "local-agent")) return 2;
        var names = args[2..];
        if (!names.All(Allowed) || names.Distinct(StringComparer.OrdinalIgnoreCase).Count() != names.Length) return 2;
        try
        {
            // Only the private pipe to the test driver receives the binary result. No console diagnostics.
            var launch = Run(id, args[1], names);
            using var pipe = Console.OpenStandardOutput();
            pipe.Write(launch.ToByteArray());
            return 0;
        }
        catch (Exception) { return 3; }
    }
}
