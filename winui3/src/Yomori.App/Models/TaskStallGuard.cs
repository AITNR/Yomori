using System.Text.Json.Serialization;

namespace Yomori.Models;

public sealed record TaskStallGuard([property: JsonPropertyName("index")] int Index, [property: JsonPropertyName("seconds")] int Seconds);
