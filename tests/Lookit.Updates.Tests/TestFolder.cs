using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using DecimalCorp.Licensing;

namespace Lookit.Updates.Tests;

/// <summary>A temporary folder, deleted afterwards.</summary>
internal sealed class TestFolder : IDisposable
{
    public TestFolder()
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "lookit-update-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path);
    }

    public string Path { get; }

    public string File(string name, byte[]? content = null)
    {
        string p = System.IO.Path.Combine(Path, name);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(p)!);
        if (content != null)
            System.IO.File.WriteAllBytes(p, content);
        return p;
    }

    /// <summary>Denies this user creating files in <paramref name="folder"/> until the returned object is disposed.</summary>
    public static IDisposable DenyWrite(string folder)
    {
        DirectoryInfo dir = new(folder);
        SecurityIdentifier me = WindowsIdentity.GetCurrent().User!;
        FileSystemAccessRule rule = new(me, FileSystemRights.CreateFiles | FileSystemRights.CreateDirectories | FileSystemRights.DeleteSubdirectoriesAndFiles,
            InheritanceFlags.None, PropagationFlags.None, AccessControlType.Deny);
        DirectorySecurity sec = dir.GetAccessControl();
        sec.AddAccessRule(rule);
        dir.SetAccessControl(sec);
        return new Undo(() =>
        {
            DirectorySecurity s = dir.GetAccessControl();
            s.RemoveAccessRule(rule);
            dir.SetAccessControl(s);
        });
    }

    public void Dispose()
    {
        foreach (Process p in Started)
        {
            try { if (!p.HasExited) { p.Kill(); p.WaitForExit(5000); } } catch { }
            p.Dispose();
        }
        try { Directory.Delete(Path, true); } catch { }
    }

    public List<Process> Started { get; } = new();

    private sealed class Undo(Action undo) : IDisposable
    {
        public void Dispose() => undo();
    }
}

/// <summary>Signs updates like ProductHub, with a key made for the test.</summary>
internal sealed class TestSigner : IDisposable
{
    public const string Kid = "test-1";
    private readonly ECDsa _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);

    public TrustedKeys Keys
    {
        get
        {
            ECParameters p = _key.ExportParameters(false);
            return new TrustedKeys().Add(Kid, B64u(new byte[] { 4 }.Concat(p.Q.X!).Concat(p.Q.Y!).ToArray()));
        }
    }

    public string Sign(string product, string version, string file, byte[] content, string notes = "Faster sharing.")
    {
        string json = JsonSerializer.Serialize(new
        {
            v = 1,
            kid = Kid,
            product,
            version,
            file,
            size = content.LongLength,
            sha256 = Convert.ToHexStringLower(SHA256.HashData(content)),
            notes,
            issued = "2026-12-02T10:00:00Z",
        });
        string signed = "DUPD1." + B64u(Encoding.UTF8.GetBytes(json));
        return signed + "." + B64u(_key.SignData(Encoding.ASCII.GetBytes(signed), HashAlgorithmName.SHA256));
    }

    public static string B64u(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public void Dispose() => _key.Dispose();
}

/// <summary>ProductHub in memory.</summary>
internal sealed class FakeServer : IUpdateServer
{
    public string? Update { get; set; }
    public byte[] File { get; set; } = Array.Empty<byte>();
    public UpdateAnswer? Answer { get; set; }
    public List<(string Product, string Version, string? Licence, string? Request)> Checks { get; } = new();
    public int Downloads { get; private set; }

    public Task<UpdateAnswer> CheckAsync(string product, string version, string? licence, string? request, CancellationToken ct)
    {
        Checks.Add((product, version, licence, request));
        return Task.FromResult(Answer ?? UpdateAnswer.Success(Update, Update == null ? null : "files/new.exe"));
    }

    public Task<bool> DownloadAsync(string url, string path, CancellationToken ct)
    {
        Downloads++;
        System.IO.File.WriteAllBytes(path, File);
        return Task.FromResult(true);
    }
}
