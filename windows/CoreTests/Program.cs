// End-to-end checks of the account rules against a pretend ChatGPT, in a temporary folder.
// Run: dotnet run --project windows\CoreTests
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ChatGPTMultiAccounts.App;
using ChatGPTMultiAccounts.Core;

if (args.Contains("--real")) return RealChatGPT.Run();
if (args.Contains("--notice-focus")) return NoticeFocusTests.Run();

int failures = 0, passed = 0;
void Check(bool ok, string what)
{
    if (ok) { passed++; Console.WriteLine($"  ok   {what}"); }
    else { failures++; Console.WriteLine($"  FAIL {what}"); }
}
void Throws(Action action, string contains, string what)
{
    try { action(); Check(false, what + " (didn't refuse)"); }
    catch (MultiException e) { Check(e.Message.Contains(contains, StringComparison.OrdinalIgnoreCase), $"{what}: {e.Message}"); }
}

string root = Path.Combine(Path.GetTempPath(), "cma-tests-" + Guid.NewGuid().ToString("N")[..8]);
var layout = new Layout
{
    MainCodexHome = Path.Combine(root, "main-codex"), MainData = Path.Combine(root, "main-data"),
    Home = Path.Combine(root, "home"), Launcher = "fake", LocalAppData = Path.Combine(root, "local"),
    Trash = Path.Combine(root, "trash"),
};
var fake = new FakeChatGPT(layout);
var manager = new AccountManager(layout, fake) { LaunchSpacing = TimeSpan.Zero, LaunchTimeout = TimeSpan.FromMilliseconds(100) };

Directory.CreateDirectory(layout.MainCodexHome);
Fake.SignIn(layout.MainCodexHome, "me@example.com", "user-main", "ws-personal", "plus");
fake.MainRunning = true;

try
{
    Console.WriteLine("Reading");
    string usageHome = Path.Combine(root, "profile space");
    string usageFolder = Path.Combine(usageHome, "sessions");
    Directory.CreateDirectory(usageFolder);
    string sample = Path.Combine(usageFolder, "rollout-sample.jsonl");
    File.WriteAllText(sample, new string('x', 1024 * 1024));
    long logicalBytes = new FileInfo(sample).Length;
    Check(Files.FolderSize(usageFolder) == logicalBytes || new FileInfo(sample).Attributes.HasFlag(FileAttributes.Compressed),
        "regular session files count toward the profile size");
    if (OperatingSystem.IsWindows() && new DriveInfo(Path.GetPathRoot(usageFolder)!).DriveFormat == "NTFS")
    {
        var start = new System.Diagnostics.ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "compact.exe"))
        {
            ArgumentList = { "/c", "/q", usageFolder }, CreateNoWindow = true, UseShellExecute = false,
        };
        using var compact = System.Diagnostics.Process.Start(start)!;
        compact.WaitForExit();
        if (new DirectoryInfo(usageFolder).Attributes.HasFlag(FileAttributes.Compressed) &&
            !new FileInfo(sample).Attributes.HasFlag(FileAttributes.Compressed))
        {
            var spaceProfile = new ChatSync.Window("sample", "sample", usageHome, false);
            string locks = Path.Combine(usageHome, "thread-writer-locks");
            Directory.CreateDirectory(locks);
            File.WriteAllText(Path.Combine(locks, ".coordination.lock"), "");
            using (var held = File.Create(Path.Combine(locks, "sample.lock")))
                Check(!ChatSync.CompressIfIdle(spaceProfile, "sample", sample), "skip NTFS compression while a chat is busy");
            Check(ChatSync.CompressIfIdle(spaceProfile, "sample", sample) && Files.FolderSize(usageFolder) < logicalBytes &&
                new FileInfo(sample).Length == logicalBytes &&
                File.ReadAllText(sample) == new string('x', 1024 * 1024),
                "profile size counts NTFS compression without changing logical chat bytes or offsets");
            Check(!ChatSync.CompressIfIdle(spaceProfile, "sample", sample), "skip previously compressed sessions");
        }
    }
    var snap = manager.Snapshot();
    Check(snap.Main.Running && snap.Main.SignIn?.Email == "me@example.com", "main is running, signed in to me@example.com");
    Check(snap.Main.SignIn?.PlanName == "Plus", "plan read from the ID token");
    Check(snap.Accounts.Count == 0 && snap.OpenCount == 1, "no extra accounts yet, one open");

    Console.WriteLine("Adding");
    var work = manager.Add("Work");
    Check(Directory.Exists(layout.CodexHome(work)) && Directory.Exists(layout.DataFolder(work)), "the account's codex and data folders exist");
    var launch = fake.Launches.Last();
    Check(launch.CodexHome == layout.CodexHome(work) && launch.Data == layout.DataFolder(work), "its copy started on its own folders");
    snap = manager.Snapshot();
    Check(snap.Accounts.Single().IsOpen && !snap.Accounts.Single().IsSignedIn, "it is open at the sign-in screen");
    Check(snap.OpenCount == 2 && fake.MainRunning, "the main ChatGPT keeps running next to it");
    Check(File.ReadAllText(layout.AccountsFile).Contains("\"name\": \"Work\""), "accounts.json has its name");
    Throws(() => manager.Add("work"), "already called", "a second “work” is refused");

    Fake.SignIn(layout.CodexHome(work), "me@work.example", "user-work", "ws-team", "team");
    snap = manager.Snapshot();
    Check(snap.Accounts.Single().SignIn?.Email == "me@work.example" && snap.Accounts.Single().SameAs == null, "it signed in to another account");

    var unnamed = manager.Add(null);
    Fake.SignIn(layout.CodexHome(unnamed), "me@example.com", "user-main", "ws-personal", "plus");
    snap = manager.Snapshot();
    var second = snap.Accounts[1];
    Check(second.DisplayName == "me@example.com", "an unnamed account shows its email");
    Check(second.SameAs == "the main ChatGPT", "signing in to the main account again is flagged");
    Check(manager.Find("2").Id == unnamed.Id && manager.Find("ME@WORK.EXAMPLE").Id == work.Id && manager.Find("work").Id == work.Id,
        "found by number, email and name");
    Throws(() => manager.Find("nobody"), "No account matches", "an unknown account is refused");

    Console.WriteLine("Opening and closing");
    int launches = fake.Launches.Count, raised = fake.Raised.Count;
    manager.Open("Work");
    Check(fake.Raised.Count == raised + 1 && fake.Launches.Count == launches && fake.Running.Count == 2,
        "opening an open account raises it without starting another process");
    int origin = snap.Accounts[0].Pid!.Value;
    Check(manager.FocusNotification(origin, work) && fake.Raised.Last() == origin && fake.Launches.Count == launches,
        "a notification click raises only the issuer");
    Check(!manager.FocusNotification(origin, unnamed) && !manager.FocusNotification(origin, null), "a PID on another profile is rejected");
    fake.Hidden.Add(origin);
    manager.Open("Work");
    Check(fake.Launches.Count == launches + 1 && fake.Launches.Last() == (layout.CodexHome(work), layout.DataFolder(work)) &&
          fake.PidUsing(layout.DataFolder(work)) == origin && fake.MainLaunches == 0,
        "Show after X uses the running account's launcher and keeps its PID");
    Check(!manager.FocusNotification(origin, work, allowReopen: false) && fake.Launches.Count == launches + 1,
        "a delayed focus retry never launches a hidden window again");
    Check(manager.FocusNotification(origin, work) && fake.Launches.Count == launches + 2 &&
          fake.Launches.Last().Data == layout.DataFolder(work), "a generic alert reopens only its hidden issuer");
    fake.Hidden.Add(fake.MainPid()!.Value);
    manager.OpenMain();
    Check(fake.MainLaunches == 1 && fake.Launches.Count == launches + 2, "Show after X on main uses only its own launcher");
    launches = fake.Launches.Count;
    string noticeId = Guid.NewGuid().ToString();
    string alertDb = Path.Combine(layout.CodexHome(work), "state_5.sqlite");
    Sqlite.Execute(alertDb, $"CREATE TABLE threads(id TEXT PRIMARY KEY, archived INTEGER);INSERT INTO threads VALUES('{noticeId}',0);");
    Check(manager.OpenNotificationChat(origin, work, noticeId) &&
          fake.Navigation.Single() == (origin, layout.CodexHome(work), layout.DataFolder(work), Guid.Parse(noticeId)) &&
          fake.Launches.Count == launches,
        "click navigation targets the local UUID and the sender's own home and window data");
    fake.Hidden.Clear();
    Check(!manager.OpenNotificationChat(origin, work, noticeId + "?prompt=x") &&
          !manager.OpenNotificationChat(origin, work, Guid.NewGuid().ToString()) &&
          !manager.OpenNotificationChat(origin, unnamed, noticeId) && !manager.OpenNotificationChat(origin, work, null),
        "missing, injected or wrong-profile navigation is rejected");
    Sqlite.Execute(alertDb, "UPDATE threads SET archived=1;");
    Check(!manager.OpenNotificationChat(origin, work, noticeId) && fake.Navigation.Count == 1, "an archived conversation is not reopened");
    File.Delete(alertDb);
    Check(manager.Close("Work").Contains("Closed"), "closing it");
    Check(!manager.FocusNotification(origin, work) && fake.Launches.Count == launches, "a late click never opens a replacement window");
    Check(!manager.Snapshot().Accounts[0].IsOpen && fake.MainRunning, "it is closed, the main ChatGPT still runs");
    Check(manager.Snapshot().Accounts[0].IsSignedIn, "and stays signed in");
    Check(manager.Close("Work").Contains("isn't open"), "closing it again says so");

    manager.Close("2");
    fake.MainRunning = false;
    string all = manager.OpenAll();
    snap = manager.Snapshot();
    Check(snap.OpenCount == 3 && fake.MainRunning, $"Open All opens the main ChatGPT and both accounts ({all})");
    Check(manager.OpenAll().Contains("already open"), "Open All again has nothing to do");

    manager.CloseMain(snap.Main.Pid!.Value + 1);
    Check(fake.MainRunning && snap.OpenAccounts.Count == 2, "stale main Close cannot quit a different process");
    fake.AllowMainQuit = true;
    manager.CloseMain(snap.Main.Pid!.Value);
    Check(!fake.MainRunning && manager.Snapshot().OpenAccounts.Count == 2, "explicit main Close leaves the additional accounts open");
    fake.MainRunning = true;
    fake.AllowMainQuit = false;
    var stale = manager.Find("Work");
    manager.CloseAccount(stale);
    manager.Open("Work");
    manager.CloseAccount(stale);
    Check(manager.Find("Work").IsOpen && manager.Find("Work").Pid != stale.Pid,
        "a late Close does not stop a replacement process for the same account");

    fake.Stuck.Add(layout.DataFolder(unnamed));
    Throws(() => manager.CloseAll(), "didn't quit", "a copy that doesn't quit is reported");
    fake.Stuck.Clear();
    manager.CloseAll();
    snap = manager.Snapshot();
    Check(snap.OpenCount == 1 && snap.Main.Running, "Close All leaves only the main ChatGPT");

    fake.FailToStart = true;
    Throws(() => manager.Open("Work"), "didn't start", "a copy that never shows is reported");
    fake.FailToStart = false;

    Console.WriteLine("The browser extension");
    string mainHost = Path.Combine(layout.MainCodexHome, @"plugins\cache\chrome\extension-host.exe");
    string workHost = Path.Combine(layout.CodexHome(work), @"plugins\cache\chrome\extension-host.exe");
    foreach (var host in new[] { mainHost, workHost }) { Directory.CreateDirectory(Path.GetDirectoryName(host)!); File.WriteAllText(host, ""); }
    Check(manager.KeepBrowserExtensionWithMain().Count == 0 && BrowserExtension.IsWithMain(layout) == null,
        "nothing changes while the main ChatGPT hasn't set the extension up");
    Fake.WriteHostRegistry(Path.Combine(layout.MainCodexHome, BrowserExtension.RegistryFile), (layout.MainCodexHome, mainHost));
    string manifest = Path.Combine(BrowserExtension.ManifestFolder(layout), "com.openai.codexextension.json");
    Fake.WriteManifest(manifest, workHost);
    Fake.WriteHostRegistry(BrowserExtension.SharedRegistry(layout), (layout.MainCodexHome, mainHost), (layout.CodexHome(work), workHost));
    Check(BrowserExtension.IsWithMain(layout) == false, "an account's copy took the extension over");
    var changes = manager.KeepBrowserExtensionWithMain();
    Check(changes.Count == 1 && changes[0].Contains("1 browser manifest") && changes[0].Contains("1 account entry"), $"fixed: {changes.FirstOrDefault()}");
    var fixedManifest = Files.ReadJson(manifest)!;
    Check(fixedManifest["path"]!.GetValue<string>() == mainHost && fixedManifest["allowed_origins"] is JsonArray, "the manifest points at the main host again, the rest kept");
    var sharedEntries = Files.ReadJson(BrowserExtension.SharedRegistry(layout))!["entries"]!.AsArray();
    Check(sharedEntries.Count == 1 && sharedEntries[0]!["paths"]!["codexHome"]!.GetValue<string>() == layout.MainCodexHome, "only the main ChatGPT stays in the shared registry");
    Check(BrowserExtension.IsWithMain(layout) == true && manager.KeepBrowserExtensionWithMain().Count == 0, "then nothing more to do");

    Console.WriteLine("Command lines");
    Check(SystemChatGPTControl.DataFolderIn(@"""C:\x\ChatGPT.exe"" --user-data-dir=C:\a\data --flag") == @"C:\a\data", "plain switch");
    Check(SystemChatGPTControl.DataFolderIn(@"x.exe --type=gpu ""--user-data-dir=C:\John Doe\data"" --x") == @"C:\John Doe\data", "switch quoted as a whole");
    Check(SystemChatGPTControl.DataFolderIn(@"x.exe --type=renderer --user-data-dir=""C:\John Doe\data"" --x") == @"C:\John Doe\data", "path quoted after =");
    Check(SystemChatGPTControl.DataFolderIn(@"x.exe --no-sandbox") == null, "no switch: the main ChatGPT");

    Console.WriteLine("The list");
    manager.Rename("me@example.com", "Personal again");
    Check(manager.Snapshot().Accounts[1].DisplayName == "Personal again", "renamed");
    manager.Open("Work");
    Throws(() => manager.Remove("Work"), "is open", "an open account can't be removed");
    manager.Close("Work");
    manager.Remove("Work");
    Check(!Directory.Exists(layout.Folder(work)) && Directory.EnumerateDirectories(layout.Trash!).Any(d => Path.GetFileName(d).StartsWith(work.Id)),
        "its folder went to the trash");
    Check(manager.Snapshot().Accounts.Count == 1 && Directory.Exists(layout.MainCodexHome), "the other account and the main ChatGPT are untouched");
    Check(File.ReadAllText(layout.LogFile).Contains("Removed “Work”"), "the activity log records it");

    using (new FileStream(layout.LockFile, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        Throws(() => manager.Add("Busy"), "already running", "a change while another runs is refused");

    Console.WriteLine("Shared profiles start without restoring an idle chat");
    var launchLayout = new Layout
    {
        Home = Path.Combine(root, "startup test"), MainData = Path.Combine(root, "primary data"),
        MainCodexHome = Path.Combine(root, "primary home"), Launcher = Environment.ProcessPath
    };
    var startup = new FakeChatGPT(launchLayout);
    var starter = new AccountManager(launchLayout, startup) { LaunchSpacing = TimeSpan.Zero, SyncChats = true };
    var profile = starter.Add("First sign-in");
    string profileData = launchLayout.DataFolder(profile), profileHome = launchLayout.CodexHome(profile);
    Check(!startup.NewChatRequests.Single(), "adding an account preserves normal sign-in");
    Fake.SignIn(profileHome, "profile@example.test", "login", "workspace", "plus");
    starter.CloseAll();
    starter.OpenAll();
    Check(startup.NewChatRequests.SequenceEqual(new[] { false, true, true }),
        "Open All starts both the main and an additional shared profile at a new chat");
    int extraPid = startup.PidUsing(profileData)!.Value;
    startup.Hidden.Add(extraPid);
    startup.Hidden.Add(startup.MainPid()!.Value);
    starter.OpenMain();
    starter.Open(profile.Id);
    Check(starter.FocusNotification(extraPid, profile) && starter.FocusNotification(startup.MainPid()!.Value, null)
        && startup.NewChatRequests.Skip(3).SequenceEqual(new[] { false, false, false, false }),
        "restoring hidden windows and activating alerts leave the current conversation alone");
    starter.CloseAll();
    startup.MainRunning = false;
    starter.OpenMain();
    starter.Open(profile.Id);
    Check(startup.NewChatRequests.TakeLast(2).All(x => x), "individual cold launches suppress session restoration");
    starter.CloseAll();
    startup.MainRunning = false;
    starter.SyncChats = false;
    starter.OpenAll();
    Check(startup.NewChatRequests.TakeLast(2).All(x => !x), "turning off sharing restores the default startup behavior");
    var windowsLauncher = new SystemChatGPTControl(launchLayout);
    var mainStart = windowsLauncher.LaunchInfo(newChat: true);
    var otherStart = windowsLauncher.AccountLaunch(profileHome, profileData, newChat: true);
    Check(!mainStart.UseShellExecute && mainStart.ArgumentList.SequenceEqual(new[] { "codex://threads/new" }) &&
        !mainStart.Environment.ContainsKey(ChatGPTApp.CodexHomeVariable), "the main launcher gets only a prompt-free new chat route");
    Check(!otherStart.UseShellExecute && otherStart.Environment[ChatGPTApp.CodexHomeVariable] == profileHome &&
        otherStart.Environment[ChatGPTApp.UserDataVariable] == profileData &&
        otherStart.ArgumentList.SequenceEqual(new[] { "--user-data-dir=" + profileData, "codex://threads/new" }),
        "the account-specific launcher keeps its profile and passes the route as a separate argument");
    Check(windowsLauncher.LaunchInfo().ArgumentList.Count == 0 &&
        windowsLauncher.AccountLaunch(profileHome, profileData).ArgumentList.Count == 1,
        "ordinary activation does not insert a new chat ahead of alert navigation");
}
finally
{
    try { Directory.Delete(root, recursive: true); } catch { }
}

// Sharing local Codex chats and projects between every window, in a folder of its own.
string root2 = Path.Combine(Path.GetTempPath(), "cma-share-" + Guid.NewGuid().ToString("N")[..8]);
var shared = new Layout
{
    MainCodexHome = Path.Combine(root2, "main-codex"), MainData = Path.Combine(root2, "main-data"),
    Home = Path.Combine(root2, "home"), Launcher = "fake", LocalAppData = Path.Combine(root2, "local"),
    Trash = Path.Combine(root2, "trash"),
};
var fake2 = new FakeChatGPT(shared);
var share = new AccountManager(shared, fake2) { LaunchSpacing = TimeSpan.Zero, LaunchTimeout = TimeSpan.FromMilliseconds(100) };
try
{
    string day = Path.Combine("2026", "05", "01");
    string Rollout(string id) => Path.Combine(day, $"rollout-2026-05-01T10-00-00-{id}.jsonl");
    string MainSessions = Path.Combine(shared.MainCodexHome, "sessions"), MainArchived = Path.Combine(shared.MainCodexHome, "archived_sessions");
    string MainChat(string id) => Path.Combine(MainSessions, Rollout(id));
    string Sessions(Account a) => Path.Combine(shared.CodexHome(a), "sessions");
    string Chat(Account a, string id, string folder = "sessions") => Path.Combine(shared.CodexHome(a), folder, Rollout(id));
    static void Write(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }
    static Dictionary<string, string> Tree(string folder) => !Directory.Exists(folder) ? new()
        : new DirectoryInfo(folder).EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 })
            .ToDictionary(f => Path.GetRelativePath(folder, f.FullName), f => File.ReadAllText(f.FullName));
    // A pretend ChatGPT database (state_5.sqlite) that lists these chat files, as ChatGPT's does in its table threads.
    static void ListChats(string database, params string[] paths) =>
        Sqlite.Execute(database, "CREATE TABLE threads (id TEXT PRIMARY KEY, rollout_path TEXT NOT NULL);"
            + string.Concat(paths.Select((p, i) => $"INSERT INTO threads VALUES ('t{i}', '{p.Replace("'", "''")}');")));
    static bool SameTree(Dictionary<string, string> a, Dictionary<string, string> b) =>
        a.Count == b.Count && a.All(p => b.TryGetValue(p.Key, out var v) && v == p.Value);

    Directory.CreateDirectory(shared.MainCodexHome);
    Fake.SignIn(shared.MainCodexHome, "me@example.com", "user-main", "ws-personal", "plus");
    fake2.MainRunning = true;
    Write(MainChat("a"), "a1\n");
    Write(MainChat("e"), "e1\ne2\n");
    Write(MainChat("f"), "f1\n");
    Write(MainChat("g"), "g-main\n");
    Write(MainChat("k") + ".zst", "k-compressed");          // ChatGPT compresses older chats
    Write(MainChat("m") + ".zst", "m-compressed");

    Console.WriteLine("Sharing chats: the data of an older version");
    Directory.CreateDirectory(shared.Home);
    File.WriteAllText(shared.AccountsFile, "{\n  \"version\": 1,\n  \"accounts\": [\n    {\n      \"id\": \"oldacc\",\n      \"name\": \"Old\",\n      \"addedAt\": \"2026-10-22T15:30:00\"\n    }\n  ]\n}");
    Check(share.Accounts() is [{ Id: "oldacc", Name: "Old", AddedAt: "2026-10-22T15:30:00" }], "an older version's accounts.json is read as it is");
    File.WriteAllText(shared.SettingsFile, "{\"KeepInTray\":false,\"OpenAllAtStartup\":true}");
    var settings = AppSettings.Load(shared.SettingsFile);
    Check(!settings.ShareCodexChats && !settings.KeepInTray && settings.OpenAllAtStartup, "an older version's settings.json: sharing off, the rest kept");
    settings.ShareCodexChats = true;
    settings.Save();
    Check(AppSettings.Load(shared.SettingsFile).ShareCodexChats, "the setting is saved");
    var older = JsonSerializer.Deserialize<OlderSettings>(File.ReadAllText(shared.SettingsFile));
    Check(older is { KeepInTray: false, OpenAllAtStartup: true }, "an older version still reads the new settings.json");
    File.WriteAllText(shared.SettingsFile, "{\"KeepInTray\":true,\"ShareCodexChats\":false,\"SomethingNewer\":3}");
    Check(AppSettings.Load(shared.SettingsFile) is { KeepInTray: true, ShareCodexChats: false }, "a setting this version doesn't know is ignored");

    Console.WriteLine("Sharing chats: off");
    var mainBefore = Tree(shared.MainCodexHome);
    var work = share.Add("Work");
    Write(Chat(work, "b"), "b1\n");
    File.SetLastWriteTimeUtc(Chat(work, "b"), new DateTime(2026, 5, 1, 10, 0, 0, DateTimeKind.Utc));
    Write(Chat(work, "c", "archived_sessions"), "c1\n");
    Write(Chat(work, "e"), "e1\n");          // the main ChatGPT has more of it
    Write(Chat(work, "f"), "f1\nf2\n");      // the account continued it
    Write(Chat(work, "g"), "g-work\n");      // it went another way
    Write(Chat(work, "k"), "k1\n");          // the main ChatGPT has it compressed
    Write(Chat(work, "m") + ".zst", "m-compressed, longer");
    Write(Chat(work, "n") + ".zst", "n-compressed");
    share.Close("Work");
    share.Open("Work");
    share.Close("Work");
    share.Reconcile();
    Check(!Directory.Exists(shared.SharingFolder) && !Junction.IsLink(Sessions(work)) && fake2.LinkedAtLaunch.All(l => !l),
        "while it is off, nothing of sharing is made");
    Check(SameTree(Tree(shared.MainCodexHome), mainBefore), "and the main ChatGPT's folder is untouched");

    Console.WriteLine("Sharing chats: turning it on");
    share.Open("Work");
    Throws(() => share.EnableSharing(), "Close every account's window", "refused while an account's window is open");
    Check(!share.ShareChats && share.SharingAccounts() == 0 && SameTree(Tree(shared.MainCodexHome), mainBefore), "…and nothing changed");
    share.Close("Work");
    string accountsBefore = File.ReadAllText(shared.AccountsFile);
    string enabled = share.EnableSharing();
    Check(share.ShareChats && Junction.PointsTo(Sessions(work), MainSessions)
          && Junction.PointsTo(Path.Combine(shared.CodexHome(work), "archived_sessions"), MainArchived),
        $"the account's chat folders are links to the main ChatGPT's: {enabled}");
    Check(File.ReadAllText(MainChat("b")) == "b1\n" && File.ReadAllText(Path.Combine(MainArchived, Rollout("c"))) == "c1\n",
        "its own chats, archived ones too, are in the main ChatGPT's folder");
    Check(File.GetLastWriteTimeUtc(MainChat("b")) == new DateTime(2026, 5, 1, 10, 0, 0, DateTimeKind.Utc), "…with their dates");
    Check(File.ReadAllText(MainChat("a")) == "a1\n" && File.ReadAllText(MainChat("e")) == "e1\ne2\n", "the main ChatGPT's chats are kept as they are");
    Check(File.ReadAllText(MainChat("f")) == "f1\nf2\n", "a chat the account continued gets its new lines");
    Check(File.ReadAllText(MainChat("g")) == "g-main\n"
          && File.ReadAllText(Path.Combine(shared.SharingFolder, "conflicts", work.Id, "sessions", Rollout("g"))) == "g-work\n",
        "a chat that went another way stays as the main ChatGPT has it; the account's is kept aside");
    string Kept(string id) => Path.Combine(shared.SharingFolder, "conflicts", work.Id, "sessions", Rollout(id));
    Check(File.ReadAllText(MainChat("n") + ".zst") == "n-compressed", "a compressed chat is copied too");
    Check(!File.Exists(MainChat("k")) && File.ReadAllText(MainChat("k") + ".zst") == "k-compressed" && File.ReadAllText(Kept("k")) == "k1\n",
        "a chat the main ChatGPT has compressed isn't added twice; the account's is kept aside");
    Check(File.ReadAllText(MainChat("m") + ".zst") == "m-compressed" && File.ReadAllText(Kept("m") + ".zst") == "m-compressed, longer",
        "a compressed chat never gets lines added; the account's is kept aside");
    Check(File.ReadAllText(Chat(work, "a")) == "a1\n", "the account sees the main ChatGPT's chats");
    Check(Directory.EnumerateDirectories(shared.Trash!).Count(d => Path.GetFileName(d).StartsWith("sessions-before-sharing")) == 1
          && Directory.EnumerateDirectories(shared.Trash!).Count(d => Path.GetFileName(d).StartsWith("archived_sessions-before-sharing")) == 1,
        "its own chat folders went to the Recycle Bin");
    Check(File.ReadAllText(shared.AccountsFile) == accountsBefore, "accounts.json is unchanged");
    Check(share.SharingAccounts() == 2 && Junction.IsLink(Path.Combine(shared.Home, "oldacc", "codex", "sessions")), "an account that never opened is linked too");

    share.Open("Work");
    Write(Chat(work, "h"), "h1\n");
    Check(File.ReadAllText(MainChat("h")) == "h1\n", "a new chat in the account's window is in the main ChatGPT's folder");
    share.Close("Work");
    var client = share.Add("Client");
    Check(fake2.LinkedAtLaunch.Last() && Junction.PointsTo(Sessions(client), MainSessions), "a new account shares from its first start");
    share.Close("Client");
    Write(Path.Combine(MainSessions, day, "big.jsonl"), new string('x', 300_000));
    Check(share.FolderSize(share.Find("Client")) < 100_000, "an account's size leaves the shared chats out");
    File.Delete(Path.Combine(MainSessions, day, "big.jsonl"));

    Console.WriteLine("Sharing chats: cut short");
    Junction.Remove(Sessions(client));
    Write(Path.Combine(Sessions(client) + "-before-sharing", Rollout("i")), "i1\n");
    Check(share.SharingAccounts() == 3, "an account half-way is counted");
    share.Reconcile();
    Check(Junction.PointsTo(Sessions(client), MainSessions) && File.ReadAllText(MainChat("i")) == "i1\n"
          && !Directory.Exists(Sessions(client) + "-before-sharing"), "sharing cut short is finished at the next start");
    Junction.Remove(Sessions(client));
    Write(Path.Combine(Sessions(client) + "-unsharing", Rollout("x")), "x1\n");
    share.Reconcile();
    Check(Junction.PointsTo(Sessions(client), MainSessions) && !Directory.Exists(Sessions(client) + "-unsharing") && !File.Exists(MainChat("x")),
        "an unfinished copy from turning it off is dropped when it is on");
    Junction.Remove(Sessions(client));
    Write(Path.Combine(Sessions(client) + "-restoring", Rollout("y")), "y1\n");
    share.Reconcile();
    Check(Junction.PointsTo(Sessions(client), MainSessions) && !Directory.Exists(Sessions(client) + "-restoring") && File.ReadAllText(MainChat("y")) == "y1\n",
        "chats half given back when that was cut short join the main ChatGPT's again");

    Console.WriteLine("Sharing chats: removing an account");
    int mainChats = Tree(MainSessions).Count;
    share.Remove("Client");
    var trashed = Directory.EnumerateDirectories(shared.Trash!).Single(d => Path.GetFileName(d).StartsWith(client.Id));
    Check(!Files.Exists(Path.Combine(trashed, "codex", "sessions")) && !Junction.IsLink(Path.Combine(trashed, "codex", "sessions")),
        "its links went before its folder did");
    Check(Tree(MainSessions).Count == mainChats && File.Exists(MainChat("i")), "the main ChatGPT keeps every chat");

    Console.WriteLine("Sharing chats: projects reach a window as it opens");
    Write(Path.Combine(shared.MainCodexHome, CodexProjects.StateFile),
        """{"electron-saved-workspace-roots":["C:\\Users\\me\\alpha"],"theme":"dark"}""");
    Write(Path.Combine(shared.CodexHome(work), CodexProjects.StateFile), """{"electron-saved-workspace-roots":["C:\\Users\\me\\beta"]}""");
    string mainState = File.ReadAllText(Path.Combine(shared.MainCodexHome, CodexProjects.StateFile));
    share.Open("Work");
    var workRoots = Files.ReadJson(Path.Combine(shared.CodexHome(work), CodexProjects.StateFile))!["electron-saved-workspace-roots"]!.AsArray();
    Check(workRoots.Select(r => r!.GetValue<string>()).SequenceEqual(new[] { @"C:\Users\me\beta", @"C:\Users\me\alpha" }), "the account gets the main ChatGPT's projects");
    Check(File.ReadAllText(Path.Combine(shared.MainCodexHome, CodexProjects.StateFile)) == mainState, "the running main ChatGPT's file is left alone");
    share.Close("Work");
    fake2.MainRunning = false;
    share.OpenMain();
    var mainJson = Files.ReadJson(Path.Combine(shared.MainCodexHome, CodexProjects.StateFile))!;
    Check(mainJson["electron-saved-workspace-roots"]!.AsArray().Count == 2 && mainJson["theme"]!.GetValue<string>() == "dark",
        "the main ChatGPT gets the account's projects before it opens, the rest of its state kept");
    Check(Directory.EnumerateFiles(Path.Combine(shared.SharingFolder, "backups", "main")).Any(), "…after a backup");

    Console.WriteLine("Sharing chats: turning it off");
    // What Work's ChatGPT lists in its database: its chats from before sharing, one it started while sharing (h), one
    // whose path went through the link (l), and one that is nowhere (z).
    Write(MainChat("l"), "l1\n");
    string workArchived = Path.Combine(shared.CodexHome(work), "archived_sessions");
    ListChats(Path.Combine(shared.CodexHome(work), "state_5.sqlite"),
        Chat(work, "b"), Path.Combine(workArchived, Rollout("c")), Chat(work, "e"), Chat(work, "f"), Chat(work, "g"), Chat(work, "k"),
        Chat(work, "m") + ".zst", Chat(work, "n") + ".zst", @"\\?\" + Chat(work, "h"), MainChat("l"), Chat(work, "z"));
    var mainBeforeOff = Tree(shared.MainCodexHome);
    int trashedBefore = Directory.EnumerateDirectories(shared.Trash!).Count();
    share.Open("Work");
    Throws(() => share.DisableSharing(), "Close every account's window", "refused while an account's window is open");
    share.Close("Work");
    string disabled = share.DisableSharing();
    Check(!share.ShareChats && !Junction.IsLink(Sessions(work)) && !Junction.IsLink(workArchived), $"the account's folders are its own again: {disabled}");
    Check(File.ReadAllText(Chat(work, "g")) == "g-work\n" && File.ReadAllText(Chat(work, "e")) == "e1\n" && File.ReadAllText(Chat(work, "k")) == "k1\n"
          && File.ReadAllText(Chat(work, "m") + ".zst") == "m-compressed, longer" && File.ReadAllText(Path.Combine(workArchived, Rollout("c"))) == "c1\n",
        "it gets back its chats from before, as they were, archived ones too");
    Check(Directory.EnumerateDirectories(shared.Trash!).Count() == trashedBefore - 2, "…out of the Recycle Bin");
    Check(File.ReadAllText(Chat(work, "h")) == "h1\n" && File.ReadAllText(Chat(work, "l")) == "l1\n",
        "and the chats its window lists that it started while sharing");
    Check(!File.Exists(Chat(work, "a")) && !File.Exists(Chat(work, "i")) && !File.Exists(Chat(work, "z")), "the other windows' chats stay out");
    Check(disabled.Contains("1 chat an account lists wasn't found"), "a chat it lists that is nowhere is reported");
    var old = share.Find("Old").Account;
    Check(SameTree(Tree(Sessions(old)), Tree(MainSessions)), "an account without a list of its chats gets a copy of every chat");
    Check(SameTree(Tree(shared.MainCodexHome), mainBeforeOff), "the main ChatGPT's folder is untouched");
    Check(share.SharingAccounts() == 0, "no account shares anymore");

    // Turning it off was cut short: the link is still there, the account's chats half given back.
    share.ShareChats = true;
    share.Reconcile();
    Check(Junction.PointsTo(Sessions(old), MainSessions) && Junction.PointsTo(Sessions(work), MainSessions), "(sharing on again for the next check)");
    share.ShareChats = false;
    Write(Path.Combine(Sessions(work) + "-restoring", Rollout("b")), "b1\n");
    Write(Path.Combine(Sessions(old) + "-unsharing", Rollout("a")), "a");
    share.Reconcile();
    Check(!Junction.IsLink(Sessions(work)) && !Directory.Exists(Sessions(work) + "-restoring")
          && File.ReadAllText(Chat(work, "b")) == "b1\n" && File.ReadAllText(Chat(work, "h")) == "h1\n",
        "turning it off cut short is finished at the next start");
    Check(!Junction.IsLink(Sessions(old)) && !Directory.Exists(Sessions(old) + "-unsharing") && SameTree(Tree(Sessions(old)), Tree(MainSessions)),
        "…and an older version's unfinished copy is dropped");
    Check(share.SharingAccounts() == 0, "(no account shares)");

    File.AppendAllText(Chat(work, "b"), "b2\n");
    Write(Chat(work, "j"), "j1\n");
    Check(File.ReadAllText(MainChat("b")) == "b1\n" && !File.Exists(MainChat("j")), "the account's chats are its own again");
    share.Open("Work");
    share.Close("Work");
    Check(!Junction.IsLink(Sessions(work)), "and stay so when it opens");

    Console.WriteLine("Sharing chats: on again");
    int before = Tree(MainSessions).Count;
    share.EnableSharing();
    Check(File.ReadAllText(MainChat("b")) == "b1\nb2\n" && File.ReadAllText(MainChat("j")) == "j1\n", "what the account added meanwhile joins the main ChatGPT's chats");
    Check(Tree(MainSessions).Count == before + 1 && Tree(Path.Combine(shared.SharingFolder, "conflicts")).Count == 3, "nothing is doubled");

    Console.WriteLine("The Recycle Bin");
    string info = Path.Combine(root2, "$Iabc123");
    string deletedFrom = @"C:\Users\me\.chatgpt-multi-accounts\k3f9q2\codex\sessions-before-sharing";
    var when = new DateTime(2026, 12, 19, 15, 0, 0, DateTimeKind.Utc);
    byte[] path2 = System.Text.Encoding.Unicode.GetBytes(deletedFrom + "\0");
    File.WriteAllBytes(info, BitConverter.GetBytes(2L).Concat(BitConverter.GetBytes(0L)).Concat(BitConverter.GetBytes(when.ToFileTimeUtc()))
        .Concat(BitConverter.GetBytes(path2.Length / 2)).Concat(path2).ToArray());
    Check(RecycleBin.ReadInfo(info) is var (from2, at2) && from2 == deletedFrom && at2 == when, "where an item came from, as Windows 10 and 11 keep it");
    byte[] path1 = new byte[520];
    System.Text.Encoding.Unicode.GetBytes(deletedFrom).CopyTo(path1, 0);
    File.WriteAllBytes(info, BitConverter.GetBytes(1L).Concat(BitConverter.GetBytes(0L)).Concat(BitConverter.GetBytes(when.ToFileTimeUtc())).Concat(path1).ToArray());
    Check(RecycleBin.ReadInfo(info) is var (from1, _) && from1 == deletedFrom, "…and as older Windows did");
    File.WriteAllBytes(info, new byte[] { 1, 2, 3 });
    Check(RecycleBin.ReadInfo(info) == null, "anything else is no such item");
}
finally
{
    try { Directory.Delete(root2, recursive: true); } catch { }
}

Console.WriteLine("Cleaning up after sharing chats");
string root4 = Path.Combine(Path.GetTempPath(), "cma-cleanup-" + Guid.NewGuid().ToString("N")[..8]);
var tidy = new Layout
{
    MainCodexHome = Path.Combine(root4, "main-codex"), MainData = Path.Combine(root4, "main-data"),
    Home = Path.Combine(root4, "home"), Launcher = "fake", LocalAppData = Path.Combine(root4, "local"),
    Trash = Path.Combine(root4, "trash"),
};
var fake4 = new FakeChatGPT(tidy);
var cleaner = new AccountManager(tidy, fake4) { LaunchSpacing = TimeSpan.Zero, LaunchTimeout = TimeSpan.FromMilliseconds(100) };
try
{
    static string R(string id, string day = "01") => Path.Combine("sessions", "2026", "05", day, $"rollout-2026-05-{day}T10-00-00-{id}.jsonl");
    static string Ar(string id) => Path.Combine("archived_sessions", $"rollout-2026-05-01T10-00-00-{id}.jsonl");
    static void Put(string home, string relative, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(home, relative))!);
        File.WriteAllText(Path.Combine(home, relative), text);
    }
    // A pretend ChatGPT database listing these chats by id (a path may start with \\?\ as ChatGPT writes them), and
    // how far ChatGPT has read some of them.
    static void Lists(string home, params (string Id, string Relative)[] chats) =>
        Sqlite.Execute(Path.Combine(home, "state_5.sqlite"), "CREATE TABLE threads (id TEXT PRIMARY KEY, rollout_path TEXT NOT NULL);"
            + string.Concat(chats.Select(c => (c.Id, Path: c.Relative.StartsWith(@"\\?\") ? @"\\?\" + Path.Combine(home, c.Relative[4..]) : Path.Combine(home, c.Relative)))
                .Select(c => $"INSERT INTO threads VALUES ('{c.Id}', '{c.Path.Replace("'", "''")}');")));
    static void Read(string home, params (string Id, long Bytes)[] seen) =>
        Sqlite.Execute(Path.Combine(home, "thread_history_1.sqlite"),
            "CREATE TABLE thread_history_projection_state (thread_id TEXT PRIMARY KEY, next_rollout_byte_offset INTEGER NOT NULL, next_rollout_ordinal INTEGER);"
            + string.Concat(seen.Select(s => $"INSERT INTO thread_history_projection_state VALUES ('{s.Id}', {s.Bytes}, 0);")));

    string M = tidy.MainCodexHome;
    Directory.CreateDirectory(M);
    var workAccount = cleaner.Add("Work");
    var clientAccount = cleaner.Add("Client");
    cleaner.CloseAll();
    string W = tidy.CodexHome(workAccount), C = tidy.CodexHome(clientAccount);
    Check(!cleaner.CleanupOffered, "not offered where sharing was never used");
    Directory.CreateDirectory(tidy.SharingFolder);
    Check(cleaner.CleanupOffered, "offered once sharing was used and is off");

    // The main ChatGPT: its own chat, one another window's archiving moved, one that is nowhere, and another
    // account's chat it lists (archived); then what it doesn't list.
    Put(M, R("own"), "own1\n");
    Put(M, Ar("moved"), "moved1\n");
    Put(M, Ar("foreign"), "f1\n");
    Put(M, R("a1"), "a1\n");                 // Work has it, the same
    Put(M, R("a2"), "a2\na3\n");             // Work's window added a3 while sharing; its file is from before
    Put(M, R("a4"), "a4-main\n");            // went another way than Work's
    Put(M, R("a5"), "a5\n");                 // Work has it compressed
    Put(M, R("a6"), "a6\n");                 // Work has it, without listing it
    Put(M, R("a7"), "a7\na8\n");             // Work's is shorter, and its window never read more
    Put(M, R("a9", "02"), "a9\n");           // alone in its folder
    Put(M, R("b1"), "b1\n");                 // Client has more of it
    Put(M, R("o1"), "o1\n");                 // no account has it
    Lists(M, ("own", R("own")), ("moved", R("moved")), ("gone", R("gone") + ".zst"), ("foreign", @"\\?\" + Ar("foreign")));
    // Work: what it lists, and the files it got back from before sharing.
    Put(W, Ar("moved"), "moved1\n");
    Put(W, R("foreign"), "f1\n");
    Put(W, R("a1"), "a1\n");
    Put(W, R("a2"), "a2\n");
    Put(W, R("a4"), "a4-work\n");
    Put(W, R("a5") + ".zst", "compressed");
    Put(W, R("a6"), "a6\n");
    Put(W, R("a7"), "a7\n");
    Put(W, R("a9", "02"), "a9\n");
    Put(W, R("s1"), "s1\n");                 // a second copy, from before Work archived it while sharing
    Put(W, Ar("s1"), "s1\ns2\n");
    Put(W, R("s3"), "s3-other\n");           // a second copy that went another way
    Put(W, Ar("s3"), "s3\n");
    // Chats Work started while sharing: its database has them in the main ChatGPT's folder, where the link led.
    Put(W, R("r1"), "r1\n");                // its copy; the main ChatGPT's file is gone
    Put(W, R("r2"), "r2\n");                // the main ChatGPT's file has more
    Put(M, R("r2"), "r2\nr3\n");
    Put(W, R("r3"), "r3-work\n");           // went another way
    Put(M, R("r3"), "r3-main\n");
    Lists(W, ("moved", Ar("moved")), ("foreign", R("foreign")), ("a1", R("a1")), ("a2", R("a2")), ("a4", R("a4")), ("a5", R("a5") + ".zst"),
        ("a7", R("a7")), ("a9", R("a9", "02")), ("s1", Ar("s1")), ("s3", Ar("s3")),
        ("r1", @"\\?\" + Path.Combine(M, R("r1"))), ("r2", Path.Combine(M, R("r2"))), ("r3", Path.Combine(M, R("r3"))));
    Read(W, ("a2", 6), ("a7", 3));
    Put(C, R("b1"), "b1\nb2\n");
    Lists(C, ("b1", R("b1")));
    byte[] mainDatabase = File.ReadAllBytes(Path.Combine(M, "state_5.sqlite"));

    fake4.MainRunning = true;
    Throws(() => cleaner.CleanUpAfterSharing(), "Quit the main ChatGPT first", "refused while the main ChatGPT runs");
    Check(File.ReadAllText(tidy.LogFile).Contains("Didn't clean up after sharing chats: Quit the main ChatGPT first (it runs as process 999)"),
        "…and the activity log says so");
    fake4.MainRunning = false;
    cleaner.Open("Work");
    try { cleaner.CleanUpAfterSharing(); Check(false, "refused while an account's window is open (didn't refuse)"); }
    catch (MultiException e) { Check(e.Message.Contains("Close every account's window") && !e.Message.Contains("can stay open"), $"refused while an account's window is open: {e.Message}"); }
    cleaner.Close("Work");
    Check(File.Exists(Path.Combine(M, R("a1"))) && !Directory.Exists(tidy.Trash), "…and nothing changed");

    string cleaned = cleaner.CleanUpAfterSharing();
    string InMain(string relative) => Path.Combine(M, relative);
    string Text(string path) => File.Exists(path) ? File.ReadAllText(path) : "(none)";
    Check(Text(InMain(R("moved"))) == "moved1\n" && !File.Exists(InMain(Ar("moved"))) && Text(Path.Combine(W, Ar("moved"))) == "moved1\n",
        $"a chat another window moved is back where the main ChatGPT looks: {cleaned}");
    Check(cleaned.Contains("1 listed chat wasn't found"), "one that is nowhere is reported");
    Check(Text(InMain(R("own"))) == "own1\n" && Text(InMain(Ar("foreign"))) == "f1\n", "the chats the main ChatGPT lists stay, another account's too");
    Check(!File.Exists(InMain(R("a1"))) && !File.Exists(InMain(R("a6"))) && !File.Exists(InMain(R("b1"))) && !File.Exists(InMain(R("a9", "02"))),
        "the accounts' chats it doesn't list are gone from its folder");
    Check(Text(Path.Combine(W, R("a1"))) == "a1\n" && Text(Path.Combine(W, R("a6"))) == "a6\n" && Text(Path.Combine(C, R("b1"))) == "b1\nb2\n",
        "…and kept in the accounts' folders");
    Check(Text(Path.Combine(W, R("a2"))) == "a2\na3\n" && !File.Exists(InMain(R("a2"))),
        "a chat that lacked lines its window had read gets them before the main ChatGPT's copy goes");
    string aside = Directory.EnumerateDirectories(Path.Combine(tidy.SharingFolder, "set-aside")).Single();
    Check(Text(Path.Combine(aside, R("a4"))) == "a4-main\n" && Text(Path.Combine(W, R("a4"))) == "a4-work\n" && !File.Exists(InMain(R("a4"))),
        "one that went another way is set aside, the account's kept");
    Check(File.Exists(Path.Combine(aside, R("a5"))) && File.Exists(Path.Combine(W, R("a5") + ".zst")), "…and one compressed in only one of them");
    Check(Text(Path.Combine(aside, R("a7"))) == "a7\na8\n" && Text(Path.Combine(W, R("a7"))) == "a7\n",
        "a shorter copy its window never read further isn't added to");
    Check(Text(InMain(R("o1"))) == "o1\n" && cleaned.Contains("1 chat file no account has stays in the main ChatGPT's folder"), "a chat no account has stays");
    Check(!File.Exists(Path.Combine(W, R("s1"))) && Text(Path.Combine(W, Ar("s1"))) == "s1\ns2\n" && Text(Path.Combine(W, R("s3"))) == "s3-other\n",
        "a second copy of a chat an account lists elsewhere goes, unless it went another way");
    var pointed = Sqlite.QueryCopy(Path.Combine(W, "state_5.sqlite"), "SELECT rollout_path FROM threads WHERE id IN ('r1', 'r2', 'r3') ORDER BY id")
        .Select(r => (string)r[0]!).ToList();
    Check(pointed.SequenceEqual(new[] { @"\\?\" + Path.Combine(W, R("r1")), Path.Combine(W, R("r2")), Path.Combine(M, R("r3")) }),
        "an account's chats listed in the main ChatGPT's folder now point at its own copies, as ChatGPT writes paths");
    Check(Text(Path.Combine(W, R("r2"))) == "r2\nr3\n" && !File.Exists(InMain(R("r2"))), "…its copy got the lines it lacked first, then the main one went");
    Check(Text(InMain(R("r3"))) == "r3-main\n" && Text(Path.Combine(W, R("r3"))) == "r3-work\n"
          && cleaned.Contains("1 chat file an account's ChatGPT lists in the main ChatGPT's folder stays there"),
        "one whose copies went different ways stays where the account's ChatGPT lists it");
    Check(Directory.EnumerateFiles(Path.Combine(tidy.SharingFolder, "backups", workAccount.Id), "state_5-*.sqlite").Any()
          && File.ReadAllText(tidy.LogFile).Contains("Pointed 2 chats of “Work” at its own folder"), "…after a backup of its database");
    var bin = Directory.EnumerateDirectories(tidy.Trash!).ToList();
    Check(bin.Count == 1 && Path.GetFileName(bin[0]).StartsWith("removed-") && Directory.EnumerateFiles(bin[0], "*", SearchOption.AllDirectories).Count() == 8
          && File.Exists(Path.Combine(bin[0], "main", R("a1"))) && File.Exists(Path.Combine(bin[0], workAccount.Id, R("s1"))),
        "what went is in the Recycle Bin, as one folder");
    Check(cleaned.Contains("8 copies of chats"), "…and counted");
    Check(!Directory.Exists(Path.Combine(M, "sessions", "2026", "05", "02")) && Directory.Exists(Path.Combine(M, "sessions", "2026", "05", "01")),
        "a date folder left empty goes too");
    Check(File.ReadAllBytes(Path.Combine(M, "state_5.sqlite")).SequenceEqual(mainDatabase), "the main ChatGPT's database is untouched");
    Check(!cleaner.CleanupOffered && File.ReadAllText(tidy.LogFile).Contains("Cleaned up after sharing chats: 1 chats put back, 1 brought up to date, 8 chat files removed"),
        "done: not offered again, and in the activity log");
    cleaner.CleanUpAfterSharing();
    Check(Directory.EnumerateDirectories(tidy.Trash!).Count() == 1 && Text(InMain(R("o1"))) == "o1\n", "a second clean-up has nothing to remove");

    // Before an account's window opens, a chat its database lists in the main ChatGPT's folder gets its own copy.
    Put(M, R("c9"), "c9\n");
    Sqlite.Execute(Path.Combine(C, "state_5.sqlite"), $"INSERT INTO threads VALUES ('c9', '{Path.Combine(M, R("c9"))}');");
    cleaner.Open("Client");
    Check(Text(Path.Combine(C, R("c9"))) == "c9\n" && Text(InMain(R("c9"))) == "c9\n"
          && Sqlite.QueryCopy(Path.Combine(C, "state_5.sqlite"), "SELECT rollout_path FROM threads WHERE id = 'c9'").Single()[0] as string == Path.Combine(C, R("c9")),
        "an account opening points its chats at its own folder, copied there first");
    cleaner.Close("Client");
}
finally
{
    try { Directory.Delete(root4, recursive: true); } catch { }
}

Console.WriteLine("Sharing chats by copying them");
string root5 = Path.Combine(Path.GetTempPath(), "cma-sync-" + Guid.NewGuid().ToString("N")[..8]);
var syncLayout = new Layout
{
    MainCodexHome = Path.Combine(root5, "main-codex"), MainData = Path.Combine(root5, "main-data"),
    Home = Path.Combine(root5, "home"), Launcher = "fake", LocalAppData = Path.Combine(root5, "local"),
    Trash = Path.Combine(root5, "trash"),
};
var fake5 = new FakeChatGPT(syncLayout);
var syncer = new AccountManager(syncLayout, fake5) { LaunchSpacing = TimeSpan.Zero, LaunchTimeout = TimeSpan.FromMilliseconds(100) };
try
{
    static string R(string id) => Path.Combine("sessions", "2026", "12", "01", $"rollout-2026-12-01T10-00-00-{id}.jsonl");
    static void Put(string home, string relative, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(home, relative))!);
        File.WriteAllText(Path.Combine(home, relative), text);
    }
    static void PutCompressed(string home, string relative, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(home, relative))!);
        using var compressor = new ZstdSharp.Compressor();
        File.WriteAllBytes(Path.Combine(home, relative + ".zst"), compressor.Wrap(Encoding.UTF8.GetBytes(text)).ToArray());
    }
    static string Text(string path) => File.Exists(path) ? File.ReadAllText(path) : "(none)";
    static string Content(string file)
    {
        using var stream = ChatSync.OpenContent(file);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
    // A database like ChatGPT 26.1215's state_5.sqlite, with the columns this needs and some it doesn't.
    static void Db(string home) => Sqlite.Execute(Path.Combine(home, "state_5.sqlite"),
        "CREATE TABLE threads (id TEXT PRIMARY KEY, rollout_path TEXT NOT NULL, created_at INTEGER NOT NULL DEFAULT 0, updated_at INTEGER NOT NULL DEFAULT 0, "
        + "updated_at_ms INTEGER, source TEXT NOT NULL DEFAULT 'vscode', cwd TEXT, title TEXT, archived INTEGER NOT NULL DEFAULT 0, project_id TEXT, "
        + "thread_section_id TEXT, is_pinned INTEGER NOT NULL DEFAULT 0, creator_user_id TEXT, first_user_message TEXT, created_at_ms INTEGER, thread_source TEXT);"
        + "CREATE TABLE projects (id TEXT PRIMARY KEY, name TEXT NOT NULL, metadata TEXT, position REAL, created_at_ms INTEGER, updated_at_ms INTEGER);"
        + "CREATE TABLE project_roots (project_id TEXT NOT NULL, position INTEGER NOT NULL, path TEXT NOT NULL, PRIMARY KEY (project_id, position));");
    static void Row(string home, string id, string relative, long updated, string? project = null, int archived = 0, string source = "vscode", string title = "")
    {
        string path = @"\\?\" + Path.Combine(home, relative);
        Sqlite.Execute(Path.Combine(home, "state_5.sqlite"),
            $"INSERT INTO threads (id, rollout_path, updated_at, updated_at_ms, source, title, archived, project_id, thread_section_id, is_pinned, creator_user_id) VALUES "
            + $"({Sqlite.Quote(id)}, {Sqlite.Quote(path)}, {updated / 1000}, {updated}, {Sqlite.Quote(source)}, {Sqlite.Quote(title.Length == 0 ? id : title)}, {archived}, {Sqlite.Quote(project)}, 'section', 1, 'user-of-{Path.GetFileName(Path.GetDirectoryName(home))}');");
    }
    static void Project(string home, string id, params string[] roots) =>
        Sqlite.Execute(Path.Combine(home, "state_5.sqlite"), $"INSERT INTO projects (id, name, position) VALUES ({Sqlite.Quote(id)}, {Sqlite.Quote(Path.GetFileName(roots[0]))}, 1);"
            + string.Concat(roots.Select((r, i) => $"INSERT INTO project_roots VALUES ({Sqlite.Quote(id)}, {i}, {Sqlite.Quote(@"\\?\" + r)});")));
    static object?[]? Get(string home, string id) =>
        Sqlite.QueryCopy(Path.Combine(home, "state_5.sqlite"), $"SELECT rollout_path, project_id, updated_at_ms, title, thread_section_id, is_pinned, archived FROM threads WHERE id = {Sqlite.Quote(id)}").SingleOrDefault();
    static List<string> Ids(string home) =>
        Sqlite.QueryCopy(Path.Combine(home, "state_5.sqlite"), "SELECT id FROM threads ORDER BY id").Select(r => (string)r[0]!).ToList();
    static List<string> Roots(string home) =>
        Sqlite.QueryCopy(Path.Combine(home, "state_5.sqlite"), "SELECT p.id || '=' || r.path FROM projects p JOIN project_roots r ON r.project_id = p.id ORDER BY p.id").Select(r => (string)r[0]!).ToList();

    string M = syncLayout.MainCodexHome;
    string app = Path.Combine(root5, "code", "app"), lib = Path.Combine(root5, "code", "lib");
    Directory.CreateDirectory(M);
    var workAccount = syncer.Add("Work");
    var clientAccount = syncer.Add("Client");
    syncer.CloseAll();
    string W = syncLayout.CodexHome(workAccount), C = syncLayout.CodexHome(clientAccount);
    Db(M); Db(W); Db(C);

    // The main ChatGPT: a chat in a project, an archived one, one of its own reviews, a compressed one (listed by its
    // plain name, as ChatGPT leaves it) and one it is writing; a project without chats.
    Project(M, "p-main-1", app);
    Project(M, "p-main-2", lib);
    Put(M, R("m1"), "m1a\nm1b\n"); Row(M, "m1", R("m1"), 1000, "p-main-1", title: "Main chat");
    Put(M, R("m2"), "m2\n"); Row(M, "m2", R("m2"), 1000, archived: 1);
    Put(M, R("m3"), "m3\n"); Row(M, "m3", R("m3"), 1000, source: "{\"subagent\":{\"review\":1}}");
    PutCompressed(M, R("m4"), "m4\n"); Row(M, "m4", R("m4"), 1000);
    Put(M, R("m5"), "m5a\nm5b-half"); Row(M, "m5", R("m5"), 1000);
    // Work: a chat in its own project for the same folder, and its versions of chats Client has too.
    Project(W, "p-work-1", app);
    Put(W, R("w1"), "w1\n"); Row(W, "w1", R("w1"), 1000, "p-work-1");
    Put(W, R("s1"), "s1a\ns1b\n"); Row(W, "s1", R("s1"), 2000, title: "s1 later");    // Client has its start
    Put(W, R("d1"), "d1-work\n"); Row(W, "d1", R("d1"), 1000);                       // went another way in Client
    PutCompressed(W, R("z1"), "z1a\n"); Row(W, "z1", R("z1"), 1000);                 // compressed here, continued in Client
    // Client.
    Put(C, R("c1"), "c1\n"); Row(C, "c1", R("c1"), 1000);
    Put(C, R("s1"), "s1a\n"); Row(C, "s1", R("s1"), 1000);
    Put(C, R("d1"), "d1-client\n"); Row(C, "d1", R("d1"), 1500);
    Put(C, R("z1"), "z1a\nz1b\n"); Row(C, "z1", R("z1"), 3000);
    fake5.MainRunning = true;
    var mainDatabase = File.ReadAllBytes(Path.Combine(M, "state_5.sqlite"));

    syncer.ShareChats = true;
    Throws(() => syncer.EnableSync(), "old way", "not with the old way of sharing on");
    syncer.ShareChats = false;
    Check(!Directory.Exists(Path.Combine(syncLayout.SharingFolder, "sync")), "…nothing done");

    string enabled = syncer.EnableSync();
    Check(syncer.SyncChats && enabled.Contains("“Work” and “Client”") && enabled.Contains("Live sync checks open profiles")
          && enabled.Contains("1 chat went different ways"),
        $"turned on: the closed windows got the others' chats: {enabled}");
    Check(Ids(W).SequenceEqual(new[] { "c1", "d1", "m1", "m4", "m5", "s1", "w1", "z1" }) && Ids(C).SequenceEqual(new[] { "c1", "d1", "m1", "m4", "m5", "s1", "w1", "z1" }),
        "every top-level chat that isn't archived, from every window, is in every closed one; reviews and archived chats aren't");
    var m1 = Get(W, "m1")!;
    Check(Text(Path.Combine(W, R("m1"))) == "m1a\nm1b\n"
          && (string)m1[0]! == @"\\?\" + Path.Combine(W, R("m1")) && (string?)m1[1] == "p-work-1" && (string?)m1[3] == "Main chat",
        "a chat is copied to the same place in the window's own folder, listed there as ChatGPT writes paths, in its own project for that folder");
    Check(m1[4] == null && (long)m1[5]! == 0, "…without the other window's section or pin");
    Check(Content(Path.Combine(W, R("m4") + ".zst")) == "m4\n" && ((string)Get(W, "m4")![0]!).EndsWith(".jsonl.zst"), "a compressed chat is copied as it is");
    Check(Text(Path.Combine(W, R("m5"))) == "m5a\n", "a chat being written is copied up to its last whole line");
    Check(Roots(W).SequenceEqual(new[] { $"p-main-2=\\\\?\\{lib}", $"p-work-1=\\\\?\\{app}" }), "a project the window lacks is added; one for a folder it has isn't");
    Check(Roots(C).SequenceEqual(new[] { $"p-main-1=\\\\?\\{app}", $"p-main-2=\\\\?\\{lib}" }) && (string?)Get(C, "w1")![1] == "p-main-1",
        "…so another window's chat lands in the project it got for that folder");
    Check(Text(Path.Combine(C, R("s1"))) == "s1a\ns1b\n" && Get(C, "s1") is { } s1 && (long)s1[2]! == 2000 && (string?)s1[3] == "s1 later",
        "a chat another window continued gets the lines it added, and its row says so");
    Check(Text(Path.Combine(W, R("z1"))) == "z1a\nz1b\n" && !File.Exists(Path.Combine(W, R("z1") + ".zst"))
          && (string)Get(W, "z1")![0]! == @"\\?\" + Path.Combine(W, R("z1"))
          && File.Exists(Path.Combine(syncLayout.SharingFolder, "backups", workAccount.Id, "replaced", R("z1") + ".zst")),
        "a compressed one is replaced by the whole chat, plain, and kept aside");
    Check(Text(Path.Combine(W, R("d1"))) == "d1-work\n" && Text(Path.Combine(C, R("d1"))) == "d1-client\n"
          && File.ReadAllText(syncLayout.LogFile).Contains("went different ways"), "two copies that went different ways each stay, and the log says so");
    Check(File.ReadAllBytes(Path.Combine(M, "state_5.sqlite")).SequenceEqual(mainDatabase) && !File.Exists(Path.Combine(M, R("w1"))),
        "the main ChatGPT, running, is only read");
    Check(Directory.EnumerateFiles(Path.Combine(syncLayout.SharingFolder, "backups", workAccount.Id), "state_5-*.sqlite").Any()
          && Directory.EnumerateFiles(Path.Combine(syncLayout.SharingFolder, "backups", clientAccount.Id), "state_5-*.sqlite").Any(),
        "each database is backed up before it changes");
    Check(File.ReadAllText(syncLayout.LogFile).Contains("Gave “Work” from the other windows: 4 chats") && !File.ReadAllText(syncLayout.LogFile).Contains("Couldn't"),
        "the log says what each window got, and nothing went wrong");

    // Again: nothing new, nothing twice.
    var workBefore = File.ReadAllBytes(Path.Combine(W, "state_5.sqlite"));
    syncer.Open("Work");
    Check(File.ReadAllBytes(Path.Combine(W, "state_5.sqlite")).SequenceEqual(workBefore), "opening again changes nothing when nothing is new");
    // Work's window continues a chat and removes another.
    syncer.Close("Work");
    File.AppendAllText(Path.Combine(W, R("m1")), "m1c\n");
    Sqlite.Execute(Path.Combine(W, "state_5.sqlite"), "UPDATE threads SET updated_at_ms = 5000 WHERE id = 'm1'; DELETE FROM threads WHERE id = 'c1';");
    syncer.Open("Client");
    Check(Text(Path.Combine(C, R("m1"))) == "m1a\nm1b\nm1c\n", "what one window adds to a chat reaches the others as they open");
    syncer.Close("Client");
    syncer.Open("Work");
    Check(!Ids(W).Contains("c1"), "a chat a window removed doesn't come back to it");
    syncer.Close("Work");

    // The main ChatGPT, once it isn't running, gets them as it opens from here.
    fake5.MainRunning = false;
    syncer.OpenMain();
    Check(fake5.MainRunning && Ids(M).SequenceEqual(new[] { "c1", "d1", "m1", "m2", "m3", "m4", "m5", "s1", "w1", "z1" }),
        "the main ChatGPT gets the accounts' chats before it opens");
    Check(Text(Path.Combine(M, R("m1"))) == "m1a\nm1b\nm1c\n" && Text(Path.Combine(M, R("s1"))) == "s1a\ns1b\n" && (string?)Get(M, "w1")![1] == "p-main-1",
        "…the newest version of each, in its own project for the folder");
    Check(Text(Path.Combine(M, R("m5"))) == "m5a\nm5b-half", "…and its own chats stay as they are");

    // Off: nothing more is given.
    Check(!File.ReadAllText(syncLayout.LogFile).Contains("Couldn't"), "…still nothing went wrong");
    File.AppendAllText(Path.Combine(M, R("m5")), "-complete\n");
    File.Delete(Path.Combine(W, R("m4") + ".zst"));
    string manual = syncer.SyncNow();
    Check(manual.Contains("Updated") && Text(Path.Combine(W, R("m5"))) == "m5a\nm5b-half-complete\n",
        "manual sync catches the last complete line even with unchanged timestamps");
    Check(Content(Path.Combine(W, R("m4") + ".zst")) == "m4\n", "a missing rollout is restored from another window");
    Check(!Ids(W).Contains("c1"), "deletions survive more than one sync");
    Check(syncer.DisableSync().Contains("keeps the chats it has") && !syncer.SyncChats, "turned off");
    Throws(() => syncer.SyncNow(), "Turn on", "manual sync respects the setting");
    Put(C, R("c2"), "c2\n"); Row(C, "c2", R("c2"), 9000);
    syncer.Open("Work");
    Check(!Ids(W).Contains("c2") && Ids(W).Contains("m1"), "…a window keeps what it got, and gets nothing new");
    syncer.Close("Work");
    syncer.Remove("Client");
    Check(!File.Exists(Path.Combine(ChatSync.StateFolder(syncLayout), clientAccount.Id + ".json")), "removing an account forgets what it had");

    Console.WriteLine("Repeated imports and continuing the shared chat");
    var isolated = new Layout { Home = Path.Combine(root5, "isolated") };
    var windows = new[] { "main", "first", "second" }.Select(id =>
        new ChatSync.Window(id, id, Path.Combine(isolated.Home, id), true)).ToArray();
    foreach (var w in windows) { Directory.CreateDirectory(w.Home); Db(w.Home); }
    string a = windows[0].Home, bHome = windows[1].Home, cHome = windows[2].Home;
    static string Database(string home) => Path.Combine(home, "state_5.sqlite");
    static string Event(string type, string text) =>
        JsonSerializer.Serialize(new { type = "event_msg", payload = new { type, message = text } }) + "\n";
    static string Response(string role, string text) =>
        JsonSerializer.Serialize(new { type = "response_item", payload = new { type = "message", role, content = new[] { new { text } } } }) + "\n";
    static void Chat(string home, string id, string body, long created, string? fork = null, int archived = 0,
        bool compressed = false, string first = "hello", string cwd = "C:\\work")
    {
        string meta = JsonSerializer.Serialize(new { type = "session_meta", payload = new { id, forked_from_id = fork } }) + "\n";
        if (compressed) PutCompressed(home, R(id), meta + body);
        else Put(home, R(id), meta + body);
        Row(home, id, R(id), created, archived: archived);
        Sqlite.Execute(Database(home), $"UPDATE threads SET cwd={Sqlite.Quote(cwd)}, first_user_message={Sqlite.Quote(first)}, created_at_ms={created} WHERE id={Sqlite.Quote(id)}");
    }
    static void Index(string home, string id, string path) =>
        File.WriteAllText(Path.Combine(home, "external_agent_session_imports.json"),
            JsonSerializer.Serialize(new { records = new[] { new { imported_thread_id = id, source_path = path } } }));
    string Backups(string id) => Path.Combine(isolated.SharingFolder, "backups", id);
    string chat = Event("user_message", "hello") + Event("agent_message", "answer\none");
    string longer = chat + Event("user_message", "next") + Event("agent_message", "answer two");
    Chat(a, "old", chat, 1);
    Chat(bHome, "middle", chat, 2, compressed: true);
    Chat(cHome, "new", Event("user_message", " hello ") + Event("agent_message", "answer\r\none "), 3, first: " hello ", cwd: "c:\\WORK\\");
    var firstRun = ChatSync.Run(isolated, windows);
    Check(firstRun.Removed == 2 && windows.All(w => Ids(w.Home).SequenceEqual(new[] { "old" })),
        "three matching chats with different ids converge on the oldest id");
    Check(File.Exists(Path.Combine(Backups("first"), "duplicates", R("middle") + ".zst"))
          && File.Exists(Path.Combine(Backups("second"), "duplicates", R("new"))),
        "both plain and compressed originals are retained under duplicates");
    Check((string?)Sqlite.QueryCopy(Directory.GetFiles(Backups("first"), "state_5-*.sqlite").Single(), "SELECT id FROM threads").Single()[0] == "middle",
        "the database backup precedes both insert and removal");
    string cache = Path.Combine(ChatSync.StateFolder(isolated), "messages.json");
    Check(File.Exists(cache) && !Text(cache).Contains("answer"), "the comparison cache holds no message text");
    var again = ChatSync.Run(isolated, windows);
    Check(again.Removed + again.Copied + again.Updated == 0 && Text(cache) == "{}", "duplicates stay gone and unused cache entries expire");
    Chat(bHome, "longer", longer, 100);
    Chat(cHome, "fork", longer, 110, fork: "old");
    Chat(a, "other-branch", chat + Event("user_message", "next") + Event("agent_message", "another answer"), 120);
    Chat(a, "user-only", Event("user_message", "hello"), 2);
    Chat(a, "other-project", chat, 1, cwd: "C:\\other");
    Chat(a, "native", chat, 3);
    Sqlite.Execute(Database(a), "UPDATE threads SET thread_source='user' WHERE id='native'");
    var openMain = windows.Select(w => w with { Closed = w.Id != "main" }).ToList();
    byte[] before = File.ReadAllBytes(Database(a));
    var combined = ChatSync.Run(isolated, openMain);
    Check(before.SequenceEqual(File.ReadAllBytes(Database(a))) && File.Exists(Path.Combine(a, R("old"))),
        "a running window keeps its database and files intact");
    Check(combined.Removed == 2 && Ids(bHome).SequenceEqual(new[] { "fork", "longer", "native", "other-branch", "other-project", "user-only" })
          && Ids(cHome).SequenceEqual(Ids(bHome)), "longer wins over older, divergent replies, forks, native chats, other projects and single prompts survive");
    var repeated = ChatSync.Run(isolated, openMain);
    Check(repeated.CacheHits > 0 && repeated.Removed == 0 && !Ids(cHome).Contains("old"),
        "cached comparisons prevent recopying a duplicate still present in an open window");
    ChatSync.Run(isolated, windows);
    Check(Ids(a).SequenceEqual(Ids(bHome)) && Ids(a).Contains("longer"), "the main window converges once closed");
    string line = Event("user_message", "from first") + Event("agent_message", "reply one");
    File.AppendAllText(Path.Combine(bHome, R("longer")), line);
    Sqlite.Execute(Database(bHome), "UPDATE threads SET updated_at_ms=200 WHERE id='longer'");
    ChatSync.Run(isolated, windows);
    string reply = Event("user_message", "from second") + Event("agent_message", "reply two");
    File.AppendAllText(Path.Combine(cHome, R("longer")), reply);
    Sqlite.Execute(Database(cHome), "UPDATE threads SET updated_at_ms=300 WHERE id='longer'");
    ChatSync.Run(isolated, windows);
    Check(windows.All(w => Text(Path.Combine(w.Home, R("longer"))).EndsWith(longer + line + reply)),
        "edits from two successive windows reach every copy of the canonical conversation");

    Chat(a, "archived-here", chat, 1, archived: 1, first: "archived");
    Chat(a, "visible-here", chat, 2, first: "archived");
    Chat(bHome, "archived-here", chat, 1, first: "archived");
    ChatSync.Run(isolated, windows);
    Check(Ids(a).Contains("visible-here") && !Ids(cHome).Contains("visible-here"), "an archived canonical chat cannot displace the local visible copy");

    string tagged = Response("user", "<tag>") + Response("assistant", "reply");
    Chat(a, "import-a", tagged, 1, first: "");
    Chat(bHome, "import-b", tagged, 2, first: "", compressed: true);
    Chat(cHome, "import-c", tagged, 3, first: "");
    Index(a, "import-a", "one.jsonl"); Index(bHome, "import-b", "one.jsonl"); Index(cHome, "import-c", "different.jsonl");
    ChatSync.Run(isolated, windows);
    Check(windows.All(w => !Ids(w.Home).Contains("import-b") && Ids(w.Home).Contains("import-a") && Ids(w.Home).Contains("import-c")),
        "an empty first message with a tagged prompt requires matching provenance and matching response items");
    string response = Response("user", "<environment>") + Response("user", "# AGENTS.md rules")
        + Response("user", "hello") + Response("assistant", "answer\none");
    Chat(bHome, "response", response, 1, first: "fallback");
    Chat(cHome, "events", chat, 2, first: "fallback");
    Chat(a, "unreadable", chat + "{", 3, first: "fallback");
    ChatSync.Run(isolated, windows);
    Check(Ids(cHome).Contains("response") && !Ids(cHome).Contains("events") && Ids(a).Contains("unreadable"),
        "response items match normalized events while a damaged file is never deduplicated");

    Chat(a, "risk", chat, 1, first: "conflicted");
    Chat(bHome, "risk", chat + Event("user_message", "distinct edit"), 1, first: "conflicted");
    Chat(cHome, "also-risk", longer, 2, first: "conflicted");
    ChatSync.Run(isolated, windows);
    Check(windows.All(w => Ids(w.Home).Contains("risk") && Ids(w.Home).Contains("also-risk"))
          && Text(Path.Combine(bHome, R("risk"))).Contains("distinct edit"), "one id with a conflicting continuation elsewhere is protected");

    Chat(bHome, "refused", longer, 1, first: "rollback");
    Chat(a, "keep-me", chat, 2, first: "rollback");
    Sqlite.Execute(Database(a), "CREATE TRIGGER reject_insert BEFORE INSERT ON threads WHEN NEW.id='refused' BEGIN SELECT RAISE(ABORT,'refused'); END;");
    var failed = ChatSync.Run(isolated, windows, new[] { "main" });
    Check(failed.Notes.Any(n => n.Contains("refused")) && Ids(a).Contains("keep-me") && File.Exists(Path.Combine(a, R("keep-me")))
          && !File.Exists(Path.Combine(a, R("refused"))), "an unsuccessful insert never removes the only usable copy");
    Sqlite.Execute(Database(a), "DROP TRIGGER reject_insert");
    ChatSync.Run(isolated, windows, new[] { "main" }, stillClosed: _ => false);
    Check(!Ids(a).Contains("refused") && Ids(a).Contains("keep-me"), "a window that has since opened is skipped");
    ChatSync.Run(isolated, windows);
    Check(Ids(a).Contains("refused") && !Ids(a).Contains("keep-me"), "the next sync can complete after the failure");
    Sqlite.Execute(Database(a), "DELETE FROM threads WHERE id='refused'");
    Chat(a, "reimported", chat, 4, first: "rollback");
    ChatSync.Run(isolated, windows);
    Check(Ids(a).Contains("refused") && !Ids(a).Contains("reimported"), "a reimport can bring the canonical id back when needed");

    Console.WriteLine("Local sidebar reconciliation");
    string sidebar = Path.Combine(a, "sqlite", "codex.db");
    Directory.CreateDirectory(Path.GetDirectoryName(sidebar)!);
    Sqlite.Execute(sidebar, """
        CREATE TABLE local_thread_catalog_hosts(host_id TEXT PRIMARY KEY, host_kind TEXT);
        INSERT INTO local_thread_catalog_hosts VALUES('here','local'),('cloud','chatgpt');
        CREATE TABLE local_thread_catalog_sync_state(host_id TEXT, observation_sequence INTEGER);
        INSERT INTO local_thread_catalog_sync_state VALUES('here',33),('cloud',98);
        CREATE TABLE local_thread_catalog_metadata(id INTEGER PRIMARY KEY, catalog_revision INTEGER NOT NULL);
        INSERT INTO local_thread_catalog_metadata VALUES(1,17);
        CREATE TABLE local_thread_catalog(host_id TEXT, thread_id TEXT, display_title TEXT, source_created_at REAL,
            source_updated_at REAL, cwd TEXT, source_kind TEXT, model_provider TEXT, git_branch TEXT,
            observation_sequence INTEGER, thread_source TEXT, source_recency_at REAL, project_id TEXT, originator TEXT,
            PRIMARY KEY(host_id,thread_id));
        INSERT INTO local_thread_catalog(host_id,thread_id,display_title) VALUES ('here','reimported','obsolete'),
            ('cloud','reimported','cloud chat'), ('here','unknown','unrelated'), ('here','fork','my name');
        CREATE TRIGGER reject_sidebar BEFORE INSERT ON local_thread_catalog BEGIN SELECT RAISE(ABORT,'full'); END;
        """);
    static long Revision(string file) => (long)Sqlite.ReadOnly(file,
        "SELECT catalog_revision FROM local_thread_catalog_metadata WHERE id=1").Single()[0]!;
    static List<string> SidebarIds(string file) =>
        Sqlite.QueryCopy(file, "SELECT thread_id FROM local_thread_catalog WHERE host_id='here' ORDER BY thread_id")
            .Select(r => (string)r[0]!).ToList();
    var untouched = File.ReadAllBytes(sidebar);
    ChatSync.Run(isolated, openMain);
    Check(untouched.SequenceEqual(File.ReadAllBytes(sidebar)), "an open window's local sidebar is read-only");
    var failedSidebar = ChatSync.Run(isolated, windows);
    Check(failedSidebar.Notes.Any(n => n.Contains("Couldn't update the local sidebar")) && SidebarIds(sidebar).Contains("reimported"),
        "a failed sidebar update rolls back and can be retried after the duplicate files have moved");
    Check(Revision(sidebar) == 17, "an aborted publication never advertises a catalog change");
    Sqlite.Execute(sidebar, "DROP TRIGGER reject_sidebar;");
    var refreshed = ChatSync.Run(isolated, windows);
    Check(Revision(sidebar) == 18 && Sqlite.ReadOnly(sidebar,
        "SELECT observation_sequence FROM local_thread_catalog_sync_state ORDER BY host_id")
        .Select(row => (long)row[0]!).SequenceEqual(new long[] { 98, 34 }),
        "the catalog publishes one revision for a batch and advances only the local observation");
    Check(refreshed.SidebarRemoved == 1 && refreshed.SidebarAdded > 0 && !SidebarIds(sidebar).Contains("reimported")
        && SidebarIds(sidebar).Contains("refused") && SidebarIds(sidebar).Contains("import-a")
        && !SidebarIds(sidebar).Contains("archived-here"), "the local catalog includes an empty-prompt import and removes only the obsolete alias");
    Check(SidebarIds(sidebar).Contains("unknown")
        && (string?)Sqlite.QueryCopy(sidebar, "SELECT display_title FROM local_thread_catalog WHERE host_id='cloud'").Single()[0] == "cloud chat"
        && (string?)Sqlite.QueryCopy(sidebar, "SELECT display_title FROM local_thread_catalog WHERE thread_id='fork'").Single()[0] == "my name",
        "cloud rows, unrelated entries and existing sidebar names stay intact");
    Check(Directory.GetFiles(Backups("main"), "codex-*.sqlite").Any(f => SidebarIds(f).Contains("reimported")),
        "the separate catalog database has its own backup");
    var cleanSidebar = File.ReadAllBytes(sidebar);
    ChatSync.Run(isolated, windows);
    Check(cleanSidebar.SequenceEqual(File.ReadAllBytes(sidebar)), "a reconciled catalog needs no further writes");
    foreach (var w in windows)
        Sqlite.Execute(Database(w.Home), "ALTER TABLE threads ADD COLUMN preview TEXT DEFAULT '';"
            + "UPDATE threads SET preview='Existing preview' WHERE id='import-c'");
    Sqlite.Execute(sidebar, "ALTER TABLE local_thread_catalog ADD COLUMN missing_candidate INTEGER NOT NULL DEFAULT 0;"
        + "UPDATE local_thread_catalog SET missing_candidate=1 WHERE thread_id='import-a'");
    ChatSync.Run(isolated, windows);
    Check(windows.All(w => Sqlite.ReadOnly(Database(w.Home),
        "SELECT preview,title,first_user_message FROM threads WHERE id='import-a'").Single() is [string preview, string title, ""]
        && preview == title && preview.Length > 0), "an indexed import with an empty preview uses its existing title across profiles without modifying messages");
    Check(Sqlite.ReadOnly(sidebar, "SELECT missing_candidate FROM local_thread_catalog WHERE thread_id='import-a'").Single()[0] is 0L,
        "a recovered imported chat is visible in the local catalog again");
    Check(windows.All(w => Sqlite.ReadOnly(Database(w.Home),
        "SELECT preview FROM threads WHERE id IN ('import-c','native') ORDER BY id").Select(r => (string?)r[0])
        .SequenceEqual(new[] { "Existing preview", "" })), "existing previews and unrelated native threads stay untouched");

    Console.WriteLine("Shared names, archive state and deletion recovery");
    var sharedLayout = new Layout { Home = Path.Combine(root5, "changes") };
    Directory.CreateDirectory(sharedLayout.Home);
    var prefs = AppSettings.Load(sharedLayout.SettingsFile);
    Check(!prefs.SyncArchives && !prefs.SyncDeletions, "new options default to off");
    prefs.SyncArchives = prefs.SyncDeletions = true;
    prefs.SaveChecked();
    Check(AppSettings.Load(sharedLayout.SettingsFile) is { SyncArchives: false, SyncDeletions: false },
        "optional settings are ignored without the parent setting");
    prefs.SyncCodexChats = true;
    prefs.SaveChecked();
    Check(AppSettings.Load(sharedLayout.SettingsFile) is { SyncArchives: true, SyncDeletions: true },
        "sync options survive restarting the app");

    var peers = new[] { "main", "peer", "away" }.Select(id =>
        new ChatSync.Window(id, id, Path.Combine(sharedLayout.Home, id), true)).ToArray();
    foreach (var w in peers)
    {
        Directory.CreateDirectory(w.Home);
        Db(w.Home);
        Sqlite.Execute(Database(w.Home), "ALTER TABLE threads ADD COLUMN name TEXT;ALTER TABLE threads ADD COLUMN archived_at INTEGER;");
        Sqlite.Execute(Database(w.Home), "ALTER TABLE threads ADD COLUMN section_position INTEGER;ALTER TABLE threads ADD COLUMN section_entered_at_ms INTEGER;"
            + "CREATE TABLE thread_sections(id TEXT PRIMARY KEY, name TEXT NOT NULL, appearance TEXT);"
            + "INSERT INTO thread_sections VALUES ('section','Default',NULL);");
    }
    var away = peers.Select(w => w with { Closed = w.Id != "away" }).ToList();
    var origin = peers[0].Home;
    var peer = peers[1].Home;
    var third = peers[2].Home;
    var archiveOnly = new ChatSync.Options(Archives: true);
    var deleteOnly = new ChatSync.Options(Deletions: true);
    var full = new ChatSync.Options(true, true);
    var off = new ChatSync.Options(Sharing: false);
    ChatSync.Report Sync(ChatSync.Options? options = null, bool busy = false) =>
        ChatSync.Run(sharedLayout, busy ? away : peers, options: options);
    static string? ReadName(string home) =>
        (string?)Sqlite.QueryCopy(Database(home), "SELECT name FROM threads WHERE id='common'").Single()[0];
    static string ChatPath(string home, string id) => ((string)Get(home, id)![0]!)[4..];
    static void ArchiveLocal(string home, string id, bool archive, long at = 100)
    {
        string from = ChatPath(home, id);
        if (!File.Exists(from)) from += ".zst";
        string to = archive ? Path.Combine(home, "archived_sessions", Path.GetFileName(from))
            : Path.Combine(home, R(id) + (from.EndsWith(".zst") ? ".zst" : ""));
        Directory.CreateDirectory(Path.GetDirectoryName(to)!);
        File.Move(from, to);
        Sqlite.Execute(Database(home), $"UPDATE threads SET rollout_path={Sqlite.Quote(@"\\?\" + to)}, "
            + $"archived={(archive ? 1 : 0)}, archived_at={(archive ? at.ToString() : "NULL")} WHERE id={Sqlite.Quote(id)}");
    }
    static void DeleteLocal(string home, string id)
    {
        string file = ChatPath(home, id);
        File.Delete(File.Exists(file) ? file : file + ".zst");
        Sqlite.Execute(Database(home), $"DELETE FROM threads WHERE id={Sqlite.Quote(id)}");
    }
    static string IndexFile(string home) => Path.Combine(home, "session_index.jsonl");
    static void SetLabel(string home, string name, int year) => File.AppendAllText(IndexFile(home),
        JsonSerializer.Serialize(new { id = "common", thread_name = name, updated_at = year + "-01-01T00:00:00Z" }) + "\n");
    Chat(origin, "common", chat, 500, compressed: true);
    Sqlite.Execute(Database(origin), "UPDATE threads SET name='Initial',thread_source='user'");
    SetLabel(origin, "From index", 2024);
    Chat(origin, "unique", longer, 1000, first: "unique");
    ArchiveLocal(origin, "unique", true);
    string catalog = Path.Combine(peer, "sqlite", "codex.db");
    Directory.CreateDirectory(Path.GetDirectoryName(catalog)!);
    File.Copy(sidebar, catalog);
    Sqlite.Execute(catalog, "DROP TABLE local_thread_catalog_metadata;");
    string? SidebarName() => (string?)Sqlite.QueryCopy(catalog,
        "SELECT display_title FROM local_thread_catalog WHERE host_id='here' AND thread_id='common'").SingleOrDefault()?[0];
    Sync();
    Check(peers.All(w => ReadName(w.Home) == "From index") && SidebarName() == "From index",
        "the initial sync picks up a rename present only in the name index");
    Check(!Ids(peer).Contains("unique") && (long?)Get(peer, "common")![5] == 0,
        "archive and pin changes are local by default");
    var previousIndex = Text(IndexFile(third));
    Sqlite.Execute(Database(third), "UPDATE threads SET name='O''Brien & Łódź' WHERE id='common'");
    var rename = Sync(busy: true);
    Check(rename.Renamed == 2 && SidebarName() == "O'Brien & Łódź" && ReadName(origin) == SidebarName()
        && (string?)Get(peer, "common")![3] == "common" && (long?)Get(peer, "common")![2] == 500,
        "a name-only edit updates other copies and the sidebar without replacing the original title or timestamp");
    Check(Text(IndexFile(third)) == previousIndex && !Text(Path.Combine(sharedLayout.SharingFolder, "changes.json")).Contains("Brien"),
        "a running window's name index stays untouched and the journal stores only fingerprints of names");
    Sync();
    Check(CodexProjects.ReadTitles(IndexFile(third))["common"].Name == SidebarName(),
        "a delayed target keeps the last rename even when its own index was stale");
    SetLabel(peer, "Changed again", 2090);
    Sync();
    Check(peers.All(w => ReadName(w.Home) == "Changed again") && SidebarName() == "Changed again",
        "a later index-only edit is recognized even if rollout content is identical");
    var settled = Text(IndexFile(peer));
    Check(Sync().Renamed == 0 && Text(IndexFile(peer)) == settled, "a repeated name sync is idempotent");
    Chat(origin, "retired-import", chat, 100, compressed: true);
    Index(origin, "retired-import", @"C:\imports\conversation");
    Index(peer, "common", @"C:\imports\conversation");
    ArchiveLocal(origin, "retired-import", true);
    Sync(archiveOnly);
    Check(!Ids(peer).Contains("retired-import") && Ids(origin).Contains("retired-import")
        && (long?)Get(peer, "unique")![6] == 1, "unique archives sync but redundant archived imports stay in place");
    ArchiveLocal(origin, "common", true);
    var firstArchive = Sync(archiveOnly, busy: true);
    Check(firstArchive.ArchiveChanges == 1 && (long?)Get(peer, "common")![6] == 1
        && ChatPath(peer, "common").Contains("archived_sessions") && ChatPath(peer, "common").EndsWith(".zst")
        && File.Exists(ChatPath(peer, "common")) && !File.Exists(Path.Combine(peer, R("common") + ".zst"))
        && SidebarName() == null && (long?)Get(third, "common")![6] == 0,
        "archive moves compressed files safely, hides the sidebar row and defers open windows");
    Sync(archiveOnly);
    Check((long?)Get(third, "common")![6] == 1 && ChatSync.NeedsRestore(sharedLayout), "archive decision survives a delayed sync");
    ArchiveLocal(peer, "common", false);
    Sync(archiveOnly);
    Check(peers.All(w => (long?)Get(w.Home, "common")![6] == 0 && File.Exists(ChatPath(w.Home, "common")))
        && SidebarName() == "Changed again", "unarchiving in another window restores all active paths and the sidebar");
    var undo = Sync(busy: true);
    Check((long?)Get(origin, "common")![6] == 1 && (long?)Get(peer, "common")![6] == 0
        && undo.ArchiveChanges == 1 && !ChatSync.NeedsRestore(sharedLayout),
        "disabling archive sync reverses only changes the manager made, preserving manual actions");
    ArchiveLocal(origin, "common", false);
    Sync();
    Chat(peer, "already-gone", longer, 1000, first: "different");
    Sync();
    DeleteLocal(origin, "already-gone");
    Sync(full);
    Check(Ids(peer).Contains("already-gone") && Ids(third).Contains("already-gone"), "turning on deletion sync never applies old deletions");
    Check(peers.All(w => (long?)Get(w.Home, "common")![5] == 1), "all three options also synchronize pinning");
    Sqlite.Execute(Database(peer), "UPDATE threads SET is_pinned=0 WHERE id='common'");
    Sync(full);
    Check(peers.All(w => (long?)Get(w.Home, "common")![5] == 0), "unpinning is detected without an updated timestamp");
    Project(origin, "project-here", app);
    Project(peer, "project-there", app);
    Sqlite.Execute(Database(origin), "INSERT INTO thread_sections VALUES ('moved','Design','{}');"
        + "UPDATE threads SET thread_section_id='moved',section_position=4,section_entered_at_ms=700,project_id='project-here' WHERE id='common'");
    Sqlite.Execute(Database(peer), "INSERT INTO thread_sections VALUES ('moved','Different',NULL),('local','Design',NULL);");
    var placed = Sync(full, busy: true);
    Check(placed.Moved == 1 && (string?)Get(peer, "common")![4] == "local" && (string?)Get(peer, "common")![1] == "project-there",
        "section and project membership map to matching local IDs, even with conflicting IDs");
    Sync(full);
    Check((long?)Sqlite.QueryCopy(Database(third), "SELECT section_position FROM threads JOIN thread_sections s ON s.id=thread_section_id "
        + "WHERE threads.id='common' AND s.name='Design' AND s.appearance='{}'").Single()[0] == 4,
        "a delayed target gets the new section with its position and appearance");
    Sqlite.Execute(Database(third), "UPDATE threads SET thread_section_id=NULL,project_id=NULL,section_position=NULL,section_entered_at_ms=NULL WHERE id='common'");
    Check(Sync(full).Moved == 2 && peers.All(w => Get(w.Home, "common")![4] == null && Get(w.Home, "common")![1] == null)
        && Sync(full).Moved == 0, "removing a chat from a section and project converges without a new message");

    string savedText = Content(ChatPath(peer, "common"));
    DeleteLocal(origin, "common");
    var deleted = Sync(full, busy: true);
    Check(deleted.Deleted == 1 && !Ids(peer).Contains("common") && SidebarName() == null
        && Ids(third).Contains("common") && !File.Exists(Path.Combine(peer, R("common") + ".zst")),
        "an observed local deletion removes only closed replicas and their sidebar entries");
    Check(Sync(full).Deleted == 1 && peers.All(w => !Ids(w.Home).Contains("common")) && Sync(full).Deleted == 0,
        "an open replica cannot resurrect a deletion and is removed once after closing");
    var partial = Sync(archiveOnly, busy: true);
    Check(partial.Restored == 1 && partial.Pending == 1 && !Ids(origin).Contains("common")
        && Content(ChatPath(peer, "common")) == savedText && SidebarName() == "Changed again" && !Ids(third).Contains("common"),
        "turning off deletion sync restores compressed copies with their metadata, leaving the original deletion alone");
    var last = Sync(off);
    Check(last.Restored == 1 && last.Pending == 0 && !ChatSync.NeedsRestore(sharedLayout)
        && Content(ChatPath(third, "common")) == savedText, "pending recovery can complete after the parent setting is turned off");
    Sync(deleteOnly);
    Check(!Ids(origin).Contains("common") && Ids(peer).Contains("common"), "reactivation cannot revive the original or replay an old deletion");

    Chat(origin, "retry", chat, 500, first: "retry");
    Sync(deleteOnly);
    Sqlite.Execute(Database(peer), "CREATE TRIGGER reject_delete BEFORE DELETE ON threads BEGIN SELECT RAISE(ABORT,'blocked'); END;");
    DeleteLocal(origin, "retry");
    var blocked = Sync(deleteOnly);
    Check(blocked.Notes.Any(n => n.Contains("blocked")) && Ids(peer).Contains("retry") && File.Exists(ChatPath(peer, "retry")),
        "a failed deletion retains a usable chat");
    Sqlite.Execute(Database(peer), "DROP TRIGGER reject_delete;");
    Check(Sync(deleteOnly).Deleted == 1 && !Ids(peer).Contains("retry"), "a failed removal is retried");
    Put(peer, R("retry"), "local conflict");
    var collision = Sync();
    Check(collision.Pending == 1 && Text(Path.Combine(peer, R("retry"))) == "local conflict" && !Ids(peer).Contains("retry"),
        "a recovery collision never overwrites a file or silently substitutes another replica");
    File.Delete(Path.Combine(peer, R("retry")));
    Check(Sync().Restored == 1 && !ChatSync.NeedsRestore(sharedLayout), "recovery resumes when a conflicting file is gone");

    Sync(full);
    Sqlite.Execute(Database(third), "DELETE FROM threads;");
    var reset = Sync(full);
    Check(reset.Deleted == 0 && Ids(peer).Contains("common") && reset.Notes.Any(n => n.Contains("reset")),
        "a reset of a profile with multiple chats is not propagated as mass deletion");
    Chat(origin, "pending", chat, 500, first: "pending");
    Sync(full);
    DeleteLocal(third, "pending");
    Check(Sync(full, busy: true).Deleted == 0 && Ids(origin).Contains("pending") && Ids(peer).Contains("pending"),
        "a disappearing row in a live window waits for a consistent closed snapshot");
    Check(Sync(full).Deleted == 2 && !Ids(origin).Contains("pending") && !Ids(peer).Contains("pending"),
        "a deletion first seen while running is confirmed after closing the source");
    Check(Sync(off).Restored == 2 && !Ids(third).Contains("pending"), "disabling all sharing recovers only the removed replicas");
    DeleteLocal(peer, "pending");
    Check(Sync(full).Deleted == 0 && Ids(origin).Contains("pending"), "changes during disabled sharing do not replay on the next opt-in");

    Chat(origin, "protected", longer, 1000, first: "protected");
    Sync(archiveOnly);
    ArchiveLocal(origin, "protected", true);
    Sqlite.Execute(Database(peer), "CREATE TRIGGER reject_archive BEFORE UPDATE OF archived ON threads BEGIN SELECT RAISE(ABORT,'busy'); END;");
    var failedArchive = Sync(archiveOnly);
    Check(failedArchive.Notes.Any(n => n.Contains("busy")) && File.Exists(Path.Combine(peer, R("protected")))
        && !File.Exists(Path.Combine(peer, "archived_sessions", Path.GetFileName(R("protected")))),
        "a rejected archive transaction retains the active file and cleans up its temporary copy");
    Sqlite.Execute(Database(peer), "DROP TRIGGER reject_archive;");
    Check(Sync(archiveOnly).ArchiveChanges == 1 && (long?)Get(peer, "protected")![6] == 1, "an archive change is retried");
    var waitUndo = Sync(off, busy: true);
    Check(waitUndo.Pending == 1 && (long?)Get(peer, "protected")![6] == 0 && (long?)Get(third, "protected")![6] == 1,
        "a running profile defers archive recovery after sharing stops");
    Check(Sync(off).ArchiveChanges == 1 && !ChatSync.NeedsRestore(sharedLayout) && (long?)Get(origin, "protected")![6] == 1,
        "recovery finishes after closing the other profile and preserves the user's own archive");

    Console.WriteLine("Live sync with open profiles and writer contention");
    {
        var testLayout = new Layout { Home = Path.Combine(root5, "handoff"), MainCodexHome = Path.Combine(root5, "white") };
        var secondary = new Account { Id = "writer" };
        string destination = testLayout.MainCodexHome, sender = testLayout.CodexHome(secondary);
        foreach (var home in new[] { destination, sender })
        {
            Directory.CreateDirectory(home);
            Db(home);
            Put(home, Path.Combine("thread-writer-locks", ".coordination.lock"), "");
        }
        Registry.Save([secondary], testLayout.AccountsFile);
        var handoffApp = new FakeChatGPT(testLayout) { MainRunning = true };
        handoffApp.Running[testLayout.DataFolder(secondary)] = 1700;
        var handoff = new AccountManager(testLayout, handoffApp) { SyncChats = true };
        const string conversation = "local-update";
        string initialReply = Event("task_complete", "first");
        string extension = Event("user_message", "next") + Event("task_complete", "second");
        Put(destination, R(conversation), initialReply);
        Row(destination, conversation, R(conversation), 1000);
        Put(sender, R(conversation), initialReply + extension);
        Row(sender, conversation, R(conversation), 2000);
        using (LockFile(LockPath(sender, conversation)))
        {
            using (LockFile(LockPath(destination, conversation)))
            {
                handoff.SyncWhenChanged(handoff.Snapshot());
                Check(handoff.WaitingChats("main") == 1 && handoff.WaitingChats("writer") == 0 &&
                      Text(Path.Combine(destination, R(conversation))) == initialReply,
                    "the waiting indicator belongs to the blocked receiver only");
            }
            handoff.SyncWhenChanged(handoff.Snapshot(), handoffApp.MainPid());
            Check(handoff.WaitingChats("main") == 0 && Text(Path.Combine(destination, R(conversation))) == initialReply + extension,
                "returning to the receiver catches up while the sender is still loaded");
            File.AppendAllText(Path.Combine(sender, R(conversation)), extension);
            handoff.SyncWhenChanged(handoff.Snapshot(), promptCheck: true);
            Check(Text(Path.Combine(destination, R(conversation))) == initialReply + extension + extension,
                "reply notices bypass the normal polling interval");
        }
        File.AppendAllText(Path.Combine(sender, R(conversation)), extension);
        handoffApp.Running.Clear();
        handoff.OnWindowClosed();
        Check(Text(Path.Combine(destination, R(conversation))) == Text(Path.Combine(sender, R(conversation))) && handoffApp.MainRunning,
            "a close event immediately publishes outstanding history to an open receiver");
    }
    var liveRoot = new Layout { Home = Path.Combine(root5, "running") };
    var running = new[] { "main", "other" }.Select(id =>
        new ChatSync.Window(id, id, Path.Combine(liveRoot.Home, id), false)).ToArray();
    string local = running[0].Home, remote = running[1].Home;
    static string LockPath(string home, string id) => Path.Combine(home, "thread-writer-locks", id + ".lock");
    static FileStream LockFile(string file)
    {
        var stream = new FileStream(file, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
        stream.Lock(0, 1);
        return stream;
    }
    foreach (var w in running)
    {
        Directory.CreateDirectory(w.Home);
        Db(w.Home);
        Sqlite.Execute(Database(w.Home), "PRAGMA journal_mode=WAL;ALTER TABLE threads ADD COLUMN name TEXT;ALTER TABLE threads ADD COLUMN archived_at INTEGER;ALTER TABLE threads ADD COLUMN recency_at INTEGER;");
        Put(w.Home, Path.Combine("thread-writer-locks", ".coordination.lock"), "");
    }
    var liveOptions = new ChatSync.Options(true, true, true, true);
    ChatSync.Report LiveSync() => ChatSync.Run(liveRoot, running, options: liveOptions);
    var monitor = new LiveSyncMonitor();
    var roots = new[] { local, remote };
    var focus = new ProfileFocus();
    var openProfiles = new Snapshot(new MainState(101, null, true), new()
    {
        new(new Account { Id = "other" }, 1, 202, null, remote),
        new(new Account { Id = "closed" }, 2, null, null, ""),
    });
    Check(!focus.Entered(null, 101, 0) && !focus.Entered(openProfiles, 999, 100)
        && focus.Entered(openProfiles, 101, 200) && !focus.Entered(openProfiles, 101, 1200),
        "only entering a recognized ChatGPT process signals a profile change");
    Check(focus.Entered(openProfiles, 202, 1300) && !focus.Entered(openProfiles, 101, 1400)
        && focus.Entered(openProfiles, 101, 2200) && !focus.Entered(openProfiles, 0, 2300)
        && focus.Entered(openProfiles, 101, 3100), "switches work in both directions and rapid focus changes are coalesced");
    var onSwitch = new LiveSyncMonitor();
    Check(onSwitch.Due(roots, 1) && !onSwitch.Due(roots, 200, activated: true), "focus alone does not force idle database writes");
    onSwitch.Retry(250);
    Check(onSwitch.Due(roots, 500, activated: true) && !onSwitch.Due(roots, 510, activated: true),
        "switching profiles immediately retries deferred work even before the next timer tick");
    Check(monitor.Due(roots, 1) && !monitor.Due(roots, 4001), "the monitor skips idle profiles");
    Chat(local, "common", chat, 500);
    Sqlite.Execute(Database(local), "UPDATE threads SET name='Initial', thread_source='user'");
    Check(onSwitch.Due(roots, 1000, activated: true), "activation detects newly committed messages before the normal poll");
    Check(!monitor.Due(roots, 5000) && monitor.Due(roots, 8001), "the monitor coalesces changes and sees a committed conversation");
    string liveCatalog = Path.Combine(remote, "sqlite", "codex.db");
    Directory.CreateDirectory(Path.GetDirectoryName(liveCatalog)!);
    File.Copy(sidebar, liveCatalog);
    Sqlite.Execute(liveCatalog, "ALTER TABLE local_thread_catalog ADD COLUMN pending_observed_title INTEGER NOT NULL DEFAULT 0;");
    object?[] LiveEntry() => Sqlite.ReadOnly(liveCatalog,
        "SELECT source_updated_at, source_recency_at, pending_observed_title, project_id FROM local_thread_catalog WHERE host_id='here' AND thread_id='common'").Single();
    using (LockFile(LockPath(local, "common")))
    {
        Check(LiveSync().Deferred > 0 && !Ids(remote).Contains("common"), "an unfinished turn in a live source stays private until complete");
        File.AppendAllText(ChatPath(local, "common"), Event("task_complete", "") + Event("item_completed", new string('x', 175000)));
        using (LockFile(LockPath(remote, "common")))
            Check(LiveSync().Deferred > 0 && !Ids(remote).Contains("common"), "a target writer lock prevents inserting a chat");
        var firstLive = LiveSync();
        Check(firstLive.Copied == 1 && Ids(remote).Contains("common") && SidebarIds(liveCatalog).Contains("common")
            && Text(ChatPath(local, "common")) == Text(ChatPath(remote, "common")), "a locked source can publish a reply followed by a large tool result to an open profile and sidebar");
    }
    Check(Sqlite.ReadOnly(Database(remote), "PRAGMA integrity_check").Single()[0] as string == "ok" &&
        Directory.GetFiles(Path.Combine(liveRoot.SharingFolder, "backups", "other"), "state_5-*.sqlite")
            .All(f => (string?)Sqlite.ReadOnly(f, "PRAGMA integrity_check").Single()[0] == "ok"), "WAL database and its online backups are consistent");
    string initial = Text(ChatPath(remote, "common"));
    var releaseMonitor = new LiveSyncMonitor();
    using var releaseSignal = new AutoResetEvent(false);
    using var releaseWatch = new WriterReleaseWatch(() => releaseSignal.Set());
    using (LockFile(LockPath(remote, "common")))
    {
        File.AppendAllText(ChatPath(local, "common"), Event("user_message", "new") + Event("task_complete", ""));
        Sqlite.Execute(Database(local), "UPDATE threads SET name='Live name',is_pinned=0");
        Chat(local, "other-chat", longer, 1000, first: "different");
        var blockedSync = LiveSync();
        Check(blockedSync.Deferred > 0 && Text(ChatPath(remote, "common")) == initial && ReadName(remote) == "Initial" &&
            Ids(remote).Contains("other-chat"), "a busy target blocks only its own conversation while other chats sync");
        releaseMonitor.Due(roots, 1);
        releaseMonitor.Retry(2, blockedSync.BusyLocks);
        releaseWatch.Update(blockedSync.BusyLocks.Keys);
        Check(blockedSync.BusyLocks.ContainsKey(LockPath(remote, "common")) &&
            blockedSync.WaitingForHistory.SetEquals([("other", "common")]) && !releaseMonitor.Due(roots, 2501),
            "watch only the blocked recipient without repeatedly starting a full sync");
        using (LockFile(LockPath(remote, "unrelated"))) { }
        File.Delete(LockPath(remote, "unrelated"));
        Check(!releaseSignal.WaitOne(150), "an unrelated unload does not wake the sync queue");
    }
    Check(releaseSignal.WaitOne(3000) && File.Exists(LockPath(remote, "common")) && releaseMonitor.Due(roots, 2502) &&
        releaseMonitor.ReleasedDestination == "other" && !releaseMonitor.Due(roots, 2503),
        "unlocking a retained empty file wakes sync before the next scan and prioritizes the released recipient once");
    File.Delete(LockPath(remote, "common"));
    releaseWatch.Update(new[] { LockPath(remote, "common") });
    Check(releaseSignal.WaitOne(3000), "catch a release between the failed write and watcher setup");
    using (LockFile(LockPath(remote, "common")))
    {
        releaseWatch.Update(new[] { LockPath(remote, "common") });
        File.Move(LockPath(remote, "common"), LockPath(remote, "renamed"));
        Check(releaseSignal.WaitOne(3000), "renaming a watched file also wakes the sync queue");
    }
    using (LockFile(LockPath(remote, "common")))
    {
        releaseWatch.Update(new[] { LockPath(remote, "common") });
        Check(!releaseSignal.WaitOne(620), "a retained exclusive writer cannot cause repeated wake-ups");
        releaseWatch.Update(Array.Empty<string>());
    }
    Check(!releaseSignal.WaitOne(620), "stopping sharing cancels the fast release check");
    using (LockFile(LockPath(remote, "common")))
        Check(LiveSync().Deferred > 0 && Text(ChatPath(remote, "common")) == initial,
            "a writer that reopened the thread before the retry is still protected");
    Check(LiveSync().Updated == 1 && ReadName(remote) == "Live name" && (long?)Get(remote, "common")![5] == 0 &&
        Text(ChatPath(local, "common")) == Text(ChatPath(remote, "common")), "release of a lock enables an automatic retry including messages, names and pins");
    var clean = LiveSync();
    Check(clean.Copied + clean.Updated + clean.Renamed + clean.ArchiveChanges + clean.Deleted == 0, "live replication does not generate an update loop");
    long revision = Revision(liveCatalog);
    Sqlite.Execute(liveCatalog, "UPDATE local_thread_catalog SET pending_observed_title=0 WHERE thread_id='common'");
    File.AppendAllText(ChatPath(local, "common"), Event("agent_message", "last line") + Event("task_complete", ""));
    Check(LiveSync().SidebarUpdated == 1 && Revision(liveCatalog) == revision + 1 && LiveEntry()[2] is 1L,
        "a completed turn in the same second is visible to the next native catalog scan");
    Sqlite.Execute(liveCatalog, "UPDATE local_thread_catalog SET pending_observed_title=0 WHERE thread_id='common'");
    Check(LiveSync().SidebarUpdated == 0 && Revision(liveCatalog) == revision + 1 && LiveEntry()[2] is 0L,
        "the manager does not resubmit a title confirmed by the native catalog");
    File.AppendAllText(ChatPath(local, "common"), Event("user_message", "later") + Event("task_complete", ""));
    Sqlite.Execute(Database(local), "UPDATE threads SET updated_at=42, updated_at_ms=42777, recency_at=37 WHERE id='common'");
    Check(LiveSync().Updated == 1 && LiveEntry() is [42d, 37d, ..] && Revision(liveCatalog) == revision + 2,
        "an appended reply updates native ordering and activity independently in seconds");
    Sqlite.Execute(liveCatalog, "UPDATE local_thread_catalog SET project_id='old' WHERE thread_id='common'");
    Check(LiveSync().SidebarUpdated == 1 && LiveEntry()[3] == null && Revision(liveCatalog) == revision + 3,
        "the sidebar follows the receiving profile's project assignment");
    Sqlite.Execute(liveCatalog, "UPDATE local_thread_catalog SET source_updated_at=99, source_recency_at=97 WHERE thread_id='common'");
    Check(LiveSync().SidebarUpdated == 0 && LiveEntry() is [99d, 97d, ..] && Revision(liveCatalog) == revision + 3,
        "the manager keeps newer native activity and does not create an update loop");
    using (LockFile(IndexFile(remote) + ".lock"))
    {
        SetLabel(local, "Next label", 2099);
        Check(LiveSync().Deferred > 0 && CodexProjects.ReadTitles(IndexFile(remote))["common"].Name == "Live name",
            "the manager respects the app's separate name index lock");
    }
    LiveSync();
    Check(CodexProjects.ReadTitles(IndexFile(remote))["common"].Name == "Next label" &&
        (string?)Sqlite.ReadOnly(liveCatalog, "SELECT display_title FROM local_thread_catalog WHERE host_id='here' AND thread_id='common'").Single()[0] == "Next label",
        "the live name reaches both the index and the sidebar");
    ArchiveLocal(local, "common", true);
    using (LockFile(LockPath(remote, "common")))
        Check(LiveSync().Deferred > 0 && (long?)Get(remote, "common")![6] == 0, "a live archive cannot move a busy rollout");
    Check(LiveSync().ArchiveChanges == 1 && !SidebarIds(liveCatalog).Contains("common"), "a deferred archive hides an idle chat in a running profile");
    ArchiveLocal(remote, "common", false);
    Check(LiveSync().ArchiveChanges == 1 && (long?)Get(local, "common")![6] == 0, "a live unarchive reaches the original profile");
    File.Delete(ChatPath(local, "common"));
    Check(LiveSync().Deleted == 0 && !File.Exists(ChatPath(local, "common")) && Ids(remote).Contains("common"),
        "a disappearing file is not resurrected while a live deletion is in progress");
    Sqlite.Execute(Database(local), "DELETE FROM threads WHERE id='common'");
    Check(LiveSync().Deleted == 0 && Ids(remote).Contains("common"), "one missing live observation never deletes a replica");
    static void AdvanceConfirmation(Layout l)
    {
        string journal = Path.Combine(l.SharingFolder, "changes.json");
        var state = System.Text.Json.Nodes.JsonNode.Parse(Text(journal))!;
        state["Profiles"]!["main"]!["MissingSince"]!["common"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - 6000;
        File.WriteAllText(journal, state.ToJsonString());
    }
    AdvanceConfirmation(liveRoot);
    Put(local, R("common"), "still here");
    Check(LiveSync().Deleted == 0 && Ids(remote).Contains("common"), "a live profile with a missing row but a retained file is not a deletion");
    File.Delete(Path.Combine(local, R("common")));
    using (LockFile(LockPath(remote, "common")))
        Check(LiveSync().Deleted == 0 && Ids(remote).Contains("common"), "a confirmed live deletion waits for the replica's writer");
    Check(LiveSync().Deleted == 1 && !Ids(remote).Contains("common") && !SidebarIds(liveCatalog).Contains("common"),
        "a confirmed live deletion removes the idle replica exactly once");
    Check(ChatSync.Run(liveRoot, running, options: liveOptions with { Deletions = false }).Restored == 1 &&
        Ids(remote).Contains("common") && !Ids(local).Contains("common"), "a live undo restores the replica and leaves the original alone");
    File.Delete(LockPath(remote, ".coordination"));
    Chat(local, "unsupported", chat, 5, first: "other");
    Check(LiveSync().Deferred > 0 && !Ids(remote).Contains("unsupported"), "incompatible live profiles stay read-only");
    monitor.Retry(9000);
    Check(monitor.Due(roots, 12001) && !monitor.Due(roots, 16001), "the monitor settles after a change");
    monitor.Retry(17000);
    Check(!monitor.Due(roots, 20001) && monitor.Due(roots, 25001), "deferred work retries without further file changes");
    Sqlite.Execute(liveCatalog, "UPDATE local_thread_catalog_metadata SET catalog_revision=catalog_revision+1");
    Check(monitor.Due(roots, 29001) && !monitor.Due(roots, 33001), "a native reindex is detected even if all chat files are unchanged");
    Sqlite.Execute(Database(local), "UPDATE threads SET recency_at=12 WHERE id='other-chat'");
    Check(monitor.Due(roots, 37001), "a change to recency alone can refresh the sidebar");

    Console.WriteLine("Paginated history, continuation files and project order");
    var repairLayout = new Layout { Home = Path.Combine(root5, "index-repair") };
    string primary = Path.Combine(repairLayout.Home, "main"), replica = Path.Combine(repairLayout.Home, "replica");
    var pair = new[] { new ChatSync.Window("main", "main", primary, false), new ChatSync.Window("replica", "replica", replica, false) };
    string tid = Guid.NewGuid().ToString(), suffix = Guid.NewGuid().ToString();
    string rollout = R(tid), continuation = R(tid + "_" + suffix);
    string header = JsonSerializer.Serialize(new { type = "session_meta", payload = new { id = tid } }) + "\n";
    string ancestor = header + Event("task_started", "") + Event("task_complete", "");
    string abandoned = Event("task_started", "") + "{\"type\":\"event_msg\",\"payload\":{\"type\":\"task_complete\",\"error\":{\"code\":\"failed\"}}}\n";
    string segment = JsonSerializer.Serialize(new { type = "session_meta", payload = new { id = tid, history_base = new
        { thread_id = tid, end_byte_offset = Encoding.UTF8.GetByteCount(ancestor), end_ordinal_exclusive = 3 } } }) + "\n"
        + Event("task_started", "") + Event("task_complete", "");
    static string HistoryFile(string home) => Path.Combine(home, "thread_history_1.sqlite");
    static string SettingsFile(string home) => Path.Combine(home, ".codex-global-state.sqlite");
    foreach (var w in pair)
    {
        Directory.CreateDirectory(w.Home);
        Db(w.Home);
        Sqlite.Execute(Database(w.Home), "ALTER TABLE threads ADD COLUMN history_mode TEXT DEFAULT 'paginated';" +
            "ALTER TABLE threads ADD COLUMN recency_at_ms INTEGER DEFAULT 1000;");
        Put(w.Home, Path.Combine("thread-writer-locks", ".coordination.lock"), "");
        Put(w.Home, rollout, ancestor + abandoned);
        Sqlite.Execute(HistoryFile(w.Home), "CREATE TABLE thread_history_projection_state(thread_id TEXT PRIMARY KEY,next_rollout_byte_offset INTEGER,next_rollout_ordinal INTEGER);" +
            "CREATE TABLE thread_turns(thread_id TEXT,turn_id TEXT,PRIMARY KEY(thread_id,turn_id));" +
            "CREATE TABLE thread_items(thread_id TEXT,item_id TEXT,PRIMARY KEY(thread_id,item_id));" +
            "CREATE TABLE thread_realtime_items(thread_id TEXT,item_id TEXT,PRIMARY KEY(thread_id,item_id));");
        string prefix = w == pair[0] ? "a" : "b";
        Project(w.Home, prefix + "1", @"C:\foo");
        Project(w.Home, prefix + "2", @"C:\bar");
        Sqlite.Execute(Database(w.Home), $"UPDATE projects SET position=0 WHERE id='{prefix}{(prefix == "a" ? 1 : 2)}'");
        Sqlite.Execute(SettingsFile(w.Home), "CREATE TABLE settings(scope TEXT,key TEXT,value TEXT);" +
            $"INSERT INTO settings VALUES('electron-owner-atoms:{prefix}','unified-sidebar-project-order-v1'," +
            $"'[\"codex:project:{prefix}2\",\"chatgpt:project:{prefix}\",\"codex:project:{prefix}1\"]');");
    }
    Put(primary, continuation, segment);
    Row(primary, tid, continuation, 1000);
    Row(replica, tid, rollout, 8000);
    Sqlite.Execute(Database(primary), "UPDATE threads SET recency_at_ms=4000");
    foreach (var (id, body) in new[] { (tid, ancestor + abandoned), (suffix, segment) })
        Sqlite.Execute(HistoryFile(primary), $"INSERT INTO thread_history_projection_state VALUES('{id}',{Encoding.UTF8.GetByteCount(body)},5);" +
            $"INSERT INTO thread_turns VALUES('{id}','turn'); INSERT INTO thread_items VALUES('{id}','text');");
    ChatSync.Report Repair() => ChatSync.Run(repairLayout, pair, options: liveOptions);
    using (LockFile(LockPath(replica, tid)))
        Check(Repair().Deferred > 0 && !File.Exists(Path.Combine(replica, continuation)), "a loaded conversation keeps its writer lock");
    var healed = Repair();
    Check(healed.Histories == 2 && Text(Path.Combine(replica, continuation)) == segment &&
        Text(Path.Combine(replica, rollout)) == ancestor + abandoned && ((string)Get(replica, tid)![0]!).EndsWith(continuation),
        "repairs both paginated indexes and switches to the verified segment without rewriting the ancestor");
    Check(Repair().Histories == 0, "a repaired history stays stable");
    Sqlite.Execute(HistoryFile(replica), $"DELETE FROM thread_items WHERE thread_id='{suffix}'");
    Check(Repair().Histories == 1 && Sqlite.ReadOnly(HistoryFile(replica), "SELECT * FROM thread_items").Count == 2,
        "an index losing an item is repaired even when file size and cursor are unchanged");
    foreach (var path in new[] { primary, replica })
        Sqlite.Execute(HistoryFile(path), "ALTER TABLE thread_turns ADD COLUMN status TEXT DEFAULT 'completed'");
    Sqlite.Execute(HistoryFile(replica), $"UPDATE thread_turns SET status='inProgress' WHERE thread_id='{suffix}'");
    Check(Repair().Histories == 1 && (string?)Sqlite.ReadOnly(HistoryFile(replica),
        $"SELECT status FROM thread_turns WHERE thread_id='{suffix}'")[0][0] == "completed" && Repair().Histories == 0,
        "an unchanged cursor cannot hide a completed turn and the repair settles");
    string extra = Path.Combine(repairLayout.Home, "active");
    Directory.CreateDirectory(extra);
    Db(extra);
    Sqlite.Execute(Database(extra), "ALTER TABLE threads ADD COLUMN history_mode TEXT DEFAULT 'paginated';");
    Put(extra, Path.Combine("thread-writer-locks", ".coordination.lock"), "");
    Put(extra, rollout, ancestor + abandoned);
    Put(extra, continuation, segment + Event("task_started", ""));
    Row(extra, tid, continuation, 10000);
    File.Copy(HistoryFile(primary), HistoryFile(extra));
    Sqlite.Execute(HistoryFile(extra), $"UPDATE thread_history_projection_state SET next_rollout_byte_offset=next_rollout_byte_offset+5 WHERE thread_id='{suffix}';");
    Sqlite.Execute(HistoryFile(replica), $"DELETE FROM thread_items WHERE thread_id='{suffix}'");
    using (LockFile(LockPath(extra, tid)))
    {
        var fallback = ChatSync.Run(repairLayout, [..pair,new("active","active",extra,false)], [pair[1].Id], options: liveOptions);
        Check(fallback.Histories == 1 && Text(Path.Combine(replica, continuation)) == segment,
            "a longer unfinished rollout does not block the last confirmed index from an idle profile");
    }
    string FirstProject(string home) => (string)Sqlite.ReadOnly(Database(home), "SELECT id FROM projects ORDER BY position")[0][0]!;
    Check(FirstProject(replica) == "b1" && (string?)Sqlite.ReadOnly(SettingsFile(replica), "SELECT value FROM settings")[0][0]
        == "[\"codex:project:b1\",\"chatgpt:project:b\",\"codex:project:b2\"]", "project order maps local IDs and preserves cloud entries");
    Sqlite.Execute(Database(replica), "UPDATE projects SET position=1-position");
    Check(Repair().Layouts > 0 && FirstProject(primary) == "a2" && Repair().Layouts == 0, "a reorder from a secondary account propagates once");
    Sqlite.Execute(Database(replica), $"UPDATE threads SET rollout_path={Sqlite.Quote(@"\\?\" + Path.Combine(replica, rollout))}");
    File.AppendAllText(Path.Combine(replica, rollout), Event("task_started", "") + Event("task_complete", ""));
    Check(Repair().Deferred > 0 && ((string)Get(replica, tid)![0]!).EndsWith(rollout),
        "a successful independent branch is never replaced by a continuation");

    Console.WriteLine("Resuming after an interrupted retry and a missing end event");
    {
        var suspendLayout = new Layout { Home = Path.Combine(root5, "suspended") };
        string sender = Path.Combine(suspendLayout.Home, "sender"), recipientHome = Path.Combine(suspendLayout.Home, "receiver");
        static string Lifecycle(string type, string turn) =>
            JsonSerializer.Serialize(new { type = "event_msg", payload = new { type, turn_id = turn, reason = "interrupted" } }) + "\n";
        string retryBase = ancestor + Lifecycle("task_started", "cancelled") + Response("user", "compare logs") +
            Lifecycle("turn_aborted", "cancelled");
        string head = segment[..(segment.IndexOf('\n') + 1)];
        string retry = head + Lifecycle("task_started", "retry") + Response("user", "compare logs") +
            Lifecycle("task_complete", "retry");
        string gap = retry + Lifecycle("task_started", "stale") + Response("user", "next step");
        string resumedBody = gap + Lifecycle("task_started", "recovered") + Response("assistant", "finished") +
            Lifecycle("task_complete", "recovered");
        static int BytesOf(string value) => Encoding.UTF8.GetByteCount(value);
        foreach (string home in new[] { sender, recipientHome })
        {
            Directory.CreateDirectory(home);
            Db(home);
            Sqlite.Execute(Database(home), "ALTER TABLE threads ADD COLUMN history_mode TEXT DEFAULT 'paginated';");
            Put(home, Path.Combine("thread-writer-locks", ".coordination.lock"), "");
            Put(home, rollout, retryBase);
            Row(home, tid, home == sender ? continuation : rollout, 1000);
            Sqlite.Execute(HistoryFile(home),
                "CREATE TABLE thread_history_projection_state(thread_id TEXT PRIMARY KEY,next_rollout_byte_offset INTEGER,next_rollout_ordinal INTEGER);" +
                "CREATE TABLE thread_turns(thread_id TEXT,turn_id TEXT,status TEXT,rollout_ordinal INTEGER,rollout_byte_offset INTEGER," +
                "rollout_end_ordinal INTEGER,rollout_end_byte_offset INTEGER,PRIMARY KEY(thread_id,turn_id));" +
                "CREATE TABLE thread_items(thread_id TEXT,item_id TEXT,PRIMARY KEY(thread_id,item_id));" +
                "CREATE TABLE thread_realtime_items(thread_id TEXT,item_id TEXT,PRIMARY KEY(thread_id,item_id));");
        }
        Put(sender, continuation, resumedBody);
        string busyHome = Path.Combine(suspendLayout.Home, "busy");
        Directory.CreateDirectory(busyHome);
        Db(busyHome);
        Sqlite.Execute(Database(busyHome), "ALTER TABLE threads ADD COLUMN history_mode TEXT DEFAULT 'paginated';");
        Put(busyHome, Path.Combine("thread-writer-locks", ".coordination.lock"), "");
        Put(busyHome, rollout, retryBase);
        Row(busyHome, tid, rollout, 1000);
        File.Copy(HistoryFile(recipientHome), HistoryFile(busyHome));
        ChatSync.Report RecoverRetry(bool withBusyMain = false)
        {
            var profiles = new List<ChatSync.Window>();
            if (withBusyMain) profiles.Add(new("main", "busy", busyHome, false));
            profiles.Add(new("sender", "sender", sender, false));
            profiles.Add(new("other", "receiver", recipientHome, false));
            return ChatSync.Run(suspendLayout, profiles, options: liveOptions);
        }
        bool WaitingForProof() => RecoverRetry().Deferred > 0 && !File.Exists(Path.Combine(recipientHome, continuation)) &&
            ((string)Get(recipientHome, tid)![0]!).EndsWith(rollout);
        Check(WaitingForProof(), "a second start without an index is insufficient to replace a chat");
        Sqlite.Execute(HistoryFile(sender),
            $"INSERT INTO thread_history_projection_state VALUES('{suffix}',{BytesOf(resumedBody)},13);" +
            $"INSERT INTO thread_turns VALUES('{suffix}','retry','completed',4,{BytesOf(head)},6,{BytesOf(retry)})," +
            $"('{suffix}','stale','inProgress',7,{BytesOf(retry) + 1},NULL,NULL)," +
            $"('{suffix}','recovered','completed',9,{BytesOf(gap)},11,{BytesOf(resumedBody)});" +
            $"INSERT INTO thread_items VALUES('{suffix}','finished');");
        Check(WaitingForProof(), "a projection past the last line blocks reconnection");
        Sqlite.Execute(HistoryFile(sender), "UPDATE thread_history_projection_state SET next_rollout_ordinal=12");
        Check(WaitingForProof(), "wrong byte offset for the interrupted turn is rejected");
        Sqlite.Execute(HistoryFile(sender), "UPDATE thread_turns SET rollout_byte_offset=rollout_byte_offset-1 WHERE turn_id='stale'");
        Put(sender, continuation, resumedBody + Lifecycle("task_started", "still-active"));
        Check(WaitingForProof(), "the newest task must have ended before switching files");
        Put(sender, continuation, resumedBody);
        foreach (string home in new[] { sender, recipientHome })
            Put(home, rollout, retryBase.Replace(Lifecycle("turn_aborted", "cancelled"), Lifecycle("turn_aborted", "different")));
        Check(WaitingForProof(), "an abort must match the preceding turn ID");
        foreach (string home in new[] { sender, recipientHome }) Put(home, rollout, retryBase);
        using (LockFile(LockPath(recipientHome, tid)))
            Check(WaitingForProof(), "the receiver's writer lock also protects an interrupted retry");
        using (LockFile(LockPath(sender, tid)))
        using (LockFile(LockPath(busyHome, tid)))
        using (new FileStream(Path.Combine(busyHome, rollout), FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete))
        {
            Check(RecoverRetry(withBusyMain: true).Histories == 1 && Text(Path.Combine(recipientHome, continuation)) == resumedBody &&
                ((string)Get(recipientHome, tid)![0]!).EndsWith(continuation) && Text(Path.Combine(recipientHome, rollout)) == retryBase &&
                Sqlite.ReadOnly(HistoryFile(recipientHome), "SELECT * FROM thread_turns WHERE status='inProgress'").Count == 1,
                "the verified retry and later replies arrive without modifying the original or inventing a completion");
            Check(!File.Exists(Path.Combine(busyHome, continuation)), "a busy main profile does not block the other receivers");
            using var heldParent = new FileStream(Path.Combine(sender, rollout), FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
            Sqlite.Execute(HistoryFile(recipientHome), $"DELETE FROM thread_items WHERE thread_id='{suffix}'");
            var stillBusy = RecoverRetry(withBusyMain: true);
            Check(stillBusy.Deferred > 0 && stillBusy.Histories == 1 &&
                !stillBusy.Notes.Any(n => n.Contains("Couldn't verify a local continuation")) &&
                !File.Exists(Path.Combine(busyHome, continuation)),
                "waiting for a locked receiver skips ancestor verification while already switched replicas still repair");
        }
        Check(RecoverRetry(withBusyMain: true).Histories == 1 && Text(Path.Combine(busyHome, continuation)) == resumedBody,
            "a newly available receiver catches up after releasing the old file");
        Check(RecoverRetry().Histories == 0, "recovery after suspension is idempotent");
    }

    Console.WriteLine("Committed messages during a live paginated turn");
    foreach (var w in pair)
        Sqlite.Execute(HistoryFile(w.Home),
            "ALTER TABLE thread_items ADD COLUMN rollout_ordinal INTEGER; ALTER TABLE thread_items ADD COLUMN item_type TEXT;" +
            "ALTER TABLE thread_items ADD COLUMN turn_id TEXT; ALTER TABLE thread_turns ADD COLUMN rollout_ordinal INTEGER;");
    string streaming = Guid.NewGuid().ToString();
    string activePath = R(streaming);
    string firstPart = JsonSerializer.Serialize(new { type = "session_meta", payload = new { id = streaming } }) + "\n"
        + Event("task_started", "") + Event("user_message", "new work");
    int firstBytes = Encoding.UTF8.GetByteCount(firstPart);
    Put(primary, activePath, firstPart + "{\"pending\":");
    Row(primary, streaming, activePath, 9000);
    Sqlite.Execute(HistoryFile(primary), $"INSERT INTO thread_history_projection_state VALUES('{streaming}',{firstBytes},3);" +
        $"INSERT INTO thread_turns VALUES('{streaming}','running','inProgress',1);" +
        $"INSERT INTO thread_items VALUES('{streaming}','ask',2,'userMessage','running');");
    string received = Path.Combine(replica, activePath);
    using (LockFile(LockPath(primary, streaming)))
    {
        using (LockFile(LockPath(replica, streaming)))
            Check(Repair().Deferred > 0 && !File.Exists(received), "an active source cannot write into an occupied recipient");
        var checkpointReport = Repair();
        Check(File.Exists(received) && Text(received) == firstPart && checkpointReport.Histories > 0 &&
            Sqlite.ReadOnly(HistoryFile(replica), $"SELECT item_id FROM thread_items WHERE thread_id='{streaming}'").Count == 1,
            "a live user message and its index are published without the unindexed partial line");
        string activeSource = Path.Combine(primary,activePath);
        File.AppendAllText(activeSource, "true}\n" + Event("agent_message", "still working"));
        long bytesNow = new FileInfo(activeSource).Length;
        Sqlite.Execute(HistoryFile(primary), $"UPDATE thread_history_projection_state SET next_rollout_byte_offset={bytesNow-1},next_rollout_ordinal=5 WHERE thread_id='{streaming}';" +
            $"INSERT INTO thread_items VALUES('{streaming}','progress',4,'agentMessage','running');");
        Repair();
        Check(Text(received) == firstPart, "a cursor inside a record is rejected");
        Sqlite.Execute(HistoryFile(primary), $"UPDATE thread_history_projection_state SET next_rollout_byte_offset={bytesNow} WHERE thread_id='{streaming}';");
        bool advancedDuringSync = false;
        var moving = ChatSync.Run(repairLayout, pair, [pair[1].Id], progress: phase =>
        {
            if (advancedDuringSync || !phase.StartsWith("Giving ")) return;
            advancedDuringSync = true;
            File.AppendAllText(activeSource, Event("token_count", ""));
            bytesNow = new FileInfo(activeSource).Length;
            Sqlite.Execute(HistoryFile(primary), $"UPDATE thread_history_projection_state SET next_rollout_byte_offset={bytesNow},next_rollout_ordinal=6 WHERE thread_id='{streaming}';");
        }, options: liveOptions);
        Check(advancedDuringSync && moving.Histories > 0 && Text(received) == Text(activeSource),
            "an advancing source between observation and backup publishes the newer committed message and index together");
        Check(Text(received) == Text(activeSource) && Repair().Histories == 0, "an additional indexed assistant message arrives before completion without a loop");
        File.AppendAllText(activeSource, Event("token_count", ""));
        Sqlite.Execute(HistoryFile(primary), $"UPDATE thread_history_projection_state SET next_rollout_byte_offset={new FileInfo(activeSource).Length},next_rollout_ordinal=7 WHERE thread_id='{streaming}';");
        Repair();
        Check(new FileInfo(received).Length == bytesNow, "token events alone do not trigger intermediate publication");
        File.AppendAllText(activeSource, Event("task_complete", ""));
        Sqlite.Execute(HistoryFile(primary), $"UPDATE thread_history_projection_state SET next_rollout_byte_offset={new FileInfo(activeSource).Length},next_rollout_ordinal=8 WHERE thread_id='{streaming}';" +
            $"UPDATE thread_turns SET status='completed' WHERE thread_id='{streaming}';");
        Repair();
        Check(Text(received) == Text(activeSource) && (string?)Sqlite.ReadOnly(HistoryFile(replica),
            $"SELECT status FROM thread_turns WHERE thread_id='{streaming}'")[0][0] == "completed", "the final answer replaces the in-progress status");
    }

    Console.WriteLine("Compressed parents, independent index guards and late command results");
    {
        var rescueLayout = new Layout { Home = Path.Combine(root5, "tail-repair") };
        var tailPeers = new[] { "main", "receiver" }.Select(id =>
            new ChatSync.Window(id, id, Path.Combine(rescueLayout.Home, id), false)).ToArray();
        string senderHome = tailPeers[0].Home, receiverHome = tailPeers[1].Home;
        foreach (var w in tailPeers)
        {
            Directory.CreateDirectory(w.Home);
            Db(w.Home);
            Sqlite.Execute(Database(w.Home), "ALTER TABLE threads ADD COLUMN history_mode TEXT DEFAULT 'paginated';");
            Put(w.Home, Path.Combine("thread-writer-locks", ".coordination.lock"), "");
            Sqlite.Execute(HistoryFile(w.Home),
                "CREATE TABLE thread_history_projection_state(thread_id TEXT PRIMARY KEY,next_rollout_byte_offset INTEGER,next_rollout_ordinal INTEGER);" +
                "CREATE TABLE thread_turns(thread_id TEXT,turn_id TEXT,status TEXT,rollout_ordinal INTEGER,rollout_end_byte_offset INTEGER,rollout_end_ordinal INTEGER,PRIMARY KEY(thread_id,turn_id));" +
                "CREATE TABLE thread_items(thread_id TEXT,item_id TEXT,turn_id TEXT,item_type TEXT,rollout_ordinal INTEGER,PRIMARY KEY(thread_id,item_id));" +
                "CREATE TABLE thread_realtime_items(thread_id TEXT,item_id TEXT,PRIMARY KEY(thread_id,item_id));");
            PutCompressed(w.Home, rollout, ancestor + abandoned);
            Row(w.Home, tid, w == tailPeers[0] ? continuation : rollout, w == tailPeers[0] ? 9000 : 1000);
        }
        ChatSync.Report Rescue() => ChatSync.Run(rescueLayout, tailPeers, options: liveOptions);
        PutCompressed(senderHome, continuation, segment);
        Check(Rescue().Updated == 1 && Content(Path.Combine(receiverHome, continuation + ".zst")) == segment,
            "an older profile can reconnect to a compressed segment after validating the compressed ancestor");
        File.Delete(Path.Combine(senderHome, continuation + ".zst"));
        string advanced = segment + Event("task_started", "") + Event("task_complete", "");
        Put(senderHome, continuation, advanced);
        Check(Rescue().Updated == 1 && Text(Path.Combine(receiverHome, continuation)) == advanced,
            "a compressed parent and a compressed replica do not hide an extended segment");
        Put(receiverHome, rollout, ancestor + abandoned);
        advanced += Event("task_started", "") + Event("task_complete", "");
        Put(senderHome, continuation, advanced);
        Check(Rescue().Updated == 1 && Text(Path.Combine(receiverHome, continuation)) == advanced,
            "already connected segments keep updating while both parent encodings exist");

        string Send(string id, string type, string turn) => JsonSerializer.Serialize(new
        {
            type = "event_msg", payload = new { type, thread_id = id, turn_id = turn, item = new { type = "CommandExecution" } }
        }) + "\n";
        static int Bytes(string text) => Encoding.UTF8.GetByteCount(text);
        string Failed(string id) => JsonSerializer.Serialize(new { type = "session_meta", payload = new { id } }) + "\n" +
            Send(id, "task_started", "old") + JsonSerializer.Serialize(new { type = "event_msg",
                payload = new { type = "task_complete", turn_id = "old", error = new { code = "failed" } } }) + "\n";
        string Completed(string id) => Failed(id) + Send(id, "task_started", "new") + Response("assistant", "recovered") +
            Send(id, "task_complete", "new");
        void Diverge(string id, string tail, bool interrupted = false)
        {
            foreach (var w in tailPeers)
            {
                bool latest = w == tailPeers[0];
                string file = latest ? Completed(id) : Failed(id) + tail;
                int lines = file.Count(c => c == '\n');
                Put(w.Home, R(id), file);
                Row(w.Home, id, R(id), latest ? 9000 : 1000);
                Sqlite.Execute(HistoryFile(w.Home),
                    $"INSERT INTO thread_history_projection_state VALUES('{id}',{Bytes(file)},{lines});" +
                    (latest || !interrupted ? $"INSERT INTO thread_turns VALUES('{id}','old','failed',1,{Bytes(Failed(id))},2);" : "") +
                    (latest ? $"INSERT INTO thread_turns VALUES('{id}','new','completed',3,{Bytes(file)},5);" +
                        $"INSERT INTO thread_items VALUES('{id}','answer','new','agentMessage',4);"
                        : interrupted ? $"INSERT INTO thread_turns VALUES('{id}','stop','interrupted',3,{Bytes(file)},{lines - 1});" +
                        $"INSERT INTO thread_items VALUES('{id}','question','stop','userMessage',4);"
                        : $"INSERT INTO thread_items VALUES('{id}','late','old','commandExecution',3);"));
            }
        }
        string failedId = Guid.NewGuid().ToString();
        string result = Send(failedId, "item_completed", "old");
        Diverge(failedId, result);
        string failedPath = Path.Combine(receiverHome, R(failedId));
        using (LockFile(LockPath(receiverHome, failedId)))
            Check(Rescue().Deferred > 0 && Text(failedPath) == Failed(failedId) + result, "late command repair respects a live writer");
        Sqlite.Execute(HistoryFile(receiverHome), "CREATE TRIGGER reject_tail BEFORE DELETE ON thread_items BEGIN SELECT RAISE(ABORT,'busy'); END;");
        Check(Rescue().Updated == 0 && Text(failedPath) == Failed(failedId) + result &&
            Sqlite.ReadOnly(HistoryFile(receiverHome), "SELECT * FROM thread_items WHERE item_id='late'").Count == 1,
            "a failed index transaction restores the exact former rollout");
        Sqlite.Execute(HistoryFile(receiverHome), "DROP TRIGGER reject_tail;");
        Check(Rescue().Updated == 1 && Text(failedPath) == Completed(failedId) &&
            Sqlite.ReadOnly(HistoryFile(receiverHome), "SELECT item_id FROM thread_items").Single()[0] as string == "answer",
            "late command receipts after failure give way to a verified continuation and its index");
        string independent = Guid.NewGuid().ToString(), wrong = Guid.NewGuid().ToString();
        Diverge(independent, Response("assistant", "different answer"));
        Diverge(wrong, Send(wrong, "item_completed", "unrelated"));
        Check(Rescue().Updated == 0 && Text(Path.Combine(receiverHome, R(independent))).Contains("different answer") &&
            Text(Path.Combine(receiverHome, R(wrong))).Contains("unrelated"), "different replies and unrelated commands stay separate");

        string stopped = Guid.NewGuid().ToString();
        string stoppedTail = Send(stopped, "task_started", "stop") + Response("user", "continue") + Send(stopped, "turn_aborted", "stop");
        Diverge(stopped, stoppedTail, interrupted: true);
        string pending = Path.Combine(ChatSync.StateFolder(rescueLayout), "approved", $"receiver-{stopped}.json");
        Directory.CreateDirectory(Path.GetDirectoryName(pending)!);
        static string Digest(string text) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(text)));
        void Approve(string localText) => File.WriteAllText(pending, JsonSerializer.Serialize(new
        {
            Turn = "stop", LocalHash = Digest(localText), IncomingHash = Digest(Completed(stopped)), IncomingBytes = Bytes(Completed(stopped))
        }));
        Check(Rescue().Updated == 0, "an unanswered interruption still needs an explicit resolution");
        Approve("wrong revision");
        Check(Rescue().Updated == 0, "a resolution for a different file cannot discard a message");
        Approve(Failed(stopped) + stoppedTail);
        Check(Rescue().Updated == 1 && !File.Exists(pending) && Text(Path.Combine(receiverHome, R(stopped))) == Completed(stopped),
            "an exact one-time decision selects the verified longer branch");

        foreach (var id in new[] { "safe", "changed" })
        {
            string key = Guid.NewGuid().ToString();
            foreach (var w in tailPeers)
            {
                string data = Completed(key);
                Put(w.Home, R(key), data);
                Row(w.Home, key, R(key), 1000);
                Sqlite.Execute(HistoryFile(w.Home), $"INSERT INTO thread_history_projection_state VALUES('{key}',{Bytes(data)},6);" +
                    $"INSERT INTO thread_turns VALUES('{key}','{(id == "changed" && w == tailPeers[1] ? "local" : "same")}','completed',3,{Bytes(data)},5);" +
                    (w == tailPeers[0] ? $"INSERT INTO thread_items VALUES('{key}','{id}','same','agentMessage',4);" : ""));
            }
        }
        var batchRepair = Rescue();
        Check(batchRepair.Histories == 1 && batchRepair.Deferred > 0 &&
            Sqlite.ReadOnly(HistoryFile(receiverHome), "SELECT item_id FROM thread_items WHERE item_id IN ('safe','changed')").Single()[0] as string == "safe",
            "a conflicting turn cannot block an unrelated repair from the same source");

        Console.WriteLine("Repeated prompts with independent completed replies");
        foreach (var w in tailPeers)
            Sqlite.Execute(HistoryFile(w.Home), "ALTER TABLE thread_items ADD COLUMN item_json TEXT;");
        string RetryCase(string scenario)
        {
            string id = Guid.NewGuid().ToString();
            foreach (var w in tailPeers)
            {
                bool donor = w == tailPeers[0];
                string shared = Failed(id);
                if (!donor && scenario == "other-prefix") shared = shared.Replace("failed", "edited");
                string branchId = donor ? "second" : "first";
                string prompt = !donor && scenario == "other-prompt" ? "unrelated" : "continue";
                string reply = donor ? "short" : new string('a', 2500);
                string body = shared + Send(id, "task_started", branchId) + Response("user", prompt) +
                    Response("assistant", reply) + Send(id, "task_complete", branchId);
                bool extra = donor && scenario != "tie";
                string full = extra ? body + Send(id, "task_started", "follow") + Response("assistant", "next") +
                    Send(id, "task_complete", "follow") : body;
                string content = Sqlite.Quote(JsonSerializer.Serialize(new { content = new[] { new { text = prompt } } }));
                Put(w.Home, R(id), full);
                Row(w.Home, id, R(id), donor ? 2000 : 9000);
                Sqlite.Execute(HistoryFile(w.Home),
                    $"INSERT INTO thread_history_projection_state VALUES('{id}',{Bytes(full)},{(extra ? 10 : 7)});" +
                    $"INSERT INTO thread_turns VALUES('{id}','common','failed',1,{Bytes(shared)},2)," +
                    $"('{id}','{branchId}','completed',3,{Bytes(body)},6);" +
                    $"INSERT INTO thread_items VALUES('{id}','{branchId}-q','{branchId}','userMessage',4,{content})," +
                    $"('{id}','{branchId}-a','{branchId}','agentMessage',5,'{{}}');" +
                    (extra ? $"INSERT INTO thread_turns VALUES('{id}','follow','completed',7,{Bytes(full)},9);" +
                        $"INSERT INTO thread_items VALUES('{id}','reply','follow','agentMessage',8,'{{}}');" : ""));
            }
            return id;
        }
        string retryId = RetryCase("longer");
        var protectedRetries = new[] { RetryCase("tie"), RetryCase("other-prompt"), RetryCase("other-prefix") };
        string oldFile = Path.Combine(receiverHome, R(retryId));
        string priorBody = Text(oldFile);
        using (LockFile(LockPath(receiverHome, retryId)))
        {
            Rescue();
            Check(Text(oldFile) == priorBody, "a completed retry never replaces an open recipient");
        }
        Sqlite.Execute(HistoryFile(receiverHome), $"CREATE TRIGGER reject_retry BEFORE DELETE ON thread_items " +
            $"WHEN OLD.thread_id='{retryId}' BEGIN SELECT RAISE(ABORT,'busy'); END;");
        Rescue();
        Check(Text(oldFile) == priorBody, "an index failure restores the original branch");
        Sqlite.Execute(HistoryFile(receiverHome), "DROP TRIGGER reject_retry;");
        Rescue();
        Check(Text(oldFile) == Text(Path.Combine(senderHome, R(retryId))) && Text(oldFile) != priorBody &&
            Sqlite.ReadOnly(HistoryFile(receiverHome), $"SELECT turn_id FROM thread_turns WHERE thread_id='{retryId}' ORDER BY rollout_ordinal")
                .Select(r => r[0]).SequenceEqual(new[] { "common", "second", "follow" }),
            "more finished turns win even when the file is smaller and its timestamp older");
        string branches = Path.Combine(rescueLayout.SharingFolder, "backups", "receiver", "branches");
        Check(Directory.Exists(branches) && Directory.GetFiles(branches, retryId + "-*.jsonl") is [string preserved] && Text(preserved) == priorBody,
            "the exact shorter history is recoverable");
        Rescue();
        Check(protectedRetries.All(id => Text(Path.Combine(receiverHome, R(id))).Contains(new string('a', 2500))) &&
            Text(oldFile) == Text(Path.Combine(senderHome, R(retryId))), "ties, unrelated prompts and changed prefixes remain separate without ping-pong");
    }

    Console.WriteLine("Native notification routing");
    var instant = new DateTimeOffset(2026, 12, 20, 12, 34, 56, TimeSpan.Zero);
    string noticeRoot = Path.Combine(root5, "notices");
    string logFolder = Directory.CreateDirectory(Path.Combine(noticeRoot, "2026", "12", "20")).FullName;
    string LogName(int pid, int thread) => Path.Combine(logFolder, $"codex-desktop-{Guid.NewGuid()}-{pid}-t{thread}-i1-123456-0.log");
    string validLog = LogName(42,0);
    const string record = "2026-12-20T12:34:56.000Z info [desktop-notifications] ";
    const string clickRecord = record + "notification click open notificationId=demo\n";
    var alerts = new NotificationMonitor(instant, noticeRoot);
    File.WriteAllText(LogName(21,0), clickRecord);
    File.WriteAllText(LogName(42,5), clickRecord);
    File.WriteAllText(validLog, "quoted " + clickRecord + clickRecord.Replace("12:34:56", "12:30:56") +
        record + "show notification actionCount=0 kind=question notificationId=ask\n" + clickRecord.TrimEnd());
    var displayed = alerts.Read([42], instant);
    Check(displayed is [{ Pid: 42, Kind: "question" }], "recognizes requests and ignores helper processes, stale, quoted and partial records");
    File.AppendAllText(validLog, "\n" + clickRecord);
    Check(alerts.Read([42], instant) is [{ Pid: 42, Kind: null }] && alerts.Read([42], instant).Count == 0,
        "a split and duplicated click record routes to its issuing PID exactly once");

    string defaultLog = LogName(71, 0);
    const string sent = record + "show notification actionCount=0 kind=turn-complete notificationId=completion\n";
    const string opened = record + "emit action actionId=test actionType=open notificationId=completion\n";
    File.WriteAllText(defaultLog, opened + clickRecord.Replace("demo", "completion"));
    File.AppendAllText(validLog, sent + sent.Replace("completion", "other") +
        record + "notification action actionId=button actionType=approve-for-session notificationId=other\n");
    var forwarded = alerts.Read([42, 71], instant.AddSeconds(3));
    Check(forwarded.Count == 3 && forwarded.Where(x => x.Kind == null).ToList() is [{ Pid: 42 }],
        "the exact sender wins across two browser logs, same-time sends, and duplicate open callbacks");
    File.AppendAllText(defaultLog, opened.Replace("completion", "other"));
    Check(alerts.Read([71], instant.AddSeconds(4)).Count == 0, "a closed sender is never redirected to the main account");
    var history = new NotificationMonitor(instant.AddSeconds(1), noticeRoot);
    File.AppendAllText(defaultLog, opened.Replace("56.000", "57.500"));
    Check(history.Read([42, 71], instant.AddSeconds(2)) is [{ Pid: 42, Kind: null }],
        "a new manager uses earlier send records without replaying the old alerts");
    File.AppendAllText(validLog, sent.Replace("completion", "both"));
    File.AppendAllText(defaultLog, sent.Replace("completion", "both") + opened.Replace("completion", "both").Replace("56.000", "58.000"));
    Check(history.Read([42, 71], instant.AddSeconds(3)).Count == 0, "ambiguous notification identifiers do not switch windows");
    File.AppendAllText(defaultLog, opened.Replace("completion", "other").Replace("56.000", "59.000"));
    Check(history.Read([42, 71], instant.AddSeconds(3), new Dictionary<int, DateTimeOffset> { [42] = instant.AddSeconds(2) }).Count == 0,
        "an old identifier cannot activate a new process with a recycled PID");
    var guard = new NotificationFocus(42, instant, 100);
    var delayed = instant.AddSeconds(5);
    Check(!guard.Candidate(42, instant) && guard.Candidate(71, delayed)
        && guard.Restore(DefaultActivation.SystemToast, delayed, 120, 120) && !guard.Candidate(71, delayed),
        "a second default browser launched by Windows can take focus five seconds later and is corrected only once");
    Check(!guard.Candidate(72, instant.AddSeconds(9)), "recovery ends after the toast activation window");
    var existing = new NotificationFocus(42, instant, 100);
    Check(existing.Restore(DefaultActivation.Existing, instant.AddSeconds(1), 100, 100) &&
        !existing.Restore(DefaultActivation.Existing, instant.AddSeconds(1), 110, 110),
        "an existing default browser is corrected only before a subsequent manual switch");
    var switched = new NotificationFocus(42, instant, 100);
    Check(!switched.Restore(DefaultActivation.Other, instant.AddSeconds(1), 100, 100)
        && !switched.Restore(DefaultActivation.SystemToast, delayed, 100, 100), "switching to a different app cancels recovery");
    Check(!guard.Restore(DefaultActivation.SystemToast, delayed, 120, 121), "input while checking the foreground app cancels a focus attempt");
    string permRoot = Path.Combine(root5, "permissions", "2026", "12", "20");
    Directory.CreateDirectory(permRoot);
    string permLog = Path.Combine(permRoot, Path.GetFileName(validLog));
    var permissions = new NotificationMonitor(instant, Path.Combine(root5, "permissions"));
    string requestLine = $"2026-12-20T12:34:56.000Z info [electron-message-handler] [desktop-notifications] show notification conversationId={tid} kind=permission rendererWebContentsId=1\n";
    const string forwarding = "2026-12-20T12:34:56.000Z info [notifications-service] [desktop-notifications] forward show kind=permission notificationId=ask1\n";
    const string approval = record + "show notification actionCount=3 kind=permission notificationId=ask1\n";
    File.WriteAllText(permLog, requestLine + forwarding);
    Check(permissions.Read([42], instant).Count == 0, "preparing a permission request never generates a premature banner");
    File.AppendAllText(permLog, approval + requestLine + forwarding + approval.Replace("ask1","ask2"));
    var approvalNotices = permissions.Read([42], instant);
    Check(approvalNotices.Count == 2 && approvalNotices[0].Thread == tid && approvalNotices[1].Thread == null,
        "permission banners require an exact forwarded ID to navigate, including across reads");

    var systemEvents = new List<WindowsToast.Entry> {
        new(2418, 77, "abc", instant.AddMilliseconds(10)), new(3054, 77, "abc", delayed.AddMilliseconds(13)),
        new(2418, 77, "other", instant.AddSeconds(3)) };
    Check(WindowsToast.Match(systemEvents, delayed) == instant.AddMilliseconds(10),
        "a unique tracking ID ties Windows activation to its delivery even when another toast arrived later");
    Check(WindowsToast.Match([..systemEvents, new(3054, 77, "other", delayed)], delayed) == null &&
        WindowsToast.Match([..systemEvents, new(2418, 77, "near", instant.AddMilliseconds(40))], delayed) == null &&
        WindowsToast.Match([systemEvents[0], new(3054, 78, "abc", delayed)], delayed) == null,
        "an ambiguous delivery, simultaneous cancellation or changed notification service cannot route a toast");
    var recovery = new NotificationMonitor(instant, noticeRoot);
    recovery.Read([42], instant);
    var sources = new Dictionary<int, DateTimeOffset> { [42] = instant.AddMinutes(-3), [71] = delayed };
    Check(recovery.Recover(71, sources, delayed.AddSeconds(1), (_, _) => true, _ => instant) == null,
        "multiple profile log entries close to the same delivery are not guessed");
    string unique = sent.Replace("completion", "unique").Replace("56.000", "58.000");
    File.AppendAllText(validLog, unique);
    var resolver = new NotificationMonitor(instant.AddSeconds(1), noticeRoot);
    resolver.Read([42], instant.AddSeconds(2));
    var afterStart = delayed.AddSeconds(2);
    Check(resolver.Recover(71, sources, afterStart, (_, _) => true, _ => instant.AddSeconds(2)) is {Pid:42,Kind:null} &&
          resolver.Recover(71, sources, afterStart, (_, _) => true, _ => instant.AddSeconds(2)) == null,
        "when the browser omitted its callback, a verified foreground toast launch recovers exactly once");
    var manualLaunch = new NotificationMonitor(instant.AddSeconds(1), noticeRoot);
    manualLaunch.Read([42], instant.AddSeconds(2));
    Check(manualLaunch.Recover(71, sources, afterStart, (_, _) => false, _ => instant.AddSeconds(2)) == null,
        "a manual start, approval button or ordinary dismissal does not qualify as a toast body activation");

    var localIdentity = AlertContent.LocalIds($"turn-[\"ignored\",\"ignored\",\"local\",\"{tid}\",\"{suffix}\"]");
    Check(localIdentity == (tid, suffix) && AlertContent.LocalIds($"turn-[null,null,\"remote\",\"{tid}\",\"{suffix}\"]") == (null, null)
        && AlertContent.LocalIds("turn-[") == (null, null), "previews require a local conversation and ignore malformed and remote identifiers");
    {
        var target = new NotificationScroll(Guid.Parse(tid), false);
        var remoteTarget = target with { Cloud = true };
        var localNotice = new DesktopNotice(42, "turn-complete", instant) { Thread = tid };
        Check(NotificationScroll.Target(localNotice) == target &&
              NotificationScroll.Target(localNotice with { Thread = null, CloudThread = tid }) == remoteTarget &&
              NotificationScroll.Target(localNotice with { CloudThread = tid }) == null &&
              NotificationScroll.Target(localNotice with { Thread = null }) == null &&
              NotificationScroll.Target(localNotice with { Thread = Guid.Empty.ToString() }) == null,
            "scroll requires an unambiguous conversation independent of preview visibility");
        string route = JsonSerializer.Serialize(new { route = "/local/" + tid + "?hostId=local", row = new { sidebarThreadLocationId = "chats" } });
        Check(target.Matches(route) && target.Matches(JsonSerializer.Serialize("/local/" + tid)) &&
              !target.Matches(JsonSerializer.Serialize("/local/" + suffix + "?id=" + tid)) &&
              !target.Matches(JsonSerializer.Serialize("/local/" + tid + "/review")) && !target.Matches("{") &&
              !target.Matches("null") && !target.Matches("{\"row\":{}}"),
            "only the selected local thread qualifies, including both desktop route formats");
        Check(!remoteTarget.Matches(route) && remoteTarget.Matches(JsonSerializer.Serialize("/c/" + tid)) &&
              remoteTarget.Matches(JsonSerializer.Serialize("/g/project/c/" + tid)) &&
              !target.Matches(JsonSerializer.Serialize("/c/" + tid)),
            "cloud and local controls are never mixed");
        var scrollHome = Directory.CreateDirectory(Path.Combine(root5, "alert-scroll")).FullName;
        var routeDb = Path.Combine(scrollHome, ".codex-global-state.sqlite");
        Check(!target.IsSelected(scrollHome), "missing route cannot scroll an unrelated conversation");
        Sqlite.Execute(routeDb, "CREATE TABLE settings(scope,key,value);" +
            $"INSERT INTO settings VALUES('electron-owner-atoms:first','desktop-last-route-v1',{Sqlite.Quote(route)})");
        Check(target.IsSelected(scrollHome), "a single workspace can confirm the requested route");
        Sqlite.Execute(routeDb, "INSERT INTO settings VALUES('electron-owner-atoms:second','desktop-last-route-v1','\"/\"')");
        Check(!target.IsSelected(scrollHome), "an ambiguous workspace waits for account selection");
        Fake.SignIn(scrollHome, "someone@example.com", "profile-user", "business", "team");
        Sqlite.Execute(routeDb, "INSERT INTO settings VALUES('electron-owner-atoms:first','chatgpt-work-models-v1/profile-user/business','[]')");
        Check(target.IsSelected(scrollHome), "the logged-in workspace supplies the navigation target");
        Sqlite.Execute(routeDb, "UPDATE settings SET value='\"/\"' WHERE key='desktop-last-route-v1'");
        Check(!target.IsSelected(scrollHome), "a navigation away cancels further attempts");
    }
    var colors = AlertContent.Colors(["[desktop]", "appearanceTheme = \"dark\"", "[desktop.appearanceDarkChromeTheme]",
        "surface = \"#0d767d\"", "ink = \"#ffffff\"", "[desktop.appearanceDarkChromeTheme.semanticColors]", "surface = \"#ffff00\""], false);
    Check(colors == ("#0d767d", "#ffffff") && AlertContent.Colors(["[desktop.appearanceDarkChromeTheme]", "surface = \"invalid\""], true).Surface == null,
        "an account's chosen appearance overrides the system mode and unrelated or invalid colors are ignored");
    var hidden = AlertContent.Read(replica, new DesktopNotice(42, "turn-complete", instant), false);
    Check(hidden.Title == "Turn complete" && hidden.Body == "ChatGPT finished a turn.", "disabled previews never look up the latest response");
    Sqlite.Execute(Database(replica), $"ALTER TABLE threads ADD COLUMN name TEXT;UPDATE threads SET name='Local task' WHERE id='{streaming}';");
    Sqlite.Execute(HistoryFile(replica), "ALTER TABLE thread_turns ADD COLUMN final_agent_item_id TEXT;" +
        "ALTER TABLE thread_items ADD COLUMN item_json TEXT;" +
        $"UPDATE thread_turns SET final_agent_item_id='progress',turn_id='{suffix}' WHERE thread_id='{streaming}';" +
        $"UPDATE thread_items SET item_json='{{\"text\":\"OK\"}}', turn_id='{suffix}' WHERE thread_id='{streaming}' AND item_id='progress';");
    var preview = new DesktopNotice(42, "turn-complete", instant) { Thread = streaming, Turn = suffix };
    Check(AlertContent.Read(replica, preview, false) is { Title: "Local task", Body: "OK" } && AlertContent.Read(replica, preview with { Turn = tid }, false).Body != "OK",
        "a banner can only display the final assistant reply from the exact turn that emitted it");

    Console.WriteLine("Account-local completion alerts");
    {
        string originHome = Path.Combine(root5, "alert-source"), copyHome = Path.Combine(root5, "alert-copy");
        long finishedAt = instant.ToUnixTimeSeconds();
        string execution = $"session_loop{{thread_id={tid}}}:submission_dispatch{{otel.name=\"op.dispatch.turn_input\"}}:" +
            $"codex.turn_input{{conversation.id={tid} turn.id=\"{streaming}\"}}:turn{{}}";
        string LogDatabase(string home) => Path.Combine(home, "logs_2.sqlite");
        foreach (var home in new[] { originHome, copyHome })
        {
            Directory.CreateDirectory(home);
            Db(home);
            Row(home, tid, continuation, 1000);
            Sqlite.Execute(Database(home), "ALTER TABLE threads ADD COLUMN name TEXT DEFAULT 'Resumed';");
            Sqlite.Execute(HistoryFile(home),
                "CREATE TABLE thread_turns(thread_id TEXT,turn_id TEXT,status TEXT,completed_at INTEGER,final_agent_item_id TEXT);" +
                $"INSERT INTO thread_turns VALUES('{suffix}','{streaming}','completed',{finishedAt},'answer');" +
                "CREATE TABLE thread_items(thread_id TEXT,turn_id TEXT,item_id TEXT,item_type TEXT,item_json TEXT);" +
                $"INSERT INTO thread_items VALUES('{suffix}','{streaming}','answer','agentMessage','{{\"text\":\"Finished here\"}}');");
            Sqlite.Execute(LogDatabase(home), "CREATE TABLE logs(ts INTEGER,target TEXT,thread_id TEXT,feedback_log_body TEXT);");
        }
        void LogExecution(string home, string prefix) => Sqlite.Execute(LogDatabase(home),
            $"INSERT INTO logs VALUES({finishedAt},'codex_core::session::turn','{tid}',{Sqlite.Quote(prefix)});");
        LogExecution(copyHome, "quoted " + execution);
        LogExecution(copyHome, execution.Replace(streaming, tid));
        LogExecution(copyHome, execution.Replace(tid, suffix));
        LogExecution(originHome, execution);
        LogExecution(originHome, execution);
        var homes = new Dictionary<int, string> { [1] = copyHome, [2] = originHome };
        var starts = homes.Keys.ToDictionary(pid => pid, _ => instant.AddHours(-2));
        var watcher = new CompletionMonitor(instant.AddHours(-1));
        var batch = new List<DesktopNotice>();
        watcher.Merge(batch, homes, starts, instant, true);
        Check(batch.Count == 0, "native alerts have priority during the grace period");
        watcher.Merge(batch, homes, starts, instant.AddSeconds(3), true);
        Check(batch is [{ Pid: 2, Kind: "turn-complete" } found] && found.Thread == tid && found.Turn == streaming &&
            AlertContent.Read(originHome, found, false) is { Title: "Resumed", Body: "Finished here" },
            "only the executing profile reports a resumed task and previews its physical session's final answer");
        batch.Add(new DesktopNotice(2, null, instant.AddSeconds(4)));
        watcher.Merge(batch, homes, starts, instant.AddSeconds(5), true);
        Check(batch is [{ Kind: null }], "a late native banner is deduplicated without suppressing a click");
        batch.Clear();
        var native = new DesktopNotice(2, "turn-complete", instant) { Thread = tid, Turn = streaming };
        batch.Add(native);
        var early = new CompletionMonitor(instant.AddMinutes(-2));
        early.Merge(batch, homes, starts, instant, true);
        Check(batch.SequenceEqual([native]), "normal completion banners pass through immediately");
        batch.Clear();
        early.Merge(batch, homes, starts, instant.AddSeconds(3), true);
        Check(batch.Count == 0, "a desktop banner prevents the fallback from repeating it");
        var muted = new CompletionMonitor(instant.AddMinutes(-2));
        muted.Merge(batch, homes, starts, instant.AddSeconds(3), false);
        muted.Merge(batch, homes, starts, instant.AddSeconds(6), true);
        Check(batch.Count == 0, "turns finished while alerts were disabled are not replayed");
        new CompletionMonitor(instant.AddMilliseconds(10)).Merge(batch, homes, starts, instant.AddSeconds(3), true);
        Check(batch.Count == 0, "no replay on manager restart in the same second");
        var pendingAlerts = new CompletionMonitor(instant.AddHours(-1));
        Sqlite.Execute(HistoryFile(originHome), "UPDATE thread_turns SET status='inProgress'");
        pendingAlerts.Merge(batch, homes, starts, instant.AddSeconds(3), true);
        Check(batch.Count == 0, "synced rows, quoted records, unrelated turns and running work cannot trigger an alert");
        Sqlite.Execute(HistoryFile(originHome), "UPDATE thread_turns SET status='failed'");
        pendingAlerts.Merge(batch, homes, starts, instant.AddSeconds(5), true);
        Check(batch.Count == 0, "a failed turn is not reported as successfully completed");
        Sqlite.Execute(HistoryFile(originHome), "UPDATE thread_turns SET status='completed'");
        Sqlite.Execute(Database(originHome), "UPDATE threads SET source='{subagent}'");
        pendingAlerts.Merge(batch, homes, starts, instant.AddSeconds(7), true);
        Check(batch.Count == 0, "background agent replies are excluded");
        Sqlite.Execute(Database(originHome), "UPDATE threads SET source='vscode'");
        starts[2] = instant.AddSeconds(1);
        pendingAlerts.Merge(batch, homes, starts, instant.AddSeconds(9), true);
        Check(batch.Count == 0, "a reopened profile cannot inherit a previous process's completion");
        starts[2] = instant.AddHours(-1);
        pendingAlerts.Merge(batch, homes, starts, instant.AddSeconds(11), true);
        Check(batch is [{ Pid: 2 }], "a delayed turn index can still supply the missing banner");
    }

    Console.WriteLine("Cloud account completion alerts");
    {
        string home = Path.Combine(root5, "cloud-owner");
        string cloudCatalog = Path.Combine(Directory.CreateDirectory(Path.Combine(home, "sqlite")).FullName, "codex.db");
        var homes = new Dictionary<int, string> { [92] = home, [93] = Path.Combine(root5, "other") };
        var starts = homes.Keys.ToDictionary(pid => pid, _ => instant.AddMinutes(-1));
        string log = LogName(92, 0);
        string Reply(int seconds = 0) =>
            $"{instant.AddSeconds(seconds):yyyy-MM-dd'T'HH:mm:ss.fff'Z'} info [electron-message-handler] " +
            $"chatgpt_conversation_refetch_completed asyncStatus=null conversationId={tid} currentNodeApplied=true " +
            "mappingSize=208 reason=explicit_update rendererWebContentsId=9 rendererWindowAppearance=primary " +
            "rendererWindowFocused=false rendererWindowId=1 rendererWindowVisible=false snapshotMappingSize=198 " +
            "statusAfter=idle statusBefore=idle\r\n";
        long stamp = instant.ToUnixTimeSeconds() - 4;
        Sqlite.Execute(cloudCatalog, "CREATE TABLE local_thread_catalog_hosts(host_id,host_kind);" +
            "INSERT INTO local_thread_catalog_hosts VALUES(1,'chatgpt');" +
            "CREATE TABLE local_thread_catalog(host_id,thread_id,source_kind,source_updated_at,display_title,missing_candidate,chatgpt_async_status);" +
            $"INSERT INTO local_thread_catalog VALUES(1,'{tid}','chatgpt',{stamp}.863,'Cloud reply',0,NULL)");
        var watcher = new NotificationMonitor(instant.AddSeconds(-5), noticeRoot);
        List<DesktopNotice> Read(int seconds, bool enabled = true, bool previews = true) =>
            watcher.Read(homes.Keys.ToHashSet(), instant.AddSeconds(seconds), starts, enabled ? homes : null, previews);
        File.WriteAllText(LogName(93, 0), Reply());
        File.WriteAllText(log, Reply(-6) + Reply().Replace("explicit_update", "missed_messages") +
            Reply().Replace("statusAfter=idle", "statusAfter=active-tpp-turn") +
            Reply().Replace("asyncStatus=null", "asyncStatus=3") +
            Reply().Replace("currentNodeApplied=true", "currentNodeApplied=false") + "quoted " + Reply());
        Check(Read(0).Count == 0, "ignore history reloads, running turns, unrelated profiles and pre-launch updates");
        File.AppendAllText(log, Reply()[..^1]);
        Check(Read(1).Count == 0, "a partial cloud event waits for the full record");
        File.AppendAllText(log, "\n");
        Check(Read(2) is [{ Pid: 92, Kind: "cloud-complete", Thread: null, Turn: null } cloud] && cloud.CloudThread == tid &&
            AlertContent.Read(home, cloud, false).Title == "Cloud reply",
            "a hidden cloud window gets its own banner without a local chat link");
        File.AppendAllText(log, Reply(3));
        Check(Read(3).Count == 0 && Read(24).Count == 0, "duplicate renderer events cannot repeat a catalog revision");
        File.AppendAllText(log, Reply(40));
        Check(Read(40).Count == 0, "stale catalog entries do not confirm a completion");
        Sqlite.Execute(cloudCatalog, $"UPDATE local_thread_catalog SET source_updated_at={stamp + 40}.12");
        Check(Read(41, previews: false) is [{ Pid: 92, CloudTitle: null } redactedCloud] && redactedCloud.CloudThread == tid &&
            AlertContent.Read(home, redactedCloud, false).Title == "Response ready",
            "late catalog confirmation works with title previews disabled");
        File.AppendAllText(log, Reply(42));
        Sqlite.Execute(cloudCatalog, $"UPDATE local_thread_catalog SET source_updated_at={stamp + 42}.15");
        Check(Read(42, enabled: false).Count == 0 && Read(43).Count == 0, "no cloud alert replay after unmuting");
        File.AppendAllText(log, Reply(44));
        starts[92] = instant.AddSeconds(45);
        Check(Read(45).Count == 0, "a recycled PID cannot claim an earlier cloud reply");
    }

    Console.WriteLine("Usage windows and workspace separation");
    var quotaUser = new SignIn(Email: "a@example.com", Plan: "team", UserId: "test", WorkspaceId: "work");
    var quotaSchedule = new UsageRefresh();
    quotaSchedule.Observe(quotaUser, null, 11, 1000);
    var backgroundRead = quotaSchedule.Begin(1000);
    quotaSchedule.Finish(backgroundRead, 1010, true);
    quotaSchedule.Observe(quotaUser, 123, 11, 2000);
    Check(quotaSchedule.Urgent && quotaSchedule.Due(2000), "opening a cached account immediately refreshes usage");
    var beforeSignIn = quotaSchedule.Begin(2000);
    quotaSchedule.Observe(quotaUser, 123, 12, 2100);
    Check(!quotaSchedule.Current(beforeSignIn) && !quotaSchedule.Finish(beforeSignIn, 2200, true) &&
        quotaSchedule.Due(2200), "a new sign-in to the same account supersedes an unfinished read");
    var loggedIn = quotaSchedule.Begin(2200);
    quotaSchedule.Finish(loggedIn, 2300, true);
    quotaSchedule.Observe(quotaUser, 123, 12, 2400);
    Check(!quotaSchedule.Due(2400) && !quotaSchedule.Due(302299) && quotaSchedule.Due(302300),
        "unchanged account checks do not repeatedly request limits");
    quotaSchedule.Observe(quotaUser with { WorkspaceId = "personal" }, 123, 12, 2600);
    Check(quotaSchedule.Urgent && quotaSchedule.Due(2600), "workspace switches bypass the five-minute interval");
    var stale = quotaSchedule.Begin(2600);
    quotaSchedule.Observe(null, 123, 13, 2700);
    Check(!quotaSchedule.Finish(stale, 2800, true) && !quotaSchedule.Due(3000), "a late reply cannot restore signed-out data");
    quotaSchedule.Observe(quotaUser, 123, 14, 3100);
    var afterLogin = quotaSchedule.Begin(3100);
    quotaSchedule.Finish(afterLogin, 3200, false);
    Check(quotaSchedule.Failed && !quotaSchedule.Due(7199) && quotaSchedule.Due(7200),
        "an unavailable server during sign-in retries after four seconds");
    quotaSchedule.Finish(quotaSchedule.Begin(7200), 7300, true);
    quotaSchedule.Activated(7500);
    Check(!quotaSchedule.Due(7500), "quick focus changes do not cause duplicate reads");
    quotaSchedule.Activated(25000);
    Check(quotaSchedule.Due(25000), "returning to an account requests current usage");
    quotaSchedule.Finish(quotaSchedule.Begin(25000), 25100, true);
    quotaSchedule.Observe(quotaUser, 124, 14, 25200);
    Check(quotaSchedule.Due(25200), "a restarted window refreshes despite the same login");
    Check(AlertContent.Colors(["[desktop]", "appearanceTheme = \"dark\""], true).Surface == null &&
        AlertContent.ReadColors(Path.Combine(root5, "no-color"), false).Surface == null,
        "the default and missing profile configurations have no invented theme color");
    var sessionsJson = JsonNode.Parse("""{"sessions":[{"isActive":true,"selectedWorkspaceAccountId":"work","workspaces":[{"accountId":"work"},{"accountId":"home","kind":"personal"},{"accountId":"closed","isDeactivated":true}]}]}""")!;
    var limitsJson = JsonNode.Parse("""{"accountId":"work","rateLimits":{"planType":"team","primary":{"windowDurationMins":10080,"usedPercent":79,"resetsAt":202600},"secondary":{"windowDurationMins":300,"usedPercent":14,"resetsAt":6160}}}""")!;
    var plans = UsageReader.Parse(quotaUser, sessionsJson, limitsJson, new(), 1000);
    string actualUsage = plans[0].Describe(1000, true);
    string AsOf(long stamp) => "as of " + DateTimeOffset.FromUnixTimeSeconds(stamp).ToLocalTime().ToString("dd MMM HH:mm");
    Check(actualUsage.EndsWith(AsOf(1000)) && plans[0].Describe(1060, true).EndsWith(AsOf(1000)),
        "fresh Team limits show the reading time, which stays fixed while countdowns advance");
    Check(!plans[1].Describe(1000, false).Contains("as of") &&
        !(plans[0] with { Checked = long.MaxValue }).Describe(1000, true).Contains("as of"),
        "an unread workspace or invalid cached time cannot show a fabricated date");
    Check(actualUsage.Contains("5-hour 86% (resets in 1h 26m)") && actualUsage.Contains("Weekly 21% (resets in 2d 8h 0m)"),
        "durations identify buckets even when the response swaps them");
    Check(plans.Count == 2 && plans[1].Label == "Personal" && !plans[1].Describe(1000, false).Contains('%'),
        "inactive workspaces never borrow active limits");
    var quotaHome = Path.Combine(root5, "quota-switch");
    Fake.SignIn(quotaHome, quotaUser.Email!, quotaUser.UserId!, "work", "team");
    string quotaFile = Path.Combine(quotaHome, SignIn.File);
    var quotaAuth = JsonNode.Parse(File.ReadAllText(quotaFile))!;
    quotaAuth["tokens"]!["account_id"] = "home";
    File.WriteAllText(quotaFile, quotaAuth.ToJsonString());
    var personalLogin = SignIn.Read(quotaHome)!;
    Check(personalLogin.WorkspaceId == "home" && personalLogin.PlanName == null &&
          personalLogin.Identity != quotaUser.Identity && UsageReader.Owner(personalLogin) == UsageReader.Owner(quotaUser),
        "switching to personal overrides the original Team claim without changing the owner of the cache");
    var homeSessions = sessionsJson.DeepClone();
    homeSessions["sessions"]![0]!["selectedWorkspaceAccountId"] = "home";
    var homeLimits = JsonNode.Parse("""{"accountId":"home","rateLimitsByLimitId":{"codex":{"planType":"plus","primary":{"windowDurationMins":300,"usedPercent":78},"secondary":{"windowDurationMins":10080,"usedPercent":13}}}}""")!;
    var personalRows = UsageReader.Parse(personalLogin, homeSessions, homeLimits, plans, 1050);
    Check(personalRows.Count == 2 && personalRows[0] is { Label: "Plus", Short.Used: 78, Week.Used: 13 } &&
        personalRows[1] == plans[0], "Plus displays both limits and preserves the previous Team reading");
    var backToTeam = UsageReader.Parse(quotaUser, sessionsJson, limitsJson, personalRows, 1100);
    Check(personalRows[0].Describe(1050, true).EndsWith(AsOf(1050)) &&
        backToTeam[0].Describe(1100, true).EndsWith(AsOf(1100)) && backToTeam[1].Describe(1100, false).EndsWith(AsOf(1050)),
        "Plus and Team keep their own reading times when the active workspace changes");
    Check(backToTeam.Count == 2 && backToTeam[0].Label == "Team" && backToTeam[1] == personalRows[0],
        "returning to Team keeps the personal limits separate");
    try { UsageReader.Parse(personalLogin, sessionsJson, homeLimits, plans, 1000); Check(false, "late personal limits should be rejected"); }
    catch (InvalidDataException) { Check(true, "a changed session selection during a Plus read is rejected"); }
    quotaAuth["tokens"]!.AsObject().Remove("account_id");
    File.WriteAllText(quotaFile, quotaAuth.ToJsonString());
    Check(SignIn.Read(quotaHome) == quotaUser, "legacy sign-ins without a workspace selection use the original claim");
    Check(!plans[0].Describe(6160, true).Contains("86%"), "expired quotas are not presented as current");
    string later = plans[0].Describe(1060, false);
    Check(later.Contains("1h 25m") && later.Contains("2d 7h 59m") && later.Contains("as of"),
        "cached inactive limits count down on both clocks with no new server response");
    Check(new QuotaWindow(86, 13000).Describe(1000).Contains("3h 20m") &&
        new QuotaWindow(86, 13000).Describe(1060).Contains("3h 19m"),
        "a minute elapses even when the profile stays closed");
    var ringSettings = AppSettings.Load(Path.Combine(root5, "ring-settings.json"));
    Check(!ringSettings.AvatarThemeRing, "profile-colored avatar rings are optional");
    ringSettings.AvatarThemeRing = true;
    ringSettings.SaveChecked();
    Check(AppSettings.Load(Path.Combine(root5, "ring-settings.json")).AvatarThemeRing, "avatar ring preference persists");
    limitsJson["accountId"] = "elsewhere";
    try { UsageReader.Parse(quotaUser, sessionsJson, limitsJson, plans, 1000); Check(false, "wrong account must be rejected"); }
    catch (InvalidDataException) { Check(true, "a workspace change during a read discards the result"); }

    Console.WriteLine("Reopening a chat in another profile");
    var resumeLayout = new Layout { Home = Path.Combine(root5, "resume") };
    var resumed = new[] { "main", "other" }.Select(id =>
        new ChatSync.Window(id, id, Path.Combine(resumeLayout.Home, id), false)).ToArray();
    foreach (var w in resumed)
    {
        Directory.CreateDirectory(w.Home);
        Db(w.Home);
        Put(w.Home, Path.Combine("thread-writer-locks", ".coordination.lock"), "");
    }
    string left = resumed[0].Home, right = resumed[1].Home;
    string priorTurn = chat + Event("task_complete", "");
    string newTurn = Event("task_started", "") + longer + Event("task_complete", "");
    static string SettingsEvent(string id, int value) => JsonSerializer.Serialize(new
        { type = "event_msg", payload = new { type = "thread_settings_applied", thread_id = id, thread_settings = new { value } } }) + "\n";
    Chat(left, "resume", priorTurn + SettingsEvent("resume", 1) + newTurn, 9000);
    Chat(right, "resume", priorTurn + SettingsEvent("resume", 2), 5000);
    string receiver = ChatPath(right, "resume");
    string startText = Text(receiver);
    var passes = new List<string>();
    ChatSync.Report FocusedSync() => ChatSync.Run(resumeLayout, resumed, progress: passes.Add,
        options: liveOptions with { FirstDestination = "other" });
    using (LockFile(LockPath(right, "resume")))
    {
        var occupied = FocusedSync();
        Check(occupied.Deferred > 0 && occupied.Conflicts == 0 && Text(receiver) == startText,
            "focusing an occupied chat cannot bypass its writer lock");
    }
    Check(passes.First(p => p.StartsWith("Giving ")).StartsWith("Giving other "), "the foreground profile is served first");
    var delivered = FocusedSync();
    Check(delivered.Updated == 1 && delivered.Conflicts == 0 && Text(receiver) == startText + newTurn,
        "a resume-only settings difference keeps the receiver's settings and appends the next completed turn");
    Check(FocusedSync().Updated == 0 && Text(receiver) == startText + newTurn, "focus changes never duplicate a delivered reply");
    File.AppendAllText(receiver, SettingsEvent("resume", 3) + newTurn);
    Sqlite.Execute(Database(right), "UPDATE threads SET updated_at=12, updated_at_ms=12000 WHERE id='resume'");
    Check(FocusedSync().Updated == 1 && Text(ChatPath(left, "resume")).EndsWith(newTurn + newTurn),
        "a later turn can travel in the opposite direction after both profiles resumed");
    Chat(left, "recent-open", priorTurn + newTurn, 6000, first: "recent-open");
    Chat(right, "recent-open", priorTurn + SettingsEvent("recent-open", 2).Replace("value", new string('s', 2048)), 8000, first: "recent-open");
    string reopened = ChatPath(right, "recent-open");
    string beforeOpening = Text(reopened);
    Sqlite.Execute(Database(right), "CREATE TRIGGER reject_resume BEFORE UPDATE ON threads WHEN NEW.id='recent-open' BEGIN SELECT RAISE(ABORT,'busy'); END;");
    Check(FocusedSync().Notes.Any(n => n.Contains("busy")) && Text(reopened) == beforeOpening,
        "a rejected update rolls back only the appended turn, including when source and target offsets differ");
    Sqlite.Execute(Database(right), "DROP TRIGGER reject_resume;");
    Check(FocusedSync().Updated == 1 && Text(reopened) == beforeOpening + newTurn && (long?)Get(right, "recent-open")![2] == 8000,
        "opening an older copy later cannot mask a shorter reply or move its activity timestamp backwards");
    foreach (string scenario in new[] { "changed", "foreign", "unfinished", "malformed" })
    {
        string beforeTurn = scenario == "changed" ? Event("agent_message", "different") + Event("task_complete", "") : priorTurn;
        string settings = scenario == "malformed" ? Event("thread_settings_applied", "unexpected")
            : SettingsEvent(scenario == "foreign" ? "another" : scenario, 2);
        Chat(left, scenario, priorTurn + (scenario == "unfinished" ? Event("task_started", "") : newTurn), 5000, first: scenario);
        Chat(right, scenario, beforeTurn + settings, 3000, first: scenario);
        string untouchedText = Text(ChatPath(right, scenario));
        Check(FocusedSync().Updated == 0 && Text(ChatPath(right, scenario)) == untouchedText,
            "does not combine an unsafe resumed conversation (" + scenario + ")");
    }
}
finally
{
    if (Environment.GetEnvironmentVariable("CMA_KEEP") == null) try { Directory.Delete(root5, recursive: true); } catch { }
    else Console.WriteLine(root5);
}

Console.WriteLine("Sharing projects, trusted folders and titles");
string root3 = Path.Combine(Path.GetTempPath(), "cma-projects-" + Guid.NewGuid().ToString("N")[..8]);
var projectsLayout = new Layout { Home = Path.Combine(root3, "home") };
try
{
    string P(string name) => @"C:\Users\me\" + name;
    string Dir(string name) { string d = Path.Combine(root3, name); Directory.CreateDirectory(d); return d; }
    string dirA = Dir("a"), dirB = Dir("b"), dirE = Dir("e"), dirU = Dir("u");
    JsonObject State(string dir) => Files.ReadJson(Path.Combine(dir, CodexProjects.StateFile))!;
    void SetState(string dir, JsonObject json) => Files.WriteJson(json, Path.Combine(dir, CodexProjects.StateFile));
    static List<string> Strings(JsonNode? node) => node!.AsArray().Select(n => n!.GetValue<string>()).ToList();
    List<string> Sync(params (string Id, string Dir, bool Writable)[] homes) =>
        CodexProjects.Sync(projectsLayout, homes.Select(h => new CodexProjects.Home(h.Id, h.Id, h.Dir, h.Writable)).ToList());

    SetState(dirA, new JsonObject
    {
        ["electron-saved-workspace-roots"] = new JsonArray(P("alpha")),
        ["electron-workspace-root-labels"] = new JsonObject { [P("alpha")] = "Alpha" },
        ["local-projects"] = new JsonObject { ["p1"] = new JsonObject { ["path"] = P("alpha"), ["name"] = "alpha" } },
        ["project-order"] = new JsonArray("p1"),
        ["thread-project-assignments"] = new JsonObject { ["t1"] = "p1" },
        ["thread-workspace-root-hints"] = new JsonObject { ["t1"] = P("alpha") },
        ["theme"] = "dark",
    });
    SetState(dirB, new JsonObject
    {
        ["electron-saved-workspace-roots"] = new JsonArray(P("beta")),
        ["local-projects"] = new JsonObject { ["p2"] = new JsonObject { ["path"] = P("beta") } },
        ["project-order"] = new JsonArray("p2"),
        ["other"] = 1,
    });
    string aBefore = File.ReadAllText(Path.Combine(dirA, CodexProjects.StateFile));
    var log = Sync(("main", dirA, false), ("b", dirB, true));
    var b = State(dirB);
    Check(Strings(b["electron-saved-workspace-roots"]).SequenceEqual(new[] { P("beta"), P("alpha") }), "a window gets the other's folders");
    Check(b["local-projects"]!["p1"]!["name"]!.GetValue<string>() == "alpha" && Strings(b["project-order"]).SequenceEqual(new[] { "p2", "p1" }),
        "…its project entries, in its order");
    Check(b["thread-project-assignments"]!["t1"]!.GetValue<string>() == "p1" && b["thread-workspace-root-hints"]!["t1"] != null
          && b["electron-workspace-root-labels"]![P("alpha")]!.GetValue<string>() == "Alpha", "…which chat is in which project, and labels");
    Check(b["other"]!.GetValue<int>() == 1, "keys it doesn't know are kept");
    Check(File.ReadAllText(Path.Combine(dirA, CodexProjects.StateFile)) == aBefore, "a running window's file isn't written");
    Check(log.Any(l => l.Contains("Shared the projects with b")), $"logged: {string.Join(" | ", log)}");

    Sync(("main", dirA, true), ("b", dirB, true));
    var a = State(dirA);
    Check(Strings(a["electron-saved-workspace-roots"]).SequenceEqual(new[] { P("alpha"), P("beta") }) && a["local-projects"]!["p2"] != null
          && a["theme"]!.GetValue<string>() == "dark", "once closed, it gets the other's projects");

    // E knows the same folder under its own id: the chat's project is translated through the folder.
    SetState(dirE, new JsonObject { ["local-projects"] = new JsonObject { ["x9"] = new JsonObject { ["path"] = P("alpha") + "\\" } } });
    Sync(("main", dirA, true), ("b", dirB, true), ("e", dirE, true));
    var e = State(dirE);
    Check(e["thread-project-assignments"]!["t1"]!.GetValue<string>() == "x9" && e["local-projects"]!.AsObject().Count == 2,
        "a chat's project is found by folder when the ids differ");

    // Removing a project in one window removes it everywhere.
    b = State(dirB);
    b["electron-saved-workspace-roots"] = new JsonArray(P("beta"));
    b["local-projects"]!.AsObject().Remove("p1");
    b["project-order"] = new JsonArray("p2");
    SetState(dirB, b);
    Sync(("main", dirA, true), ("b", dirB, true), ("e", dirE, true));
    a = State(dirA);
    e = State(dirE);
    Check(Strings(a["electron-saved-workspace-roots"]).SequenceEqual(new[] { P("beta") }) && a["local-projects"]!["p1"] == null
          && Strings(a["project-order"]).SequenceEqual(new[] { "p2" }) && e["local-projects"]!["x9"] == null,
        "a project removed in one window is removed from the others");
    Check(a["thread-project-assignments"] != null, "(assignments are kept)");

    // A window that lost every project at once was reset: it gets them back.
    SetState(dirB, new JsonObject());
    Sync(("main", dirA, true), ("b", dirB, true), ("e", dirE, true));
    Check(Strings(State(dirB)["electron-saved-workspace-roots"]).SequenceEqual(new[] { P("beta") })
          && Strings(State(dirA)["electron-saved-workspace-roots"]).SequenceEqual(new[] { P("beta") }), "a window that was reset gets its projects back");

    // local-projects written in a way this doesn't know: left alone, the rest still shared.
    SetState(dirU, new JsonObject { ["local-projects"] = new JsonArray("weird"), ["electron-saved-workspace-roots"] = new JsonArray() });
    log = Sync(("main", dirA, true), ("u", dirU, true));
    var u = State(dirU);
    Check(u["local-projects"]!.ToJsonString() == "[\"weird\"]" && Strings(u["electron-saved-workspace-roots"]).Contains(P("beta"))
          && log.Any(l => l.Contains("Left local-projects alone")), "an unknown shape is left alone and logged");
    File.WriteAllText(Path.Combine(dirU, CodexProjects.StateFile), "not json");
    log = Sync(("main", dirA, true), ("u", dirU, true));
    Check(File.ReadAllText(Path.Combine(dirU, CodexProjects.StateFile)) == "not json" && log.Any(l => l.Contains("isn't the JSON")), "a damaged file is left alone");

    Console.WriteLine("Sharing trusted folders");
    string configA = "model = \"gpt-5\"\r\n\r\n[projects.'C:\\Users\\me\\a']\r\ntrust_level = \"trusted\"\r\n\r\n[projects.\"C:\\\\Users\\\\me\\\\b\"]\r\ntrust_level = \"untrusted\"\r\n";
    string configB = "[projects]\n'C:\\Users\\me\\c' = { trust_level = \"trusted\" }\n\n[desktop]\nfoo = 1";
    File.WriteAllText(Path.Combine(dirA, CodexProjects.ConfigFile), configA);
    File.WriteAllText(Path.Combine(dirB, CodexProjects.ConfigFile), configB);
    Sync(("main", dirA, true), ("b", dirB, true), ("e", dirE, true));
    string newA = File.ReadAllText(Path.Combine(dirA, CodexProjects.ConfigFile)), newB = File.ReadAllText(Path.Combine(dirB, CodexProjects.ConfigFile));
    Check(newA.StartsWith(configA) && newA.EndsWith("\r\n[projects.'C:\\Users\\me\\c']\r\ntrust_level = \"trusted\"\r\n"), "the main ChatGPT trusts the account's folder, every other line kept");
    var readB = CodexProjects.ReadProjects(newB)!;
    Check(newB.StartsWith(configB) && readB[@"C:\Users\me\a"].Trust == "trusted" && !readB.ContainsKey(@"C:\Users\me\b"),
        "the account trusts the main ChatGPT's trusted folder, not the untrusted one");
    Check(CodexProjects.ReadProjects(File.ReadAllText(Path.Combine(dirE, CodexProjects.ConfigFile)))!.Count == 2, "a window without config.toml gets one with the trusted folders");
    Sync(("main", dirA, true), ("b", dirB, true));
    Check(File.ReadAllText(Path.Combine(dirA, CodexProjects.ConfigFile)) == newA, "nothing more to add the second time");
    File.WriteAllText(Path.Combine(dirU, CodexProjects.ConfigFile), "projects = { }\n");
    log = Sync(("main", dirA, true), ("u", dirU, true));
    Check(File.ReadAllText(Path.Combine(dirU, CodexProjects.ConfigFile)) == "projects = { }\n" && log.Any(l => l.Contains("Left")), "projects written inline are left alone");
    Check(CodexProjects.ReadProjects("[projects.\"C:\\\\x\\\\\\u00e9\"]\ntrust_level = 'trusted'")!.ContainsKey(@"C:\x\é"), "escapes in a key are read");

    Console.WriteLine("Sharing chat titles");
    string titlesA = Path.Combine(dirA, CodexProjects.TitlesFile), titlesB = Path.Combine(dirB, CodexProjects.TitlesFile);
    File.WriteAllText(titlesA, "{\"id\":\"t1\",\"thread_name\":\"Old\",\"updated_at\":\"2026-01-01T00:00:00Z\"}\n{\"id\":\"t3\",\"thread_name\":\"Three\",\"updated_at\":\"2026-01-03T00:00:00Z\"}");
    File.WriteAllText(titlesB, "{\"id\":\"t1\",\"thread_name\":\"New\",\"updated_at\":\"2026-02-01T00:00:00Z\"}\n{\"id\":\"t2\",\"thread_name\":\"Two\",\"updated_at\":\"2026-01-02T00:00:00Z\"}\n");
    Sync(("main", dirA, true), ("b", dirB, true));
    var linesA = File.ReadAllLines(titlesA);
    var linesB = File.ReadAllLines(titlesB);
    Check(linesA.Length == 4 && linesA[2].Contains("\"New\"") && linesA[3].Contains("\"Two\""), "newer titles are added after the old ones");
    Check(linesB.Length == 3 && linesB[2].Contains("\"Three\""), "and only what is missing");
    Sync(("main", dirA, true), ("b", dirB, true));
    Check(File.ReadAllLines(titlesA).Length == 4 && File.ReadAllLines(titlesB).Length == 3, "nothing more the second time");
}
finally
{
    try { Directory.Delete(root3, recursive: true); } catch { }
}

Console.WriteLine($"\n{passed} passed, {failures} failed");
return failures == 0 ? 0 : 1;

/// <summary>A pretend ChatGPT: copies are entries in a list, keyed by their data folder.</summary>
sealed class FakeChatGPT : IChatGPTControl
{
    readonly Layout layout;
    public FakeChatGPT(Layout layout) => this.layout = layout;

    public readonly Dictionary<string, int> Running = new(StringComparer.OrdinalIgnoreCase);
    public readonly List<(string CodexHome, string Data)> Launches = new();
    public readonly List<int> Raised = new();
    public readonly List<(int, string, string?, Guid)> Navigation = new();
    public bool NavigateLocal(int pid, string home, string? folder, Guid thread)
    {
        Navigation.Add((pid, home, folder, thread));
        return true;
    }
    public readonly HashSet<string> Stuck = new(StringComparer.OrdinalIgnoreCase);
    public bool FailToStart;
    int nextPid = 1000;
    const int MainPidValue = 999;

    public bool MainRunning { get; set; }
    public bool AllowMainQuit;
    public Action<int>? BeforeQuit;
    public bool Installed => true;
    public int? MainPid() => MainRunning ? MainPidValue : null;
    public int? PidUsing(string dataFolder) => Running.TryGetValue(dataFolder, out int pid) ? pid : null;
    public bool AnyInstanceRunning() => MainRunning || Running.Count > 0;

    public bool Quit(int pid, TimeSpan timeout)
    {
        BeforeQuit?.Invoke(pid);
        if (pid == MainPidValue)
        {
            if (!AllowMainQuit) throw new InvalidOperationException("Main quit without an explicit request.");
            MainRunning = false;
            return true;
        }
        var entry = Running.FirstOrDefault(e => e.Value == pid);
        if (entry.Key == null) return true;
        if (Stuck.Contains(entry.Key)) return false;
        Running.Remove(entry.Key);
        return true;
    }

    public int MainLaunches;
    public readonly List<bool> NewChatRequests = new();
    public void LaunchMain(bool newChat = false) { NewChatRequests.Add(newChat); MainLaunches++; MainRunning = true; }

    /// <summary>Whether the account's chats were linked to the main ChatGPT's when each copy started.</summary>
    public readonly List<bool> LinkedAtLaunch = new();

    public void LaunchAccount(string codexHome, string dataFolder, bool newChat = false)
    {
        NewChatRequests.Add(newChat);
        Launches.Add((codexHome, dataFolder));
        LinkedAtLaunch.Add(Junction.IsLink(Path.Combine(codexHome, "sessions")));
        if (!FailToStart && !Running.ContainsKey(dataFolder)) Running[dataFolder] = nextPid++;
    }

    public readonly HashSet<int> Hidden = new();
    public bool BringForward(int pid) { if (Hidden.Contains(pid)) return false; Raised.Add(pid); return true; }
}

static class Fake
{
    /// <summary>Writes an auth.json like ChatGPT's, with an unsigned ID token carrying these claims.</summary>
    public static void SignIn(string codexHome, string email, string userId, string workspace, string plan)
    {
        static string B64(string s) => Convert.ToBase64String(Encoding.UTF8.GetBytes(s)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var claims = new JsonObject
        {
            ["email"] = email, ["sub"] = "auth0|" + userId,
            ["https://api.openai.com/auth"] = new JsonObject
            {
                ["chatgpt_plan_type"] = plan, ["chatgpt_user_id"] = userId, ["chatgpt_account_id"] = workspace,
            },
        };
        var auth = new JsonObject
        {
            ["auth_mode"] = "chatgpt", ["OPENAI_API_KEY"] = null,
            ["tokens"] = new JsonObject
            {
                ["id_token"] = $"{B64("{\"alg\":\"none\"}")}.{B64(claims.ToJsonString())}.sig",
                ["access_token"] = "secret-access", ["refresh_token"] = "secret-refresh", ["account_id"] = workspace,
            },
        };
        Directory.CreateDirectory(codexHome);
        Files.WriteJson(auth, Path.Combine(codexHome, ChatGPTMultiAccounts.Core.SignIn.File));
    }

    public static void WriteManifest(string path, string host)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        Files.WriteJson(new JsonObject
        {
            ["allowed_origins"] = new JsonArray("chrome-extension://abc/"), ["name"] = "com.openai.codexextension",
            ["path"] = host, ["type"] = "stdio",
        }, path);
    }

    public static void WriteHostRegistry(string path, params (string CodexHome, string Host)[] entries)
    {
        var list = new JsonArray();
        foreach (var (home, host) in entries)
            list.Add(new JsonObject
            {
                ["nativeHostNames"] = new JsonArray("com.openai.codexextension"),
                ["paths"] = new JsonObject { ["codexHome"] = home, ["extensionHostPath"] = host },
            });
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        Files.WriteJson(new JsonObject { ["schemaVersion"] = 2, ["entries"] = list }, path);
    }
}

/// <summary>settings.json as versions before sharing chats read it.</summary>
sealed class OlderSettings
{
    public bool KeepInTray { get; set; } = true;
    public bool OpenAllAtStartup { get; set; }
}
