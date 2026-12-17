using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Kdock
{
    /// <summary>Static entry points (used by Kdock.Server and by the old Kdock project). The server itself is <see cref="BrokerServer"/>.</summary>
    public static class DeskBroker
    {
        private static int _started;

        public static bool IsHosted()
        {
            return !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("ASPNETCORE_IIS_PHYSICAL_PATH"))
                || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("APP_POOL_ID"));
        }

        public static bool Ensure(int port)
        {
            if (port < 1 || port > 65535) port = 12605;
            if (Interlocked.CompareExchange(ref _started, 1, 0) != 0)
                return true;
            try
            {
                WebApplicationOptions options = new WebApplicationOptions
                {
                    Args = new string[0],
                    ContentRootPath = AppContext.BaseDirectory
                };
                WebApplicationBuilder builder = WebApplication.CreateBuilder(options);
                builder.Logging.ClearProviders();
                if (!IsHosted() && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("ASPNETCORE_URLS")))
                    builder.WebHost.UseUrls("http://0.0.0.0:" + port);
                WebApplication app = builder.Build();
                BrokerServer server = new BrokerServer(BrokerOptions.FromConfiguration(builder.Configuration, AppContext.BaseDirectory));
                app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(20) });
                server.Map(app);
                Task.Run(delegate () { app.StartAsync().GetAwaiter().GetResult(); }).GetAwaiter().GetResult();
                return true;
            }
            catch
            {
                Interlocked.Exchange(ref _started, 0);
                return false;
            }
        }

        public static void RunHosted(string[] args)
        {
            if (Interlocked.CompareExchange(ref _started, 1, 0) != 0)
                return;
            WebApplicationBuilder builder = WebApplication.CreateBuilder(args ?? new string[0]);
            builder.Logging.ClearProviders();
            // Only the scheme is taken from the proxy (so https handling keeps working). X-Forwarded-For is NOT applied to the request:
            // anybody could send it. The address used for limits is chosen by ClientAddress, which only reads that header when the
            // connection itself comes from this machine or a private network (a proxy) and then reads it from the right.
            builder.Services.Configure<ForwardedHeadersOptions>(options =>
            {
                options.ForwardedHeaders = ForwardedHeaders.XForwardedProto;
                options.KnownIPNetworks.Clear();
                options.KnownProxies.Clear();
            });
            WebApplication app = builder.Build();
            BrokerServer server = new BrokerServer(BrokerOptions.FromConfiguration(builder.Configuration, builder.Environment.ContentRootPath));
            app.UseForwardedHeaders();
            app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(20) });
            server.Map(app);
            Console.WriteLine("Lookit meeting service is hosted.");
            app.Run();
        }

        public static void Run(int port)
        {
            if (IsHosted())
            {
                RunHosted(Environment.GetCommandLineArgs());
                return;
            }
            if (port < 1 || port > 65535) port = 12605;
            if (!Ensure(port))
            {
                Console.Error.WriteLine("Could not listen on port " + port + ".");
                return;
            }
            Console.WriteLine("Lookit meeting service is listening.");
            Console.WriteLine("http://0.0.0.0:" + port + "/api/health");
            Console.WriteLine("Leave this process running. Both PCs use this machine's address and port " + port + ".");
            Thread.Sleep(Timeout.Infinite);
        }
    }

    /// <summary>A started server on its own address, for tests and tools. Url looks like "http://127.0.0.1:54321".</summary>
    public sealed class BrokerHost : IAsyncDisposable
    {
        private readonly WebApplication _app;

        private BrokerHost(WebApplication app, BrokerServer server, string url)
        {
            _app = app;
            Server = server;
            Url = url;
        }

        public BrokerServer Server { get; }
        public string Url { get; }

        /// <summary>Starts on 127.0.0.1 with a free port.</summary>
        public static async Task<BrokerHost> StartAsync(BrokerOptions options)
        {
            WebApplicationBuilder builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = new string[0], ContentRootPath = AppContext.BaseDirectory });
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            WebApplication app = builder.Build();
            BrokerServer server = new BrokerServer(options);
            app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(20) });
            server.Map(app);
            await app.StartAsync().ConfigureAwait(false);
            string url = new System.Collections.Generic.List<string>(app.Urls)[0];
            return new BrokerHost(app, server, url);
        }

        public async ValueTask DisposeAsync()
        {
            Server.Dispose();
            try { using (CancellationTokenSource stop = new CancellationTokenSource(TimeSpan.FromSeconds(2))) await _app.StopAsync(stop.Token).ConfigureAwait(false); } catch { }
            await _app.DisposeAsync().ConfigureAwait(false);
        }
    }
}
