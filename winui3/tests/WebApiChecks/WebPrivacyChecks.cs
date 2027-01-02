using System.Net;
using Microsoft.AspNetCore.TestHost;
using Yomori.Web;
using Yomori.WebBridge;
using App = Microsoft.AspNetCore.Builder.WebApplication;

namespace WebApiChecks;

internal static class WebPrivacyChecks
{
    internal static async Task RunAsync(App app, BridgeClient bridge, Action<bool, string> check)
    {
        check(app.Environment.IsProduction() && !app.Services.GetServices<ILoggerProvider>().Any(),
            "production disables the developer page and all default request log providers");
        var options = FixtureEndpoint.Options;
        var origin = new UriBuilder(Uri.UriSchemeHttps, options.Address, options.Port).Uri;
        using var client = app.GetTestClient();
        client.BaseAddress = new Uri(origin, "/api/v1/");
        client.DefaultRequestHeaders.Add("Origin", origin.GetLeftPart(UriPartial.Authority));
        const string marker = "fixture-private-marker";
        var ticket = bridge.Sessions.Exchange(bridge.Sessions.IssueCode().Code!, marker)!;
        var id = bridge.Sessions.State().Devices.Single(d => d.Confirmation != null).DeviceId;
        check(bridge.Sessions.Approve(id, ["channel-a"]), "approve local audit fixture");
        client.DefaultRequestHeaders.Add("Cookie", "yomori_lan_session=" + ticket.Token);
        var audit = bridge.Sessions.ReadAudit()[^1];
        var blocked = await BridgeServer.DispatchSessionAsync(new(Guid.NewGuid(), "audit", ticket.Token),
            bridge.Sessions, options, (_, _, _) => throw new InvalidOperationException("unexpected Host dispatch"), default);
        check(blocked is { Status: "error", Grant: null }, "approved read grants cannot dispatch desktop audit");

        var stdout = Console.Out;
        var stderr = Console.Error;
        using var output = new StringWriter();
        using var errors = new StringWriter();
        try
        {
            Console.SetOut(output);
            Console.SetError(errors);
            using var hidden = await client.GetAsync("audit?sample=" + marker);
            using var status = await client.GetAsync("status?sample=" + marker);
            var payload = await status.Content.ReadAsStringAsync();
            check(hidden.StatusCode == HttpStatusCode.NotFound && status.IsSuccessStatusCode &&
                !payload.Contains(audit.OperationId.ToString()) && !payload.Contains("audit", StringComparison.OrdinalIgnoreCase),
                "audit has no HTTP route and is absent from paired status");
            using var denied = await client.PostAsJsonAsync("pairing/exchange?sample=" + marker,
                new { code = "xxxxxx", deviceName = marker });
            check(denied.StatusCode == HttpStatusCode.BadRequest && !(await denied.Content.ReadAsStringAsync()).Contains(marker),
                "pairing refusal has no request text");
            using var malformed = await client.PostAsync("pairing/exchange", new StringContent("{" + marker,
                System.Text.Encoding.UTF8, "application/json"));
            check(malformed.StatusCode == HttpStatusCode.BadRequest && !(await malformed.Content.ReadAsStringAsync()).Contains(marker),
                "body binding rejection has no exception details");
            using var missing = await client.GetAsync(marker + "?sample=" + marker);
            check(missing.StatusCode == HttpStatusCode.NotFound && output.ToString().Length == 0 && errors.ToString().Length == 0,
                "no access log for missing routes, requests or refusals");

            var exception = new IOException(marker + " " + options.Address + " " + ticket.Token + @" C:\fixture-account\private");
            bridge.StatusFailure = exception;
            using var failure = await client.GetAsync("status?sample=" + marker);
            check(failure.StatusCode == HttpStatusCode.InternalServerError && failure.Headers.CacheControl?.NoStore == true &&
                (await failure.Content.ReadAsByteArrayAsync()).Length == 0, "request exceptions return an empty non-cacheable error");
            check(await WebPrivacy.RunAsync(() => throw exception) == 4, "process exception has a fixed exit code");
            check(output.ToString().Length == 0 && errors.ToString() == "web_request_failed" + Environment.NewLine +
                "web_failed" + Environment.NewLine, "only allowlisted error codes reach stderr");
        }
        finally
        {
            Console.SetOut(stdout);
            Console.SetError(stderr);
            bridge.StatusFailure = null;
            bridge.Sessions.Revoke(id);
        }
    }
}
