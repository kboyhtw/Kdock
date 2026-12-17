using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Kdock.Wire;

namespace Kdock
{
    public enum BindResult
    {
        /// <summary>A new ID was recorded for this key.</summary>
        Created,
        /// <summary>The ID was already bound to this same key.</summary>
        Known,
        /// <summary>The ID is bound to another key.</summary>
        Taken,
        /// <summary>Too many new IDs from this address or in total.</summary>
        Limited,
        /// <summary>The file could not be written; nothing was registered.</summary>
        StorageError
    }

    /// <summary>
    /// ID to key binding, kept in an append-only file "ids.txt" (id TAB base64 key TAB utc time, one line each).
    /// The first valid login for an ID binds it for good. A line is only believed when it is complete (ends in a newline) and valid,
    /// so a torn last line is ignored; the next write starts on a fresh line.
    /// </summary>
    public sealed class IdRegistry
    {
        private readonly object _gate = new object();
        private readonly Dictionary<string, byte[]> _keys = new Dictionary<string, byte[]>();
        private readonly string _directory;
        private readonly string _path;
        private readonly Func<DateTime> _clock;
        private readonly RateLimiter _perAddress;
        private readonly RateLimiter _total;
        private bool _needNewline;

        public IdRegistry(string directory, Func<DateTime> clock, RateLimiter perAddress, RateLimiter total)
        {
            _directory = directory;
            _path = Path.Combine(directory, "ids.txt");
            _clock = clock;
            _perAddress = perAddress;
            _total = total;
            Load();
        }

        public string FilePath => _path;

        public int Count
        {
            get { lock (_gate) return _keys.Count; }
        }

        private void Load()
        {
            try
            {
                if (!File.Exists(_path))
                    return;
                byte[] bytes;
                using (FileStream stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    bytes = new byte[stream.Length];
                    int read = 0;
                    while (read < bytes.Length)
                    {
                        int n = stream.Read(bytes, read, bytes.Length - read);
                        if (n <= 0) break;
                        read += n;
                    }
                    if (read < bytes.Length)
                        Array.Resize(ref bytes, read);
                }
                if (bytes.Length == 0)
                    return;
                _needNewline = bytes[bytes.Length - 1] != (byte)'\n';
                int lastNewline = Array.LastIndexOf(bytes, (byte)'\n');
                if (lastNewline < 0)
                    return;
                string text = Encoding.UTF8.GetString(bytes, 0, lastNewline + 1);
                foreach (string line in text.Split('\n'))
                {
                    string[] parts = line.TrimEnd('\r').Split('\t');
                    if (parts.Length < 2 || !ServerAuth.IsValidId(parts[0]))
                        continue;
                    byte[] key;
                    try { key = Convert.FromBase64String(parts[1]); }
                    catch (FormatException) { continue; }
                    if (!P256.IsValidPublicKey(key) || _keys.ContainsKey(parts[0]))
                        continue;
                    _keys[parts[0]] = key;
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        public bool HasKey(string id)
        {
            lock (_gate)
                return _keys.ContainsKey(id ?? "");
        }

        public BindResult Bind(string id, byte[] key, string address)
        {
            lock (_gate)
            {
                byte[] existing;
                if (_keys.TryGetValue(id, out existing))
                    return System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(existing, key) ? BindResult.Known : BindResult.Taken;

                if (!_perAddress.CanAcquire(address) || !_total.CanAcquire("all"))
                    return BindResult.Limited;

                try
                {
                    Directory.CreateDirectory(_directory);
                    string line = id + "\t" + Convert.ToBase64String(key) + "\t" + _clock().ToString("o", System.Globalization.CultureInfo.InvariantCulture) + "\n";
                    byte[] data = Encoding.UTF8.GetBytes((_needNewline ? "\n" : "") + line);
                    using (FileStream stream = new FileStream(_path, FileMode.Append, FileAccess.Write, FileShare.Read))
                    {
                        stream.Write(data, 0, data.Length);
                        stream.Flush(true);
                    }
                    _needNewline = false;
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is NotSupportedException)
                {
                    _needNewline = true;
                    return BindResult.StorageError;
                }
                _keys[id] = (byte[])key.Clone();
                _perAddress.Record(address);
                _total.Record("all");
                return BindResult.Created;
            }
        }
    }
}
