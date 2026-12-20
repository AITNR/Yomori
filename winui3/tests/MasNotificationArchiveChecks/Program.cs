using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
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

static string NewRoot()
{
    var path = Path.Combine(Path.GetTempPath(), "yomori-mas-archive-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(path);
    return path;
}

static void DeleteRoot(string path)
{
    try
    {
        if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
    }
    catch (IOException)
    {
    }
    catch (UnauthorizedAccessException)
    {
    }
}

static byte[] Png(string marker)
{
    var markerBytes = Encoding.UTF8.GetBytes(marker);
    var bytes = new byte[8 + markerBytes.Length];
    new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }.CopyTo(bytes, 0);
    markerBytes.CopyTo(bytes, 8);
    return bytes;
}

static byte[] Jpeg(string marker) => new byte[] { 0xFF, 0xD8, 0xFF }.Concat(Encoding.UTF8.GetBytes(marker)).ToArray();

static byte[] Gif(string marker) => Encoding.ASCII.GetBytes("GIF89a" + marker);

static byte[] Webp(string marker)
{
    var bytes = new byte[12 + Encoding.UTF8.GetByteCount(marker)];
    Encoding.ASCII.GetBytes("RIFF").CopyTo(bytes, 0);
    Encoding.ASCII.GetBytes("WEBP").CopyTo(bytes, 8);
    Encoding.UTF8.GetBytes(marker).CopyTo(bytes, 12);
    return bytes;
}

static JsonObject Image(string mimeType, byte[] bytes, string? id = null, string? alt = null, string? url = null) =>
    new()
    {
        ["id"] = id ?? "image-id",
        ["data"] = Convert.ToBase64String(bytes),
        ["url"] = url,
        ["alt"] = alt ?? "alt",
        ["mime_type"] = mimeType,
    };

static JsonObject Notify(JsonArray images) => new()
{
    ["payload"] = new JsonObject
    {
        ["title"] = "notification",
        ["text"] = "body",
        ["images"] = images,
    },
};

static string FullPath(string account, JsonObject descriptor) =>
    Path.Combine(account, descriptor["relative_path"]!.GetValue<string>().Replace('/', Path.DirectorySeparatorChar));

Run("inline notification images are archived under the selected account", () =>
{
    var root = NewRoot();
    try
    {
        var accountA = Path.Combine(root, "account-a");
        var accountB = Path.Combine(root, "account-b");
        var png = Png("account-a-png");
        var jpeg = Jpeg("account-a-jpeg");
        var payload = Notify(new JsonArray(
            Image("image/png", png, id: "secret-image-id", alt: "secret-alt", url: "https://user:password@example.invalid/secret"),
            Image("image/jpeg", jpeg)));

        var first = MasNotificationArchive.Capture(accountA, payload, remote: true);
        var second = MasNotificationArchive.Capture(accountB, payload, remote: true);
        var json = first.ToJsonString() + second.ToJsonString();

        Check(first.Count == 2, "expected two accepted images");
        Check(second.Count == 2, "expected two independently archived images");
        Check(!json.Contains("secret-image-id", StringComparison.Ordinal), "image id must not leak");
        Check(!json.Contains("secret-alt", StringComparison.Ordinal), "image alt must not leak");
        Check(!json.Contains("password", StringComparison.Ordinal), "image URL credentials must not leak");
        Check(!json.Contains(Convert.ToBase64String(png), StringComparison.Ordinal), "inline base64 must not leak");
        Check(first[0]!["kind"]!.GetValue<string>() == "image", "kind is image");
        Check(first[0]!["role"]!.GetValue<string>() == "notification", "role is fixed");
        Check(first[0]!["available"]!.GetValue<bool>(), "descriptor is available");
        Check(first[0]!["saved_via"]!.GetValue<string>() == "copy", "archived copy is explicit");

        var relativeA = first[0]!["relative_path"]!.GetValue<string>();
        var relativeB = second[0]!["relative_path"]!.GetValue<string>();
        var fullA = FullPath(accountA, first[0]!.AsObject());
        var fullB = FullPath(accountB, second[0]!.AsObject());
        Check(relativeA.StartsWith("attachments/", StringComparison.Ordinal), "path is account-relative");
        Check(!Path.IsPathFullyQualified(relativeA), "descriptor must not expose an absolute path");
        Check(fullA.StartsWith(accountA + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase),
            "account A file stays under account A");
        Check(fullB.StartsWith(accountB + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase),
            "account B file stays under account B");
        Check(!string.Equals(fullA, fullB, StringComparison.OrdinalIgnoreCase),
            "the same relative path resolves inside each account separately");
        Check(File.ReadAllBytes(fullA).SequenceEqual(png), "account A image bytes match");
        Check(File.ReadAllBytes(fullB).SequenceEqual(png), "account B image bytes match");
        Check(relativeA == relativeB, "content-addressed relative names are stable");
    }
    finally
    {
        DeleteRoot(root);
    }
});

Run("d6f9081 notification shapes are recognized without recursive data scraping", () =>
{
    var root = NewRoot();
    try
    {
        var account = Path.Combine(root, "account");
        var jpeg = Jpeg("nested");
        var proxyResult = new JsonObject
        {
            ["title"] = "report",
            ["images"] = new JsonObject
            {
                ["title"] = "packed",
                ["text"] = "",
                ["images"] = new JsonArray(Image("image/jpeg", jpeg)),
            },
        };
        var direct = new JsonObject { ["images"] = new JsonArray(Image("image/jpeg", jpeg)) };
        var envelope = new JsonObject
        {
            ["method"] = "notify",
            ["data"] = Notify(new JsonArray(Image("image/jpeg", jpeg))),
        };
        var statistics = new JsonObject
        {
            ["user_id"] = "u1",
            ["payload"] = Notify(new JsonArray(Image("image/jpeg", jpeg)))["payload"]!.DeepClone(),
        };
        var history = new JsonObject
        {
            ["record"] = new JsonObject
            {
                ["data"] = new JsonObject
                {
                    ["images"] = new JsonArray(Image("image/jpeg", jpeg)),
                },
            },
        };

        Check(MasNotificationArchive.Capture(account, proxyResult, true).Count == 1, "proxy_result packed images");
        Check(MasNotificationArchive.Capture(account, direct, true).Count == 1, "direct packed payload");
        Check(MasNotificationArchive.Capture(account, envelope, true).Count == 1, "RPC call envelope");
        Check(MasNotificationArchive.Capture(account, statistics, true).Count == 1, "statistics payload");
        Check(MasNotificationArchive.Capture(account, history, true).Count == 0,
            "arbitrary history data images must not be captured");
    }
    finally
    {
        DeleteRoot(root);
    }
});

Run("only declared image types matching real magic bytes are accepted", () =>
{
    var root = NewRoot();
    try
    {
        var account = Path.Combine(root, "account");
        var png = Png("type-check");
        var html = Encoding.UTF8.GetBytes("<html><script>alert(1)</script></html>");
        var svg = Encoding.UTF8.GetBytes("<svg xmlns=\"http://www.w3.org/2000/svg\"></svg>");
        var mismatch = Notify(new JsonArray(Image("image/jpeg", png)));
        var script = Notify(new JsonArray(Image("image/png", html)));
        var vector = Notify(new JsonArray(Image("image/svg+xml", svg)));
        var padded = Notify(new JsonArray(Image(" IMAGE/PNG ", png)));
        var allAllowed = Notify(new JsonArray(
            Image("image/png", Png("png-ok")),
            Image("image/jpeg", Jpeg("jpeg-ok")),
            Image("image/gif", Gif("gif-ok")),
            Image("image/webp", Webp("webp-ok"))));

        Check(MasNotificationArchive.Capture(account, mismatch, true).Count == 0, "mismatched declared MIME rejected");
        Check(MasNotificationArchive.Capture(account, script, true).Count == 0, "HTML disguised as PNG rejected");
        Check(MasNotificationArchive.Capture(account, vector, true).Count == 0, "SVG rejected");
        Check(MasNotificationArchive.Capture(account, padded, true).Count == 1, "normalized MIME accepted");
        Check(MasNotificationArchive.Capture(account, allAllowed, true).Count == 4, "four image types accepted");
    }
    finally
    {
        DeleteRoot(root);
    }
});

Run("image count, per-image size, total size, and base64 syntax are bounded", () =>
{
    var root = NewRoot();
    try
    {
        var account = Path.Combine(root, "account");
        var five = new JsonArray();
        for (var index = 0; index < 5; index++)
            five.Add(Image("image/png", Png("five-" + index)));
        Check(MasNotificationArchive.Capture(account, Notify(five), true).Count == 4, "at most four images");

        var oversized = new byte[4 * 1024 * 1024 + 1];
        new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }.CopyTo(oversized, 0);
        Check(MasNotificationArchive.Capture(account, Notify(new JsonArray(Image("image/png", oversized))), true).Count == 0,
            "single image over 4 MiB rejected");

        byte[] LargePng(int marker)
        {
            var bytes = new byte[3 * 1024 * 1024];
            new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }.CopyTo(bytes, 0);
            bytes[^1] = (byte)marker;
            return bytes;
        }

        var total = Notify(new JsonArray(
            Image("image/png", LargePng(1)),
            Image("image/png", LargePng(2)),
            Image("image/png", LargePng(3))));
        Check(MasNotificationArchive.Capture(account, total, true).Count == 2, "total archive is capped at 8 MiB");

        var whitespace = new JsonObject
        {
            ["payload"] = new JsonObject
            {
                ["images"] = new JsonArray(new JsonObject
                {
                    ["data"] = Convert.ToBase64String(Png("syntax")).Insert(4, "\n"),
                    ["mime_type"] = "image/png",
                }),
            },
        };
        Check(MasNotificationArchive.Capture(account, whitespace, true).Count == 0, "non-canonical base64 rejected");
        Check(MasNotificationArchive.Capture(account, Notify(new JsonArray(Image("image/png", Png("syntax")))), true).Count == 1,
            "valid image still accepted after invalid payload");
    }
    finally
    {
        DeleteRoot(root);
    }
});

Run("path-backed history attachments are never read or copied", () =>
{
    var root = NewRoot();
    try
    {
        var account = Path.Combine(root, "account");
        var secretPath = Path.Combine(root, "outside-secret.txt");
        const string secret = "CANARY_PATH_SECRET";
        File.WriteAllText(secretPath, secret);
        var history = new JsonObject
        {
            ["uid"] = "u1",
            ["record"] = new JsonObject
            {
                ["attachments"] = new JsonArray(new JsonObject
                {
                    ["path"] = secretPath,
                    ["kind"] = "video",
                    ["role"] = "failure_replay",
                    ["display_name"] = secret,
                    ["archive_mode"] = "move",
                }),
            },
        };

        var remote = MasNotificationArchive.Capture(account, history, remote: true);
        var local = MasNotificationArchive.Capture(account, history, remote: false);
        Check(remote.Count == 0, "remote path attachment rejected");
        Check(local.Count == 0, "local path attachment rejected");
        Check(File.Exists(secretPath), "source path must remain untouched");
        Check(File.ReadAllText(secretPath) == secret, "source path content must remain intact");
        Check(!Directory.Exists(Path.Combine(account, "attachments")), "no attachment directory for rejected path");
        Check(!remote.ToJsonString().Contains(secret, StringComparison.Ordinal), "path payload not echoed");
        Check(!local.ToJsonString().Contains(secret, StringComparison.Ordinal), "local path payload not echoed");

        var mixed = new JsonObject
        {
            ["attachments"] = new JsonArray(new JsonObject { ["path"] = secretPath }),
            ["payload"] = Notify(new JsonArray(Image("image/png", Png("mixed"))))["payload"]!.DeepClone(),
        };
        Check(MasNotificationArchive.Capture(account, mixed, remote: true).Count == 0,
            "remote mixed payload with path attachment is rejected");
        var localMixed = MasNotificationArchive.Capture(account, mixed, remote: false);
        Check(localMixed.Count == 1, "local inline image remains available without reading path");
        Check(!localMixed.ToJsonString().Contains(secret, StringComparison.Ordinal), "mixed path is not echoed");
    }
    finally
    {
        DeleteRoot(root);
    }
});

Run("URL-only images and unsafe account roots are rejected", () =>
{
    var root = NewRoot();
    try
    {
        var account = Path.Combine(root, "account");
        var urlOnly = Notify(new JsonArray(new JsonObject
        {
            ["data"] = null,
            ["url"] = "file:///" + Uri.EscapeDataString(Path.Combine(root, "secret.png")),
            ["mime_type"] = "image/png",
        }));
        Check(MasNotificationArchive.Capture(account, urlOnly, true).Count == 0, "URL-only image rejected");
        Check(MasNotificationArchive.Capture(account, urlOnly, false).Count == 0, "local file URL rejected");
        Check(MasNotificationArchive.Capture("relative-account", Notify(new JsonArray(Image("image/png", Png("rel")))), true).Count == 0,
            "relative account root rejected");
        Check(MasNotificationArchive.Capture(Path.GetPathRoot(root)!, Notify(new JsonArray(Image("image/png", Png("root")))), true).Count == 0,
            "volume root rejected");

        var fileAsRoot = Path.Combine(root, "not-a-directory");
        File.WriteAllText(fileAsRoot, "x");
        Check(MasNotificationArchive.Capture(fileAsRoot, Notify(new JsonArray(Image("image/png", Png("file")))), true).Count == 0,
            "file used as account root rejected");
    }
    finally
    {
        DeleteRoot(root);
    }
});

Run("identical images are deduplicated and tampered archive files are repaired", () =>
{
    var root = NewRoot();
    try
    {
        var account = Path.Combine(root, "account");
        var png = Png("dedupe");
        var payload = Notify(new JsonArray(
            Image("image/png", png, id: "first"),
            Image("image/png", png, id: "second")));
        var first = MasNotificationArchive.Capture(account, payload, true);
        Check(first.Count == 1, "duplicate content produces one descriptor");

        var descriptor = first[0]!.AsObject();
        var path = FullPath(account, descriptor);
        File.WriteAllBytes(path, new byte[png.Length]);
        var repaired = MasNotificationArchive.Capture(account, payload, true);
        Check(repaired.Count == 1, "repeat capture remains one descriptor");
        Check(File.ReadAllBytes(path).SequenceEqual(png), "tampered derived file is replaced from verified bytes");
        Check(Directory.GetFiles(Path.Combine(account, "attachments"), "*.png").Length == 1, "only one archive file exists");

        var expectedHash = Convert.ToHexString(SHA256.HashData(png)).ToLowerInvariant();
        Check(descriptor["sha256"]!.GetValue<string>() == expectedHash, "sha256 descriptor matches bytes");
        Check(descriptor["id"]!.GetValue<string>() == expectedHash[..32], "id is a stable content prefix");
    }
    finally
    {
        DeleteRoot(root);
    }
});

Console.WriteLine($"{failures.Count} failures");
foreach (var failure in failures) Console.WriteLine(failure);
return failures.Count == 0 ? 0 : 1;
