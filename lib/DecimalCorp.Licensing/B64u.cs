using System;

namespace DecimalCorp.Licensing
{
    /// <summary>Base64url without padding (SPEC.md section 2).</summary>
    public static class B64u
    {
        public static string Encode(byte[] data) => Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');

        /// <summary>Null when the text is not base64url.</summary>
        public static byte[]? TryDecode(string text)
        {
            if (text == null) return null;
            var s = text.Replace('-', '+').Replace('_', '/');
            switch (s.Length % 4)
            {
                case 1: return null;
                case 2: s += "=="; break;
                case 3: s += "="; break;
            }
            try { return Convert.FromBase64String(s); }
            catch (FormatException) { return null; }
        }
    }
}
