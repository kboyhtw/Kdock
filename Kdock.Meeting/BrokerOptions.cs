using System;
using System.IO;
using Microsoft.Extensions.Configuration;

namespace Kdock
{
    public sealed class BrokerOptions
    {
        /// <summary>Folder for ids.txt. Null: env LOOKIT_DATA, else "App_Data" under the content root.</summary>
        public string DataDirectory { get; set; }
        public string ContentRoot { get; set; }
        /// <summary>Clock for every limit and timeout of the tokens. Tests replace it.</summary>
        public Func<DateTime> UtcNow { get; set; } = () => DateTime.UtcNow;
        /// <summary>Old protocol 2 routes (pair, call, online, hello, events?id=). Default off. Setting Lookit:AllowProtocol2.</summary>
        public bool AllowProtocol2 { get; set; }
        /// <summary>See <see cref="ClientAddress"/>. Setting Lookit:TrustedProxyHops.</summary>
        public int TrustedProxyHops { get; set; }
        public TimeSpan AuthTimeout { get; set; } = TimeSpan.FromSeconds(BrokerLimits.AuthTimeoutSeconds);
        /// <summary>Run the 1 second sweeper timer. Tests that drive a fake clock call Sweep() themselves.</summary>
        public bool AutoSweep { get; set; } = true;

        public string ResolveDataDirectory()
        {
            if (!string.IsNullOrWhiteSpace(DataDirectory))
                return DataDirectory;
            string env = Environment.GetEnvironmentVariable("LOOKIT_DATA");
            if (!string.IsNullOrWhiteSpace(env))
                return env;
            return Path.Combine(string.IsNullOrEmpty(ContentRoot) ? AppContext.BaseDirectory : ContentRoot, "App_Data");
        }

        public static BrokerOptions FromConfiguration(IConfiguration configuration, string contentRoot)
        {
            BrokerOptions options = new BrokerOptions { ContentRoot = contentRoot };
            if (configuration != null)
            {
                bool allow;
                if (bool.TryParse(configuration["Lookit:AllowProtocol2"], out allow))
                    options.AllowProtocol2 = allow;
                int hops;
                if (int.TryParse(configuration["Lookit:TrustedProxyHops"], out hops) && hops >= 0 && hops <= 5)
                    options.TrustedProxyHops = hops;
            }
            return options;
        }
    }
}
