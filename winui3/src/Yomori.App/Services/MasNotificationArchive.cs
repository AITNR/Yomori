using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace Yomori.Services;

/// <summary>
/// Archives the inline notification images that AUTO-MAS sends over its notification RPC.
///
/// <para>AUTO-MAS d6f9081 builds <c>HistoryWrite</c> with path-backed attachments, but
/// <c>HistorySession</c> and <c>remote_runner.py</c> strip them before the worker boundary.
/// There is no portable byte transport for history paths, so this archive never opens a
/// path supplied by a worker. The only accepted source is a bounded, inline base64 image
/// from an actual notification payload.</para>
///
/// <para>The returned descriptors contain only host-generated metadata and an account-relative
/// path. Callers should pass the per-account directory, never a shared accounts root.</para>
/// </summary>
internal static class MasNotificationArchive
{
    private const int MaxImages = 4;
    private const int MaxImageBytes = 4 * 1024 * 1024;
    private const int MaxTotalBytes = 8 * 1024 * 1024;
    private const int MaxBase64Chars = ((MaxImageBytes + 2) / 3) * 4;
    private const string AttachmentDirectoryName = "attachments";

    /// <summary>
    /// Captures legal inline images from a MAS notification RPC payload.
    /// This method never creates a Toast or a notification-center entry; the master controller
    /// decides once whether to notify under its existing preferences.
    /// </summary>
    /// <param name="accountDirectory">
    /// The resolved per-account data directory. Must be an absolute, non-root path. Files are
    /// written only below <c>attachments</c> inside this directory.
    /// </param>
    /// <param name="payload">
    /// A MAS RPC data object, a direct packed <c>NotifyPayload</c>, or an RPC call envelope.
    /// Recognized shapes match AUTO-MAS d6f9081: <c>payload.images</c> for
    /// <c>notify</c>/<c>statistics</c>, nested <c>images.images</c> for <c>proxy_result</c>,
    /// and a direct <c>images</c> array.
    /// </param>
    /// <param name="remote">
    /// When true, any path-backed history attachment is rejected outright because the remote
    /// worker boundary has no reliable transport for it. Inline image bytes remain valid.
    /// </param>
    internal static JsonArray Capture(string accountDirectory, JsonObject payload, bool remote)
    {
        var result = new JsonArray();
        if (payload is null || string.IsNullOrWhiteSpace(accountDirectory)) return result;
        try
        {
            var source = UnwrapSource(payload);
            if (remote && HasPathBackedAttachments(source)) return result;

            var images = CollectImages(source);
            if (images.Count == 0) return result;
            if (!TryResolveAccountRoot(accountDirectory, out var accountRoot)) return result;
            if (!TryEnsureAttachmentDirectory(accountRoot, out var attachmentDirectory)) return result;

            var totalBytes = 0;
            var accepted = 0;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var inspected = Math.Min(images.Count, MaxImages);
            for (var index = 0; index < inspected && accepted < MaxImages; index++)
            {
                if (!TryReadInlineImage(images[index], MaxTotalBytes - totalBytes,
                        out var mimeType, out var extension, out var bytes, out var hash))
                    continue;

                var hashText = Convert.ToHexString(hash).ToLowerInvariant();
                if (!seen.Add(hashText)) continue;

                var fileName = hashText + extension;
                if (!TryWriteArchiveFile(attachmentDirectory, fileName, hash, bytes)) continue;

                totalBytes += bytes.Length;
                accepted++;
                result.Add(new JsonObject
                {
                    ["id"] = hashText[..32],
                    ["kind"] = "image",
                    ["role"] = "notification",
                    ["display_name"] = "通知图片 " + accepted,
                    ["mime_type"] = mimeType,
                    ["relative_path"] = AttachmentDirectoryName + "/" + fileName,
                    ["byte_size"] = bytes.Length,
                    ["sha256"] = hashText,
                    ["available"] = true,
                    ["saved_via"] = "copy",
                });
            }
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException or
                                      NotSupportedException or IOException or UnauthorizedAccessException)
        {
            FailureLog.Write("mas.notification.archive", error, level: FailureLog.Level.Warning);
            return result;
        }

        return result;
    }

    private static JsonObject UnwrapSource(JsonObject payload)
    {
        if (payload["method"] is JsonValue methodNode &&
            methodNode.TryGetValue<string>(out var method) &&
            !string.IsNullOrWhiteSpace(method) &&
            payload["data"] is JsonObject rpcData)
        {
            return rpcData;
        }

        if (payload["data"] is JsonObject data &&
            payload["payload"] is null &&
            payload["images"] is null &&
            (data["payload"] is not null || data["images"] is not null))
        {
            return data;
        }

        return payload;
    }

    private static bool HasPathBackedAttachments(JsonObject source)
    {
        if (HasAnyAttachments(source["attachments"])) return true;
        if (source["record"] is JsonObject record && HasAnyAttachments(record["attachments"])) return true;
        if (source["records"] is JsonArray records)
        {
            foreach (var item in records)
            {
                if (item is JsonObject recordEntry && HasAnyAttachments(recordEntry["attachments"]))
                    return true;
            }
        }
        return false;
    }

    private static bool HasAnyAttachments(JsonNode? node) => node is JsonArray { Count: > 0 };

    private static List<JsonObject> CollectImages(JsonObject source)
    {
        var arrays = new List<JsonArray>();

        void AddImages(JsonNode? node)
        {
            JsonArray? array = node switch
            {
                JsonArray direct => direct,
                JsonObject packed when packed["images"] is JsonArray nested => nested,
                _ => null,
            };
            if (array is null || arrays.Contains(array)) return;
            arrays.Add(array);
        }

        if (source["payload"] is JsonObject payload)
            AddImages(payload["images"]);
        AddImages(source["images"]);

        var images = new List<JsonObject>();
        foreach (var array in arrays)
        {
            var inspected = 0;
            foreach (var item in array)
            {
                if (++inspected > MaxImages) break;
                if (item is JsonObject image) images.Add(image);
                if (images.Count >= MaxImages) return images;
            }
        }
        return images;
    }

    private static bool TryResolveAccountRoot(string accountDirectory, out string root)
    {
        root = string.Empty;
        if (!Path.IsPathFullyQualified(accountDirectory)) return false;

        var resolved = Path.GetFullPath(accountDirectory);
        var trimmed = resolved.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var volumeRoot = Path.GetPathRoot(resolved)?.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (trimmed.Length == 0 ||
            string.Equals(trimmed, volumeRoot, StringComparison.OrdinalIgnoreCase) ||
            File.Exists(resolved) ||
            IsReparsePoint(resolved))
            return false;

        root = resolved;
        return true;
    }

    private static bool TryEnsureAttachmentDirectory(string accountRoot, out string attachmentDirectory)
    {
        attachmentDirectory = string.Empty;
        Directory.CreateDirectory(accountRoot);
        if (IsReparsePoint(accountRoot)) return false;

        var directory = Path.Combine(accountRoot, AttachmentDirectoryName);
        Directory.CreateDirectory(directory);
        if (IsReparsePoint(directory)) return false;

        var expectedPrefix = accountRoot.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!Path.GetFullPath(directory).StartsWith(expectedPrefix, StringComparison.OrdinalIgnoreCase))
            return false;

        attachmentDirectory = directory;
        return true;
    }

    private static bool IsReparsePoint(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch (FileNotFoundException)
        {
            FailureLog.Write("mas.notification.archive.reparse-missing", level: FailureLog.Level.Info);
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            FailureLog.Write("mas.notification.archive.reparse-missing", level: FailureLog.Level.Info);
            return false;
        }
    }

    private static bool TryReadInlineImage(JsonObject image, int remainingTotalBytes,
        out string mimeType, out string extension, out byte[] bytes, out byte[] hash)
    {
        mimeType = string.Empty;
        extension = string.Empty;
        bytes = Array.Empty<byte>();
        hash = Array.Empty<byte>();

        if (remainingTotalBytes <= 0) return false;
        if (!TryString(image, "mime_type", out var declaredMime)) return false;
        declaredMime = declaredMime.Trim().ToLowerInvariant();
        if (!TryExtensionForMime(declaredMime, out extension)) return false;

        if (image["data"] is not JsonValue dataNode ||
            !dataNode.TryGetValue<string>(out var encoded) ||
            string.IsNullOrEmpty(encoded) ||
            encoded.Length > MaxBase64Chars)
            return false;

        var limit = Math.Min(MaxImageBytes, remainingTotalBytes);
        if (!TryDecodeBase64(encoded, limit, out bytes)) return false;

        var detected = DetectMime(bytes);
        if (detected is null || !string.Equals(detected, declaredMime, StringComparison.Ordinal))
            return false;

        mimeType = detected;
        hash = SHA256.HashData(bytes);
        return true;
    }

    private static bool TryString(JsonObject source, string name, out string value)
    {
        value = string.Empty;
        if (source[name] is not JsonValue node ||
            !node.TryGetValue<string>(out var text) ||
            text is null)
            return false;
        value = text;
        return true;
    }

    private static bool TryExtensionForMime(string mimeType, out string extension)
    {
        extension = mimeType switch
        {
            "image/png" => ".png",
            "image/jpeg" => ".jpg",
            "image/gif" => ".gif",
            "image/webp" => ".webp",
            _ => string.Empty,
        };
        return extension.Length > 0;
    }

    private static string? DetectMime(byte[] bytes)
    {
        ReadOnlySpan<byte> data = bytes;
        if (data.Length >= 8 &&
            data[0] == 0x89 && data[1] == 0x50 && data[2] == 0x4E && data[3] == 0x47 &&
            data[4] == 0x0D && data[5] == 0x0A && data[6] == 0x1A && data[7] == 0x0A)
            return "image/png";
        if (data.Length >= 3 && data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF)
            return "image/jpeg";
        if (data.Length >= 6 &&
            data[0] == (byte)'G' && data[1] == (byte)'I' && data[2] == (byte)'F' &&
            data[3] == (byte)'8' && (data[4] == (byte)'7' || data[4] == (byte)'9') &&
            data[5] == (byte)'a')
            return "image/gif";
        if (data.Length >= 12 &&
            data[0] == (byte)'R' && data[1] == (byte)'I' && data[2] == (byte)'F' && data[3] == (byte)'F' &&
            data[8] == (byte)'W' && data[9] == (byte)'E' && data[10] == (byte)'B' && data[11] == (byte)'P')
            return "image/webp";
        return null;
    }

    private static bool TryDecodeBase64(string encoded, int maxBytes, out byte[] bytes)
    {
        bytes = Array.Empty<byte>();
        if (encoded.Length == 0 || (encoded.Length & 3) != 0) return false;
        if (!HasCanonicalBase64(encoded)) return false;

        var padding = encoded[^1] == '=' ? (encoded[^2] == '=' ? 2 : 1) : 0;
        var size = (long)(encoded.Length / 4) * 3 - padding;
        if (size <= 0 || size > maxBytes || size > MaxImageBytes) return false;

        var buffer = new byte[(int)size];
        if (!Convert.TryFromBase64String(encoded, buffer, out var written) || written != buffer.Length)
            return false;
        bytes = buffer;
        return true;
    }

    private static bool HasCanonicalBase64(string text)
    {
        var dataLength = text.Length;
        if (text[^1] == '=') dataLength--;
        if (dataLength > 0 && text[dataLength - 1] == '=') dataLength--;

        for (var index = 0; index < dataLength; index++)
        {
            var ch = text[index];
            if (ch is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '+' or '/')
                continue;
            return false;
        }

        for (var index = dataLength; index < text.Length; index++)
        {
            if (text[index] != '=') return false;
        }
        return true;
    }

    private static bool TryWriteArchiveFile(string directory, string fileName, byte[] expectedHash, byte[] bytes)
    {
        var path = Path.Combine(directory, fileName);
        try
        {
            if (File.Exists(path))
            {
                if (IsReparsePoint(path)) return false;
                var info = new FileInfo(path);
                if (info.Length == bytes.Length)
                {
                    using var existing = new FileStream(path, FileMode.Open, FileAccess.Read,
                        FileShare.Read, 64 * 1024, FileOptions.SequentialScan);
                    var existingHash = SHA256.HashData(existing);
                    if (CryptographicOperations.FixedTimeEquals(existingHash, expectedHash)) return true;
                }
            }

            var temp = Path.Combine(directory, "." + fileName + "." + Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write,
                           FileShare.None, 64 * 1024, FileOptions.WriteThrough))
                {
                    stream.Write(bytes);
                    stream.Flush(flushToDisk: true);
                }

                if (IsReparsePoint(directory) || IsReparsePoint(path)) return false;
                File.Move(temp, path, overwrite: true);
                return true;
            }
            finally
            {
                try
                {
                    if (File.Exists(temp)) File.Delete(temp);
                }
                catch (IOException)
                {
                    FailureLog.Write("mas.notification.archive.cleanup", level: FailureLog.Level.Info);
                }
                catch (UnauthorizedAccessException)
                {
                    FailureLog.Write("mas.notification.archive.cleanup", level: FailureLog.Level.Info);
                }
            }
        }
        catch (IOException)
        {
            FailureLog.Write("mas.notification.archive.write", level: FailureLog.Level.Warning);
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            FailureLog.Write("mas.notification.archive.write", level: FailureLog.Level.Warning);
            return false;
        }
    }
}
