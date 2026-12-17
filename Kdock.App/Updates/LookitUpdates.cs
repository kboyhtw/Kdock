using System.Diagnostics;
using System.IO;
using System.Net.Http;
using DecimalCorp.Licensing;

namespace Kdock.App.Updates;

/// <summary>What <see cref="LookitUpdates.Install"/> did.</summary>
public enum InstallResult
{
    /// <summary>The new Lookit is in place and running; this copy should close now.</summary>
    Started,
    NothingReady,
    /// <summary>The downloaded file no longer matches the signed update. Nothing was changed.</summary>
    NotGenuine,
    /// <summary>Lookit's folder cannot be written. Nothing was changed.</summary>
    NotWritable,
    /// <summary>Lookit is not running as its own exe (for example under dotnet.exe). Nothing was changed.</summary>
    NotPortable,
    /// <summary>Something went wrong. The old Lookit is back in place.</summary>
    Failed,
}

/// <summary>
/// Lookit's updates from ProductHub (UPDATES.md): checks about a minute after start and then every 6 hours, downloads and checks a newer
/// version in the background, and installs it only when the user presses Install now (owner decision 2026-12-02: ask, then install).
/// Lookit has no signed licence; it sends this PC's request code and ProductHub answers it without a licence.
/// </summary>
public sealed class LookitUpdates : IDisposable
{
    public const string Product = "Lookit";
    public const string AfterUpdateArgument = "--after-update";
    public static readonly TimeSpan FirstCheck = TimeSpan.FromMinutes(1);
    public static readonly TimeSpan Every = TimeSpan.FromHours(6);

    private readonly UpdateManager _manager;
    private readonly string _folder;
    private readonly TrustedKeys _keys;
    private readonly string? _exe;
    private readonly Func<ProcessStartInfo, bool> _start;
    private readonly HttpClient? _http;
    private readonly CancellationTokenSource _stop = new();
    private string? _later;

    public LookitUpdates(string version, string folder, TrustedKeys keys, IUpdateServer server, string? exe,
        Func<ProcessStartInfo, bool>? start = null, Func<string>? requestCode = null, HttpClient? ownedHttp = null)
    {
        CurrentVersion = version;
        _folder = folder;
        _keys = keys;
        _exe = exe;
        _start = start ?? StartAndWatch;
        _http = ownedHttp;
        _manager = new UpdateManager(
            new UpdateOptions
            {
                Product = Product,
                Version = version,
                Folder = folder,
                RequestCode = requestCode ?? UpdateOptions.ForThisPc(Product, version),
            },
            keys, server, licence: null);
        _manager.Changed += (_, _) => Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Lookit's real settings: ProductHub, the production keys, <c>%LOCALAPPDATA%\Lookit\Updates</c> and the running exe.</summary>
    public static LookitUpdates ForThisCopy()
    {
        string version = VersionOf(typeof(LookitUpdates).Assembly.GetName().Version);
        string folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), Product, "Updates");
        HttpClient http = new() { Timeout = TimeSpan.FromMinutes(10) };
        HttpUpdateServer server = new(http, HttpLicenceServer.AddressOrDefault(null));
        return new LookitUpdates(version, folder, TrustedKeys.Default, server, Environment.ProcessPath, ownedHttp: http);
    }

    public static string VersionOf(Version? v) =>
        v == null ? "0.0.0" : v.ToString(v.Revision > 0 ? 4 : 3);

    public event EventHandler? Changed;

    public string CurrentVersion { get; }
    /// <summary>The checked update that is ready to install, or null.</summary>
    public UpdateManifest? Ready => _manager.Ready;
    public UpdateState State => _manager.State;
    public UpdateAnswer? LastProblem => _manager.LastProblem;
    public DateTime? LastChecked => _manager.LastChecked;
    public bool IsChecking { get; private set; }

    /// <summary>True when an update is ready and the user has not said Later to that version.</summary>
    public bool HasOffer => Ready != null && !string.Equals(Ready.Version, _later, StringComparison.Ordinal);

    /// <summary>Checks about a minute from now, then every 6 hours, until disposed. Never installs.</summary>
    public void Start(TimeSpan? first = null, TimeSpan? every = null) =>
        _ = LoopAsync(first ?? FirstCheck, every ?? Every, _stop.Token);

    private async Task LoopAsync(TimeSpan first, TimeSpan every, CancellationToken ct)
    {
        try
        {
            await Task.Delay(first, ct).ConfigureAwait(false);
            while (!ct.IsCancellationRequested)
            {
                await CheckNowAsync(ct).ConfigureAwait(false);
                await Task.Delay(every, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>Asks ProductHub now and downloads a newer version. True when one is ready afterwards.</summary>
    public async Task<bool> CheckNowAsync(CancellationToken ct = default)
    {
        IsChecking = true;
        Changed?.Invoke(this, EventArgs.Empty);
        try
        {
            return await _manager.CheckAsync(ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or HttpRequestException)
        {
            return _manager.Ready != null;
        }
        finally
        {
            IsChecking = false;
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>The user said Later: stop offering this version (until a newer one, or the next start).</summary>
    public void Later()
    {
        _later = Ready?.Version;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Installs the ready update: checks the downloaded exe once more against the saved signed update, swaps it in for the running exe
    /// and starts it. On <see cref="InstallResult.Started"/> the caller closes Lookit; on anything else nothing has changed.
    /// </summary>
    public InstallResult Install()
    {
        UpdateManifest? ready = _manager.Ready;
        string? download = _manager.InstallerPath;
        if (ready == null || download == null)
            return InstallResult.NothingReady;
        string? exe = _exe;
        if (string.IsNullOrEmpty(exe) || !exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            || Path.GetFileName(exe).Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase))
            return InstallResult.NotPortable;

        UpdateText? saved = ReadSaved();
        if (saved == null || !saved.IsNewerFor(Product, CurrentVersion, _keys)
            || !string.Equals(saved.Manifest.Sha256, ready.Sha256, StringComparison.OrdinalIgnoreCase) || !saved.Matches(download))
            return InstallResult.NotGenuine;

        switch (ExeSwap.Replace(exe, download))
        {
            case SwapResult.NotWritable:
                return InstallResult.NotWritable;
            case SwapResult.Failed:
                return InstallResult.Failed;
        }

        bool started;
        try
        {
            started = saved.Matches(exe) && _start(new ProcessStartInfo(exe)
            {
                UseShellExecute = false,
                WorkingDirectory = Path.GetDirectoryName(exe) ?? "",
                ArgumentList = { AfterUpdateArgument, Environment.ProcessId.ToString() },
            });
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
        {
            started = false;
        }

        if (started)
            return InstallResult.Started;
        ExeSwap.RollBack(exe);
        return InstallResult.Failed;
    }

    /// <summary>Starts the new exe and gives it two seconds: one that quits at once (it cannot run here) counts as not started.</summary>
    private static bool StartAndWatch(ProcessStartInfo info)
    {
        using Process? p = Process.Start(info);
        return p != null && !p.WaitForExit(2000);
    }

    /// <summary>
    /// Called first thing at start: when started by an update, waits for the old copy to close (it holds the LAN port), then deletes the
    /// old exe it left behind.
    /// </summary>
    public static void FinishPreviousUpdate(string[] args, string? exe)
    {
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (!args[i].Equals(AfterUpdateArgument, StringComparison.OrdinalIgnoreCase) || !int.TryParse(args[i + 1], out int pid))
                continue;
            try
            {
                using Process old = Process.GetProcessById(pid);
                old.WaitForExit(15000);
            }
            catch (ArgumentException)
            {
                // already gone
            }
            catch (InvalidOperationException)
            {
            }
        }

        if (!string.IsNullOrEmpty(exe))
            ExeSwap.CleanupOld(exe);
    }

    private UpdateText? ReadSaved()
    {
        try
        {
            string file = Path.Combine(_folder, UpdatePackage.ManifestEntry);
            return File.Exists(file) ? UpdateText.TryParse(File.ReadAllText(file)) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        _http?.Dispose();
    }
}
