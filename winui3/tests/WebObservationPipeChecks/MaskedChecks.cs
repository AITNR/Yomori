using System.Net;
using System.Text;
using Yomori.Lan;
using Yomori.Transport;
using Yomori.Web;
using Yomori.WebMedia;

internal static partial class PipeChecks
{
    private const int Selected = 51234;
    private const string Profile = "a=fmtp:96 level-asymmetry-allowed=1;packetization-mode=1;profile-level-id=42e01f";
    private static readonly string MaskedOffer = Sdp(Local, "sendonly")
        .Replace("m=video", "a=group:BUNDLE 0\r\nm=video").Replace("a=mid:0", "a=mid:0\r\n" + Profile);
    // Synthetic equivalent of the isolated createAnswer() specimen. No candidate or selected port.
    private static readonly string MaskedAnswer = string.Join("\r\n", "v=0", "o=- 1 2 IN IP4 127.0.0.1", "s=-", "t=0 0",
        "a=group:BUNDLE 0", "a=msid-semantic: WMS", "m=video 9 UDP/TLS/RTP/SAVPF 96", "c=IN IP4 0.0.0.0",
        "a=rtcp:9 IN IP4 0.0.0.0", "a=ice-ufrag:test", "a=ice-pwd:" + new string('x', 24), "a=ice-options:trickle",
        "a=fingerprint:sha-256 " + string.Join(':', Enumerable.Repeat("11", 32)), "a=setup:active", "a=mid:0",
        "a=recvonly", "a=rtcp-mux", "a=rtcp-rsize", "a=rtpmap:96 H264/90000", Profile, "");

    private static void MaskedShapes()
    {
        bool Valid(string answer) => ObservationSdp.MaskedAnswer(answer, MaskedOffer, Local);
        Check(Valid(MaskedAnswer) && !ObservationSdp.VideoOnly(MaskedAnswer, Peer, "a=recvonly", MaskedOffer), "distinct-dialects");
        Check(Valid(MaskedAnswer.Replace("a=msid-semantic: WMS\r\n", "").Replace("a=ice-options:trickle\r\n", "")
            .Replace("a=rtcp-rsize\r\n", "")), "isolated-minimal");
        Check(Valid(MaskedAnswer.Replace("a=msid-semantic: WMS", "a=extmap-allow-mixed\r\na=msid-semantic: WMS *")),
            "chromium-session-attributes");
        Check(!Valid(MaskedAnswer[..^2]) && !Valid(MaskedAnswer.Replace("m=video", "a=ice-options:trickle\r\nm=video")
            .Replace("a=ice-options:trickle\r\na=fingerprint", "a=fingerprint")), "complete-media-attributes");
        foreach (var bad in new[] {
            MaskedOffer.Replace(Local, Peer), MaskedOffer.Replace("0.0.0.0", "host.example"),
            MaskedOffer.Replace("BUNDLE 0", "BUNDLE 1"), MaskedOffer.Replace("mid:0", "mid:1"),
            MaskedOffer.Replace("96", "97"), MaskedOffer.Replace("42e01f", "64001f"), MaskedOffer.Replace("actpass", "passive"),
            MaskedOffer.Replace(Profile, "a=rtcp-rsize"), MaskedOffer.Replace("sendonly", "sendrecv"), MaskedOffer + Profile + "\r\n" })
            Check(!ObservationSdp.MaskedAnswer(MaskedAnswer, bad, Local), "original-offer");
        foreach (var extra in new[] { "a=candidate:1 1 UDP 1 " + Peer + " 5000 typ host", "a=Candidate:1 1 UDP 1 name.local 5000 typ host",
            "a=end-of-candidates", "a=remote-candidates:1 " + Peer + " 5000", "a=ice-lite", "a=mid:0", "a=sendonly", "a=recvonly",
            "a=rtcp-mux", "a=rtcp:9 IN IP4 0.0.0.0", "a=ssrc:1 cname:host.example", "a=group:BUNDLE 0", "a=ice-ufrag:next",
            "a=rtpmap:97 H264/90000", "a=extmap:1 https://host.example", "m=audio 9 UDP/TLS/RTP/SAVPF 111", "", Profile })
            Check(!Valid(MaskedAnswer + extra + "\r\n"), "extra-masked-field");
        foreach (var (from, to) in new[] { ("video 9", "video 51000"), ("127.0.0.1", Peer), ("0.0.0.0", Peer),
            ("0.0.0.0", "hidden.local"), ("0.0.0.0", "host.example"), ("rtcp:9", "rtcp:1"), ("ice-ufrag:test", "ice-ufrag:x"),
            ("ice-ufrag:test", "ice-ufrag:dns.example"), ("WMS", "WMS host.example"), ("sha-256", "sha-1"), ("trickle", "trickle:foo"),
            ("active", "passive"), ("BUNDLE 0", "BUNDLE 1"), ("mid:0", "mid:1"), ("96", "97"), ("42e01f", "64001f"),
            ("recvonly", "sendrecv"), ("H264", "VP8"), ("mode=1", "mode=0"), ("\r\n", "\n"), (Profile, ""), ("a=recvonly\r\n", "") })
            Check(!Valid(MaskedAnswer.Replace(from, to)), "malformed-masked-field");

        static int Parse(string json) => ObservationProtocol.Parse(Encoding.UTF8.GetBytes(json)).Port;
        Check(Parse("""{"type":"confirm","port":65535}""") == 65535, "confirm-integer");
        foreach (string value in new[] { "0", "65536", "-1", "1.0", "1e2", "true", "null", "\"1234\"", "[]", "1,\"address\":1",
            "1,\"p\\u006frt\":1", "1,\"type\":\"confirm\"" })
        {
            bool rejected = false;
            try { Parse("{\"type\":\"confirm\",\"port\":" + value + "}"); }
            catch (Exception e) when (e is InvalidDataException or System.Text.Json.JsonException) { rejected = true; }
            Check(rejected, "confirm-closed-shape");
        }
    }

    // Exercise the production sender adapter. The supplied port can only match or fail.
    private sealed class MaskedProbe(Platform platform, string scenario) : IWebMediaSender
    {
        private readonly CancellationTokenSource _lost = new();
        internal readonly TaskCompletionSource Preparing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Confirming = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Sent = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Prepares, Confirms, Reads, Sends, Releases, Fallbacks;
        internal CancellationToken NativeStop;
        public CancellationToken Lost => _lost.Token;
        public Task<string?> CreateOfferAsync(CancellationToken stopped) => Task.FromResult<string?>(MaskedOffer);
        public Task<bool> AcceptAnswerAsync(string sdp, CancellationToken stopped)
        {
            Interlocked.Increment(ref Fallbacks);
            return Task.FromResult(false);
        }
        public async Task<bool> PrepareMaskedAnswerAsync(string sdp, CancellationToken stopped)
        {
            NativeStop = stopped;
            Interlocked.Increment(ref Prepares);
            Preparing.TrySetResult();
            if (scenario == "pending-prepare") await Task.Delay(Timeout.Infinite, stopped);
            return scenario != "reject" && sdp == MaskedAnswer;
        }
        public async Task<bool> ConfirmMaskedPortAsync(int port, CancellationToken stopped)
        {
            NativeStop = stopped;
            Interlocked.Increment(ref Confirms);
            Confirming.TrySetResult();
            if (scenario == "pending-confirm") await Task.Delay(Timeout.Infinite, stopped);
            if (scenario == "changed") platform.Generation = Guid.NewGuid();
            return port == Selected && Prepares == 1;
        }
        public ValueTask<uint?> SendH264Async(ReadOnlyMemory<byte> data, long us, bool keyFrame, CancellationToken stopped)
        {
            Interlocked.Increment(ref Sends);
            Sent.TrySetResult();
            return new(123u);
        }
        public Task<bool> ReleaseAsync()
        {
            _lost.Dispose();
            Interlocked.Increment(ref Releases);
            Interlocked.Increment(ref platform.Releases);
            return Task.FromResult(true);
        }
    }

    private static async Task MaskedSessionAsync(CancellationToken ct)
    {
        foreach (var scenario in new[] { "early", "malformed", "duplicate-answer", "duplicate-confirm", "changed", "timeout", "revoked" })
        {
            var clock = new TestClock();
            var options = Options(Guid.NewGuid(), Guid.NewGuid());
            using var pairing = new PairingSessionStore(options.Workspace, clock);
            var paired = pairing.Exchange(pairing.IssueCode().Code!, "fixture")!;
            var device = pairing.State().Devices.Single().DeviceId;
            Check(pairing.Approve(device, ["live"]), "masked-pair");
            using var platform = new Platform(options);
            var probe = platform.Probe = new(platform, scenario == "duplicate-confirm" ? "pending-confirm" : scenario);
            await using var owner = new WebObservationSession(pairing, options, platform, platform, null, true, clock);
            await using var connection = owner.Bind(paired.Token, Guid.NewGuid(), IPAddress.Parse(Peer), ct)!;
            Check(await connection.RequestOfferAsync("live", ct) == MaskedOffer, "masked-offer");
            if (scenario == "early") Check(!await connection.ConfirmMaskedPortAsync(Selected, ct), "before-prepare");
            else if (scenario == "malformed") Check(!await connection.PrepareMaskedAnswerAsync(MaskedAnswer + "a=end-of-candidates\r\n", ct), "owner-envelope");
            else
            {
                clock.Advance(9000);
                Check(await connection.PrepareMaskedAnswerAsync(MaskedAnswer, ct) && connection.ApprovedPrompt == null &&
                    probe.Prepares == 1 && probe.Reads == 0, "prepare-keeps-lease-opening");
                switch (scenario)
                {
                    case "duplicate-answer": Check(!await connection.AcceptAnswerAsync("answer", ct), "no-fallback"); break;
                    case "duplicate-confirm":
                        var pending = connection.ConfirmMaskedPortAsync(Selected, ct);
                        await probe.Confirming.Task.WaitAsync(PromptStop, ct);
                        Check(!await connection.ConfirmMaskedPortAsync(Selected, ct) && !await pending, "duplicate-cancels");
                        break;
                    case "timeout": clock.Advance(1000); break;
                    case "revoked": Check(pairing.Revoke(device), "revoke-prepared"); break;
                    case "changed": Check(!await connection.ConfirmMaskedPortAsync(Selected, ct), "generation-changed"); break;
                }
            }
            Check(await connection.Released.WaitAsync(PromptStop, ct) && connection.Invalidated && connection.ApprovedPrompt == null &&
                probe.Reads == 0 && probe.Sends == 0 && probe.Fallbacks == 0 && probe.Releases == 1 && platform.Releases == 2 &&
                probe.Confirms == (scenario is "duplicate-confirm" or "changed" ? 1 : 0) &&
                probe.Prepares == (scenario is "early" or "malformed" ? 0 : 1), "owner-zero-media-" + scenario);
        }
    }
}
