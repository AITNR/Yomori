using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Yomori.Host;

internal sealed partial class WorkspaceDelegation
{
    internal static string[] Strategies(bool input) => input ? ["auto", "absolute", "relative"] : ["auto"];

    // WorkspaceMcp validates the exact lower-case caller header before passing its Guid.
    // Neither the caller nor a local binding is ever accepted from the JSON body.
    private sealed record Request(string Action, Guid Operation, Guid Key, Guid Ticket,
        string Channel, string Scope, string Strategy, string Text)
    {
        public override string ToString() => "Workspace delegation request";

        // A receipt can reject a changed start without keeping its original command text.
        internal byte[] Fingerprint() => SHA256.HashData(Encoding.UTF8.GetBytes(
            string.Join('\0', Ticket.ToString("N"), Channel, Scope, Strategy, Text)));

        internal static Request? Parse(JsonElement args, bool input)
        {
            if (args.ValueKind != JsonValueKind.Object) return null;
            var fields = new Dictionary<string, string>(StringComparer.Ordinal);
            try
            {
                foreach (var property in args.EnumerateObject())
                {
                    if (fields.Count == 7 || property.Value.ValueKind != JsonValueKind.String ||
                        property.Value.GetString() is not { Length: > 0 and <= 800 } value ||
                        string.IsNullOrWhiteSpace(value) || value.Any(char.IsControl) ||
                        !fields.TryAdd(property.Name, value)) return null;
                }
            }
            catch (InvalidOperationException) { return null; } // Invalid UTF-16 escape in a JSON string.

            string Get(string name) => fields.GetValueOrDefault(name, "");
            Guid Id(string name) => Guid.TryParseExact(Get(name), "N", out var id) && id.ToString("N") == Get(name)
                ? id : Guid.Empty;
            var request = new Request(Get("action"), Id("operation"), Id("request"), Id("target"),
                Get("channel"), Get("scope"), Get("strategy"), Get("text"));
            bool valid = request.Action switch
            {
                "status" or "targets" => fields.Count == 1,
                "start" => fields.Count == 7 && request.Key != Guid.Empty && request.Ticket != Guid.Empty &&
                    request.Channel.Length is > 0 and <= 64 && request.Scope is "window" or "desktop" &&
                    Strategies(input).Contains(request.Strategy) && request.Text.Length != 0,
                "instruct" => fields.Count == 4 && request.Operation != Guid.Empty && request.Key != Guid.Empty &&
                    request.Text.Length is > 0 and <= 256,
                "progress" or "result" or "pause" or "resume" or "stop" or "handoff" =>
                    fields.Count == 2 && request.Operation != Guid.Empty,
                _ => false
            };
            return valid ? request : null;
        }
    }
}
