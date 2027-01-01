using System.Text.Json;
using System.Text.Json.Serialization;
using Yomori.Client;
using Yomori.Contracts;

Console.OutputEncoding = new System.Text.UTF8Encoding(false);
Console.InputEncoding = new System.Text.UTF8Encoding(false);
if (args.Length is not (2 or 3) || !Guid.TryParse(args[0], out var workspace) || workspace == Guid.Empty)
{
    Console.Error.WriteLine("Yomori.Control <GUID> <snapshot|calendar-snapshot|history|notices|scripts|watch|view-requests|replay-requests|request> [epoch]");
    return 2;
}
var client = new HostClient(workspace, Path.Combine(AppContext.BaseDirectory, "..", "server"));
var json = new JsonSerializerOptions { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };
try
{
    if (args[1] == "watch")
    {
        await foreach (var snapshot in client.WatchAsync()) Console.WriteLine(JsonSerializer.Serialize(snapshot));
        return 0;
    }
    if (args is [_, "calendar-snapshot"])
    {
        Console.WriteLine(JsonSerializer.Serialize(await client.ReadSnapshotAsync()));
        return 0;
    }
    // A display lease belongs to its creating PID. Keep the client alive across
    // newline-delimited viewer calls, pinning the first host epoch until EOF.
    if (args[1] is "view-requests" or "replay-requests")
    {
        var epoch = args.Length == 3 ? Guid.Parse(args[2]) : Guid.Empty;
        while (Console.ReadLine() is { } line)
        {
            var intent = JsonSerializer.Deserialize<Command>(line, json);
            if (intent == null || (args[1] == "replay-requests"
                ? intent.Method is not ("preview-replay" or "grant-replay")
                : intent.Method is not ("surface-mount" or "surface-renew" or "surface-unmount" or "snapshot"))) return 2;
            var result = await client.SendAsync(intent, epoch);
            if (epoch == Guid.Empty) epoch = result.Position.Epoch;
            Console.WriteLine(JsonSerializer.Serialize(result));
            if (epoch != result.Position.Epoch) return 3;
        }
        return 0;
    }
    Command command;
    try
    {
        command = args[1] == "request" ? JsonSerializer.Deserialize<Command>(Console.ReadLine() ?? "", json)
            ?? throw new JsonException() : new Command(args[1]);
    }
    catch (JsonException error)
    {
        Console.Error.WriteLine($"请求格式错误，尚未发送。请检查 {error.Path}，操作 ID 和代次使用带连字符的 GUID。");
        return 2;
    }
    var response = await client.SendAsync(command, args.Length == 3 ? Guid.Parse(args[2]) : default);
    Console.WriteLine(JsonSerializer.Serialize(response));
    return response.Error == null ? 0 : 3;
}
catch (Exception ex)
{
    if (ex is UnauthorizedAccessException && ex.Message.StartsWith("peer-", StringComparison.Ordinal))
        Console.Error.WriteLine(ex.Message);
    Console.Error.WriteLine($"请求未确认 {ex.GetType().Name}，写操作请按原操作 ID 查询，勿直接重试。");
    return 5;
}
