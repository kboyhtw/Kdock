using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DecimalCorp.Licensing
{
    /// <summary>The request code a product sends to ProductHub (SPEC.md section 4).</summary>
    public sealed class LicenceRequest
    {
        public const string Prefix = "DREQ1.";

        [JsonPropertyName("v")] public int V { get; set; } = 1;
        [JsonPropertyName("product")] public string Product { get; set; } = "";
        [JsonPropertyName("version")] public string Version { get; set; } = "";
        [JsonPropertyName("machine")] public string Machine { get; set; } = "";
        [JsonPropertyName("fp")] public Fingerprint Fp { get; set; } = new Fingerprint();
        [JsonPropertyName("created")] public DateTime Created { get; set; }
        [JsonPropertyName("nonce")] public string Nonce { get; set; } = "";

        public static LicenceRequest For(string product, string version, MachineIds ids, DateTime utcNow)
        {
            var nonce = new byte[12];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(nonce);
            return new LicenceRequest { Product = product, Version = version, Machine = ids.MachineName, Fp = Fingerprint.Of(ids), Created = utcNow, Nonce = B64u.Encode(nonce) };
        }

        public string ToText() => Prefix + B64u.Encode(JsonSerializer.SerializeToUtf8Bytes(this, Json.Options));

        /// <summary>Null when the text is not a request code.</summary>
        public static LicenceRequest? TryParse(string? text)
        {
            var t = Json.Squeeze(text);
            if (!t.StartsWith(Prefix, StringComparison.Ordinal)) return null;
            var bytes = B64u.TryDecode(t.Substring(Prefix.Length));
            if (bytes == null) return null;
            try { var r = JsonSerializer.Deserialize<LicenceRequest>(bytes, Json.Options); return r != null && r.V == 1 ? r : null; }
            catch (JsonException) { return null; }
        }
    }

    /// <summary>What a licence says (SPEC.md section 5). Only trusted after <see cref="LicenceVerifier"/> has checked its signature.</summary>
    public sealed class LicencePayload
    {
        [JsonPropertyName("v")] public int V { get; set; } = 1;
        [JsonPropertyName("kid")] public string Kid { get; set; } = "";
        [JsonPropertyName("lid")] public string Lid { get; set; } = "";
        [JsonPropertyName("product")] public string Product { get; set; } = "";
        [JsonPropertyName("edition")] public string Edition { get; set; } = "";
        [JsonPropertyName("customer")] public string Customer { get; set; } = "";
        [JsonPropertyName("fp")] public Fingerprint Fp { get; set; } = new Fingerprint();
        [JsonPropertyName("issued")] public DateTime Issued { get; set; }
        [JsonPropertyName("expires")] public DateTime? Expires { get; set; }
        [JsonPropertyName("renewDays")] public int RenewDays { get; set; }
        [JsonPropertyName("trial")] public bool Trial { get; set; }
        [JsonPropertyName("features")] public Dictionary<string, string> Features { get; set; } = new Dictionary<string, string>();

        /// <summary>The end of validity: <see cref="Expires"/>, or for an online licence the renewal deadline when that comes first. Null: no end.</summary>
        [JsonIgnore]
        public DateTime? ValidUntil
        {
            get
            {
                DateTime? renew = RenewDays > 0 ? Issued.AddDays(RenewDays) : (DateTime?)null;
                if (Expires == null) return renew;
                if (renew == null) return Expires;
                return renew < Expires ? renew : Expires;
            }
        }

        /// <summary>From when the product renews an online licence: half its renewal time.</summary>
        [JsonIgnore] public DateTime? RenewFrom => RenewDays > 0 ? Issued.AddDays(RenewDays / 2.0) : (DateTime?)null;

        public bool Has(string feature) => feature != null && Features.Keys.Any(k => string.Equals(k, feature, StringComparison.OrdinalIgnoreCase));

        /// <summary>The number given for a feature; null when the feature is missing or has no number (no limit).</summary>
        public int? Limit(string feature)
        {
            var hit = Features.FirstOrDefault(kv => string.Equals(kv.Key, feature, StringComparison.OrdinalIgnoreCase));
            return hit.Key != null && int.TryParse(hit.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : (int?)null;
        }
    }

    /// <summary>A licence as text: <c>DLIC1.payload.signature</c>, with optional <c>#</c> lines before it.</summary>
    public sealed class LicenceText
    {
        public const string Prefix = "DLIC1.";

        LicenceText(string text, string signed, byte[] signature, LicencePayload payload) { Text = text; Signed = signed; Signature = signature; Payload = payload; }

        /// <summary>The licence without comment lines or white space.</summary>
        public string Text { get; }
        internal string Signed { get; }
        internal byte[] Signature { get; }
        public LicencePayload Payload { get; }

        /// <summary>Null when the text is not a version 1 licence. The signature is not checked here.</summary>
        public static LicenceText? TryParse(string? text)
        {
            var lines = (text ?? "").Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith("#", StringComparison.Ordinal));
            var t = Json.Squeeze(string.Concat(lines));
            if (!t.StartsWith(Prefix, StringComparison.Ordinal)) return null;
            var parts = t.Split('.');
            if (parts.Length != 3) return null;
            var body = B64u.TryDecode(parts[1]);
            var sig = B64u.TryDecode(parts[2]);
            if (body == null || sig == null || sig.Length != 64) return null;
            try
            {
                var p = JsonSerializer.Deserialize<LicencePayload>(body, Json.Options);
                if (p == null || p.V != 1 || p.Fp == null || p.Features == null) return null;
                p.Issued = DateTime.SpecifyKind(p.Issued, DateTimeKind.Utc);
                if (p.Expires != null) p.Expires = DateTime.SpecifyKind(p.Expires.Value, DateTimeKind.Utc);
                return new LicenceText(t, parts[0] + "." + parts[1], sig, p);
            }
            catch (JsonException) { return null; }
        }

        /// <summary>The text for a <c>.lic</c> file: readable comment lines, then the licence.</summary>
        public string ToFileText()
        {
            var p = Payload;
            var sb = new StringBuilder();
            sb.Append("# ").Append(p.Product).Append(" - ").Append(p.Edition).Append('\n');
            if (p.Customer.Length > 0) sb.Append("# ").Append(p.Customer).Append('\n');
            sb.Append("# ").Append(p.Expires?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "-").Append('\n');
            sb.Append(Text).Append('\n');
            return sb.ToString();
        }
    }

    static class Json
    {
        internal static readonly JsonSerializerOptions Options = new JsonSerializerOptions { PropertyNameCaseInsensitive = false };

        /// <summary>The text without any white space (a code pasted across lines still reads).</summary>
        internal static string Squeeze(string? text) => new string((text ?? "").Where(c => !char.IsWhiteSpace(c)).ToArray());
    }
}
