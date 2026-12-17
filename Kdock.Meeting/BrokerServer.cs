using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Kdock.Wire;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Kdock
{
    /// <summary>
    /// The meeting server (spec section 4): device login by key, ring and online queries on the login socket, and the relay of the
    /// two sockets behind a call token. One instance holds all state, so tests can run several next to each other.
    /// </summary>
    public sealed partial class BrokerServer : IDisposable
    {
        private readonly BrokerOptions _options;
        private readonly Func<DateTime> _clock;
        private readonly Dictionary<string, DeskLink> _online = new Dictionary<string, DeskLink>();
        private readonly object _gate = new object();
        private readonly RateLimiter _connects;
        private readonly RateLimiter _callsPerId;
        private readonly RateLimiter _callsPerPair;
        private readonly RateLimiter _onlineQueries;
        private readonly Timer _sweeper;

        public BrokerServer(BrokerOptions options)
        {
            _options = options ?? new BrokerOptions();
            _clock = _options.UtcNow ?? (() => DateTime.UtcNow);
            _connects = new RateLimiter(_clock, TimeSpan.FromMinutes(1), BrokerLimits.EventConnectsPerMinutePerAddress);
            _callsPerId = new RateLimiter(_clock, TimeSpan.FromMinutes(1), BrokerLimits.CallsPerMinutePerId);
            _callsPerPair = new RateLimiter(_clock, TimeSpan.FromMinutes(1), BrokerLimits.CallsPerMinutePerPair);
            _onlineQueries = new RateLimiter(_clock, TimeSpan.FromMinutes(1), BrokerLimits.OnlineQueriesPerMinutePerId);
            NewIdsPerAddress = new RateLimiter(_clock, TimeSpan.FromHours(1), BrokerLimits.NewIdsPerHourPerAddress);
            NewIdsTotal = new RateLimiter(_clock, TimeSpan.FromHours(1), BrokerLimits.NewIdsPerHourTotal);
            Registry = new IdRegistry(_options.ResolveDataDirectory(), _clock, NewIdsPerAddress, NewIdsTotal);
            Relays = new RelayHub(_clock);
            if (_options.AutoSweep)
                _sweeper = new Timer(delegate (object state) { Sweep(); }, null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
        }

        public IdRegistry Registry { get; }
        public RelayHub Relays { get; }
        public RateLimiter NewIdsPerAddress { get; }
        public RateLimiter NewIdsTotal { get; }
        public bool AllowProtocol2 => _options.AllowProtocol2;

        public int OnlineCount
        {
            get
            {
                lock (_gate)
                    return _online.Values.Count(link => link.IsOpen);
            }
        }

        /// <summary>Prunes limiter memory and removes expired join tokens. Runs every second by itself unless AutoSweep is off.</summary>
        public void Sweep()
        {
            Relays.Sweep();
            _connects.Prune();
            _callsPerId.Prune();
            _callsPerPair.Prune();
            _onlineQueries.Prune();
            NewIdsPerAddress.Prune();
            NewIdsTotal.Prune();
            PruneLegacy();
        }

        public void Dispose()
        {
            if (_sweeper != null)
                _sweeper.Dispose();
        }

        public void Map(IEndpointRouteBuilder app)
        {
            app.MapGet("/", () => Results.Text("Lookit meeting service\r\nGET /api/health\r\nGET /api/version\r\nWS /api/events\r\nWS /api/join/{token}\r\n", "text/plain"));
            app.MapGet("/api/health", () => Json("{\"status\":\"ok\",\"sockets\":" + OnlineCount + "}"));
            app.MapGet("/api/version", () => Json("{\"protocol\":3,\"product\":\"1.0.0\",\"packageUrl\":\"\"}"));
            MapLegacy(app);
            app.Map("/api/events", Events);
            app.Map("/api/join/{token}", Join);
        }

        // ------------------------------------------------------------------ helpers

        private string AddressOf(HttpContext context)
        {
            return ClientAddress.Resolve(context.Connection.RemoteIpAddress, context.Request.Headers["X-Forwarded-For"].ToString(), _options.TrustedProxyHops);
        }

        internal static IResult Json(string json) => Results.Text(json, "application/json", Encoding.UTF8);

        internal static string Digits(string value) => new string((value ?? "").Where(char.IsDigit).ToArray());

        private static byte[] Message(params object[] pairs)
        {
            Dictionary<string, object> map = new Dictionary<string, object>();
            for (int i = 0; i + 1 < pairs.Length; i += 2)
                map[(string)pairs[i]] = pairs[i + 1];
            return JsonSerializer.SerializeToUtf8Bytes(map);
        }

        private static string ReadString(JsonElement body, string name)
        {
            JsonElement value;
            if (body.ValueKind == JsonValueKind.Object && body.TryGetProperty(name, out value) && value.ValueKind == JsonValueKind.String)
                return value.GetString() ?? "";
            return "";
        }

        /// <summary>Only a short plain reference string is echoed back.</summary>
        private static string ReadRef(JsonElement body)
        {
            string value = ReadString(body, "ref");
            return value.Length > 64 ? "" : value;
        }

        private static async Task SendOnce(WebSocket socket, byte[] message, CancellationToken token)
        {
            await socket.SendAsync(new ArraySegment<byte>(message), WebSocketMessageType.Text, true, token).ConfigureAwait(false);
        }

        private static async Task CloseQuietly(WebSocket socket, WebSocketCloseStatus status)
        {
            try
            {
                if (socket.State == WebSocketState.Open || socket.State == WebSocketState.CloseReceived)
                {
                    using (CancellationTokenSource timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2)))
                        await socket.CloseOutputAsync(status, "", timeout.Token).ConfigureAwait(false);
                }
            }
            catch
            {
            }
            try { socket.Abort(); } catch { }
        }

        /// <summary>Reads one complete text message of at most 8 KB. Null at close. Throws InvalidDataException for binary or too long.</summary>
        private static async Task<string> ReceiveText(WebSocket socket, byte[] buffer, CancellationToken token)
        {
            int total = 0;
            while (true)
            {
                WebSocketReceiveResult result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer, total, buffer.Length - total), token).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close)
                    return null;
                if (result.MessageType != WebSocketMessageType.Text)
                    throw new InvalidDataException("binary");
                total += result.Count;
                if (total > BrokerLimits.EventMessageMaxBytes)
                    throw new InvalidDataException("too long");
                if (result.EndOfMessage)
                    return Encoding.UTF8.GetString(buffer, 0, total);
            }
        }

        // ------------------------------------------------------------------ /api/events (protocol 3)

        private async Task Events(HttpContext context)
        {
            if (!context.WebSockets.IsWebSocketRequest)
            {
                context.Response.StatusCode = 400;
                return;
            }
            if (!string.IsNullOrEmpty(context.Request.Query["id"].ToString()))
            {
                await LegacyEvents(context).ConfigureAwait(false);
                return;
            }

            string address = AddressOf(context);
            string host = context.Request.Host.Host;
            bool allowed = _connects.TryAcquire(address);
            WebSocket socket = await context.WebSockets.AcceptWebSocketAsync().ConfigureAwait(false);
            CancellationToken stop = context.RequestAborted;
            DeskLink link = null;
            string id = null;
            Task send = Task.CompletedTask;
            try
            {
                if (!allowed)
                {
                    await Fail(socket, "limited", stop).ConfigureAwait(false);
                    return;
                }

                byte[] nonce = RandomNumberGenerator.GetBytes(ServerAuth.NonceLength);
                await SendOnce(socket, Message("type", "challenge", "nonce", Convert.ToBase64String(nonce), "v", ServerAuth.Version), stop).ConfigureAwait(false);

                byte[] buffer = new byte[BrokerLimits.EventMessageMaxBytes + 1];
                string text;
                using (CancellationTokenSource authTimeout = CancellationTokenSource.CreateLinkedTokenSource(stop))
                {
                    authTimeout.CancelAfter(_options.AuthTimeout);
                    try
                    {
                        text = await ReceiveText(socket, buffer, authTimeout.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!stop.IsCancellationRequested)
                    {
                        text = null; // took too long
                    }
                }
                if (text == null)
                {
                    await CloseQuietly(socket, WebSocketCloseStatus.PolicyViolation).ConfigureAwait(false);
                    return;
                }

                byte[] key;
                if (!TryReadAuth(text, nonce, host, out id, out key))
                {
                    await Fail(socket, "bad_auth", stop).ConfigureAwait(false);
                    id = null;
                    return;
                }

                switch (Registry.Bind(id, key, address))
                {
                    case BindResult.Taken:
                        await Fail(socket, "id_taken", stop).ConfigureAwait(false);
                        id = null;
                        return;
                    case BindResult.Limited:
                        await Fail(socket, "limited", stop).ConfigureAwait(false);
                        id = null;
                        return;
                    case BindResult.StorageError:
                        await Fail(socket, "storage", stop).ConfigureAwait(false);
                        id = null;
                        return;
                }

                link = new DeskLink(socket);
                DeskLink previous = null;
                lock (_gate)
                {
                    _online.TryGetValue(id, out previous);
                    _online[id] = link;
                }
                if (previous != null)
                    previous.Replace();
                send = link.SendLoop(stop);
                link.Enqueue(Message("type", "ready", "v", ServerAuth.Version));

                while (socket.State == WebSocketState.Open && !stop.IsCancellationRequested)
                {
                    string message = await ReceiveText(socket, buffer, stop).ConfigureAwait(false);
                    if (message == null)
                        break;
                    HandleMessage(link, id, message);
                }
            }
            catch
            {
                // Closed, too long, not JSON, cancelled: the socket is dropped below.
            }
            finally
            {
                if (link != null)
                {
                    link.Close();
                    lock (_gate)
                    {
                        DeskLink current;
                        if (_online.TryGetValue(id, out current) && current == link)
                            _online.Remove(id);
                    }
                }
                try { await send.ConfigureAwait(false); } catch { }
                try { socket.Abort(); } catch { }
            }
        }

        private static async Task Fail(WebSocket socket, string error, CancellationToken token)
        {
            try
            {
                await SendOnce(socket, Message("type", "error", "error", error), token).ConfigureAwait(false);
            }
            catch
            {
            }
            try
            {
                if (socket.State == WebSocketState.Open)
                    await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", token).ConfigureAwait(false);
                // Let the client read the answer before the connection goes away (an abrupt reset can drop it).
                byte[] sink = new byte[256];
                using (CancellationTokenSource wait = CancellationTokenSource.CreateLinkedTokenSource(token))
                {
                    wait.CancelAfter(TimeSpan.FromSeconds(1));
                    while (socket.State == WebSocketState.Open || socket.State == WebSocketState.CloseSent)
                    {
                        WebSocketReceiveResult r = await socket.ReceiveAsync(new ArraySegment<byte>(sink), wait.Token).ConfigureAwait(false);
                        if (r.MessageType == WebSocketMessageType.Close) break;
                    }
                }
            }
            catch
            {
            }
            await CloseQuietly(socket, WebSocketCloseStatus.NormalClosure).ConfigureAwait(false);
        }

        private static bool TryReadAuth(string text, byte[] nonce, string host, out string id, out byte[] key)
        {
            id = null;
            key = null;
            try
            {
                using (JsonDocument document = JsonDocument.Parse(text))
                {
                    JsonElement root = document.RootElement;
                    JsonElement version;
                    if (root.ValueKind != JsonValueKind.Object || ReadString(root, "type") != "auth"
                        || !root.TryGetProperty("v", out version) || version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out int v) || v != ServerAuth.Version)
                        return false;
                    string claimedId = ReadString(root, "id");
                    byte[] claimedKey = Convert.FromBase64String(ReadString(root, "key"));
                    byte[] signature = Convert.FromBase64String(ReadString(root, "sig"));
                    // The host the client dialled must be the host this request arrived for.
                    if (!string.Equals(ServerAuth.NormalizeHost(ReadString(root, "host")), ServerAuth.NormalizeHost(host), StringComparison.Ordinal))
                        return false;
                    if (!ServerAuth.Verify(nonce, claimedId, host, claimedKey, signature))
                        return false;
                    id = claimedId;
                    key = claimedKey;
                    return true;
                }
            }
            catch (Exception ex) when (ex is JsonException || ex is FormatException || ex is InvalidOperationException)
            {
                return false;
            }
        }

        private void HandleMessage(DeskLink link, string id, string text)
        {
            JsonElement root;
            using (JsonDocument document = JsonDocument.Parse(text))
                root = document.RootElement.Clone();
            if (root.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("not an object");
            string type = ReadString(root, "type");
            string reference = ReadRef(root);
            if (type == "call")
                HandleCall(link, id, root, reference);
            else if (type == "online")
                HandleOnline(link, id, root, reference);
            // Unknown types are ignored.
        }

        private void HandleCall(DeskLink caller, string id, JsonElement root, string reference)
        {
            string target = ReadString(root, "target");
            if (!_callsPerId.TryAcquire(id) || !_callsPerPair.TryAcquire(id + ">" + (target.Length > 16 ? target.Substring(0, 16) : target)))
            {
                caller.Enqueue(Message("type", "call-result", "ref", reference, "error", "limited"));
                return;
            }
            DeskLink targetLink = null;
            if (ServerAuth.IsValidId(target))
                lock (_gate)
                    _online.TryGetValue(target, out targetLink);
            if (targetLink == null || !targetLink.IsOpen)
            {
                caller.Enqueue(Message("type", "call-result", "ref", reference, "error", "offline"));
                return;
            }
            string token = Relays.TryIssue(id, target);
            if (token == null)
            {
                caller.Enqueue(Message("type", "call-result", "ref", reference, "error", "limited"));
                return;
            }
            if (!targetLink.Enqueue(Message("type", "ring", "token", token, "fromId", id)))
            {
                Relays.Cancel(token);
                caller.Enqueue(Message("type", "call-result", "ref", reference, "error", "offline"));
                return;
            }
            caller.Enqueue(Message("type", "call-result", "ref", reference, "token", token));
        }

        private void HandleOnline(DeskLink caller, string id, JsonElement root, string reference)
        {
            if (!_onlineQueries.TryAcquire(id))
            {
                caller.Enqueue(Message("type", "online-result", "ref", reference, "error", "limited"));
                return;
            }
            List<string> asked = new List<string>();
            JsonElement ids;
            if (root.TryGetProperty("ids", out ids) && ids.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in ids.EnumerateArray())
                {
                    if (asked.Count >= BrokerLimits.OnlineIdsMax)
                        break; // only the first 100 are looked at
                    if (item.ValueKind == JsonValueKind.String && ServerAuth.IsValidId(item.GetString()))
                        asked.Add(item.GetString());
                }
            }
            List<string> online = new List<string>();
            lock (_gate)
            {
                foreach (string other in asked)
                {
                    DeskLink link;
                    if (_online.TryGetValue(other, out link) && link.IsOpen)
                        online.Add(other);
                }
            }
            caller.Enqueue(Message("type", "online-result", "ref", reference, "online", online));
        }

        // ------------------------------------------------------------------ /api/join/{token}

        private async Task Join(HttpContext context)
        {
            string token = context.Request.RouteValues["token"] as string;
            if (!Relays.CanJoin(token))
            {
                context.Response.StatusCode = 404;
                return;
            }
            if (!context.WebSockets.IsWebSocketRequest)
            {
                context.Response.StatusCode = 400;
                return;
            }
            WebSocket socket = await context.WebSockets.AcceptWebSocketAsync().ConfigureAwait(false);
            WebSocket other;
            RelayHub.Slot slot = Relays.Attach(token, socket, out other);
            if (slot == null)
            {
                await CloseQuietly(socket, WebSocketCloseStatus.PolicyViolation).ConfigureAwait(false);
                return;
            }
            try
            {
                if (other == null)
                {
                    // First socket: wait until the second joins and the relay ends, or the token expires, or this client leaves.
                    using (context.RequestAborted.Register(delegate () { slot.Done.TrySetResult(false); }))
                        await slot.Done.Task.ConfigureAwait(false);
                    Relays.Finish(slot);
                }
                else
                {
                    try
                    {
                        await RelayHub.Pump(other, socket).ConfigureAwait(false);
                    }
                    finally
                    {
                        Relays.Finish(slot);
                    }
                }
            }
            catch
            {
                try { Relays.Finish(slot); } catch { }
                try { socket.Abort(); } catch { }
            }
        }
    }
}
