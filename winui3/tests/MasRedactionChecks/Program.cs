using System.Text.Json.Nodes;
using Yomori.Models;
using Yomori.Services;

var failures = new List<string>();

void Run(string name, Action test)
{
    try
    {
        test();
        Console.WriteLine("PASS " + name);
    }
    catch (Exception error)
    {
        failures.Add(name + ": " + error.Message);
        Console.WriteLine("FAIL " + name + ": " + error.Message);
    }
}

static void Check(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

static JsonObject User(string id, string name, string passwordValue)
{
    return new JsonObject
    {
        ["info"] = new JsonObject
        {
            ["id"] = id,
            ["name"] = name,
            ["password"] = passwordValue,
        },
    };
}

Run("collects more than 64 secrets sans fixed truncation", () =>
{
    var users = new JsonObject();
    for (var index = 0; index < 100; index++)
    {
        users[$"u{index:D3}"] = User(
            $"account-{index:D3}",
            $"name-{index:D3}",
            $"pw-{index:D3}-" + new string('x', index % 7));
    }
    var profile = new JsonObject
    {
        ["users"] = users,
        ["plans"] = new JsonObject
        {
            ["u001"] = new JsonObject
            {
                ["Plan"] = new JsonObject { ["token"] = "plan-token-001" },
            },
            ["u099"] = new JsonObject
            {
                ["Plan"] = new JsonObject { ["secret"] = "plan-secret-099" },
            },
        },
    };
    var redactor = MasSecretRedactor.Create(profile);
    Check(!redactor.Overflow, "default profile must not overflow");
    Check(redactor.Count >= 200, "late account secrets were truncated: " + redactor.Count);
    var output = redactor.Redact(
        "account account-099 password pw-080-xxxx token plan-token-001 secret plan-secret-099");
    foreach (var secret in new[]
             {
                 "account-099", "pw-080-xxxx", "plan-token-001", "plan-secret-099",
             })
        Check(!output.Contains(secret, StringComparison.Ordinal), secret + " leaked: " + output);
    Check(output.Contains("***", StringComparison.Ordinal), "redaction marker missing");
});

Run("redacts short credentials", () =>
{
    var profile = new JsonObject
    {
        ["plans"] = new JsonObject
        {
            ["u1"] = new JsonObject
            {
                ["P"] = new JsonObject
                {
                    ["token"] = "7",
                    ["secret"] = "Zq",
                },
            },
        },
    };
    var redactor = MasSecretRedactor.Create(profile);
    var output = redactor.Redact("value=7; pair=Zq; done");
    Check(!output.Contains('7'), "single-character credential leaked: " + output);
    Check(!output.Contains("Zq", StringComparison.Ordinal), "two-character credential leaked: " + output);
    Check(output.Contains("value=***; pair=***", StringComparison.Ordinal), output);
});

Run("redacts dynamic Editor.Fields marked Secret across script, accounts and plans", () =>
{
    var editor = new MasEditorSchema
    {
        AccountGroup = "info",
        AccountNameField = "name",
        AccountEnabledField = "enabled",
        Fields = new[]
        {
            new MasConfigField
            {
                Section = "script", Group = "Custom", Field = "TenantCode", Secret = true,
            },
            new MasConfigField
            {
                Section = "account", Group = "Auth", Field = "OpaqueCred", Kind = "secret",
            },
            new MasConfigField
            {
                Section = "account", Group = "Auth", Field = "PassPhrase", Secret = true,
            },
            new MasConfigField
            {
                Section = "plan", Group = "P", Field = "PlanOpaque", Secret = true,
            },
        },
    };
    var profile = new JsonObject
    {
        ["script"] = new JsonObject
        {
            ["Custom"] = new JsonObject
            {
                ["TenantCode"] = "tenant-opaque-1",
                ["Visible"] = "script-visible",
            },
        },
        ["user"] = new JsonObject
        {
            ["info"] = new JsonObject
            {
                ["id"] = "main-account-id",
                ["name"] = "Main",
            },
            ["Auth"] = new JsonObject
            {
                ["OpaqueCred"] = "account-opaque-main",
                ["PassPhrase"] = "phrase-opaque-main",
            },
        },
        ["users"] = new JsonObject
        {
            ["u1"] = new JsonObject
            {
                ["info"] = new JsonObject
                {
                    ["id"] = "second-account-id",
                    ["name"] = "Second",
                },
                ["Auth"] = new JsonObject
                {
                    ["OpaqueCred"] = "account-opaque-second",
                    ["PassPhrase"] = "phrase-opaque-second",
                },
            },
        },
        ["plans"] = new JsonObject
        {
            ["u1"] = new JsonObject
            {
                ["P"] = new JsonObject
                {
                    ["PlanOpaque"] = "plan-opaque-1",
                    ["Visible"] = "plan-visible",
                },
            },
        },
    };
    var redactor = MasSecretRedactor.Create(profile, editor.Fields);
    var text = string.Join(" ",
        "tenant-opaque-1", "account-opaque-main", "phrase-opaque-main",
        "account-opaque-second", "phrase-opaque-second", "plan-opaque-1",
        "main-account-id", "second-account-id");
    var output = redactor.Redact(text);
    foreach (var secret in text.Split(' '))
        Check(!output.Contains(secret, StringComparison.Ordinal), secret + " leaked: " + output);
    Check(redactor.Redact("script-visible plan-visible") == "script-visible plan-visible",
        "non-secret fields must stay readable");
});

Run("redacts nested history data without mutating input", () =>
{
    var profile = new JsonObject
    {
        ["users"] = new JsonObject
        {
            ["u1"] = new JsonObject
            {
                ["info"] = new JsonObject
                {
                    ["id"] = "history-account-id",
                    ["name"] = "History",
                    ["password"] = "history-password",
                },
            },
        },
        ["plans"] = new JsonObject
        {
            ["u1"] = new JsonObject
            {
                ["P"] = new JsonObject { ["token"] = "history-plan-token" },
            },
        },
    };
    var redactor = MasSecretRedactor.Create(profile);
    var data = new JsonObject
    {
        ["visible"] = "kept",
        ["nested"] = new JsonArray(new JsonObject
        {
            ["detail"] = "used history-password with history-plan-token",
            ["count"] = 3,
        }),
        ["account"] = "history-account-id",
    };
    var safe = redactor.RedactNode(data) as JsonObject
        ?? throw new InvalidOperationException("history data must stay an object");
    var serialized = safe.ToJsonString();
    foreach (var secret in new[]
             {
                 "history-account-id", "history-password", "history-plan-token",
             })
        Check(!serialized.Contains(secret, StringComparison.Ordinal), secret + " leaked: " + serialized);
    Check(safe["visible"]?.GetValue<string>() == "kept", "visible history field changed");
    Check(data.ToJsonString().Contains("history-password", StringComparison.Ordinal),
        "input history data was mutated");
});

Run("redacts before truncation boundaries", () =>
{
    var profile = new JsonObject
    {
        ["script"] = new JsonObject
        {
            ["S"] = new JsonObject { ["token"] = "boundary-credential-9" },
        },
    };
    var redactor = MasSecretRedactor.Create(profile);
    var raw = new string('a', 3992) + "boundary-credential-9" + new string('b', 100);
    var truncated = redactor.RedactAndTruncate(raw, 4000);
    Check(truncated.Length <= 4000, "truncated text exceeded limit");
    Check(!truncated.Contains("boundary", StringComparison.Ordinal), "secret prefix leaked at truncation");

    var rawTail = new string('x', 100) + "boundary-credential-9" + new string('y', 479);
    var tail = redactor.RedactTail(rawTail, 500);
    Check(tail.Length <= 500, "tail exceeded limit");
    Check(!tail.Contains("credential", StringComparison.Ordinal), "secret leaked in tail");
    Check(tail.Contains("***", StringComparison.Ordinal), "tail redaction marker missing");
});

Run("hides all output when secret limit is exceeded", () =>
{
    var profile = new JsonObject
    {
        ["token"] = "overflow-one",
        ["secret"] = "overflow-two",
        ["passwd"] = "overflow-three",
    };
    var redactor = MasSecretRedactor.Create(profile, maxSecrets: 2);
    Check(redactor.Overflow, "limit overflow was not detected");
    Check(redactor.Redact(string.Empty) == string.Empty, "empty input should remain empty");
    Check(redactor.Redact("anything at all") == "***", "overflow text must be fully hidden");
    var nested = new JsonArray();
    nested.Add(JsonValue.Create("overflow-three"));
    var hidden = redactor.RedactNode(new JsonObject
    {
        ["plain"] = "kept?",
        ["nested"] = nested,
    })?.ToJsonString() ?? string.Empty;
    foreach (var value in new[] { "kept?", "overflow-one", "overflow-two", "overflow-three" })
        Check(!hidden.Contains(value, StringComparison.Ordinal), value + " leaked on overflow: " + hidden);
    Check(hidden.Contains("***", StringComparison.Ordinal), "overflow marker missing");
});

Run("notification titles and bodies use safe truncation", () =>
{
    var profile = new JsonObject
    {
        ["users"] = new JsonObject
        {
            ["u1"] = new JsonObject
            {
                ["info"] = new JsonObject
                {
                    ["id"] = "notify-account",
                    ["name"] = "Notify",
                    ["password"] = "notify-secret",
                },
            },
        },
    };
    var redactor = MasSecretRedactor.Create(profile);
    var title = redactor.RedactAndTruncate("MAS notify-secret title", 200);
    var body = redactor.RedactAndTruncate(new string('z', 150) + " notify-secret", 160);
    Check(!title.Contains("notify-secret", StringComparison.Ordinal), "notification title leaked: " + title);
    Check(!body.Contains("notify-secret", StringComparison.Ordinal), "notification body leaked: " + body);
    Check(title.Contains("***", StringComparison.Ordinal), "notification marker missing");
});

if (failures.Count > 0)
{
    Console.Error.WriteLine("MasRedactionChecks failed: " + string.Join("; ", failures));
    return 1;
}

Console.WriteLine("MasRedactionChecks passed");
return 0;
