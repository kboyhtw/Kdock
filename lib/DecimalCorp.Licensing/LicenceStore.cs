using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DecimalCorp.Licensing
{
    /// <summary>What the product remembers on the PC besides the licence: the latest time seen, the newest licence per <c>lid</c>, the trial start.</summary>
    public sealed class LicenceMemory
    {
        /// <summary>The ids of the PC this was written on (a copy from another PC is ignored).</summary>
        [JsonPropertyName("pc")] public string Pc { get; set; } = "";
        [JsonPropertyName("seen")] public DateTime LastSeen { get; set; }
        [JsonPropertyName("issued")] public Dictionary<string, DateTime> NewestIssued { get; set; } = new Dictionary<string, DateTime>();
        [JsonPropertyName("trial")] public DateTime? TrialStart { get; set; }

        /// <summary>Two copies made one: the latest time, the newest licences, the earliest trial start.</summary>
        public static LicenceMemory Merge(string pc, IEnumerable<LicenceMemory?> copies)
        {
            var m = new LicenceMemory { Pc = pc };
            foreach (var c in copies.Where(c => c != null && c.Pc == pc))
            {
                if (c!.LastSeen > m.LastSeen) m.LastSeen = c.LastSeen;
                foreach (var kv in c.NewestIssued)
                    if (!m.NewestIssued.TryGetValue(kv.Key, out var t) || kv.Value > t) m.NewestIssued[kv.Key] = kv.Value;
                if (c.TrialStart != null && (m.TrialStart == null || c.TrialStart < m.TrialStart)) m.TrialStart = c.TrialStart;
            }
            return m;
        }
    }

    /// <summary>Where the licence text and <see cref="LicenceMemory"/> are kept.</summary>
    public interface ILicenceStore
    {
        string? ReadLicence();
        void WriteLicence(string? text);
        LicenceMemory ReadMemory(string pc);
        void WriteMemory(LicenceMemory memory);
    }

    /// <summary>Keeps everything in memory (tests).</summary>
    public sealed class MemoryLicenceStore : ILicenceStore
    {
        public string? Licence { get; set; }
        public LicenceMemory? Memory { get; set; }
        public string? ReadLicence() => Licence;
        public void WriteLicence(string? text) => Licence = text;
        public LicenceMemory ReadMemory(string pc) => LicenceMemory.Merge(pc, new[] { Memory });
        public void WriteMemory(LicenceMemory memory) => Memory = memory;
    }

    /// <summary>
    /// The PC store: <c>licence.lic</c> and <c>state.dat</c> in a folder (for example <c>%ProgramData%\VisionPilot\Licence\Station</c>) and a second copy of the state in
    /// the user's registry. The state is protected with Windows DPAPI (machine scope); on other systems it is kept as written.
    /// </summary>
    public sealed class FileLicenceStore : ILicenceStore
    {
        readonly string _folder;
        readonly string _product;
        readonly bool _registryCopy;

        public FileLicenceStore(string folder, string product, bool registryCopy = true)
        {
            _folder = folder ?? throw new ArgumentNullException(nameof(folder));
            _product = product ?? throw new ArgumentNullException(nameof(product));
            _registryCopy = registryCopy && RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
        }

        public string Folder => _folder;
        string LicencePath => Path.Combine(_folder, "licence.lic");
        string StatePath => Path.Combine(_folder, "state.dat");
        string RegistryPath => @"Software\DecimalCorp\Licensing\" + _product;

        public string? ReadLicence() => File.Exists(LicencePath) ? File.ReadAllText(LicencePath) : null;

        public void WriteLicence(string? text)
        {
            if (text == null) { if (File.Exists(LicencePath)) File.Delete(LicencePath); return; }
            Directory.CreateDirectory(_folder);
            File.WriteAllText(LicencePath, text);
        }

        public LicenceMemory ReadMemory(string pc)
        {
            var copies = new List<LicenceMemory?>();
            try { if (File.Exists(StatePath)) copies.Add(Open(File.ReadAllBytes(StatePath))); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            if (_registryCopy) copies.Add(Open(ReadRegistry()));
            return LicenceMemory.Merge(pc, copies);
        }

        public void WriteMemory(LicenceMemory memory)
        {
            var bytes = Seal(memory);
            try { Directory.CreateDirectory(_folder); File.WriteAllBytes(StatePath, bytes); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }   // the registry copy still holds it
            if (_registryCopy) WriteRegistry(bytes);
        }

        byte[] Entropy => Encoding.UTF8.GetBytes("DecimalCorp.Licensing|" + _product);

        byte[] Seal(LicenceMemory m)
        {
            var plain = JsonSerializer.SerializeToUtf8Bytes(m);
            return RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? ProtectedData.Protect(plain, Entropy, DataProtectionScope.LocalMachine) : plain;
        }

        LicenceMemory? Open(byte[]? sealedBytes)
        {
            if (sealedBytes == null || sealedBytes.Length == 0) return null;
            try
            {
                var plain = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? ProtectedData.Unprotect(sealedBytes, Entropy, DataProtectionScope.LocalMachine) : sealedBytes;
                return JsonSerializer.Deserialize<LicenceMemory>(plain);
            }
            catch (CryptographicException) { return null; }   // edited or from another PC
            catch (JsonException) { return null; }
        }

        byte[]? ReadRegistry()
        {
            try
            {
                using (var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RegistryPath))
                    return key?.GetValue("State") as byte[];
            }
            catch (Exception ex) when (ex is System.Security.SecurityException || ex is UnauthorizedAccessException || ex is IOException) { return null; }
        }

        void WriteRegistry(byte[] bytes)
        {
            try
            {
                using (var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(RegistryPath))
                    key?.SetValue("State", bytes, Microsoft.Win32.RegistryValueKind.Binary);
            }
            catch (Exception ex) when (ex is System.Security.SecurityException || ex is UnauthorizedAccessException || ex is IOException) { }
        }
    }
}
