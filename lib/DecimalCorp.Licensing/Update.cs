using System;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DecimalCorp.Licensing
{
    /// <summary>What a signed update says (UPDATES.md section 3). ProductHub signs it; the download is checked against <see cref="Sha256"/>.</summary>
    public sealed class UpdateManifest
    {
        [JsonPropertyName("v")] public int V { get; set; } = 1;
        [JsonPropertyName("kid")] public string Kid { get; set; } = "";
        [JsonPropertyName("product")] public string Product { get; set; } = "";
        [JsonPropertyName("version")] public string Version { get; set; } = "";
        /// <summary>The installer's file name, for example <c>VisionPilot-Station-Setup-1.4.0.exe</c>.</summary>
        [JsonPropertyName("file")] public string File { get; set; } = "";
        [JsonPropertyName("size")] public long Size { get; set; }
        /// <summary>SHA-256 of the installer, lower-case hex.</summary>
        [JsonPropertyName("sha256")] public string Sha256 { get; set; } = "";
        /// <summary>What changed, in plain words for the user.</summary>
        [JsonPropertyName("notes")] public string Notes { get; set; } = "";
        [JsonPropertyName("issued")] public DateTime Issued { get; set; }

        /// <summary>The version as a number; null when it is not one (such an update is never offered).</summary>
        public Version? ParsedVersion => UpdateText.TryVersion(Version);
    }

    /// <summary>The signed text <c>DUPD1.payload.signature</c> (UPDATES.md section 3).</summary>
    public sealed class UpdateText
    {
        public const string Prefix = "DUPD1.";

        UpdateText(string text, string signed, byte[] signature, UpdateManifest manifest) { Text = text; Signed = signed; Signature = signature; Manifest = manifest; }

        public string Text { get; }
        internal string Signed { get; }
        internal byte[] Signature { get; }
        public UpdateManifest Manifest { get; }

        /// <summary>Null when the text is not a version 1 update. The signature is not checked here.</summary>
        public static UpdateText? TryParse(string? text)
        {
            var t = Json.Squeeze(text);
            if (!t.StartsWith(Prefix, StringComparison.Ordinal)) return null;
            var parts = t.Split('.');
            if (parts.Length != 3) return null;
            var body = B64u.TryDecode(parts[1]);
            var sig = B64u.TryDecode(parts[2]);
            if (body == null || sig == null || sig.Length != 64) return null;
            try
            {
                var m = JsonSerializer.Deserialize<UpdateManifest>(body, Json.Options);
                if (m == null || m.V != 1 || m.Size <= 0 || m.Sha256.Length != 64 || !SafeFileName(m.File)) return null;
                m.Issued = DateTime.SpecifyKind(m.Issued, DateTimeKind.Utc);
                return new UpdateText(t, parts[0] + "." + parts[1], sig, m);
            }
            catch (JsonException) { return null; }
        }

        /// <summary>True when ProductHub signed it with a trusted key and it is for <paramref name="product"/>.</summary>
        public bool IsGenuineFor(string product, TrustedKeys keys)
        {
            if (keys == null) throw new ArgumentNullException(nameof(keys));
            var m = Manifest;
            return keys.Knows(m.Kid) && keys.Verify(m.Kid, Encoding.ASCII.GetBytes(Signed), Signature)
                && string.Equals(m.Product, product, StringComparison.Ordinal) && m.ParsedVersion != null;
        }

        /// <summary>True when the update is genuine, for this product and newer than <paramref name="currentVersion"/> (never a downgrade).</summary>
        public bool IsNewerFor(string product, string currentVersion, TrustedKeys keys)
        {
            var now = TryVersion(currentVersion) ?? new Version(0, 0);
            return IsGenuineFor(product, keys) && Manifest.ParsedVersion! > now;
        }

        internal static Version? TryVersion(string? text)
        {
            var t = (text ?? "").Trim();
            var plus = t.IndexOfAny(new[] { '+', '-', ' ' });
            if (plus >= 0) t = t.Substring(0, plus);
            if (!System.Version.TryParse(t, out var v)) return null;
            return new Version(v.Major, v.Minor, Math.Max(0, v.Build), Math.Max(0, v.Revision));
        }

        /// <summary>A plain file name: no folder, no "..", ends in .exe or .msi.</summary>
        internal static bool SafeFileName(string? name)
        {
            if (string.IsNullOrWhiteSpace(name) || name!.Length > 200) return false;
            if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.Contains("..") || name.IndexOfAny(new[] { '/', '\\', ':' }) >= 0) return false;
            var ext = Path.GetExtension(name).ToLowerInvariant();
            return ext == ".exe" || ext == ".msi";
        }

        /// <summary>SHA-256 of a file, lower-case hex.</summary>
        public static string Sha256Of(string path)
        {
            using (var sha = SHA256.Create())
            using (var f = System.IO.File.OpenRead(path))
                return string.Concat(sha.ComputeHash(f).Select(b => b.ToString("x2", CultureInfo.InvariantCulture)));
        }

        /// <summary>True when the file has the size and hash the signed update names.</summary>
        public bool Matches(string path)
        {
            var info = new FileInfo(path);
            return info.Exists && info.Length == Manifest.Size && string.Equals(Sha256Of(path), Manifest.Sha256, StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>
    /// An offline update package (<c>.vpupd</c>, UPDATES.md section 6): a zip with <c>update.dupd</c> (the signed text) and the installer.
    /// Anyone may carry it; the signature and the hash decide whether it is used.
    /// </summary>
    public static class UpdatePackage
    {
        public const string Extension = ".vpupd";
        public const string ManifestEntry = "update.dupd";

        /// <summary>Writes a package from a signed text and its installer.</summary>
        public static void Write(string packagePath, string updateText, string installerPath)
        {
            var u = UpdateText.TryParse(updateText) ?? throw new ArgumentException("Not a signed update.", nameof(updateText));
            using (var zip = ZipFile.Open(packagePath, ZipArchiveMode.Create))
            {
                using (var w = new StreamWriter(zip.CreateEntry(ManifestEntry).Open(), new UTF8Encoding(false))) w.Write(u.Text);
                zip.CreateEntryFromFile(installerPath, u.Manifest.File);
            }
        }

        /// <summary>
        /// Opens a package: returns the signed text and copies the installer to <paramref name="folder"/> under its SHA-256 name.
        /// Null (and nothing kept) when it is not a package, not signed with a trusted key, or the installer does not match. The caller checks the product and version.
        /// </summary>
        public static UpdateText? Extract(Stream package, string folder, TrustedKeys keys, out string? installerPath)
        {
            installerPath = null;
            try
            {
                using (var zip = new ZipArchive(package, ZipArchiveMode.Read, leaveOpen: true))
                {
                    var entry = zip.GetEntry(ManifestEntry);
                    if (entry == null || entry.Length > 64 * 1024) return null;
                    string text;
                    using (var r = new StreamReader(entry.Open(), Encoding.UTF8)) text = r.ReadToEnd();
                    var u = UpdateText.TryParse(text);
                    if (u == null || !u.IsGenuineFor(u.Manifest.Product, keys)) return null;
                    var file = zip.GetEntry(u.Manifest.File);
                    if (file == null || file.Length != u.Manifest.Size) return null;
                    Directory.CreateDirectory(folder);
                    var target = Path.Combine(folder, u.Manifest.Sha256.ToLowerInvariant() + Path.GetExtension(u.Manifest.File));
                    var temp = target + ".part";
                    using (var src = file.Open())
                    using (var dst = System.IO.File.Create(temp)) src.CopyTo(dst);
                    if (!u.Matches(temp)) { System.IO.File.Delete(temp); return null; }
                    if (System.IO.File.Exists(target)) System.IO.File.Delete(target);
                    System.IO.File.Move(temp, target);
                    installerPath = target;
                    return u;
                }
            }
            catch (InvalidDataException) { return null; }
        }
    }
}
