using System.Buffers.Binary;
using System.Text.Json;

namespace Yomori.Services;

internal sealed record ScriptAdaptationIconPackage(int Revision, string PayloadHash, IReadOnlyDictionary<string, byte[]> Icons)
{
    internal const string AssetName = "script-adaptation-icons.json";
    internal const string SignatureContext = "Yomori script adaptation icons v1\n";
    internal const int MaxIconBytes = 32 * 1024;

    internal ReadOnlyMemory<byte> Envelope { get; private init; }

    internal static ScriptAdaptationIconPackage Read(byte[] bytes, byte[] publicKey)
    {
        if (bytes.Length is < 1 or > ScriptAdaptationPackage.MaxBytes)
            throw new InvalidDataException("脚本图标包大小无效。");
        using var envelope = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 8 });
        var payload = ScriptAdaptationPackage.VerifyPayload(envelope.RootElement, publicKey, SignatureContext);
        var revision = payload.GetProperty("rev").GetInt32();
        if (payload.EnumerateObject().Count() != 3 || payload.GetProperty("schema").GetInt32() != 1 || revision <= 0)
            throw new InvalidDataException("脚本图标包格式或版本无效。");

        var icons = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var property in payload.GetProperty("icons").EnumerateObject())
        {
            var id = property.Name;
            if (icons.Count >= 512 || !IsProjectId(id)) throw new InvalidDataException("脚本图标项目 ID 无效。");
            var png = property.Value.GetBytesFromBase64();
            if (!IsValidPng(png) || !icons.TryAdd(id, png)) throw new InvalidDataException($"脚本图标无效：{id}。");
        }
        return new ScriptAdaptationIconPackage(revision, ScriptAdaptationPackage.HashPayload(payload), icons) { Envelope = bytes };
    }

    internal static bool IsProjectId(string? id) => id is { Length: > 0 and <= 64 }
        && char.IsAsciiLetterOrDigit(id[0]) && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    private static bool IsValidPng(ReadOnlySpan<byte> png)
    {
        if (png.Length is < 45 or > MaxIconBytes) return false;
        if (!png[..8].SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }) ||
            !png[8..16].SequenceEqual("\0\0\0\rIHDR"u8)) return false;
        var width = BinaryPrimitives.ReadUInt32BigEndian(png[16..]);
        var height = BinaryPrimitives.ReadUInt32BigEndian(png[20..]);
        if (width is < 32 or > 128 || height != width || png[24] != 8 || png[25] is not (2 or 6)
            || png[26] != 0 || png[27] != 0 || png[28] != 0) return false;

        var sawImageData = false;
        var chunks = png[33..];
        while (chunks.Length >= 12)
        {
            var length = BinaryPrimitives.ReadUInt32BigEndian(chunks);
            if (length > chunks.Length - 12) return false;
            var type = chunks[4..8];
            if (type.SequenceEqual("IDAT"u8)) sawImageData |= length > 0;
            if (type.SequenceEqual("IEND"u8)) return sawImageData && length == 0 && chunks.Length == 12;
            chunks = chunks[(12 + (int)length)..];
        }
        return false;
    }
}
