using System.IO;
using System.Windows;
using Kdock.App.Access;
using Kdock.Wire;

namespace Kdock.App;

public partial class App : System.Windows.Application
{
    public static AppState State { get; private set; } = null!;
    public static SessionListener LanListener { get; private set; } = null!;
    public static MeetingClient Meeting { get; private set; } = null!;
    public static ConversationHub Sessions { get; private set; } = null!;
    public static ConversationViewModel Conversation => Sessions.Shell;
    /// <summary>Our key, our desk ID and the name we show.</summary>
    public static LocalDevice Local { get; private set; } = null!;
    public static ContactStore Contacts { get; private set; } = null!;
    public static AccessCenter Access { get; private set; } = null!;
    public static bool IsPeopleOpen { get; set; }
    /// <summary>The command-line arguments this copy got; a relaunch as administrator passes the same ones on.</summary>
    public static string[] StartArgs { get; private set; } = [];
    public static event EventHandler<SessionAcceptedEventArgs>? SessionAccepted;
    public static event Func<IncomingCall, Task>? CallReceived;
    /// <summary>The desk ID changed because the server said the old one belongs to another key.</summary>
    public static event Action? DeskIdChanged;
    /// <summary>Lookit's updates from ProductHub (Updates\LookitUpdates.cs). Null with --data.</summary>
    public static global::Kdock.App.Updates.LookitUpdates? Updates { get; private set; }

    private static readonly Dictionary<GatedSession, IDisposable> Notices = new();
    // When each device's last link ended: a quick reconnect of the same device shows no new notice.
    private static readonly Dictionary<string, DateTime> NoticeEnded = new(StringComparer.OrdinalIgnoreCase);
    private static readonly TimeSpan QuietReconnect = TimeSpan.FromSeconds(60);
    private static CngDeviceIdentity? _identity;

    protected override void OnStartup(StartupEventArgs e)
    {
        StartArgs = e.Args;
        string? dataFolder = ReadArg(e.Args, "--data");
        bool isTest = !string.IsNullOrWhiteSpace(dataFolder);
        // A copy relaunched as administrator waits for the old copy first: the old one holds the LAN port.
        AdminMode.WaitForPreviousCopy(e.Args);
        if (!isTest)
            global::Kdock.App.Updates.LookitUpdates.FinishPreviousUpdate(e.Args, Environment.ProcessPath);
        State = new AppState(dataFolder);
        if (isTest)
            Diag.File = Path.Combine(State.DataDirectory, "diag.log");
        AppSettings.Current = new AppSettings(State.DataDirectory);
        AppSettings.Current.ApplyTheme();
        bool elevated = AdminMode.IsElevated();
        Diag.Log("start: running as administrator: " + (elevated ? "yes" : "no"));
        if (AdminMode.HasArgument(e.Args, AdminMode.FromTaskArgument) && !AppSettings.Current.RunAtStartup)
        {
            // The sign-in task is left over (it could not be deleted from a normal copy). Remove it and do not start.
            if (elevated)
                StartupTask.Delete();
            Environment.Exit(0);
        }
        if (AdminMode.ShouldElevateAtStartup(AppSettings.Current.RunAsAdministrator, elevated, e.Args)
            && AdminMode.RelaunchElevated(e.Args) == AdminMode.RelaunchResult.Started)
        {
            // Nothing is open yet, so this copy can simply leave. If the UAC question is refused we carry on as a normal
            // user; the new copy carries --after-restart, so it can never start another relaunch.
            Environment.Exit(0);
        }
        if (isTest)
            ConversationViewModel.InboxFolder = Path.Combine(State.DataDirectory, "Inbox");
        else if (AppSettings.Current.RunAtStartup || elevated)
            StartupLaunch.Apply(AppSettings.Current.RunAtStartup, AppSettings.Current.RunAsAdministrator, elevated);

        _identity = CngDeviceIdentity.OpenOrCreate(isTest ? State.DataDirectory : null);
        Local = new LocalDevice(_identity, State.DeskId, State.DeviceName);
        Contacts = new ContactStore(State.DataDirectory);
        Access = new AccessCenter(Local, Contacts, new AccessPolicy(), new WindowPrompter(Dispatcher));
        Access.LinkOpened += LinkOpened;
        Access.LinkEnded += LinkEnded;

        Sessions = new ConversationHub(State.DataDirectory) { Center = Access };
        Directory.CreateDirectory(ConversationViewModel.InboxFolder);
        Sessions.ChatTouched += RememberChat;
        Meeting = new MeetingClient(State.DataDirectory, State.IsCustomData)
        {
            IdTaken = IdWasTaken
        };
        Meeting.StartLogin(Local, call => CallReceived?.Invoke(call) ?? Task.CompletedTask);
        LanListener = new SessionListener(Local, ReadListenerPort(e.Args));
        LanListener.SessionAccepted += LanSessionAccepted;
        LanListener.Start();
        if (!isTest)
        {
            Updates = global::Kdock.App.Updates.LookitUpdates.ForThisCopy();
            Updates.Start();
        }
        base.OnStartup(e);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        Updates?.Dispose();
        LanListener.SessionAccepted -= LanSessionAccepted;
        Sessions.ChatTouched -= RememberChat;
        foreach (GatedSession link in Access.LiveLinks())
            link.Close();
        Sessions.DisposeAsync().AsTask().GetAwaiter().GetResult();
        Meeting.Dispose();
        LanListener.DisposeAsync().AsTask().GetAwaiter().GetResult();
        _identity?.Dispose();
        base.OnExit(e);
    }

    private static Task IdWasTaken()
    {
        State.RegenerateDeskId();
        Local.DeskId = State.DeskId;
        Current.Dispatcher.InvokeAsync(() =>
        {
            DeskIdChanged?.Invoke();
            Access.Prompter.Notify("Your " + Brand.Name + " ID changed");
        });
        return Task.CompletedTask;
    }

    private static void RememberChat(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
            return;
        try
        {
            Contacts.Ensure(key);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    /// <summary>A call came in through the server. The access step runs before any conversation sees the link.</summary>
    public static async Task<ConversationViewModel?> AcceptMeetingCallAsync(IncomingCall call, CancellationToken cancellationToken)
    {
        MeetingSessionTransport raw = await Meeting.JoinSessionAsync(call.Token, Local, initiator: false, cancellationToken);
        GatedSession? link = await Access.AcceptAsync(raw, call.FromId, cancellationToken, expectedId: call.FromId);
        if (link == null)
            return null;
        ConversationViewModel vm = Sessions.ForLink(link);
        await vm.AcceptSessionAsync(link, link.PeerDeskId.Length == 10 ? link.PeerDeskId : call.FromId);
        return vm;
    }

    /// <summary>We called a device through the server. The other side decides first.</summary>
    public static async Task<ConversationViewModel> DialMeetingAsync(ConversationViewModel into, string token, string id, CancellationToken cancellationToken)
    {
        MeetingSessionTransport raw = await Meeting.JoinSessionAsync(token, Local, initiator: true, cancellationToken);
        GatedSession link = await Access.DialAsync(raw, id, cancellationToken, expectedId: id, expectedKey: Contacts.FindById(id)?.Key);
        await into.AcceptSessionAsync(link, id);
        return into;
    }

    private static async void LanSessionAccepted(object? sender, SessionAcceptedEventArgs e)
    {
        SessionAccepted?.Invoke(sender, e);
        try
        {
            GatedSession? link = await Access.AcceptAsync(e.Session, e.RemoteAddress);
            if (link == null)
                return;
            if (link.Key.Equals(Local.Identity.Fingerprint, StringComparison.OrdinalIgnoreCase)
                && Sessions.TryTakeSelfPeer(out ConversationViewModel? self) && self != null)
            {
                self.AttachPeer(link);
                return;
            }
            ConversationViewModel vm = Sessions.ForLink(link);
            await vm.AcceptSessionAsync(link, link.PeerDeskId.Length == 10 ? link.PeerDeskId : e.RemoteAddress);
            RememberChat(link.PeerDeskId.Length == 10 ? link.PeerDeskId : e.RemoteAddress);
        }
        catch
        {
            await e.Session.DisposeAsync();
        }
    }

    // ---------------- notices for connected devices ----------------

    private static void LinkOpened(GatedSession link)
    {
        if (link.Key.Equals(Local.Identity.Fingerprint, StringComparison.OrdinalIgnoreCase))
            return;
        Current.Dispatcher.InvokeAsync(async () =>
        {
            Contact? contact = Contacts.FindByKey(link.Key);
            string shown = contact?.Shown ?? Contact.Formatted(link.PeerDeskId);
            string key = link.Key;
            bool quiet;
            lock (Notices)
            {
                quiet = Notices.Keys.Any(other => other.Key.Equals(key, StringComparison.OrdinalIgnoreCase))
                    || (NoticeEnded.TryGetValue(key, out DateTime ended) && DateTime.UtcNow - ended < QuietReconnect);
            }
            Diag.Log("link opened " + shown + (quiet ? " (reconnect, no notice)" : ""));
            if (quiet)
                return;
            IDisposable notice = Access.Prompter.ShowConnected(shown, () => Access.Disconnect(key));
            lock (Notices)
                Notices[link] = notice;
            if (link.IsConnected == false)
                LinkEnded(link);
            if (contact != null && !contact.NameAsked && string.IsNullOrWhiteSpace(contact.Name))
            {
                Contacts.MarkNameAsked(key);
                string? name = await Access.Prompter.AskNameAsync(contact.Id, contact.OwnName, CancellationToken.None);
                if (!string.IsNullOrWhiteSpace(name))
                    Contacts.SetName(key, name);
            }
        });
    }

    private static void LinkEnded(GatedSession link)
    {
        IDisposable? notice;
        lock (Notices)
        {
            NoticeEnded[link.Key] = DateTime.UtcNow;
            if (!Notices.Remove(link, out notice))
                return;
        }
        notice.Dispose();
    }

    private static string? ReadArg(string[] args, string name)
    {
        for (int index = 0; index < args.Length - 1; index++)
        {
            if (args[index].Equals(name, StringComparison.OrdinalIgnoreCase))
                return args[index + 1];
        }
        return null;
    }

    private static int ReadListenerPort(string[] args)
    {
        if (int.TryParse(ReadArg(args, "--port"), out int port) && port is >= 1024 and <= 65535)
            return port;
        return Protocol.LanPort;
    }
}
