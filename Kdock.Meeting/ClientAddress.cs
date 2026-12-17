using System;
using System.Net;
using System.Net.Sockets;

namespace Kdock
{
    /// <summary>
    /// Picks the address the per-address limits are counted on.
    ///
    /// The old code trusted X-Forwarded-For from anybody, so a client could send a new fake address with every request and
    /// never hit a limit. Now:
    ///  - If the connection comes from a public address, the connection address is used and X-Forwarded-For is ignored (a client
    ///    cannot forge its TCP source address).
    ///  - If the connection comes from this machine or a private network (a reverse proxy or load balancer in front of the app),
    ///    X-Forwarded-For is read from the RIGHT: the entry the nearest proxy appended. The left side is written by the client and
    ///    is never used. With <paramref name="trustedHops"/> = N (setting Lookit:TrustedProxyHops) the Nth entry from the right is used;
    ///    with 0 the right-most public entry is used.
    ///  - IPv6 clients are counted by /64, since one customer owns a whole /64.
    /// With IIS in-process the connection address is the real client, so nothing is read from the header at all.
    /// </summary>
    public static class ClientAddress
    {
        public static string Resolve(IPAddress remote, string forwardedFor, int trustedHops)
        {
            if (remote == null)
                return "unknown";
            remote = Unmap(remote);
            IPAddress chosen = remote;
            if (!string.IsNullOrWhiteSpace(forwardedFor) && (trustedHops > 0 || IsLocalOrPrivate(remote)))
            {
                string[] parts = forwardedFor.Split(',');
                if (trustedHops > 0)
                {
                    int index = parts.Length - trustedHops;
                    IPAddress parsed;
                    if (index >= 0 && TryParse(parts[index], out parsed))
                        chosen = parsed;
                }
                else
                {
                    for (int i = parts.Length - 1; i >= 0; i--)
                    {
                        IPAddress parsed;
                        if (!TryParse(parts[i], out parsed))
                            break; // garbage: stop, use what we have
                        if (!IsLocalOrPrivate(parsed))
                        {
                            chosen = parsed;
                            break;
                        }
                    }
                }
            }
            return Key(chosen);
        }

        private static bool TryParse(string text, out IPAddress address)
        {
            text = (text ?? "").Trim();
            // "1.2.3.4:5678" and "[::1]:80" forms
            if (text.StartsWith("[") && text.IndexOf(']') > 0)
                text = text.Substring(1, text.IndexOf(']') - 1);
            else if (text.IndexOf(':') > 0 && text.IndexOf(':') == text.LastIndexOf(':'))
                text = text.Substring(0, text.IndexOf(':'));
            if (IPAddress.TryParse(text, out address))
            {
                address = Unmap(address);
                return true;
            }
            return false;
        }

        private static IPAddress Unmap(IPAddress address)
        {
            return address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
        }

        public static bool IsLocalOrPrivate(IPAddress address)
        {
            if (IPAddress.IsLoopback(address))
                return true;
            byte[] b = address.GetAddressBytes();
            if (address.AddressFamily == AddressFamily.InterNetwork)
            {
                return b[0] == 10
                    || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
                    || (b[0] == 192 && b[1] == 168)
                    || (b[0] == 169 && b[1] == 254)
                    || (b[0] == 100 && b[1] >= 64 && b[1] <= 127);
            }
            return address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || (b[0] & 0xFE) == 0xFC;
        }

        private static string Key(IPAddress address)
        {
            if (address.AddressFamily == AddressFamily.InterNetworkV6)
            {
                byte[] b = address.GetAddressBytes();
                Array.Clear(b, 8, 8);
                return new IPAddress(b).ToString() + "/64";
            }
            return address.ToString();
        }
    }
}
