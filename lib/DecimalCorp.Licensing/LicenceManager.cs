using System;
using System.Threading;
using System.Threading.Tasks;

namespace DecimalCorp.Licensing
{
    /// <summary>What a product needs to know to set up licensing.</summary>
    public sealed class LicensingOptions
    {
        /// <summary>The product name in licences: <c>VisionPilot.Setup</c>, <c>VisionPilot.Station</c>, <c>VisionPilot.Hub</c>.</summary>
        public string Product { get; set; } = "";
        /// <summary>The product version, sent in the request code.</summary>
        public string Version { get; set; } = "";
        /// <summary>Days the product runs without a licence; 0: no trial.</summary>
        public int TrialDays { get; set; }
    }

    /// <summary>Where the product stands now.</summary>
    public sealed class LicenceStatus
    {
        public LicenceStatus(LicenceCode code, LicencePayload? licence, LicenceCode? problem, DateTime? trialEnds, DateTime utcNow)
        {
            Code = code; Licence = licence; Problem = problem; TrialEnds = trialEnds;
            TrialDaysLeft = trialEnds == null ? 0 : Math.Max(0, (int)Math.Ceiling((trialEnds.Value - utcNow).TotalDays));
        }

        public LicenceCode Code { get; }
        /// <summary>The licence, when <see cref="Code"/> is <see cref="LicenceCode.Licensed"/>.</summary>
        public LicencePayload? Licence { get; }
        /// <summary>Why a licence that is on the PC was not accepted (the product may still run its trial).</summary>
        public LicenceCode? Problem { get; }
        public DateTime? TrialEnds { get; }
        public int TrialDaysLeft { get; }

        public bool IsLicensed => Code == LicenceCode.Licensed;
        /// <summary>Licensed, or in the trial.</summary>
        public bool MayRun => Code == LicenceCode.Licensed || Code == LicenceCode.Trial;

        public bool Has(string feature) => Licence != null && Licence.Has(feature);
        public int? Limit(string feature) => Licence?.Limit(feature);
    }

    /// <summary>The result of activate, install, renew or deactivate.</summary>
    public sealed class LicenceResult
    {
        LicenceResult(bool ok, LicenceCode? code, ServerAnswer? server) { Ok = ok; Code = code; Server = server; }

        public bool Ok { get; }
        /// <summary>Why the licence was refused by this PC's checks.</summary>
        public LicenceCode? Code { get; }
        /// <summary>ProductHub's answer, when it refused or could not be reached.</summary>
        public ServerAnswer? Server { get; }
        /// <summary>No licence server address is set (online calls cannot run).</summary>
        public bool NoServer => Server != null && Server.Unreachable;

        public static LicenceResult Done() => new LicenceResult(true, null, null);
        public static LicenceResult Refused(LicenceCode code) => new LicenceResult(false, code, null);
        public static LicenceResult FromServer(ServerAnswer answer) => new LicenceResult(false, null, answer);
    }

    /// <summary>
    /// The one object a product talks to: the status now, the request code, activation online, a licence file or pasted text, renewal and deactivation.
    /// It never makes a licence; it only checks ProductHub's signature (SPEC.md).
    /// </summary>
    public sealed class LicenceManager
    {
        readonly LicensingOptions _options;
        readonly TrustedKeys _keys;
        readonly IMachineIdSource _ids;
        readonly ILicenceStore _store;
        readonly ILicenceServer? _server;
        readonly Func<DateTime> _utcNow;
        readonly object _gate = new object();
        MachineIds? _machine;
        LicenceStatus _status;

        public LicenceManager(LicensingOptions options, TrustedKeys keys, IMachineIdSource ids, ILicenceStore store, ILicenceServer? server, Func<DateTime>? utcNow = null)
        {
            _options = options ?? throw new ArgumentNullException(nameof(options));
            if (string.IsNullOrEmpty(options.Product)) throw new ArgumentException("Product is required.", nameof(options));
            _keys = keys ?? throw new ArgumentNullException(nameof(keys));
            _ids = ids ?? throw new ArgumentNullException(nameof(ids));
            _store = store ?? throw new ArgumentNullException(nameof(store));
            _server = server;
            _utcNow = utcNow ?? (() => DateTime.UtcNow);
            _status = new LicenceStatus(LicenceCode.NotRegistered, null, null, null, _utcNow());
        }

        public string Product => _options.Product;

        /// <summary>The status of the last <see cref="Refresh"/>.</summary>
        public LicenceStatus Status => _status;

        /// <summary>Raised after the status was worked out again.</summary>
        public event EventHandler? Changed;

        MachineIds Machine => _machine ?? (_machine = _ids.Read());
        Fingerprint Pc => Fingerprint.Of(Machine);

        /// <summary>The request code of this PC (the text, or the content of a <c>.req</c> file).</summary>
        public string RequestCode() => LicenceRequest.For(_options.Product, _options.Version, Machine, _utcNow()).ToText();

        /// <summary>The licence text when the last <see cref="Refresh"/> found a valid licence; otherwise null.</summary>
        public string? CurrentLicence() => _status.IsLicensed ? LicenceText.TryParse(_store.ReadLicence())?.Text : null;

        /// <summary>Reads the licence on the PC, checks it, starts or counts the trial, and remembers the time (for the clock-back check).</summary>
        public LicenceStatus Refresh()
        {
            lock (_gate)
            {
                var now = _utcNow();
                var pc = Pc;
                var memory = _store.ReadMemory(pc.Joined);
                LicenceCode? problem = null;
                var text = LicenceText.TryParse(_store.ReadLicence());
                if (text != null)
                {
                    var code = LicenceVerifier.Check(text, _options.Product, pc, _keys, now, memory);
                    if (code == LicenceCode.Licensed) return Set(new LicenceStatus(LicenceCode.Licensed, text.Payload, null, null, now), memory, now);
                    problem = code;
                }
                else if (_store.ReadLicence() != null) problem = LicenceCode.NotALicence;

                if (LicenceVerifier.IsClockBack(now, memory)) return Set(new LicenceStatus(_options.TrialDays > 0 ? LicenceCode.TrialEnded : LicenceCode.NotRegistered, null, LicenceCode.ClockBack, null, now), memory, now);
                if (_options.TrialDays <= 0) return Set(new LicenceStatus(LicenceCode.NotRegistered, null, problem, null, now), memory, now);
                if (memory.TrialStart == null) memory.TrialStart = now;
                var ends = memory.TrialStart.Value.AddDays(_options.TrialDays);
                return Set(new LicenceStatus(now < ends ? LicenceCode.Trial : LicenceCode.TrialEnded, null, problem, ends, now), memory, now);
            }
        }

        LicenceStatus Set(LicenceStatus status, LicenceMemory memory, DateTime now)
        {
            if (!LicenceVerifier.IsClockBack(now, memory) && now > memory.LastSeen) memory.LastSeen = now;
            if (status.Licence != null && (!memory.NewestIssued.TryGetValue(status.Licence.Lid, out var t) || status.Licence.Issued > t)) memory.NewestIssued[status.Licence.Lid] = status.Licence.Issued;
            _store.WriteMemory(memory);
            _status = status;
            Changed?.Invoke(this, EventArgs.Empty);
            return status;
        }

        /// <summary>Checks a licence (the text of a <c>.lic</c> file, or pasted) and keeps it when it passes. A licence that fails is not kept.</summary>
        public LicenceResult Install(string licenceText)
        {
            lock (_gate)
            {
                var text = LicenceText.TryParse(licenceText);
                if (text == null) return LicenceResult.Refused(LicenceCode.NotALicence);
                var code = LicenceVerifier.Check(text, _options.Product, Pc, _keys, _utcNow(), _store.ReadMemory(Pc.Joined));
                if (code != LicenceCode.Licensed) return LicenceResult.Refused(code);
                _store.WriteLicence(text.ToFileText());
            }
            Refresh();
            return LicenceResult.Done();
        }

        /// <summary>Online: sends the key and the request code to ProductHub and installs the licence it signs.</summary>
        public async Task<LicenceResult> ActivateAsync(string key, CancellationToken ct)
        {
            if (_server == null) return LicenceResult.FromServer(ServerAnswer.NoServer(null));
            var answer = await _server.ActivateAsync(NormalizeKey(key), RequestCode(), ct).ConfigureAwait(false);
            return answer.Ok && answer.Licence != null ? Install(answer.Licence) : LicenceResult.FromServer(answer);
        }

        /// <summary>True when an online licence is in its renewal time (from half its renewal days on).</summary>
        public bool RenewDue => _status.Licence?.RenewFrom is DateTime from && _utcNow() >= from;

        /// <summary>Renews an online licence. A licence ProductHub has blocked is removed. Offline licences have nothing to renew.</summary>
        public async Task<LicenceResult> RenewAsync(CancellationToken ct)
        {
            var current = _store.ReadLicence();
            if (_server == null || current == null || _status.Licence == null || _status.Licence.RenewDays <= 0) return LicenceResult.Done();
            var answer = await _server.RenewAsync(LicenceText.TryParse(current)?.Text ?? current, RequestCode(), ct).ConfigureAwait(false);
            if (answer.Ok && answer.Licence != null) return Install(answer.Licence);
            if (answer.Error == ServerAnswer.Blocked) { lock (_gate) _store.WriteLicence(null); Refresh(); }
            return LicenceResult.FromServer(answer);
        }

        /// <summary><see cref="RenewAsync"/> only when it is due; quiet when ProductHub cannot be reached (it tries again later).</summary>
        public Task<LicenceResult> RenewIfDueAsync(CancellationToken ct) => RenewDue ? RenewAsync(ct) : Task.FromResult(LicenceResult.Done());

        /// <summary>Frees this PC's activation at ProductHub (to move the licence to another PC) and removes the licence here.</summary>
        public async Task<LicenceResult> DeactivateAsync(CancellationToken ct)
        {
            var current = _store.ReadLicence();
            if (current == null) return LicenceResult.Done();
            if (_server == null) return LicenceResult.FromServer(ServerAnswer.NoServer(null));
            var answer = await _server.DeactivateAsync(LicenceText.TryParse(current)?.Text ?? current, RequestCode(), ct).ConfigureAwait(false);
            if (!answer.Ok) return LicenceResult.FromServer(answer);
            lock (_gate) _store.WriteLicence(null);
            Refresh();
            return LicenceResult.Done();
        }

        /// <summary>The key as ProductHub keeps it: upper case, groups of five joined by '-', no spaces.</summary>
        public static string NormalizeKey(string? key)
        {
            var chars = (key ?? "").ToUpperInvariant().Replace("-", "").Replace(" ", "").Trim();
            var sb = new System.Text.StringBuilder();
            for (int i = 0; i < chars.Length; i++) { if (i > 0 && i % 5 == 0) sb.Append('-'); sb.Append(chars[i]); }
            return sb.ToString();
        }

        /// <summary>True for 25 characters of the key alphabet (SPEC.md section 1), with or without the dashes.</summary>
        public static bool LooksLikeKey(string? key)
        {
            var k = NormalizeKey(key).Replace("-", "");
            if (k.Length != 25) return false;
            foreach (var c in k) if ("0123456789ABCDEFGHJKLMNPQRSTUVWXYZ".IndexOf(c) < 0) return false;
            return true;
        }
    }
}
