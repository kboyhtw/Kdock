using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;

namespace DecimalCorp.Licensing
{
    /// <summary>The raw ids of a PC (SPEC.md section 3). They never leave the PC; only <see cref="Fingerprint"/> does.</summary>
    public sealed class MachineIds
    {
        public MachineIds(string? machineGuid, string? boardSerial, string? diskSerial, string machineName)
        {
            MachineGuid = machineGuid; BoardSerial = boardSerial; DiskSerial = diskSerial; MachineName = machineName ?? "";
        }

        public string? MachineGuid { get; }
        public string? BoardSerial { get; }
        public string? DiskSerial { get; }
        public string MachineName { get; }
    }

    /// <summary>Reads the ids of this PC.</summary>
    public interface IMachineIdSource
    {
        MachineIds Read();
    }

    /// <summary>The hashed ids (<c>fp</c> in the request code and the licence).</summary>
    public sealed class Fingerprint
    {
        const string Salt = "Decimal.Licensing.v1|";
        static readonly string[] Junk = { "0", "NONE", "DEFAULT STRING", "TO BE FILLED BY O.E.M.", "NOT APPLICABLE", "SYSTEM SERIAL NUMBER", "N/A", "NULL" };

        [JsonPropertyName("m")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? M { get; set; }
        [JsonPropertyName("b")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? B { get; set; }
        [JsonPropertyName("d")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? D { get; set; }

        public static Fingerprint Of(MachineIds ids) => new Fingerprint { M = Hash("m", ids.MachineGuid), B = Hash("b", ids.BoardSerial), D = Hash("d", ids.DiskSerial) };

        /// <summary>The trimmed, upper-cased value, or null for a value that says nothing (empty, "To be filled by O.E.M.", "0000…").</summary>
        public static string? Normalize(string? value)
        {
            var v = (value ?? "").Trim().ToUpperInvariant();
            if (v.Length == 0 || Junk.Contains(v)) return null;
            if (v.All(c => c == v[0])) return null;
            return v;
        }

        internal static string? Hash(string key, string? value)
        {
            var v = Normalize(value);
            if (v == null) return null;
            using (var sha = SHA256.Create())
            {
                var h = sha.ComputeHash(Encoding.UTF8.GetBytes(Salt + key + "|" + v));
                var first = new byte[16];
                Array.Copy(h, first, 16);
                return B64u.Encode(first);
            }
        }

        IEnumerable<KeyValuePair<string, string>> Present()
        {
            if (M != null) yield return new KeyValuePair<string, string>("m", M);
            if (B != null) yield return new KeyValuePair<string, string>("b", B);
            if (D != null) yield return new KeyValuePair<string, string>("d", D);
        }

        /// <summary>SPEC.md section 3: of the ids in <paramref name="licensed"/>, at least min(2, count) must equal this PC's, and there must be at least one.</summary>
        public static bool Matches(Fingerprint licensed, Fingerprint pc)
        {
            if (licensed == null || pc == null) return false;
            var ids = licensed.Present().ToList();
            int needed = Math.Min(2, ids.Count);
            if (needed < 1) return false;
            var mine = pc.Present().ToDictionary(kv => kv.Key, kv => kv.Value);
            int equal = ids.Count(kv => mine.TryGetValue(kv.Key, out var v) && string.Equals(v, kv.Value, StringComparison.Ordinal));
            return equal >= needed;
        }

        /// <summary>One text of the ids, used to tie the trial and the clock state to this PC.</summary>
        internal string Joined => (M ?? "") + "." + (B ?? "") + "." + (D ?? "");
    }

    /// <summary>Reads the ids of this PC: Windows registry and WMI, or the Linux machine-id and board serial.</summary>
    public sealed class SystemMachineIds : IMachineIdSource
    {
        public MachineIds Read()
        {
            var name = Environment.MachineName;
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                return new MachineIds(Safe(WindowsMachineGuid), Safe(() => Wmi("SELECT SerialNumber FROM Win32_BaseBoard")), Safe(WindowsDiskSerial), name);
            return new MachineIds(Safe(() => ReadFile("/etc/machine-id")), Safe(() => ReadFile("/sys/class/dmi/id/board_serial")), null, name);
        }

        static string? Safe(Func<string?> read)
        {
            try { return read(); }
            catch (Exception) { return null; }   // a missing id is allowed (the match rule needs 2 of 3)
        }

        static string? ReadFile(string path) => File.Exists(path) ? File.ReadAllText(path).Trim() : null;

        static string? WindowsMachineGuid()
        {
            using (var key = Microsoft.Win32.RegistryKey.OpenBaseKey(Microsoft.Win32.RegistryHive.LocalMachine, Microsoft.Win32.RegistryView.Registry64))
            using (var crypto = key.OpenSubKey(@"SOFTWARE\Microsoft\Cryptography"))
                return crypto?.GetValue("MachineGuid") as string;
        }

        static string? Wmi(string query)
        {
            using (var searcher = new System.Management.ManagementObjectSearcher(query))
            using (var results = searcher.Get())
                foreach (System.Management.ManagementObject o in results)
                    using (o)
                    {
                        var v = o["SerialNumber"]?.ToString();
                        if (Fingerprint.Normalize(v) != null) return v;
                    }
            return null;
        }

        /// <summary>The serial of the disk that holds Windows (the partition of the system drive), else disk 0.</summary>
        static string? WindowsDiskSerial()
        {
            var drive = (Environment.GetFolderPath(Environment.SpecialFolder.Windows) ?? "C:").Substring(0, 2);
            try
            {
                using (var parts = new System.Management.ManagementObjectSearcher("ASSOCIATORS OF {Win32_LogicalDisk.DeviceID='" + drive + "'} WHERE AssocClass=Win32_LogicalDiskToPartition"))
                    foreach (System.Management.ManagementObject part in parts.Get())
                        using (part)
                        using (var disks = new System.Management.ManagementObjectSearcher("ASSOCIATORS OF {Win32_DiskPartition.DeviceID='" + part["DeviceID"] + "'} WHERE AssocClass=Win32_DiskDriveToDiskPartition"))
                            foreach (System.Management.ManagementObject disk in disks.Get())
                                using (disk)
                                {
                                    var v = disk["SerialNumber"]?.ToString();
                                    if (Fingerprint.Normalize(v) != null) return v;
                                }
            }
            catch (System.Management.ManagementException) { }
            return Wmi("SELECT SerialNumber FROM Win32_DiskDrive WHERE Index = 0");
        }
    }
}
