using System;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace DecimalCorp.Licensing
{
    /// <summary>The answer of ProductHub (SPEC.md section 6).</summary>
    public sealed class ServerAnswer
    {
        public bool Ok { get; private set; }
        /// <summary>The licence text on success.</summary>
        public string? Licence { get; private set; }
        /// <summary>The error code (<c>unknown_key</c>, <c>key_in_use</c>, <c>blocked</c> …) on failure.</summary>
        public string? Error { get; private set; }
        /// <summary>ProductHub's own words for the user, when it sent any.</summary>
        public string? Message { get; private set; }
        /// <summary>The server could not be reached (no network, no answer, not set).</summary>
        public bool Unreachable { get; private set; }

        public const string Blocked = "blocked";

        public static ServerAnswer Success(string? licence) => new ServerAnswer { Ok = true, Licence = licence };
        public static ServerAnswer Failure(string error, string? message) => new ServerAnswer { Error = error, Message = message };
        public static ServerAnswer NoServer(string? message) => new ServerAnswer { Unreachable = true, Message = message };
    }

    /// <summary>ProductHub's licensing calls.</summary>
    public interface ILicenceServer
    {
        Task<ServerAnswer> ActivateAsync(string key, string request, CancellationToken ct);
        Task<ServerAnswer> RenewAsync(string licence, string request, CancellationToken ct);
        Task<ServerAnswer> DeactivateAsync(string licence, string request, CancellationToken ct);
    }

    /// <summary>ProductHub over HTTPS (plain HTTP only to this PC, for a ProductHub under test).</summary>
    public sealed class HttpLicenceServer : ILicenceServer
    {
        /// <summary>The ProductHub address used when the setting <c>Licensing:Server</c> is empty.</summary>
        public const string ProductHub = "https://decimalcorpapi.runasp.net";

        /// <summary><paramref name="configured"/>, or <see cref="ProductHub"/> when it is empty.</summary>
        public static string AddressOrDefault(string? configured) => string.IsNullOrWhiteSpace(configured) ? ProductHub : configured!;

        readonly HttpClient _http;
        readonly Uri? _base;

        public HttpLicenceServer(HttpClient http, string? address)
        {
            _http = http ?? throw new ArgumentNullException(nameof(http));
            if (Uri.TryCreate((address ?? "").Trim().TrimEnd('/') + "/", UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttps || (u.Scheme == Uri.UriSchemeHttp && u.IsLoopback)))
                _base = u;
        }

        /// <summary>False when no usable address is set; online calls then answer <see cref="ServerAnswer.Unreachable"/>.</summary>
        public bool IsSet => _base != null;

        public Task<ServerAnswer> ActivateAsync(string key, string request, CancellationToken ct) => PostAsync("api/licensing/v1/activate", new { key, request }, ct);
        public Task<ServerAnswer> RenewAsync(string licence, string request, CancellationToken ct) => PostAsync("api/licensing/v1/renew", new { licence, request }, ct);
        public Task<ServerAnswer> DeactivateAsync(string licence, string request, CancellationToken ct) => PostAsync("api/licensing/v1/deactivate", new { licence, request }, ct);

        async Task<ServerAnswer> PostAsync(string path, object body, CancellationToken ct)
        {
            if (_base == null) return ServerAnswer.NoServer(null);
            try
            {
                using (var content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"))
                using (var res = await _http.PostAsync(new Uri(_base, path), content, ct).ConfigureAwait(false))
                {
                    var text = await res.Content.ReadAsStringAsync().ConfigureAwait(false);
                    string? Get(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
                    JsonElement doc = default;
                    try { using (var d = JsonDocument.Parse(text)) doc = d.RootElement.Clone(); }
                    catch (JsonException) { }
                    if (res.IsSuccessStatusCode) return ServerAnswer.Success(Get(doc, "licence"));
                    if ((int)res.StatusCode >= 500 || doc.ValueKind != JsonValueKind.Object) return ServerAnswer.NoServer(Get(doc, "message"));
                    return ServerAnswer.Failure(Get(doc, "error") ?? "bad_request", Get(doc, "message"));
                }
            }
            catch (HttpRequestException ex) { return ServerAnswer.NoServer(ex.Message); }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested) { return ServerAnswer.NoServer(null); }   // time-out
        }
    }
}
