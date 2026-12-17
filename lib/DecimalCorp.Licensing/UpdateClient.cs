using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace DecimalCorp.Licensing
{
    /// <summary>The answer to an update check (UPDATES.md section 4).</summary>
    public sealed class UpdateAnswer
    {
        public bool Ok { get; private set; }
        /// <summary>The signed text, or null when there is no newer version.</summary>
        public string? Update { get; private set; }
        /// <summary>Where to download the installer: absolute, or relative to the server that answered.</summary>
        public string? Url { get; private set; }
        /// <summary>The error code (<c>not_licensed</c>, <c>blocked</c>, <c>wrong_product</c> …) on failure.</summary>
        public string? Error { get; private set; }
        public string? Message { get; private set; }
        public bool Unreachable { get; private set; }

        public static UpdateAnswer Success(string? update, string? url) => new UpdateAnswer { Ok = true, Update = update, Url = url };
        public static UpdateAnswer Failure(string error, string? message) => new UpdateAnswer { Error = error, Message = message };
        public static UpdateAnswer NoServer(string? message) => new UpdateAnswer { Unreachable = true, Message = message };
    }

    /// <summary>ProductHub's update calls, or a Hub that passes them on (UPDATES.md section 4).</summary>
    public interface IUpdateServer
    {
        Task<UpdateAnswer> CheckAsync(string product, string version, string? licence, string? request, CancellationToken ct);

        /// <summary>Downloads <paramref name="url"/> to <paramref name="path"/>. False when it could not.</summary>
        Task<bool> DownloadAsync(string url, string path, CancellationToken ct);
    }

    /// <summary>ProductHub (or a Hub) over HTTPS; plain HTTP to this PC or, with <c>allowHttp</c>, to a Hub on the plant network.</summary>
    public sealed class HttpUpdateServer : IUpdateServer
    {
        readonly HttpClient _http;
        readonly Uri? _base;

        /// <param name="allowHttp">True for a Hub on the plant network that has no certificate; the signature and hash still protect the update.</param>
        public HttpUpdateServer(HttpClient http, string? address, bool allowHttp = false)
        {
            _http = http ?? throw new ArgumentNullException(nameof(http));
            if (Uri.TryCreate((address ?? "").Trim().TrimEnd('/') + "/", UriKind.Absolute, out var u)
                && (u.Scheme == Uri.UriSchemeHttps || (u.Scheme == Uri.UriSchemeHttp && (u.IsLoopback || allowHttp))))
                _base = u;
        }

        public bool IsSet => _base != null;

        public async Task<UpdateAnswer> CheckAsync(string product, string version, string? licence, string? request, CancellationToken ct)
        {
            if (_base == null) return UpdateAnswer.NoServer(null);
            try
            {
                var body = JsonSerializer.Serialize(new { product, version, licence, request });
                using (var content = new StringContent(body, Encoding.UTF8, "application/json"))
                using (var res = await _http.PostAsync(new Uri(_base, "api/updates/v1/check"), content, ct).ConfigureAwait(false))
                {
                    var text = await res.Content.ReadAsStringAsync().ConfigureAwait(false);
                    JsonElement doc = default;
                    try { using (var d = JsonDocument.Parse(text)) doc = d.RootElement.Clone(); }
                    catch (JsonException) { }
                    string? Get(string name) => doc.ValueKind == JsonValueKind.Object && doc.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
                    if (res.IsSuccessStatusCode && doc.ValueKind == JsonValueKind.Object) return UpdateAnswer.Success(Get("update"), Get("url"));
                    if ((int)res.StatusCode >= 500 || doc.ValueKind != JsonValueKind.Object) return UpdateAnswer.NoServer(Get("message"));
                    return UpdateAnswer.Failure(Get("error") ?? "bad_request", Get("message"));
                }
            }
            catch (HttpRequestException e) { return UpdateAnswer.NoServer(e.Message); }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested) { return UpdateAnswer.NoServer(null); }
        }

        public async Task<bool> DownloadAsync(string url, string path, CancellationToken ct)
        {
            if (_base == null || !Uri.TryCreate(_base, url, out var target)) return false;
            if (target.Scheme != Uri.UriSchemeHttps && target.Scheme != Uri.UriSchemeHttp) return false;
            try
            {
                using (var res = await _http.GetAsync(target, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
                {
                    if (!res.IsSuccessStatusCode) return false;
                    using (var src = await res.Content.ReadAsStreamAsync().ConfigureAwait(false))
                    using (var dst = File.Create(path))
                        await src.CopyToAsync(dst, 81920, ct).ConfigureAwait(false);
                    return true;
                }
            }
            catch (HttpRequestException) { return false; }
            catch (IOException) { return false; }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested) { return false; }
        }
    }

    /// <summary>Where an update stands on this PC.</summary>
    public enum UpdateState { None, Ready, Failed }

    /// <summary>Settings of <see cref="UpdateManager"/>.</summary>
    public sealed class UpdateOptions
    {
        public string Product { get; set; } = "";
        /// <summary>The version running now (for example the assembly's file version).</summary>
        public string Version { get; set; } = "";
        /// <summary>Where downloads are kept, for example <c>%ProgramData%\VisionPilot\Updates\Setup</c>.</summary>
        public string Folder { get; set; } = "";
        /// <summary>The installer's switches for an unattended install (Inno Setup by default).</summary>
        public string InstallerArguments { get; set; } = "/SILENT /SUPPRESSMSGBOXES /NORESTART /CLOSEAPPLICATIONS";

        /// <summary>
        /// For a product without a signed licence (Lookit, UPDATES.md section 4): the request code sent with each check.
        /// <see cref="ForThisPc"/> makes it from this PC's ids. Ignored when a <see cref="LicenceManager"/> is given.
        /// </summary>
        public Func<string>? RequestCode { get; set; }

        /// <summary>This PC's request code for <paramref name="product"/> (hashed PC ids, no licence needed).</summary>
        public static Func<string> ForThisPc(string product, string version)
        {
            MachineIds? ids = null;
            return () => LicenceRequest.For(product, version, ids ?? (ids = new SystemMachineIds().Read()), DateTime.UtcNow).ToText();
        }
    }

    /// <summary>
    /// Checks for a newer version, downloads it in the background and checks it, then installs it only when asked (owner decision 2026-12-02:
    /// ask, then install). Only a licensed product (or Setup in its trial) is answered by ProductHub.
    /// </summary>
    public sealed class UpdateManager
    {
        readonly UpdateOptions _options;
        readonly TrustedKeys _keys;
        readonly IUpdateServer _server;
        readonly LicenceManager? _licence;
        readonly SemaphoreSlim _gate = new SemaphoreSlim(1, 1);

        public UpdateManager(UpdateOptions options, TrustedKeys keys, IUpdateServer server, LicenceManager? licence)
        {
            _options = options ?? throw new ArgumentNullException(nameof(options));
            if (string.IsNullOrEmpty(options.Product)) throw new ArgumentException("Product is required.", nameof(options));
            _keys = keys ?? throw new ArgumentNullException(nameof(keys));
            _server = server ?? throw new ArgumentNullException(nameof(server));
            _licence = licence;
        }

        public string Product => _options.Product;
        public string CurrentVersion => _options.Version;
        public UpdateState State { get; private set; }
        /// <summary>The checked update that is ready to install.</summary>
        public UpdateManifest? Ready { get; private set; }
        /// <summary>The installer of <see cref="Ready"/> on this PC.</summary>
        public string? InstallerPath { get; private set; }
        /// <summary>The server's answer to the last check, when it was not a success.</summary>
        public UpdateAnswer? LastProblem { get; private set; }
        public DateTime? LastChecked { get; private set; }

        public event EventHandler? Changed;

        /// <summary>Asks the server, and downloads and checks a newer version. True when one is ready afterwards.</summary>
        public async Task<bool> CheckAsync(CancellationToken ct = default)
        {
            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                LastChecked = DateTime.UtcNow;
                if (Ready == null) FindDownloaded();
                string? licence = null, request = null;
                if (_licence != null)
                {
                    licence = _licence.CurrentLicence();
                    if (licence == null) request = _licence.RequestCode();
                }
                else if (_options.RequestCode != null) request = _options.RequestCode();
                var answer = await _server.CheckAsync(_options.Product, _options.Version, licence, request, ct).ConfigureAwait(false);
                if (!answer.Ok) { LastProblem = answer; Raise(); return Ready != null; }
                LastProblem = null;
                var u = UpdateText.TryParse(answer.Update);
                if (u == null || !u.IsNewerFor(_options.Product, _options.Version, _keys) || string.IsNullOrEmpty(answer.Url)) { Raise(); return Ready != null; }
                if (Ready != null && u.Manifest.ParsedVersion! <= Ready.ParsedVersion!) { Raise(); return true; }

                Directory.CreateDirectory(_options.Folder);
                var target = Path.Combine(_options.Folder, u.Manifest.File);
                var temp = target + ".part";
                if (!(File.Exists(target) && u.Matches(target)))
                {
                    if (!await _server.DownloadAsync(answer.Url!, temp, ct).ConfigureAwait(false) || !u.Matches(temp))
                    {
                        TryDelete(temp);
                        State = UpdateState.Failed;
                        Raise();
                        return Ready != null;
                    }
                    TryDelete(target);
                    File.Move(temp, target);
                }
                File.WriteAllText(Path.Combine(_options.Folder, UpdatePackage.ManifestEntry), u.Text);
                SetReady(u.Manifest, target);
                return true;
            }
            finally { _gate.Release(); }
        }

        /// <summary>Uses an offline package (<c>.vpupd</c>) for this product. False when it is not genuine, not this product or not newer.</summary>
        public bool UsePackage(Stream package)
        {
            var u = UpdatePackage.Extract(package, _options.Folder, _keys, out var path);
            if (u == null || path == null) return false;
            if (!u.IsNewerFor(_options.Product, _options.Version, _keys)) { TryDelete(path); return false; }
            File.WriteAllText(Path.Combine(_options.Folder, UpdatePackage.ManifestEntry), u.Text);
            SetReady(u.Manifest, path);
            return true;
        }

        /// <summary>
        /// Starts the installer of the ready update (it asks Windows for administrator rights) and returns true; the caller then closes the app.
        /// The file is checked once more just before it runs.
        /// </summary>
        public bool Install(Func<ProcessStartInfo, bool>? start = null)
        {
            var path = InstallerPath;
            var ready = Ready;
            if (ready == null || path == null) return false;
            var text = ReadSaved();
            if (text == null || !text.IsNewerFor(_options.Product, _options.Version, _keys) || text.Manifest.Sha256 != ready.Sha256 || !text.Matches(path)) return false;
            var info = new ProcessStartInfo(path, _options.InstallerArguments) { UseShellExecute = true, Verb = "runas" };
            try { return start != null ? start(info) : Process.Start(info) != null; }
            catch (System.ComponentModel.Win32Exception) { return false; } // the user said No to Windows' administrator question
        }

        void FindDownloaded()
        {
            var u = ReadSaved();
            if (u == null || !u.IsNewerFor(_options.Product, _options.Version, _keys)) return;
            foreach (var candidate in new[] { Path.Combine(_options.Folder, u.Manifest.File), Path.Combine(_options.Folder, u.Manifest.Sha256 + Path.GetExtension(u.Manifest.File)) })
                if (File.Exists(candidate) && u.Matches(candidate)) { SetReady(u.Manifest, candidate); return; }
        }

        UpdateText? ReadSaved()
        {
            try
            {
                var file = Path.Combine(_options.Folder, UpdatePackage.ManifestEntry);
                return File.Exists(file) ? UpdateText.TryParse(File.ReadAllText(file)) : null;
            }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
        }

        void SetReady(UpdateManifest m, string path)
        {
            Ready = m;
            InstallerPath = path;
            State = UpdateState.Ready;
            foreach (var old in SafeFiles().Where(f => !string.Equals(f, path, StringComparison.OrdinalIgnoreCase))) TryDelete(old);
            Raise();
        }

        string[] SafeFiles()
        {
            try { return Directory.GetFiles(_options.Folder).Where(f => f.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".msi", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".part", StringComparison.OrdinalIgnoreCase)).ToArray(); }
            catch (IOException) { return new string[0]; }
        }

        static void TryDelete(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        void Raise() => Changed?.Invoke(this, EventArgs.Empty);
    }
}
