using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Compression;
using System.Net.NetworkInformation;
using System.Text;
using Yomori.WebMedia;

int count = 0;
void Check(bool ok, string message)
{
    if (!ok) throw new InvalidOperationException(message);
    count++;
}

using var fixture = typeof(Program).Assembly.GetManifestResourceStream("black")!;
using var gzip = new GZipStream(fixture, CompressionMode.Decompress);
using var output = new MemoryStream();
gzip.CopyTo(output);
var frame = output.ToArray();
var local = NetworkInterface.GetAllNetworkInterfaces().Where(n => n.OperationalStatus == OperationalStatus.Up)
    .SelectMany(n => n.GetIPProperties().UnicastAddresses).Select(a => a.Address)
    .First(a => a.GetAddressBytes() is [10, _, _, _] or [172, >= 16 and <= 31, _, _] or [192, 168, _, _]);
Check(WebMediaSender.IsAvailable, "missing or mismatched helper");

static string Corrupt(string sdp, string prefix)
{
    int offset = sdp.IndexOf(prefix, StringComparison.Ordinal);
    if (offset < 0) throw new InvalidOperationException("missing field");
    offset += prefix.Length;
    return sdp[..offset] + (sdp[offset] == 'A' ? 'B' : 'A') + sdp[(offset + 1)..];
}

async Task Run(string scenario)
{
    using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(18));
    var ct = budget.Token;
    using var lease = CancellationTokenSource.CreateLinkedTokenSource(ct);
    IWebMediaSender sender = new WebMediaSender(Guid.NewGuid(), local, local);
    using var receiver = new Process { StartInfo = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "MaskedReceiver.exe"))
    {
        UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true,
        RedirectStandardError = true
    }};
    bool started = false;
    try
    {
        Check(sender.LastMarkerWrittenAt == 0, "marker clock must start unknown");
        string offer = await sender.CreateOfferAsync(lease.Token) ?? throw new InvalidOperationException("offer");
        started = receiver.Start();
        var writer = receiver.StandardInput.BaseStream;
        var reader = receiver.StandardOutput.BaseStream;
        async Task<uint> Read(char command = default)
        {
            if (command != default) await writer.WriteAsync(new byte[] { (byte)command }, ct);
            byte[] reply = new byte[4];
            await reader.ReadExactlyAsync(reply, ct);
            return BinaryPrimitives.ReadUInt32LittleEndian(reply);
        }
        await writer.WriteAsync(local.GetAddressBytes(), ct);
        await writer.WriteAsync(BitConverter.GetBytes(offer.Length), ct);
        await writer.WriteAsync(Encoding.ASCII.GetBytes(offer), ct);
        uint size = await Read();
        Check(size is > 0 and <= 32768, "answer length");
        byte[] bytes = new byte[size];
        await reader.ReadExactlyAsync(bytes, ct);
        var answer = Encoding.ASCII.GetString(bytes);
        Check(!answer.Contains("a=candidate:"), "receiver must hide candidates");
        switch (scenario)
        {
            case "host-only":
                Check(!await sender.AcceptAnswerAsync(answer, ct), "host mode accepted absent candidate");
                break;
            case "candidate":
                Check(!await sender.PrepareMaskedAnswerAsync(answer + "a=candidate:1 1 UDP 123 masked.local 50000 typ host\r\n", ct), "mDNS candidate");
                break;
            case "order":
                Check(!await sender.ConfirmMaskedPortAsync(1, ct), "confirmation before prepare");
                break;
            case "cancel-opening":
                // Mismatched ufrag keeps the handshake pending while the lease is withdrawn.
                var opening = sender.PrepareMaskedAnswerAsync(Corrupt(answer, "a=ice-ufrag:"), ct);
                await Task.Delay(100, ct);
                Check(!opening.IsCompleted, "unexpected handshake");
                lease.Cancel();
                Check(!await opening.WaitAsync(TimeSpan.FromSeconds(2)), "canceled handshake");
                break;
            case "fingerprint":
            case "remote-password":
            case "ufrag":
                var field = scenario switch
                {
                    "fingerprint" => "a=fingerprint:sha-256 ", "remote-password" => "a=ice-pwd:", _ => "a=ice-ufrag:"
                };
                Check(!await sender.PrepareMaskedAnswerAsync(Corrupt(answer, field), ct), "mismatched identity");
                break;
            default:
                Check(await sender.PrepareMaskedAnswerAsync(answer, ct), "handshake");
                await Task.Delay(scenario == "send" ? 1200 : 100, ct);
                Check(await Read('n') == 0, "media before confirmation");
                int port = (int)await Read('p');
                Check(port is > 0 and <= 65535, "missing selected port");
                switch (scenario)
                {
                    case "send":
                    case "duplicate":
                        Check(await sender.ConfirmMaskedPortAsync(port, ct), "matching selected port");
                        if (scenario == "duplicate")
                        {
                            Check(!await sender.ConfirmMaskedPortAsync(port, ct), "replayed confirmation");
                            break;
                        }
                        var stamp = await sender.SendH264Async(frame, 0, true, ct);
                        long markerWrittenAt = sender.LastMarkerWrittenAt;
                        Check(stamp.HasValue && markerWrittenAt > 0 && markerWrittenAt <= Stopwatch.GetTimestamp() &&
                            stamp == await Read('s'), "actual marker timestamp and QPC");
                        Check(await Read('n') > 3, "fragmented wire delivery");
                        lease.Cancel();
                        Check(await sender.SendH264Async(frame, 125000, true, ct) is null && sender.LastMarkerWrittenAt == 0,
                            "revoked send or stale marker time");
                        return;
                    case "early-frame":
                        Check(await sender.SendH264Async(frame, 0, true, ct) is null, "early send");
                        break;
                    case "withdraw":
                        lease.Cancel();
                        Check(!await sender.ConfirmMaskedPortAsync(port, ct), "confirmation after cancellation");
                        break;
                    case "timeout":
                        Check(sender.Lost.WaitHandle.WaitOne(TimeSpan.FromSeconds(11)), "idle confirmation timeout");
                        Check(!await sender.ConfirmMaskedPortAsync(port, ct), "late confirmation");
                        break;
                    case "mixed":
                        Check(!await sender.AcceptAnswerAsync(answer, ct), "mode change after prepare");
                        break;
                    case "repeat":
                        Check(!await sender.PrepareMaskedAnswerAsync(answer, ct), "replayed prepare");
                        break;
                    default:
                        int wrong = scenario switch { "zero" => 0, "overflow" => port + 65536, _ => port == 65535 ? 1 : port + 1 };
                        Check(!await sender.ConfirmMaskedPortAsync(wrong, ct), "invalid port accepted");
                        Check(!await sender.ConfirmMaskedPortAsync(port, ct), "confirmation revived");
                        break;
                }
                break;
        }
        Check(sender.Lost.IsCancellationRequested, "failure did not cancel");
        Check(await sender.SendH264Async(frame, 0, true, ct) is null, "late media");
        Check(await sender.ReleaseAsync(), "worker still alive");
        await Task.Delay(70, ct);
        Check(await Read('n') == 0, "unexpected wire media");
    }
    finally
    {
        Check(sender.LastMarkerWrittenAt == 0, "failed marker must not reuse a previous QPC");
        Check(await sender.ReleaseAsync() && sender.Lost.IsCancellationRequested, "release");
        if (started && !receiver.HasExited)
        {
            receiver.StandardInput.Close();
            if (!receiver.WaitForExit(2000)) receiver.Kill();
        }
    }
}

foreach (string scenario in new[] { "send", "host-only", "candidate", "order", "wrong-port", "zero", "overflow", "early-frame",
    "withdraw", "duplicate", "mixed", "repeat", "cancel-opening", "timeout", "fingerprint", "remote-password", "ufrag" })
{
    await Run(scenario);
    Console.WriteLine($"PASS {scenario}");
}
Console.WriteLine($"WebMediaMaskedChecks {count} passed");
