using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Yomori.Transport;
using Yomori.WebMedia;

int count = 0;
void Check(bool ok, string detail)
{
    if (!ok) throw new InvalidOperationException(detail);
    count++;
}

static byte[] Sample(string name)
{
    // WebCaptureEncoderChecks --export-hd. Synthetic solid textures only.
    using var fixture = typeof(Program).Assembly.GetManifestResourceStream(name)!;
    using var gzip = new GZipStream(fixture, CompressionMode.Decompress);
    using var output = new MemoryStream();
    gzip.CopyTo(output);
    return output.ToArray();
}

var black = Sample("black");
var bright = Sample("bright");
var oversized = Sample("oversize");
Check(WebMediaSender.IsAvailable, "Missing or mismatched Pion build");
Check(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Yomori.WebMedia.NOTICES.txt"))
    .Contains("github.com/pion/webrtc/v4 v"), "linked Pion notices");
var interfaces = NetworkInterface.GetAllNetworkInterfaces().Where(n => n.OperationalStatus == OperationalStatus.Up)
    .SelectMany(n => n.GetIPProperties().UnicastAddresses).Select(a => a.Address)
    .Where(a => a.GetAddressBytes() is [10, _, _, _] or [172, >= 16 and <= 31, _, _] or [192, 168, _, _]).ToArray();
var local = interfaces.First();
using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(75));
var ct = budget.Token;

if (args is ["--browser"] && Console.IsInputRedirected && Console.IsOutputRedirected)
{
    // Only a private pipe to check_browser.py, never a listening test service.
    // Both ends must be a local interface selected by the fixture before mounting Vue.
    var selected = await Console.In.ReadLineAsync(ct);
    local = interfaces.Single(a => a.ToString() == selected);
    using var lease = CancellationTokenSource.CreateLinkedTokenSource(ct);
    var sender = new WebMediaSender(Guid.NewGuid(), local, local);
    try
    {
        var offer = await sender.CreateOfferAsync(lease.Token);
        Check(ObservationSdp.VideoOnly(offer, local.ToString(), "a=sendonly"), "browser offer");
        Console.WriteLine(JsonSerializer.Serialize(new { type = "offer", offerSdp = offer, peerAddress = local.ToString() }));
        var answer = await Console.In.ReadLineAsync(ct);
        if (answer is null or "stop") return;
        var sdp = JsonSerializer.Deserialize<string>(answer)!;
        if (ObservationSdp.MaskedAnswer(sdp, offer, local.ToString()))
        {
            if (!await sender.PrepareMaskedAnswerAsync(sdp, lease.Token))
            {
                Console.WriteLine("denied");
                return;
            }
            Console.WriteLine("verify");
            var confirmation = await Console.In.ReadLineAsync(ct);
            if (confirmation is null or "stop") return;
            if (confirmation.Split(' ') is not ["confirm", var value] || !int.TryParse(value, out var port) ||
                !await sender.ConfirmMaskedPortAsync(port, lease.Token))
            {
                Console.WriteLine("denied");
                return;
            }
        }
        else
        {
            Check(ObservationSdp.VideoOnly(sdp, local.ToString(), "a=recvonly", offer), "browser answer");
            Check(await sender.AcceptAnswerAsync(sdp, lease.Token), "browser handshake");
        }
        Console.WriteLine("ready");
        for (int i = 0; i < 80 && await Console.In.ReadLineAsync(ct) == "send"; i++)
        {
            bool key = (i & 1) == 0;
            var stamp = await sender.SendH264Async(key ? black : bright, i * 125000, key, lease.Token);
            Check(stamp.HasValue, "browser packet dispatch");
            Console.WriteLine(stamp);
        }
    }
    finally
    {
        lease.Cancel();
        Check(await sender.ReleaseAsync(), "browser release");
    }
    return;
}

foreach (var address in new[] { "127.0.0.1", "0.0.0.0", "192.0.2.1", "172.32.0.1", "169.254.0.1", "::1", "::ffff:10.0.0.1" })
{
    var denied = new WebMediaSender(Guid.NewGuid(), local, IPAddress.Parse(address));
    Check(await denied.CreateOfferAsync(ct) == null && denied.Lost.IsCancellationRequested, "invalid peer");
    Check(await denied.ReleaseAsync(), "inactive release");
}

async Task Run(string scenario)
{
    using var lease = CancellationTokenSource.CreateLinkedTokenSource(ct);
    var sender = new WebMediaSender(Guid.NewGuid(), local, local);
    using var receiver = new Process { StartInfo = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "WebMediaReceiver.exe"))
    {
        UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true,
        RedirectStandardError = true
    }};
    bool started = false;
    try
    {
        Check(sender.LastMarkerWrittenAt == 0, "marker clock must start unknown");
        string offer = await sender.CreateOfferAsync(lease.Token) ?? throw new InvalidOperationException("offer");
        Check(ObservationSdp.VideoOnly(offer, local.ToString(), "a=sendonly"), "offer rejected by shared guard");
        Check(offer.Contains("a=cryptex\r\n") && offer.Contains("a=end-of-candidates\r\n"), "complete Pion SDP");
        foreach (string invalid in new[] { "a=cryptex:", "a=cryptex:1", "a=cryptex\r\na=cryptex" })
            Check(!ObservationSdp.VideoOnly(offer.Replace("a=cryptex", invalid), local.ToString(), "a=sendonly"), "invalid cryptex");
        if (scenario == "premature")
        {
            Check(await sender.SendH264Async(black, 0, true, ct) == null, "early send");
            return;
        }
        started = receiver.Start();
        var writer = receiver.StandardInput.BaseStream;
        var reader = receiver.StandardOutput.BaseStream;
        await writer.WriteAsync(local.GetAddressBytes(), ct);
        await writer.WriteAsync(BitConverter.GetBytes(offer.Length), ct);
        await writer.WriteAsync(Encoding.ASCII.GetBytes(offer), ct);
        byte[] length = new byte[4];
        await reader.ReadExactlyAsync(length, ct);
        int answerSize = BinaryPrimitives.ReadInt32LittleEndian(length);
        Check(answerSize is > 0 and <= 32768, "answer size");
        byte[] bytes = new byte[answerSize];
        await reader.ReadExactlyAsync(bytes, ct);
        string answer = Encoding.ASCII.GetString(bytes);
        Check(ObservationSdp.VideoOnly(answer, local.ToString(), "a=recvonly", offer), "answer rejected by shared guard");
        if (scenario == "mdns")
        {
            Check(!await sender.AcceptAnswerAsync(answer.Replace(local.ToString(), "masked.local"), ct), "mDNS admission");
            return;
        }
        if (scenario == "cancel-opening")
        {
            // A local socket that receives connectivity checks but never answers.
            using var silent = new UdpClient(new IPEndPoint(local, 0));
            string candidate = answer.Split("\r\n").Single(line => line.StartsWith("a=candidate:"));
            var fields = candidate.Split(' ');
            fields[5] = ((IPEndPoint)silent.Client.LocalEndPoint!).Port.ToString();
            var opening = sender.AcceptAnswerAsync(answer.Replace(candidate, string.Join(' ', fields)), lease.Token);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            var check = await silent.ReceiveAsync(deadline.Token);
            Check(check.RemoteEndPoint.Address.Equals(local) && !opening.IsCompleted, "unconfirmed ICE opened");
            lease.Cancel();
            Check(!await opening.WaitAsync(TimeSpan.FromSeconds(2)) && sender.Lost.IsCancellationRequested, "cancel pending ICE");
            return;
        }
        Check(await sender.AcceptAnswerAsync(answer, lease.Token), "ICE/DTLS handshake");
        if (scenario == "peer-lost")
        {
            receiver.StandardInput.Close();
            await receiver.WaitForExitAsync(ct);
            Check(sender.Lost.WaitHandle.WaitOne(TimeSpan.FromSeconds(8)), "idle peer loss");
            Check(await sender.SendH264Async(black, 0, true, ct) == null, "dispatch after loss");
            return;
        }
        if (scenario == "wrong-profile" || scenario == "wrong-label" || scenario == "raw")
        {
            var frame = black.ToArray();
            if (scenario == "wrong-profile") frame[12] &= 0xbf;
            if (scenario == "raw") frame = new byte[16384];
            Check(await sender.SendH264Async(frame, 0, scenario != "wrong-label", ct) == null, "bad H.264 accepted");
            return;
        }
        if (scenario == "oversize" || scenario == "forged")
        {
            var frame = oversized.ToArray();
            if (scenario == "forged") frame[13] = 31; // Keep the actual 1080p macroblock grid.
            Check(await sender.SendH264Async(frame, 0, true, ct) == null && sender.Lost.IsCancellationRequested, "1080p accepted");
            return;
        }
        if (scenario == "first-delta")
        {
            Check(await sender.SendH264Async(bright, 0, false, ct) == null, "initial delta");
            return;
        }
        uint? first = null;
        long previousMarkerWrittenAt = 0;
        int packets = 0;
        for (int i = 0; i < 2; i++)
        {
            byte[] frame = i == 0 ? black : bright;
            var sent = await sender.SendH264Async(frame, i * 125000, i == 0, lease.Token);
            Check(sent.HasValue, "send receipt");
            long markerWrittenAt = sender.LastMarkerWrittenAt;
            Check(markerWrittenAt > 0 && markerWrittenAt >= previousMarkerWrittenAt &&
                markerWrittenAt <= Stopwatch.GetTimestamp(), "marker completion QPC");
            previousMarkerWrittenAt = markerWrittenAt;
            var confirmation = new byte[40];
            await reader.ReadExactlyAsync(confirmation, ct);
            Check(sent == BinaryPrimitives.ReadUInt32LittleEndian(confirmation), "independent decrypted timestamp");
            first ??= sent;
            Check(unchecked(sent - first) == i * 11250, "capture clock");
            int fragments = BinaryPrimitives.ReadInt32LittleEndian(confirmation.AsSpan(4));
            Check(fragments > 3, "fragmented access unit");
            packets += fragments;
            // The fixture starts with a six-byte AUD. RFC 6184 payloader omits it.
            Check(SHA256.HashData(frame.AsSpan(6)).AsSpan().SequenceEqual(confirmation.AsSpan(8)), "reassembled H.264");
        }
        if (scenario == "rate")
            Check(await sender.SendH264Async(black, 126000, true, ct) == null && sender.LastMarkerWrittenAt == 0,
                "level 3.1 macroblock rate or stale marker time");
        else
        {
            lease.Cancel();
            Check(sender.Lost.IsCancellationRequested, "lease invalidation");
            Check(await sender.SendH264Async(black, 250000, true, ct) == null && sender.LastMarkerWrittenAt == 0,
                "revoked dispatch or stale marker time");
            Console.WriteLine($"Verified {packets} SRTP packets, 2 full access units, timestamps and payloads");
        }
    }
    finally
    {
        Check(sender.LastMarkerWrittenAt == 0, "failed marker must not reuse a previous QPC");
        bool released = await sender.ReleaseAsync();
        if (started && !receiver.HasExited)
        {
            receiver.StandardInput.Close();
            if (!receiver.WaitForExit(2000)) receiver.Kill();
        }
        Check(released && await sender.ReleaseAsync() && sender.Lost.IsCancellationRequested, "confirmed release");
    }
}

foreach (var scenario in new[] { "premature", "mdns", "send", "oversize", "forged", "first-delta", "rate",
    "cancel-opening", "peer-lost", "wrong-profile", "wrong-label", "raw" })
    await Run(scenario);
Console.WriteLine($"WebMediaChecks {count} passed");
