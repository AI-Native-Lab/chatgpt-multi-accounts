# ChatGPT Multi-Accounts for Windows (beta)

Several ChatGPT accounts at the same time in the ChatGPT desktop app for Windows: each account opens in its own
ChatGPT window, signed in on its own, next to your main ChatGPT. The same rules and the same `accounts.json` format
as the [macOS app](../macos), ported to C# / WinForms.

## Install

1. Download `ChatGPTMultiAccounts-<version>-windows-x64.zip` from the releases and unzip it anywhere (for example
   `%LOCALAPPDATA%\Programs\ChatGPTMultiAccounts`).
2. Run `ChatGPTMultiAccounts.exe`. It is one file with .NET included; Windows 10 or 11, 64-bit.
   SmartScreen may warn the first time because the file isn't signed: **More info → Run anyway**.

Needs the ChatGPT desktop app that includes Codex, from the Microsoft Store (package `OpenAI.Codex`, checked with
26.1103). Open it once before adding accounts.

## Use

The manager opens at its usual height or grows to fit all account cards, up to 80% of the current
screen height. Longer lists scroll. You can still resize the window manually.

- **Add Account**: a new ChatGPT window opens at its sign-in screen; the main ChatGPT keeps running. Sign in there
  with the other account. If the sign-in page goes straight to an account you already use, log out on that page
  and sign in with the other one. The account shows in the list as soon as it has signed in.
- **Open** starts a signed-in account in its own window; **Show** brings an open one forward; **Close** quits that
  window, and the account stays signed in.
- **Open All** starts every signed-in account, and the main ChatGPT; **Close All** quits every account's window
  and leaves the main ChatGPT running.
- The notification-area icon (next to the clock) lists the main ChatGPT and every account: one click opens it or
  brings it forward.
- **Settings**: keep running in the notification area, start with Windows, open every account at startup, share local
  Codex projects and chats between all windows.

## Sharing local Codex projects and chats

Enable **Settings → Data → Share local Codex projects and chats between all windows**. Sharing is off by default.
Keep the manager running, including in the notification area. Version 0.1.1 checks for local changes about
every four seconds and syncs open and closed profiles. Switching to another ChatGPT window also checks
for changes and retries pending work, starting with that profile. You can also choose **Settings → Data → Sync Now**.
Finish a turn before continuing the conversation on another account. A new profile first needs ChatGPT to
create its database.

- **During sync**, the manager copies each missing conversation to the receiving profile. The chat file
  goes to the same place in its own folder (`sessions\YYYY\MM\DD\rollout-….jsonl`, compressed ones as they are), and
  the other window's row in the table `threads` of `state_5.sqlite` is added to its database, pointing at that copy.
  ChatGPT 26.1215 shows only the chats in that table, so this is what makes them appear.
- **Projects** (tables `projects` and `project_roots`) the window doesn't have are added too, and a copied chat goes
  into the window's own project for the same folder. Trusted folders in `config.toml` sync only while closed.
- **Renaming a chat** updates its local name, the name index (`session_index.jsonl`) and the sidebar.
  A new message isn't needed. If multiple profiles rename the same chat between syncs, only one name wins.
- **A chat continued in one window** reaches the others on sync. The app appends complete lines to their copy
  when their copy is the start of it (a compressed copy is replaced by the whole chat, and kept in
  `sharing\backups\<id>\replaced`). If two windows add to one chat, it went different ways: each keeps its own version,
  and the activity log names it once.
- **Repeated imports** can have different thread IDs in each profile. The app checks the source session and the
  sequence of user and assistant messages. It keeps the longest matching history, then the oldest copy in a tie.
  Forks and conversations with different replies stay separate. A visible copy stays if its replacement is archived,
  missing, or incomplete in that profile.
- **Local sidebar** entries follow each profile's chat activity, titles and project assignments.
  The manager adds missing active chats, including imports with an empty first message, and removes obsolete
  duplicates and entries for synchronized archives and deletions. Cloud entries stay unchanged.
  When an imported chat has an empty preview, the manager uses its title so ChatGPT can index it.
  This leaves the original first message unchanged.
- **Only active top-level chats** are shared by default. Reviews and sub-agent threads stay local.
  Archiving and deleting are independent options under **Data**, both off by default.
- **Busy conversations** wait until Codex releases its writer lock in the receiving window. The manager
  retries automatically and keeps syncing other conversations. A profile without compatible writer locks
  receives updates when closed. The manager never restarts ChatGPT to refresh a view.
- **Resuming the same conversation** in two windows can add different settings to each local file.
  If the prior turns match, the manager can append a completed turn to an uncompressed chat while
  preserving the receiving profile's settings. Different messages still count as a conflict.
- **Database backups** go to `%USERPROFILE%\.chatgpt-multi-accounts\sharing\backups\<id>` before changes.
  The app keeps the latest five database backups. It moves extra chat files to the `duplicates` subfolder with
  their original relative paths. Those files remain available after the database backups rotate.

### Optional archive and deletion sync

- **Sync archiving and unarchiving** includes existing archives and propagates moves in either direction.
  On first sync the manager compares the archive date with the most recent activity. Turning this off tries
  to restore each other profile's previous state unless there was a later local change.
- **Sync chat deletions** starts with a snapshot. Older missing chats don't trigger deletions. When a previously
  observed chat disappears, the manager removes replicas on subsequent syncs. For a live source it requires
  repeated observations of a missing row, no remaining chat file and no active writer.
  This includes divergent copies. The manager keeps their files and thread rows under
  `sharing\backups\<id>\deleted`. These backups retain chat content on this PC and do not rotate.
  Turning the option off tries to restore those replicas. **The original deletion can be permanent.**
- **All three options** also sync pin changes, section membership and ordering, and project assignments.
  Accounts keep their own sign-ins, permissions, read state and local browser context.
- **Turning sharing off** disables both options and attempts both recoveries. Busy conversations are retried.
  Recovery needs the journal and intact backups. A new copy or conflicting file takes precedence.
  Names, pins, sections, project assignments and copied chats remain. Check **Activity Log** for skipped changes.

Limits:

- Changes are local to this PC. ChatGPT 26.1215 checks its sidebar when its window regains focus.
  The manager updates the catalog in the background. ChatGPT controls when it redraws the list and reads
  messages again. An open conversation can stay cached or locked and may need to be reopened.
- ChatGPT can reimport a session or show an old sidebar entry temporarily. Sync checks for duplicates again.
  ChatGPT keeps its own import records.
- Continue a chat in one window at a time; one open in two windows at once may show "This is open in another app".
- A chat started with another ChatGPT account may be refused by OpenAI when continued, if the two accounts are in
  different workspaces.
- Each window holds a copy of every chat, so this takes disk space.
- ChatGPT doesn't document its databases. A table or column this needs that isn't there is skipped, with a line in the
  activity log, and the window opens as it is.

### Migrating from shared folders

Some development builds used directory junctions to share the main ChatGPT profile's `sessions` and
`archived_sessions` folders across accounts. This approach stopped working with ChatGPT 26.1215.
The manager shows the legacy option only when it is already enabled, so you can turn it off.

- **Each window lists only the chats in its own database.** ChatGPT keeps its list of chats in `state_5.sqlite` (table
  `threads`, with each chat file's full path), their contents in `thread_history_1.sqlite` and its sidebar in
  `sqlite\codex.db`. It picks up only some of the chat files that appear in its folder later, so most shared files
  don't show.
- **Each chat records the user who started it** (`creator_user_id`, with `account_scoped`), and every account's window
  is signed in as a different user.
- **ChatGPT compresses older chats** (`rollout-….jsonl` to `rollout-….jsonl.zst`). In a shared folder, one window
  compresses another window's chats, which then can't open them ("failed to resolve rollout path … file does not
  exist").
- **Projects** are in the tables `projects` and `project_roots` of `state_5.sqlite`, no longer in
  `.codex-global-state.json`.

**Turning it off** (every account's window is closed first) gives each account its own chats back: the chat folders it
had before sharing (`sessions-before-sharing`, taken back out of the Recycle Bin), and every chat its window lists in its
database that isn't in them (one it started or continued while sharing was on), copied from the main ChatGPT's folder.
So don't empty the Recycle Bin before. A chat an account lists that is in neither place is named in the activity log.
The copies of the accounts' chats stay in the main ChatGPT's folder, which doesn't list them, until you clean up;
trusted folders and chat titles that were shared stay as they are.

**Chats an account lists in the main ChatGPT's folder.** While the old sharing was on, an account's ChatGPT could record a chat
by its path in the main ChatGPT's folder (where the junction led). Once sharing is off, the app points each such chat at
the account's own folder: it copies the file there if it isn't (or adds the lines its copy lacks), backs up the
account's `state_5.sqlite` to `sharing\backups\<id>`, and changes the chat's path in the table `threads`. This happens
only while that account's window is closed: when the app starts, before the account opens, when sharing is turned off and
before cleaning up. A chat whose two copies went different ways keeps its path, and the activity log names it. Apart
from sharing chats (above), this is the only change the app makes to ChatGPT's databases.

**Cleaning up** (**Settings → Data → Clean Up After Sharing…**, offered once sharing is off; every account's window is
closed first, and the main ChatGPT must be quit, from its icon in the notification area) tidies up what sharing left:

- A chat a window lists whose file another window moved (archiving moves a chat to `archived_sessions`) is copied back
  where that window looks for it.
- A chat file a window lists that lacks lines its window read while sharing was on (the file it got back is from before;
  `thread_history_1.sqlite` records how far each chat was read) gets them from a copy that starts with the whole file.
- A second file of a chat a window lists elsewhere, left by archiving, is removed once the listed file is checked to
  hold all of it.
- The accounts' chat files in the main ChatGPT's folder that it doesn't list are removed, each once an account's own
  copy is checked, byte by byte, to hold all of it. One that differs from every account's copy, or is compressed in only
  one of them, is set aside in `sharing\set-aside`; a file no account has stays, and so does one an account still lists
  there (see above).

What it removes goes to the Recycle Bin as one folder (`removed-<date>`). Chats a window lists stay, other accounts'
chats it lists included; the accounts' chats are first pointed at their own folders, as above. The activity log names
every change.

`windows\scripts\inspect-codex.ps1` checks for missing files, repeated opening messages, duplicate backups,
import counts and local sidebar entries missing from the thread database. A repeated opening message alone
does not identify a duplicate. Run the script after reopening the profiles to check for stale sidebar entries.

Never delete `.chatgpt-multi-accounts` with `Remove-Item -Recurse` in Windows PowerShell 5.1 while sharing is on: it
follows the junctions and deletes the main ChatGPT's chats. File Explorer, and **Remove…** in this app, only remove the
links.

## How it differs from the Mac

The rules are those of [docs/how-it-works.md](../docs/how-it-works.md). What is different on Windows:

| | macOS | Windows |
|---|---|---|
| ChatGPT app | `/Applications/ChatGPT.app` (`com.openai.codex`) | Microsoft Store package `OpenAI.Codex`, `ChatGPT.exe` |
| Main ChatGPT's folders | `~/.codex`, `~/Library/Application Support/Codex` | `%USERPROFILE%\.codex`, `%APPDATA%\Codex` |
| Starting a copy | `open -n -a ChatGPT --env … --args --user-data-dir=…` | `chatgpt-desktop.exe --user-data-dir=…` (the Store app's execution alias), with `CODEX_HOME`, `CODEX_ELECTRON_USER_DATA_PATH` and `CODEX_SPARKLE_ENABLED=false` in its environment |
| Telling copies apart | `sysctl(KERN_PROCARGS2)` | each `ChatGPT.exe`'s command line, through WMI; helpers (`--type=`) are left out |
| Quitting a copy | `NSRunningApplication.terminate()` | `WM_QUERYENDSESSION` + `WM_ENDSESSION` (`ENDSESSION_CLOSEAPP`) to its window, as Windows does when signing out; ChatGPT quits normally. Closing the window would only hide it in the notification area, so it isn't used. Nothing is force-quit. |
| Bringing a copy forward | `NSRunningApplication.activate` | starting it again on the same folders: ChatGPT hands that start to the running copy, which shows its window |
| Browser extension | manifests under `~/Library/Application Support/<browser>/NativeMessagingHosts`; shared registry `~/Library/Application Support/OpenAI/Codex/chrome-native-hosts-v2.json` | the manifest `%LOCALAPPDATA%\OpenAI\extension\com.openai.codexextension.json` (and any other the browsers' `HKCU\Software\…\NativeMessagingHosts` keys point at); shared registry `%LOCALAPPDATA%\OpenAI\Codex\chrome-native-hosts-v2.json`. The Windows registry itself is only read. |
| Dock icon setting | copied from the main ChatGPT before each start | not needed: Windows has no Dock icon setting |
| Socket paths | 103 bytes at most, so account folders stay short | no such limit |
| Removing | Trash | Recycle Bin |
| Sharing local Codex projects and chats | no | by copying them into each window's own folder and database (see above) |
| This tool's folder | `~/.chatgpt-multi-accounts` | `%USERPROFILE%\.chatgpt-multi-accounts` (`CMA_HOME` moves it) |

Checked on ChatGPT 26.1103 for Windows: two account copies run next to the main ChatGPT, each on its own
`CODEX_HOME` and window data; starting one again brings it forward without a second copy; both quit in a few
seconds; the main ChatGPT keeps the same process throughout.

Not ported yet: the `chatgpt-multi` command line tool and the `--demo` mode.

## Build

```powershell
windows\scripts\build.ps1        # tests, then writes the EXE, ZIP, diagnostic script and checksums to windows\dist
dotnet run --project windows\CoreTests              # the account rules against a pretend ChatGPT
dotnet run --project windows\CoreTests -- --real    # adds, opens, brings forward, closes and removes two throwaway accounts
```

Needs the .NET 8 SDK. NuGet packages: `System.Management` (reading ChatGPT's command lines) and `ZstdSharp.Port` (MIT;
reading the chats ChatGPT compresses). `windows\scripts\make-icon.ps1` makes `AppIcon.ico` from
`assets/icon/AppIcon-1024.png`.

```powershell
powershell -ExecutionPolicy Bypass -File windows\scripts\inspect-codex.ps1   # how ChatGPT keeps local projects and chats here (read-only)
```
