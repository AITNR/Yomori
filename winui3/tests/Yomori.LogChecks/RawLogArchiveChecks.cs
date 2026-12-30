using System.Text.Json;
using Yomori.Services;

internal static class RawLogArchiveChecks
{
    private static void Require(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }

    internal static void Check()
    {
        var root = Path.Combine(Path.GetTempPath(), "raw-log-check-" + Guid.NewGuid().ToString("N"));
        try
        {
            byte[] original = [0xef, 0xbb, 0xbf, 0, 0xff, 0x0d, 0x0a, 0x41];
            var archive = new RawLogArchive(root, "local", "aabbccddee11", "fixture-generation", available: true);
            archive.Begin();
            archive.Accept(new(1, 1, "tail_begin", 0, 0));
            archive.Accept(new(1, 2, "file_begin", 1, 123, "source.log"));
            archive.Accept(new(1, 3, "data", 1, 123, Data: Convert.ToBase64String(original)));
            archive.Accept(new(1, 4, "file_end", 1, 123 + original.Length, Complete: true));
            archive.Accept(new(1, 5, "tail_end", 0, 0, Complete: true));
            archive.Close("capture_ended");
            var complete = Read(Directory.GetFiles(Path.Combine(root, "local")).Single());
            Require(complete.Any(r => r.GetProperty("kind").GetString() == "file_begin" &&
                r.GetProperty("offset").GetInt64() == 123), "Baseline offset not preserved.");
            var bytes = Convert.FromBase64String(complete.Single(r => r.GetProperty("kind").GetString() == "data").GetProperty("data").GetString()!);
            Require(original.SequenceEqual(bytes), "Byte archive changed original bytes.");
            Require(complete.Last().GetProperty("allObservedRangesComplete").GetBoolean(), "Valid observed ranges incomplete.");
            var bad = new RawLogArchive(root, "bad", "aabbccddee22", "fixture-generation", available: true);
            bad.Begin();
            bad.Accept(new(1, 1, "tail_begin", 0, 0));
            bad.Accept(new(1, 3, "tail_end", 0, 0, Complete: true));
            bad.Close("capture_ended");
            Require(!Read(Directory.GetFiles(Path.Combine(root, "bad")).Single()).Any(r =>
                r.TryGetProperty("allObservedRangesComplete", out var completeValue) && completeValue.GetBoolean()),
                "Sequence gap became complete.");
            var old = new RawLogArchive(root, "old", "aabbccddee33", "fixture-generation", available: false);
            old.Begin();
            Require(Read(Directory.GetFiles(Path.Combine(root, "old")).Single()).First().GetProperty("status").GetString() ==
                "unavailable_old_agent", "Old agent was treated as byte-capable.");
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    private static JsonElement[] Read(string path) =>
        File.ReadAllLines(path).Select(line => JsonDocument.Parse(line).RootElement.Clone()).ToArray();
}
