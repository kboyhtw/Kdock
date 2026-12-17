using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Kdock.Wire;

namespace Kdock.App;

/// <summary>
/// The link to the meeting server. After <see cref="StartLogin"/> this client signs in with the device key on one socket and
/// makes calls and online queries on it. A client that never calls StartLogin only does plain HTTP checks and never signs in
/// (a second sign in for the same ID would kick the first).
/// </summary>
public sealed class MeetingClient : IDisposable
{
    private const int MaxMessageBytes = 64 * 1024;
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan LoginStepTimeout = TimeSpan.FromSeconds(15);

    private readonly HttpClient _httpClient = CreateHttp();
    private readonly string _serverPath;
    private readonly CancellationTokenSource _eventsStop = new();
    private readonly SemaphoreSlim _socketSend = new(1, 1);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonElement>> _pending = new();
    private ClientWebSocket? _eventsSocket;
    private Task? _eventsTask;
    private LocalDevice? _local;
    private int _refCounter;

    /// <param name="isolated">Test or --data mode: with no server.txt in the folder there is no server at all (never the hosted one).</param>
    public MeetingClient(string dataDirectory, bool isolated = false)
    {
        _serverPath = Path.Combine(dataDirectory, "server.txt");
        _isolated = isolated;
        ServerAddress = LoadServerAddress();
    }

    private readonly bool _isolated;
    public bool HasServer => !string.IsNullOrWhiteSpace(ServerAddress);

    public bool IsServerConnected { get; private set; }
    public event Action<bool>? ServerConnectionChanged;
    /// <summary>Raised when the server says the ID belongs to another key (exactly that error). Return when a new ID is saved.</summary>
    public Func<Task>? IdTaken { get; set; }
    /// <summary>The last reason a sign in failed (bad_auth, limited, storage, ...), empty after a good sign in.</summary>
    public string LastLoginError { get; private set; } = string.Empty;
    public string ServerAddress { get; private set; }

    private static HttpClient CreateHttp()
    {
        SocketsHttpHandler handler = new()
        {
            UseProxy = false,
            AutomaticDecompression = DecompressionMethods.All,
            ConnectTimeout = TimeSpan.FromSeconds(10),
            Expect100ContinueTimeout = TimeSpan.Zero,
            AllowAutoRedirect = true
        };
        HttpClient client = new(handler)
        {
            Timeout = TimeSpan.FromSeconds(20),
            DefaultRequestVersion = HttpVersion.Version11,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower
        };
        client.DefaultRequestHeaders.ExpectContinue = false;
        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", Brand.Name + "/1.0");
        client.DefaultRequestHeaders.ConnectionClose = false;
        return client;
    }

    /// <summary>Signs in on the events socket and stays signed in. Only one client per app should call this.</summary>
    public void StartLogin(LocalDevice local, Func<IncomingCall, Task> onCall)
    {
        if (_eventsTask != null || !HasServer)
            return;
        _local = local;
        _eventsTask = Task.Run(() => EventsLoopAsync(local, onCall, _eventsStop.Token));
    }

    private static void Observe(Task task)
    {
        task.ContinueWith(static completed => _ = completed.Exception, TaskContinuationOptions.OnlyOnFaulted);
    }

    private Uri EventsUri()
    {
        Uri baseUri = GetBaseUri();
        UriBuilder builder = new(baseUri)
        {
            Scheme = baseUri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase) ? "wss" : "ws",
            Path = "/api/events",
            Query = string.Empty
        };
        return builder.Uri;
    }

    private async Task EventsLoopAsync(LocalDevice local, Func<IncomingCall, Task> onCall, CancellationToken cancellationToken)
    {
        int badRounds = 0;
        while (!cancellationToken.IsCancellationRequested)
        {
            TimeSpan wait = TimeSpan.FromSeconds(1);
            bool changedId = false;
            long startedAt = Environment.TickCount64;
            bool signedIn = false;
            ClientWebSocket socket = CreateSocket();
            try
            {
                _eventsSocket = socket;
                Uri uri = EventsUri();
                await socket.ConnectAsync(uri, cancellationToken).ConfigureAwait(false);
                string? loginError = await LoginAsync(socket, local, uri.Host, cancellationToken).ConfigureAwait(false);
                if (loginError != null)
                {
                    LastLoginError = loginError;
                    Diag.Log($"server: sign-in refused: {loginError}");
                    if (loginError == "id_taken")
                        changedId = true;
                    else
                        wait = TimeSpan.FromSeconds(loginError == "limited" ? 30 : 10);
                }
                else
                {
                    LastLoginError = string.Empty;
                    SetServerConnected(true);
                    Diag.Log($"server: signed in at {uri.Host}");
                    signedIn = true;
                    await ReadLoopAsync(socket, onCall, cancellationToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                Diag.Log($"server: {ex.GetType().Name}: {ex.Message}");
            }
            finally
            {
                SetServerConnected(false);
                FailPending("offline");
                try { socket.Abort(); } catch { }
                socket.Dispose();
                if (ReferenceEquals(_eventsSocket, socket))
                    _eventsSocket = null;
            }

            // Back off when sign in keeps failing, the ID keeps being taken, or two copies keep replacing each other.
            bool shortLived = !signedIn || Environment.TickCount64 - startedAt < 15000;
            badRounds = shortLived ? Math.Min(badRounds + 1, 10) : 0;
            if (changedId && IdTaken != null)
            {
                try { await IdTaken().ConfigureAwait(false); } catch (Exception) { }
                wait = badRounds > 2 ? BackOff(badRounds) : TimeSpan.Zero;
            }
            else if (badRounds > 1)
            {
                TimeSpan back = BackOff(badRounds);
                if (back > wait) wait = back;
            }
            try
            {
                if (wait > TimeSpan.Zero)
                    await Task.Delay(wait, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private static TimeSpan BackOff(int rounds) => TimeSpan.FromSeconds(Math.Min(300, 5 * Math.Pow(2, Math.Min(rounds - 2, 6))));

    /// <summary>Returns null when signed in, or the server's error word.</summary>
    private async Task<string?> LoginAsync(ClientWebSocket socket, LocalDevice local, string host, CancellationToken cancellationToken)
    {
        using CancellationTokenSource step = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        step.CancelAfter(LoginStepTimeout);
        string? challenge = await ReceiveTextAsync(socket, step.Token).ConfigureAwait(false);
        if (challenge == null)
            return "closed";
        if (!ServerAuth.TryParseChallenge(challenge, out byte[] nonce))
            return TryReadError(challenge) ?? "bad_challenge";
        string auth = ServerAuth.CreateAuthMessage(nonce, local.DeskId, local.Identity.PublicKey, host, data => local.Identity.Sign(data));
        await SendTextAsync(socket, auth, step.Token).ConfigureAwait(false);
        string? answer = await ReceiveTextAsync(socket, step.Token).ConfigureAwait(false);
        if (answer == null)
            return "closed";
        string type = ReadType(answer);
        if (type == "ready")
            return null;
        return TryReadError(answer) ?? "failed";
    }

    private static string ReadType(string json)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(json);
            return document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty("type", out JsonElement t)
                ? t.GetString() ?? string.Empty : string.Empty;
        }
        catch (JsonException)
        {
            return string.Empty;
        }
    }

    private static string? TryReadError(string json)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty("error", out JsonElement e))
                return e.GetString();
        }
        catch (JsonException)
        {
        }
        return null;
    }

    private async Task ReadLoopAsync(ClientWebSocket socket, Func<IncomingCall, Task> onCall, CancellationToken cancellationToken)
    {
        while (socket.State == WebSocketState.Open && !cancellationToken.IsCancellationRequested)
        {
            string? text = await ReceiveTextAsync(socket, cancellationToken).ConfigureAwait(false);
            if (text == null)
                return;
            JsonDocument document;
            try { document = JsonDocument.Parse(text); }
            catch (JsonException) { continue; }
            using (document)
            {
                JsonElement root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("type", out JsonElement type))
                    continue;
                string kind = type.GetString() ?? string.Empty;
                if (kind == "ring"
                    && root.TryGetProperty("token", out JsonElement token) && root.TryGetProperty("fromId", out JsonElement fromId)
                    && ServerAuth.IsValidId(fromId.GetString()))
                {
                    Observe(onCall(new IncomingCall(token.GetString() ?? string.Empty, fromId.GetString() ?? string.Empty)));
                }
                else if ((kind == "call-result" || kind == "online-result") && root.TryGetProperty("ref", out JsonElement reference))
                {
                    string key = reference.GetString() ?? string.Empty;
                    if (_pending.TryRemove(key, out TaskCompletionSource<JsonElement>? source))
                        source.TrySetResult(root.Clone());
                }
            }
        }
    }

    private static async Task<string?> ReceiveTextAsync(ClientWebSocket socket, CancellationToken token)
    {
        byte[] buffer = new byte[8 * 1024];
        using MemoryStream message = new();
        while (true)
        {
            ValueWebSocketReceiveResult result = await socket.ReceiveAsync(buffer.AsMemory(), token).ConfigureAwait(false);
            if (result.MessageType == WebSocketMessageType.Close)
                return null;
            if (message.Length + result.Count > MaxMessageBytes)
                throw new InvalidDataException("The server message is too large.");
            message.Write(buffer, 0, result.Count);
            if (result.EndOfMessage)
                return Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length);
        }
    }

    /// <summary>The caller's token only limits the wait for the send lock. Once writing, only the login's own stop can interrupt it, so a cancelled call never aborts the login socket.</summary>
    private async Task SendTextAsync(ClientWebSocket socket, string text, CancellationToken token, bool callerCancels = false)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(text);
        await _socketSend.WaitAsync(token).ConfigureAwait(false);
        try
        {
            using CancellationTokenSource writeLimit = CancellationTokenSource.CreateLinkedTokenSource(_eventsStop.Token);
            if (callerCancels) writeLimit.CancelAfter(RequestTimeout);
            await socket.SendAsync(bytes, WebSocketMessageType.Text, true, callerCancels ? writeLimit.Token : token).ConfigureAwait(false);
        }
        finally
        {
            _socketSend.Release();
        }
    }

    private void FailPending(string error)
    {
        foreach (string key in _pending.Keys.ToList())
        {
            if (_pending.TryRemove(key, out TaskCompletionSource<JsonElement>? source))
            {
                using JsonDocument document = JsonDocument.Parse("{\"error\":\"" + error + "\"}");
                source.TrySetResult(document.RootElement.Clone());
            }
        }
    }

    private async Task<JsonElement> RequestAsync(object body, string reference, CancellationToken cancellationToken)
    {
        ClientWebSocket? socket = _eventsSocket;
        if (socket == null || socket.State != WebSocketState.Open || !IsServerConnected)
            throw new InvalidOperationException("offline-server");
        TaskCompletionSource<JsonElement> source = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[reference] = source;
        try
        {
            await SendTextAsync(socket, JsonSerializer.Serialize(body), cancellationToken, callerCancels: true).ConfigureAwait(false);
            return await source.Task.WaitAsync(RequestTimeout, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _pending.TryRemove(reference, out _);
        }
    }

    private string NextRef() => "r" + Interlocked.Increment(ref _refCounter).ToString();

    /// <summary>Asks the server to ring the other desk. Returns the call token, or a short plain message.</summary>
    public async Task<(string? Token, string? Error)> CallDetailedAsync(string targetId, CancellationToken cancellationToken = default)
    {
        string target = Digits(targetId);
        if (!ServerAuth.IsValidId(target))
            return (null, "That ID is not right. A " + Brand.Name + " ID has 10 digits.");
        try
        {
            string reference = NextRef();
            JsonElement answer = await RequestAsync(new { type = "call", @ref = reference, target }, reference, cancellationToken).ConfigureAwait(false);
            if (answer.TryGetProperty("token", out JsonElement token) && !string.IsNullOrWhiteSpace(token.GetString()))
                return (token.GetString(), null);
            string error = answer.TryGetProperty("error", out JsonElement e) ? e.GetString() ?? string.Empty : string.Empty;
            return (null, error switch
            {
                "offline" => "That device is not online. Open " + Brand.Name + " on it and try again.",
                "limited" => "Too many tries. Wait a minute and try again.",
                _ => "Could not start the call. Try again."
            });
        }
        catch (InvalidOperationException)
        {
            return (null, "This PC is still connecting. Wait a few seconds, then try again.");
        }
        catch (TimeoutException)
        {
            return (null, "The server did not answer. Try again.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return (null, "The server did not answer. Try again.");
        }
        catch (WebSocketException)
        {
            return (null, "The connection to the server was lost. Try again.");
        }
    }

    /// <summary>Which of these IDs are online now. Empty when the server cannot be asked.</summary>
    public async Task<HashSet<string>> OnlineAsync(IEnumerable<string> ids, CancellationToken cancellationToken = default)
    {
        HashSet<string> online = new(StringComparer.Ordinal);
        List<string> asked = ids.Select(Digits).Where(ServerAuth.IsValidId).Distinct().Take(100).ToList();
        if (asked.Count == 0)
            return online;
        try
        {
            string reference = NextRef();
            JsonElement answer = await RequestAsync(new { type = "online", @ref = reference, ids = asked }, reference, cancellationToken).ConfigureAwait(false);
            if (answer.TryGetProperty("online", out JsonElement list) && list.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in list.EnumerateArray())
                    if (item.GetString() is string id && asked.Contains(id))
                        online.Add(id);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or TimeoutException or WebSocketException
            || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
        }
        return online;
    }

    public async Task<bool> IsOnlineAsync(string deskId, CancellationToken cancellationToken = default)
    {
        string id = Digits(deskId);
        return (await OnlineAsync(new[] { id }, cancellationToken).ConfigureAwait(false)).Contains(id);
    }

    public Task<MeetingSessionTransport> JoinSessionAsync(string token, LocalDevice local, bool initiator, CancellationToken cancellationToken = default)
    {
        Uri baseUri = GetBaseUri();
        UriBuilder builder = new(baseUri)
        {
            Scheme = baseUri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase) ? "wss" : "ws",
            Path = $"/api/join/{Uri.EscapeDataString(token)}"
        };
        return MeetingSessionTransport.ConnectAsync(builder.Uri, local, initiator, cancellationToken);
    }

    private static string Digits(string value) => new string((value ?? string.Empty).Where(char.IsDigit).ToArray());

    private static ClientWebSocket CreateSocket()
    {
        ClientWebSocket socket = new();
        socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
        socket.Options.HttpVersion = HttpVersion.Version11;
        socket.Options.HttpVersionPolicy = HttpVersionPolicy.RequestVersionOrLower;
        return socket;
    }

    public async Task<MeetingVersion?> GetVersionAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            return await _httpClient.GetFromJsonAsync<MeetingVersion>($"{GetBaseUri()}/api/version", cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidOperationException)
        {
            return null;
        }
        catch (HttpRequestException)
        {
            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public async Task<bool> IsHealthyAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            using HttpResponseMessage response = await _httpClient.GetAsync($"{GetBaseUri()}/api/health", cancellationToken).ConfigureAwait(false);
            return response.IsSuccessStatusCode;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
        catch (HttpRequestException)
        {
            return false;
        }
        catch (UriFormatException)
        {
            return false;
        }
    }

    /// <summary>The hosted meeting server, so PCs can meet over the internet without any setting (HTTPS, see <see cref="UsesHttps"/>).</summary>
    public const string DefaultServerAddress = "kdockserver.runasp.net";

    /// <summary>The default saved by earlier versions; it only reached a server on the same PC, so it is moved to <see cref="DefaultServerAddress"/>.</summary>
    private static readonly string OldDefaultServerAddress = $"localhost:{Protocol.MeetingPort}";

    public void SetServerAddress(string value)
    {
        bool none = _isolated && string.IsNullOrWhiteSpace(value);
        string normalized = none ? string.Empty : NormalizeServerAddress(value);
        bool changed = !string.Equals(ServerAddress, normalized, StringComparison.OrdinalIgnoreCase);
        ServerAddress = normalized;
        File.WriteAllText(_serverPath, normalized);
        if (changed)
        {
            SetServerConnected(false);
            try { _eventsSocket?.Abort(); } catch { }
        }
    }

    private void SetServerConnected(bool connected)
    {
        if (IsServerConnected == connected)
            return;
        IsServerConnected = connected;
        ServerConnectionChanged?.Invoke(connected);
    }

    private Uri GetBaseUri()
    {
        string raw = (ServerAddress ?? string.Empty).Trim().TrimEnd('/');
        if (raw.Length == 0)
            throw new InvalidOperationException("no-server");
        if (raw.Contains("://", StringComparison.Ordinal))
            return new Uri(raw);
        return new Uri((UsesHttps(raw) ? "https://" : "http://") + raw);
    }

    private static bool UsesHttps(string address)
    {
        string host = address;
        int colon = address.LastIndexOf(':');
        if (colon > 0 && int.TryParse(address[(colon + 1)..], out _))
            host = address[..colon];
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || System.Net.IPAddress.TryParse(host, out _))
            return false;
        return host.Contains("runasp.net", StringComparison.OrdinalIgnoreCase)
            || host.Contains("tryasp.net", StringComparison.OrdinalIgnoreCase)
            || (host.Contains('.') && host.Any(char.IsLetter) && colon < 0);
    }

    private string LoadServerAddress()
    {
        if (File.Exists(_serverPath))
        {
            string value = File.ReadAllText(_serverPath).Trim();
            if (!string.IsNullOrWhiteSpace(value) && !string.Equals(NormalizeServerAddress(value), OldDefaultServerAddress, StringComparison.OrdinalIgnoreCase))
                return NormalizeServerAddress(value);
        }

        if (_isolated)
            return string.Empty;
        // No address yet, or the old same-PC default: use the hosted server. An address the user typed is kept above.
        File.WriteAllText(_serverPath, DefaultServerAddress);
        return DefaultServerAddress;
    }

    private static string NormalizeServerAddress(string value)
    {
        string address = (value ?? string.Empty).Trim();
        if (address.Contains("://", StringComparison.Ordinal))
            address = new Uri(address).Authority;
        return string.IsNullOrWhiteSpace(address) ? DefaultServerAddress : address.TrimEnd('/');
    }

    public void Dispose()
    {
        _eventsStop.Cancel();
        try { _eventsSocket?.Abort(); } catch { }
        try { _eventsTask?.GetAwaiter().GetResult(); } catch { }
        _eventsStop.Dispose();
        _httpClient.Dispose();
    }
}

public sealed class MeetingVersion
{
    public int Protocol { get; set; }
    public string Product { get; set; } = string.Empty;
    public string PackageUrl { get; set; } = string.Empty;
}

public sealed record IncomingCall(string Token, string FromId);
