using System.Security.Cryptography;
using System.Text.Json;

namespace Yomori.Contracts;

// Bulk operations are conditional on the displayed inbox. The digest fits the
// existing Target field even when all 50 notifications are present.
public static class HistoryNotices
{
    public static string Version(IEnumerable<string> ids) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(ids.Order(StringComparer.Ordinal).ToArray())));
}
