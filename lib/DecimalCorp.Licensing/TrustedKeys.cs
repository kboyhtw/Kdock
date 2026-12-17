using System;
using System.Collections.Generic;
using System.Security.Cryptography;

namespace DecimalCorp.Licensing
{
    /// <summary>
    /// The ProductHub public keys a product trusts, by <c>kid</c> (SPEC.md section 8). Public keys only: they check a signature and cannot make one.
    /// </summary>
    public sealed class TrustedKeys
    {
        /// <summary>
        /// Keys of the ProductHub that signs real licences (https://decimalcorpapi.runasp.net/api/licensing/v1/keys). When ProductHub makes a new key,
        /// add it here and keep the old one, so licences signed with it stay valid.
        /// </summary>
        public const string ProductionKid = "ph-2026-1";

        static readonly KeyValuePair<string, string>[] Production =
        {
            new KeyValuePair<string, string>(ProductionKid, "BFF2zQdi2vc4FM7R0rGi1EhlinpvYS81_suatalPCdIYhg1MBLGc47YH1vWFQRfd-JKevDgIi4Gt3uzwrdAg5zs"),
        };

        /// <summary>True when this build trusts <paramref name="kid"/>.</summary>
        public bool Trusts(string kid) => Knows(kid);

        /// <summary>The development key. Trusted by Debug builds only; its private key stays on the developer PC.</summary>
        public const string DevKid = "dev-1";
        const string DevPublic = "BCTCowtmieSBvK3PT0y6nAl-uyoU_qAeUG_86UMXt5brzQHDOwYyiIVcVK0R1x7lWAc2b24wGOjXTpZ2KTEAq4g";

        readonly Dictionary<string, ECParameters> _keys = new Dictionary<string, ECParameters>(StringComparer.Ordinal);

        /// <summary>The keys this build trusts.</summary>
        public static TrustedKeys Default
        {
            get
            {
                var t = new TrustedKeys();
                foreach (var kv in Production) t.Add(kv.Key, kv.Value);
#if DEBUG
                t.Add(DevKid, DevPublic);
#endif
                return t;
            }
        }

        public int Count => _keys.Count;

        /// <summary>Adds a key given as <c>b64u(0x04 || X || Y)</c> (65 bytes, P-256).</summary>
        public TrustedKeys Add(string kid, string publicKey)
        {
            var raw = B64u.TryDecode(publicKey);
            if (raw == null || raw.Length != 65 || raw[0] != 4) throw new ArgumentException("Not a P-256 public key: " + kid, nameof(publicKey));
            var x = new byte[32]; var y = new byte[32];
            Array.Copy(raw, 1, x, 0, 32); Array.Copy(raw, 33, y, 0, 32);
            _keys[kid] = new ECParameters { Curve = ECCurve.NamedCurves.nistP256, Q = new ECPoint { X = x, Y = y } };
            return this;
        }

        internal bool Verify(string kid, byte[] data, byte[] signature)
        {
            if (!_keys.TryGetValue(kid, out var p)) return false;
            using (var ec = ECDsa.Create(p))
                return ec.VerifyData(data, signature, HashAlgorithmName.SHA256);
        }

        internal bool Knows(string kid) => _keys.ContainsKey(kid);
    }
}
