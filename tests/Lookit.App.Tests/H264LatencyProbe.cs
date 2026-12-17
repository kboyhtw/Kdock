using System.Drawing;
using System.Drawing.Imaging;
using Kdock.App;
using Xunit;
using Xunit.Abstractions;

namespace Lookit.App.Tests;

/// <summary>Does the encoder on this machine give back the frame it was just given, or an older one?
/// Each frame is a flat grey of a different level; the decoded level tells which input came out.</summary>
public sealed class H264LatencyProbe
{
    private readonly ITestOutputHelper _out;
    public H264LatencyProbe(ITestOutputHelper output) => _out = output;

    [Fact]
    public void EachFrameComesOutAtOnce()
    {
        const int w = 1280, h = 720;
        using H264Encoder encoder = new();
        using H264Decoder decoder = new();
        List<string> lines = new();
        int late = 0, missing = 0;
        for (int i = 0; i < 20; i++)
        {
            int level = 20 + i * 10;
            using Bitmap frame = new(w, h, PixelFormat.Format24bppRgb);
            using (Graphics g = Graphics.FromImage(frame))
                g.Clear(Color.FromArgb(level, level, level));
            if (!encoder.TryEncode(frame, 4_000_000, i == 0, out byte[] packet))
            {
                missing++;
                lines.Add($"{i}: in {level} -> encoder gave nothing ({H264Encoder.LastError})");
                continue;
            }
            if (!decoder.TryDecode(packet, out byte[] bgr, out int dw, out int dh))
            {
                missing++;
                lines.Add($"{i}: in {level} -> decoder gave nothing ({H264Encoder.LastError})");
                continue;
            }
            int got = bgr[(dh / 2 * dw + dw / 2) * 3 + 1];
            if (Math.Abs(got - level) > 6)
                late++;
            lines.Add($"{i}: in {level} -> out {got}");
        }
        foreach (string line in lines)
            _out.WriteLine(line);
        File.WriteAllLines(Path.Combine(Path.GetTempPath(), "h264-latency.txt"), lines);
        Assert.True(late == 0 && missing == 0, $"late {late}, missing {missing}");
    }
}
