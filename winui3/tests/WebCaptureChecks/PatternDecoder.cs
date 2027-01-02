using System.Diagnostics;
using System.Text;
using Yomori.WebCapture;

sealed partial class Checks
{
    // Decode the complete Annex-B stream in another process. PPM gives us the actual
    // decoded width and height for every frame, with no scaler or external files.
    private async Task DecodeAsync(string decoder, Size size, List<EncodedVideoFrame> packets, int first)
    {
        using var child = Process.Start(new ProcessStartInfo(decoder,
            "-v error -xerror -f h264 -i pipe:0 -fps_mode passthrough -c:v ppm -pix_fmt rgb24 -f image2pipe pipe:1")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true
        }) ?? throw new InvalidOperationException("Could not launch decoder.");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            var header = Encoding.ASCII.GetBytes($"P6\n{size.Width} {size.Height}\n255\n");
            var stride = header.Length + 3 * size.Width * size.Height;
            var decoded = new byte[packets.Count * stride];
            var output = child.StandardOutput.BaseStream;
            var read = output.ReadExactlyAsync(decoded, timeout.Token);
            foreach (var packet in packets) await child.StandardInput.BaseStream.WriteAsync(packet.AnnexB, timeout.Token);
            child.StandardInput.Close();
            await read;
            Check(await output.ReadAsync(new byte[1], timeout.Token) == 0, "no unexpected decoded frames");
            await child.WaitForExitAsync(timeout.Token);
            Check(child.ExitCode == 0, "independent H.264 decode");
            for (int i = 0; i < packets.Count; i++)
            {
                Check(decoded.AsSpan(i * stride, header.Length).SequenceEqual(header), "decoded size matches source size");
                int offset = i * stride + header.Length;
                int number = first + i;
                Sample(size.Width / 4, size.Height / 4, HarmlessCaptureWindow.Tile(number));
                Sample(3 * size.Width / 4, size.Height / 4, HarmlessCaptureWindow.Tile(number + 1));
                for (int bit = 0; bit < 4; bit++)
                    Sample((2 * bit + 1) * size.Width / 8, 3 * size.Height / 4,
                        (number & (1 << bit)) != 0 ? Color.White : Color.Black);

                void Sample(int x, int y, Color expected)
                {
                    int p = offset + 3 * (y * size.Width + x);
                    var actual = Color.FromArgb(decoded[p], decoded[p + 1], decoded[p + 2]);
                    Check(Math.Abs(actual.R - expected.R) <= 40 && Math.Abs(actual.G - expected.G) <= 40 &&
                        Math.Abs(actual.B - expected.B) <= 40, $"pattern {number} ({x},{y}) expected {expected}, got {actual}");
                }
            }
        }
        finally
        {
            if (!child.HasExited) child.Kill();
        }
    }
}
