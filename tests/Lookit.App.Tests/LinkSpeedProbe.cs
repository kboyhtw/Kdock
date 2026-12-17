using System.Diagnostics;
using System.Net;
using Kdock.App;
using Kdock.App.Access;
using Kdock.Wire;
using Xunit;
using Xunit.Abstractions;

namespace Lookit.App.Tests;

public class LinkSpeedProbe
{
    private readonly ITestOutputHelper _out;
    public LinkSpeedProbe(ITestOutputHelper output) => _out = output;

    private static async Task<double> MeasureAsync(int megabytes)
    {
        string dirA = Temp.NewDir();
        string dirB = Temp.NewDir();
        LocalDevice a = new(CngDeviceIdentity.OpenOrCreate(dirA), "1111111111", "A");
        LocalDevice b = new(CngDeviceIdentity.OpenOrCreate(dirB), "2222222222", "B");
        await using SessionListener listener = new(b, 0, IPAddress.Loopback);
        long total = (long)megabytes * 1024 * 1024;
        long got = 0;
        TaskCompletionSource done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        listener.SessionAccepted += (_, e) =>
        {
            e.Session.PacketReceived += p =>
            {
                if (Interlocked.Add(ref got, p.Data?.Length ?? 0) >= total) done.TrySetResult();
            };
            e.Session.Start();
        };
        listener.Start();
        await using SessionTransport link = await SessionTransport.ConnectAsync("127.0.0.1", listener.Port, a);
        link.Start();
        byte[] chunk = new byte[64 * 1024];
        Random.Shared.NextBytes(chunk);
        Stopwatch watch = Stopwatch.StartNew();
        for (long sent = 0; sent < total; sent += chunk.Length)
            await link.SendAsync(WirePacket.Binary("Put:id:name:1:" + sent, chunk));
        await done.Task.WaitAsync(TimeSpan.FromSeconds(120));
        watch.Stop();
        try { CngDeviceIdentity.DeleteKey(dirA); CngDeviceIdentity.DeleteKey(dirB); } catch { }
        return megabytes / watch.Elapsed.TotalSeconds;
    }

    [Fact]
    public async Task LocalLinkSpeed()
    {
        Diag.File = null;
        double plain = await MeasureAsync(256);
        string log = Path.Combine(Temp.NewDir(), "diag.log");
        Diag.File = log;
        double logged;
        try { logged = await MeasureAsync(256); }
        finally { Diag.File = null; }
        _out.WriteLine($"no log: {plain:0} MB/s, with diag log: {logged:0} MB/s");
        Console.WriteLine($"PROBE no log: {plain:0} MB/s, with diag log: {logged:0} MB/s");
    }
}
