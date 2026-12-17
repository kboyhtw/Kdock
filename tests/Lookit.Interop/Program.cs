using System.IO;
using System.Net;
using System.Text;
using Kdock.App;
using Kdock.App.Access;
using Kdock.Wire;

// A real Lookit PC core (own key, contact store, access centre, conversations) with no windows.
// Usage: Lookit.Interop.exe <data dir> <10 digit id> <name>
// It reads one command per line on stdin and writes lines to stdout: "OK ..." / "ERR ..." for a command, "EV ..." for events.
// Commands: listen | dial <port> | answer <deny|once|always|full> | files | browse [path] | list | download <remote> <dir> |
//           upload <local> <remoteFolder> | inbox <path> | msg <text> | cut | disconnect | state | quit

namespace Lookit.Interop;

internal sealed class Prompter : IAccessPrompter
{
    public AccessChoice Answer = AccessChoice.Once;
    public bool ConnectAnyway = false;
    public int DelayMs = 0;
    public Action<string>? Event;

    public async Task<AccessChoice> AskIncomingAsync(IncomingRequest request, CancellationToken cancellationToken)
    {
        Event?.Invoke($"ASKED peer={request.Id} firstContact={request.FirstContact} keyChanged={request.KeyChanged} check=\"{request.CheckText}\"");
        if (DelayMs > 0) await Task.Delay(DelayMs, cancellationToken);
        return Answer;
    }
    public IDisposable ShowWaiting(string shown, int checkNumber, string checkText, Action cancel) { Event?.Invoke($"WAITING check=\"{checkText}\""); return new Nop(); }
    public Task<bool> ConfirmChangedKeyAsync(string shown, string id, CancellationToken cancellationToken) { Event?.Invoke("CHANGEDKEY " + id); return Task.FromResult(ConnectAnyway); }
    public Task<PermitChoice> AskPermitAsync(string shown, string kind, CancellationToken cancellationToken) => Task.FromResult(PermitChoice.Allow);
    public Task<bool> ConfirmFullAsync(string shown, CancellationToken cancellationToken) => Task.FromResult(true);
    public IDisposable ShowConnected(string shown, Action disconnect) => new Nop();
    public Task<string?> AskNameAsync(string id, string ownName, CancellationToken cancellationToken) => Task.FromResult<string?>(null);
    public void Notify(string text) => Event?.Invoke("NOTICE " + text);
    private sealed class Nop : IDisposable { public void Dispose() { } }
}

internal static class Program
{
    private static readonly object Out = new();
    private static void Say(string line) { lock (Out) { Console.Out.WriteLine(line); Console.Out.Flush(); } }

    [STAThread]
    private static int Main(string[] args)
    {
        string dir = args.Length > 0 ? args[0] : Path.Combine(Path.GetTempPath(), "lookit-interop-" + Guid.NewGuid().ToString("N"));
        string id = args.Length > 1 ? args[1] : "2222222222";
        string name = args.Length > 2 ? args[2] : "Interop PC";
        Directory.CreateDirectory(dir);
        ConversationViewModel.InboxFolder = Path.Combine(dir, "Inbox");
        Directory.CreateDirectory(ConversationViewModel.InboxFolder);

        LocalDevice local = new(CngDeviceIdentity.OpenOrCreate(dir), id, name);
        ContactStore contacts = new(dir);
        Prompter prompter = new() { Event = s => Say("EV " + s) };
        AccessCenter center = new(local, contacts, new AccessPolicy(), prompter);
        ConversationHub hub = new(dir) { Center = center };
        SessionListener? listener = null;
        ConversationViewModel? vm = null;
        MeetingClient? meeting = null;
        CancellationTokenSource stop = new();

        Say($"EV HELLO key={local.Identity.Fingerprint} id={id}");

        string? line;
        while ((line = Console.In.ReadLine()) != null)
        {
            string[] parts = line.Split(' ', 2);
            string cmd = parts[0].Trim().ToLowerInvariant();
            string arg = parts.Length > 1 ? parts[1] : string.Empty;
            try
            {
                switch (cmd)
                {
                    case "listen":
                    {
                        listener = new SessionListener(local, 0, IPAddress.Loopback);
                        listener.SessionAccepted += (_, e) => _ = Task.Run(async () =>
                        {
                            GatedSession? g = await center.AcceptAsync(e.Session, e.RemoteAddress, default, null);
                            if (g == null) { Say("EV REFUSED " + e.RemoteAddress); return; }
                            ConversationViewModel v = hub.ForLink(g);
                            vm = v;
                            await v.AcceptSessionAsync(g, e.RemoteAddress);
                            Say($"EV LINK check=\"{g.CheckText}\" peer={g.PeerDeskId} kind={g.Peer?.Kind} name=\"{g.Peer?.Name}\" key={g.Key}");
                            g.Closed += () => Say("EV CLOSED");
                        });
                        listener.Start();
                        Say("OK port=" + listener.Port);
                        break;
                    }
                    case "dial":
                    {
                        string address = "127.0.0.1:" + arg.Trim();
                        ConversationViewModel v = hub.Get(address);
                        vm = v;
                        try
                        {
                            v.RestoreSession = async ct => { Say("EV REDIAL"); await v.ConnectDirectAsync(address, ct); };
                            await_(v.ConnectDirectAsync(address));
                            GatedSession g = (GatedSession)typeof(ConversationViewModel).GetField("_session", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(v)!;
                            g.Closed += () => Say("EV CLOSED");
                            Say($"OK check=\"{g.CheckText}\" peer={g.PeerDeskId} kind={g.Peer?.Kind} name=\"{g.Peer?.Name}\" key={g.Key}");
                        }
                        catch (Exception ex)
                        {
                            Say($"ERR {ex.GetType().Name} {ex.Message}");
                        }
                        break;
                    }
                    case "answer":
                        prompter.Answer = arg.Trim() switch { "deny" => AccessChoice.Deny, "always" => AccessChoice.Always, "full" => AccessChoice.Full, _ => AccessChoice.Once };
                        Say("OK");
                        break;
                    case "anyway":
                        prompter.ConnectAnyway = arg.Trim() == "yes";
                        Say("OK");
                        break;
                    case "files":
                        await_(Need(vm).RequestPermissionAsync("files"));
                        Wait(() => Need(vm).PeerFilesOpen, 15);
                        Say("OK peerFilesOpen=" + Need(vm).PeerFilesOpen);
                        break;
                    case "browse":
                        await_(Need(vm).BrowseRemoteAsync(arg));
                        Thread.Sleep(1200);
                        Say("OK");
                        break;
                    case "list":
                        foreach (RemoteFileEntry e in Need(vm).RemoteFiles.ToList())
                            Say($"ENTRY path={e.Path} name={e.Name} folder={e.IsFolder} size={e.Size}");
                        Say("OK count=" + Need(vm).RemoteFiles.Count);
                        break;
                    case "download":
                    {
                        string[] a = arg.Split('|');
                        await_(Need(vm).DownloadRemoteAsync(a[0], a[1]));
                        Say("OK started");
                        break;
                    }
                    case "upload":
                    {
                        string[] a = arg.Split('|');
                        await_(Need(vm).UploadLocalAsync(a[0], a[1]));
                        Say("OK started");
                        break;
                    }
                    case "inbox":
                        await_(Need(vm).SendToInboxAsync(string.Empty, new[] { arg }));
                        Say("OK started");
                        break;
                    case "msg":
                        await_(Need(vm).SendTextAsync(arg));
                        Say("OK");
                        break;
                    case "cut":
                    {
                        GatedSession g = (GatedSession)typeof(ConversationViewModel).GetField("_session", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(Need(vm))!;
                        g.Close();
                        Say("OK");
                        break;
                    }
                    case "disconnect":
                        await_(Need(vm).DisconnectAsync(userInitiated: true));
                        Say("OK");
                        break;
                    case "state":
                        Say($"OK live={Need(vm).IsLive} hosting={Need(vm).IsHostingFiles} peerFilesOpen={Need(vm).PeerFilesOpen} messages={Need(vm).Transcript.Count}");
                        break;
                    case "messages":
                        foreach (var m in AllMessages(Need(vm)))
                            Say($"MSG sender={m.Sender} text={m.Text?.Replace("\n", " ")} file={m.FileName}");
                        Say("OK");
                        break;
                    case "srvlogin":
                    {
                        meeting = new MeetingClient(dir, isolated: true);
                        meeting.SetServerAddress(arg.Trim());
                        meeting.StartLogin(local, call => Task.Run(async () =>
                        {
                            MeetingSessionTransport raw = await meeting.JoinSessionAsync(call.Token, local, initiator: false);
                            GatedSession? g = await center.AcceptAsync(raw, call.FromId, default, call.FromId);
                            if (g == null) { Say("EV REFUSED server call"); return; }
                            ConversationViewModel v = hub.ForLink(g);
                            vm = v;
                            await v.AcceptSessionAsync(g, g.PeerDeskId.Length == 10 ? g.PeerDeskId : call.FromId);
                            Say($"EV LINK check=\"{g.CheckText}\" peer={g.PeerDeskId} kind={g.Peer?.Kind} name=\"{g.Peer?.Name}\" key={g.Key} via=server");
                            g.Closed += () => Say("EV CLOSED");
                        }));
                        Wait(() => meeting.IsServerConnected, 15);
                        Say("OK signedIn=" + meeting.IsServerConnected + " error=" + meeting.LastLoginError);
                        break;
                    }
                    case "srvcall":
                    {
                        string target = arg.Trim();
                        var (token, error) = await_(meeting!.CallDetailedAsync(target));
                        if (token == null) { Say("ERR call " + error); break; }
                        MeetingSessionTransport raw = await_(meeting.JoinSessionAsync(token, local, initiator: true));
                        GatedSession g = await_(center.DialAsync(raw, target, default, target, null));
                        ConversationViewModel v = hub.Get(target);
                        vm = v;
                        await_(v.AcceptSessionAsync(g, target));
                        g.Closed += () => Say("EV CLOSED");
                        Say($"OK check=\"{g.CheckText}\" peer={g.PeerDeskId} kind={g.Peer?.Kind} name=\"{g.Peer?.Name}\" key={g.Key}");
                        break;
                    }
                    case "srvonline":
                        Say("OK online=" + await_(meeting!.IsOnlineAsync(arg.Trim())));
                        break;
                    case "delay":
                        prompter.DelayMs = int.Parse(arg);
                        Say("OK");
                        break;
                    case "rawlisten":
                        Say("OK port=" + Raw.Listen());
                        break;
                    case "rawdial":
                        Say("OK " + Raw.Dial(int.Parse(arg.Trim()), local));
                        break;
                    case "rawsend":
                        Say("OK " + Raw.SendEcho(arg));
                        break;
                    case "rawpush":
                        Say("OK " + Raw.Push(arg));
                        break;
                    case "rawclose":
                        Raw.Close();
                        Say("OK");
                        break;
                    case "quit":
                        if (listener != null) await_(listener.DisposeAsync().AsTask());
                        try { CngDeviceIdentity.DeleteKey(dir); } catch { }
                        Say("OK bye");
                        return 0;
                    default:
                        Say("ERR unknown command");
                        break;
                }
            }
            catch (Exception ex)
            {
                Say($"ERR {ex.GetType().Name} {ex.Message}");
            }
        }
        try { CngDeviceIdentity.DeleteKey(dir); } catch { }
        return 0;
    }

    private static System.Collections.Generic.List<ConversationMessage> AllMessages(ConversationViewModel v)
    {
        var d = (System.Collections.IDictionary)typeof(ConversationViewModel).GetField("_transcripts", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(v)!;
        var all = new System.Collections.Generic.List<ConversationMessage>();
        foreach (System.Collections.DictionaryEntry e in d) all.AddRange(((System.Collections.IEnumerable)e.Value!).Cast<ConversationMessage>());
        return all;
    }
    private static ConversationViewModel Need(ConversationViewModel? vm) => vm ?? throw new InvalidOperationException("no conversation yet");
    private static void await_(Task t) => t.GetAwaiter().GetResult();
    private static T await_<T>(Task<T> t) => t.GetAwaiter().GetResult();
    private static void Wait(Func<bool> condition, int seconds)
    {
        DateTime end = DateTime.UtcNow.AddSeconds(seconds);
        while (!condition() && DateTime.UtcNow < end) Thread.Sleep(50);
    }
}
