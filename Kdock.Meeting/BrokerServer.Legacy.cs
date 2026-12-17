using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Kdock
{
    // Protocol 2 routes (pair codes, plain call, online by id, /api/events?id=). They only work when Lookit:AllowProtocol2 is true
    // (default false) and never for an ID that has a key at the server. Kept so an old setup can be switched back on by the owner.
    public sealed partial class BrokerServer
    {
        private sealed class PairCode
        {
            public PairCode(string code, DateTime expiresUtc)
            {
                Code = code;
                ExpiresUtc = expiresUtc;
            }

            public string Code { get; }
            public DateTime ExpiresUtc { get; }
        }

        private readonly Dictionary<string, PairCode> _pairCodes = new Dictionary<string, PairCode>();

        private static IResult Error(int status, string error)
        {
            return Results.Text("{\"error\":\"" + error + "\"}", "application/json", Encoding.UTF8, status);
        }

        private bool LegacyBlocked(params string[] ids)
        {
            if (!_options.AllowProtocol2)
                return true;
            foreach (string id in ids)
                if (Registry.HasKey(id))
                    return true;
            return false;
        }

        private void PruneLegacy()
        {
            DateTime now = _clock();
            lock (_gate)
            {
                foreach (string key in _pairCodes.Where(item => item.Value.ExpiresUtc <= now).Select(item => item.Key).ToList())
                    _pairCodes.Remove(key);
            }
        }

        private void MapLegacy(IEndpointRouteBuilder app)
        {
            app.MapGet("/api/online/{id}", (string id) =>
            {
                string desk = Digits(id);
                if (LegacyBlocked(desk))
                    return Error(404, "not_found");
                bool online;
                lock (_gate)
                {
                    DeskLink link;
                    online = _online.TryGetValue(desk, out link) && link.IsOpen;
                }
                return Json(online ? "{\"online\":true}" : "{\"online\":false}");
            });
            app.MapPost("/api/hello", async (HttpRequest request) =>
            {
                if (!_options.AllowProtocol2)
                    return Error(404, "not_found");
                string id = Digits(ReadString(await ReadJson(request), "id"));
                if (string.IsNullOrEmpty(id) || LegacyBlocked(id))
                    return Error(400, "id required");
                return Json("{\"status\":\"ready\",\"id\":\"" + id + "\"}");
            });
            app.MapPost("/api/pair/ask", async (HttpRequest request) =>
            {
                JsonElement body = await ReadJson(request);
                string fromId = Digits(ReadString(body, "fromId"));
                string targetId = Digits(ReadString(body, "targetId"));
                if (LegacyBlocked(fromId, targetId))
                    return Error(404, "not_found");
                if (fromId.Length == 0 || targetId.Length == 0)
                    return Error(400, "fromId and targetId are required");
                string code = System.Security.Cryptography.RandomNumberGenerator.GetInt32(0, 1000000).ToString("D6");
                lock (_gate)
                    _pairCodes[targetId + "|" + fromId] = new PairCode(code, _clock().AddMinutes(10));
                byte[] message = Encoding.UTF8.GetBytes("{\"type\":\"pair\",\"fromId\":\"" + fromId + "\",\"code\":\"" + code + "\"}");
                return Push(targetId, message) ? Json("{\"status\":\"sent\"}") : Error(404, "offline");
            });
            app.MapPost("/api/pair/register", async (HttpRequest request) =>
            {
                JsonElement body = await ReadJson(request);
                string fromId = Digits(ReadString(body, "fromId"));
                string targetId = Digits(ReadString(body, "targetId"));
                string code = ReadString(body, "code");
                if (LegacyBlocked(fromId, targetId))
                    return Error(404, "not_found");
                if (string.IsNullOrEmpty(fromId) || string.IsNullOrEmpty(targetId) || code.Length != 6)
                    return Error(400, "fromId, targetId, and a six-digit code are required");
                lock (_gate)
                    _pairCodes[targetId + "|" + fromId] = new PairCode(code, _clock().AddMinutes(10));
                return Json("{\"status\":\"registered\"}");
            });
            app.MapPost("/api/pair", async (HttpRequest request) =>
            {
                JsonElement body = await ReadJson(request);
                string fromId = Digits(ReadString(body, "fromId"));
                string targetId = Digits(ReadString(body, "targetId"));
                if (LegacyBlocked(fromId, targetId))
                    return Error(404, "not_found");
                return TakePairCode(targetId, fromId, ReadString(body, "code"))
                    ? Json("{\"status\":\"paired\"}")
                    : Error(403, "invalid or expired code");
            });
            app.MapPost("/api/call", async (HttpRequest request) =>
            {
                JsonElement body = await ReadJson(request);
                string fromId = Digits(ReadString(body, "fromId"));
                string targetId = Digits(ReadString(body, "targetId"));
                string code = ReadString(body, "code");
                if (LegacyBlocked(fromId, targetId))
                    return Error(404, "not_found");
                if (!string.IsNullOrEmpty(code) && !TakePairCode(targetId, fromId, code))
                    return Error(403, "invalid or expired code");
                if (fromId.Length == 0 || targetId.Length == 0)
                    return Error(400, "fromId and targetId are required");
                string token = Relays.TryIssue(fromId, targetId);
                if (token == null)
                    return Error(429, "limited");
                byte[] ring = Encoding.UTF8.GetBytes("{\"type\":\"ring\",\"token\":\"" + token + "\",\"fromId\":\"" + fromId + "\"}");
                if (Push(targetId, ring))
                    return Json("{\"token\":\"" + token + "\"}");
                Relays.Cancel(token);
                return Error(404, "offline");
            });
        }

        private bool TakePairCode(string targetId, string fromId, string code)
        {
            lock (_gate)
            {
                string key = targetId + "|" + fromId;
                PairCode slot;
                if (!_pairCodes.TryGetValue(key, out slot))
                    return false;
                bool valid = slot.ExpiresUtc > _clock() && slot.Code == code;
                if (valid || slot.ExpiresUtc <= _clock())
                    _pairCodes.Remove(key);
                return valid;
            }
        }

        private bool Push(string targetId, byte[] message)
        {
            DeskLink link;
            lock (_gate)
            {
                if (!_online.TryGetValue(targetId ?? "", out link) || !link.IsOpen)
                    return false;
            }
            return link.Enqueue(message);
        }

        private static async Task<JsonElement> ReadJson(HttpRequest request)
        {
            using (System.IO.MemoryStream copy = new System.IO.MemoryStream())
            {
                byte[] buffer = new byte[4096];
                int read;
                while ((read = await request.Body.ReadAsync(buffer, 0, buffer.Length)) > 0)
                {
                    copy.Write(buffer, 0, read);
                    if (copy.Length > 16 * 1024)
                        return default(JsonElement);
                }
                if (copy.Length == 0)
                    return default(JsonElement);
                try
                {
                    using (JsonDocument document = JsonDocument.Parse(copy.ToArray()))
                        return document.RootElement.Clone();
                }
                catch (JsonException)
                {
                    return default(JsonElement);
                }
            }
        }

        private async Task LegacyEvents(HttpContext context)
        {
            string id = Digits(context.Request.Query["id"].ToString());
            if (string.IsNullOrEmpty(id) || LegacyBlocked(id))
            {
                context.Response.StatusCode = 404;
                return;
            }
            WebSocket socket = await context.WebSockets.AcceptWebSocketAsync();
            DeskLink link = new DeskLink(socket);
            DeskLink previous;
            lock (_gate)
            {
                _online.TryGetValue(id, out previous);
                _online[id] = link;
            }
            if (previous != null)
                previous.Replace();
            CancellationToken stop = context.RequestAborted;
            Task send = link.SendLoop(stop);
            try
            {
                link.Enqueue(Encoding.UTF8.GetBytes("{\"type\":\"ready\"}"));
                byte[] buffer = new byte[256];
                while (socket.State == WebSocketState.Open && !stop.IsCancellationRequested)
                {
                    WebSocketReceiveResult result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), stop);
                    if (result.MessageType == WebSocketMessageType.Close)
                        break;
                }
            }
            catch
            {
            }
            finally
            {
                link.Close();
                lock (_gate)
                {
                    DeskLink current;
                    if (_online.TryGetValue(id, out current) && current == link)
                        _online.Remove(id);
                }
                try { await send; } catch { }
                try { socket.Abort(); } catch { }
            }
        }
    }
}
