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
26.1215.5372.0). Open it once before adding accounts.

## Use

The manager opens at its usual height or grows to fit all account cards, up to 80% of the current
screen height. Longer lists scroll. You can still resize the window manually.

- **Add Account**: a new ChatGPT window opens at its sign-in screen; the main ChatGPT keeps running. Sign in there
  with the other account. If the sign-in page goes straight to an account you already use, log out on that page
  and sign in with the other one. The account shows in the list as soon as it has signed in.
- **Open** starts a signed-in account in its own window. **Show** brings an open one forward.
  **Close** on a row or in the tray menu asks that profile to quit, including the main ChatGPT
  when selected explicitly. It waits for the profile's process and helpers to exit and reports
  a timeout without force-quitting. The account stays signed in. Other rows remain usable.
  If the window was hidden with **X**, **Show** asks ChatGPT to restore it through the same profile's launcher.
- **Open All** starts every signed-in account and the main ChatGPT. **Close All** quits the extra
  accounts and leaves the main ChatGPT running.
- The notification-area icon (next to the clock) lists the main ChatGPT and every account: one click opens it or
  brings it forward.
- **Settings**: keep running in the notification area, start with Windows, open every account at startup, share local
  Codex projects and chats between all windows.

### Plans and usage

Each signed-in account card lists the workspaces reported by ChatGPT. A separate **Profile** line
below the plans shows total local disk usage, even for a single workspace. Each plan with a reading
shows its last check in local time next to **as of**. The 5-hour and weekly figures show percentages
remaining and the time until reset. Both countdowns update every minute even for closed accounts,
using the last known reset times. When a timer reaches zero the card waits for a new limit reading.
Exact token balances are unavailable.

Select **Settings → This app → Use account colors around avatars** to add a ring around each
account's initials. The ring uses the same profile color as the alert. Profiles without a configured
color have a neutral avatar and no ring. The green Open indicator shows window status.

The manager uses the installed Codex app server to request workspace metadata and rate limits from OpenAI.
Opening a profile, signing in again or switching workspaces triggers a fresh limit check without waiting
for chat synchronization. When switching between Team and personal Plus, the selected workspace takes
precedence over the plan recorded at sign-in. The manager saves the matching reading as soon as it arrives,
so switching back keeps both sets of limits. It also checks active workspaces about every five minutes and updates
the countdown locally. A pending refresh keeps the last known reading visible. The manager never
switches workspaces automatically. Inactive workspaces show the last known reading with a timestamp, or a
prompt to switch to that workspace once. A workspace can appear as **Personal** or **Workspace** until
Codex provides a plan name. The local cache under `%USERPROFILE%\.chatgpt-multi-accounts\usage` stores
plan labels, limits, timestamps and hashed workspace identifiers. Chat messages are not used to calculate limits.

## Sharing local Codex projects and chats

Enable **Settings → Data → Share local Codex projects and chats between all windows**. Sharing is off by default.
Keep the manager running, including in the notification area. Version 0.1.1 checks for local changes in a
background task about every 2.5 seconds and schedules a full check every 45 seconds. Both open and closed
profiles participate. The footer shows the last sync check. Switching to another ChatGPT window also checks
for changes and retries pending work, starting with that profile. You can also choose **Settings → Data → Sync Now**.
**Show** starts a check before raising a running profile and waits at most 350 ms for that check.
A reply notification also schedules an early check. A long sync continues in the background.
Finish a turn before continuing the conversation on another account. A new profile first needs ChatGPT to
create its database.

- **Starting a closed profile** with **Open** or **Open All** requests the new chat screen while sharing
  is enabled. This avoids restoring the last conversation and holding its writer lock on startup.
  The manager passes `codex://threads/new` directly to the profile's launcher without sending a message.
  Showing a hidden window, clicking an alert and launching ChatGPT outside the manager are unchanged.
- **During sync**, the manager copies each missing conversation to the receiving profile. The chat file
  goes to the same place in its own folder (`sessions\YYYY\MM\DD\rollout-….jsonl`, compressed ones as they are), and
  the other window's row in the table `threads` of `state_5.sqlite` is added to its database, pointing at that copy.
  ChatGPT 26.1215 shows only the chats in that table, so this is what makes them appear.
- **Projects** (tables `projects` and `project_roots`) the window doesn't have are added too, and a copied chat goes
  into the window's own project for the same folder. Trusted folders in `config.toml` sync only while closed.
- **Project layout** follows the main profile initially when all three sharing options are on.
  Later reorders in any window propagate by folder. The manager aligns local project positions, sort preferences,
  expanded lists, and activity times for matching chats. It can fold an unused metadata-free duplicate with
  the same name and roots into the local project. Cloud projects remain account-specific.
- **Automatic history repair** checks the paginated turn and message indexes as well as the conversation files.
  The manager copies missing index rows from a compatible profile after verifying the file contents.
  When Codex retries a failed or interrupted turn in a second file, the manager keeps both files and verifies
  the link, byte offset and record count before switching profiles to the continuation. If a previous turn
  lacks an end event after an interruption, a later completed turn can still sync once the native index confirms
  the turn IDs, positions and statuses. The manager leaves the interrupted turn's status unchanged.
  The repeated-prompt rule below handles conflicting completed replies.
- **Renaming a chat** updates its local name, the name index (`session_index.jsonl`) and the sidebar.
  A new message isn't needed. If multiple profiles rename the same chat between syncs, only one name wins.
- **A chat continued in one window** reaches the others on sync. The app appends complete lines to their copy
  when their copy is the start of it (a compressed copy is replaced by the whole chat, and kept in
  `sharing\backups\<id>\replaced`).
- **Different answers to the same prompt** can be reconciled automatically for indexed, plain JSONL
  sessions. The manager checks the shared history byte for byte through the last common turn and
  compares the first user message on both branches. A branch must have more turns, more finished
  turns and more completed turns to replace a shorter history ending in a completed reply.
  File size and timestamps cannot break a tie. The shorter file is verified in
  `sharing\backups\<id>\branches` before replacement. The activity log records its name.
  A busy recipient waits for the writer lock. Unrelated prompts and ties stay separate.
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
- **Messages during a long turn** can reach another profile before the final answer. For compatible
  paginated histories the manager copies complete lines up to the byte offset committed in Codex's
  message index. It only appends to a matching prefix and never transfers ownership of a running task.
  Wait for the original turn to finish before sending a message on another account.
- **Busy conversations** wait until Codex releases its writer lock in the receiving window. The manager
  checks only the blocked lock files every half second and queues a retry with the released account
  first, even if the empty lock file remains on disk. Periodic scans cover missed releases. A live update always
  requires acquiring the writer lock again, even after a release event. A profile without compatible
  writer locks receives updates when closed. **Sync Now** lists the accounts holding up a retry.
  The manager never restarts ChatGPT to refresh a view.
  To release idle threads as soon as the last client unsubscribes, set
  [`thread_unload_delay_secs = 0`](https://learn.chatgpt.com/docs/config-file/config-reference)
  at the top level of the relevant profile's `config.toml`. This applies to newly loaded threads.
  ChatGPT can keep a previously viewed chat loaded for hours after you switch away. The manager
  cannot force that window to unsubscribe or interrupt a running task.
  A pending history update appears on the receiving account's row. A loaded sender can still
  publish a completed reply, including large command results after its last turn. Allow the
  receiving account to release the chat before continuing it there.
- **Resuming the same conversation** in two windows can add different settings to each local file.
  If the prior turns match, the manager can append a completed turn to an uncompressed chat.
  Paginated indexes require matching byte offsets, so the receiving file can be backed up and replaced
  with the verified complete copy. Other conflicts follow the repeated-prompt rule above.
- **Continued chats** can keep syncing when ChatGPT compresses their older history. If a failed turn
  has only late command results after its end, the manager saves that file under `backups\<id>\resumed`
  and adopts the longer verified history with its turn index. An index conflict in one chat does
  not block unrelated updates.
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
- Each window keeps its own writable history and indexes. A lock on a single thread cannot isolate
  profile-specific paths, read receipts or native database maintenance. Keep the profile folders separate.
  On NTFS, you can enable Windows compression on `sessions`, `archived_sessions` and the manager's
  `sharing\backups` folder. New files inherit compression. Live sync retries plain rollout files
  skipped while busy, one per profile per pass, when both the session root and the containing folder
  are marked for compression. It leaves live SQLite files alone. Profile sizes include NTFS savings.
  To revert, clear the compression attribute on the directories and their contents with enough free space.
- ChatGPT doesn't document its databases. A table or column this needs that isn't there is skipped, with a line in the
  activity log, and the window opens as it is.

### Account alerts

**Settings → This app → Show clickable account alerts** is on by default. While the manager runs,
it looks for notification records in local ChatGPT desktop logs. Its alerts show the account name or
number and follow the profile's desktop colors. When available, a local chat title and a short preview
of a completed answer appear on the banner. Turn off **Show chat titles and reply previews** to use
generic messages. The manager does not write previews to the activity log. Click the banner to raise
the issuer's existing window. For a known local conversation the manager passes its UUID to the
running profile through the ChatGPT launcher. It verifies the profile and checks for an active
local chat first. Generic test alerts and events without a conversation ID only raise the window.
Showing, stacking and dismissing banners leave keyboard focus in the current window.
Closing the account also dismisses its alerts. To test activation without sending a message,
open an extra account and choose **Test account alert** in its menu.

After a banner click, the manager waits for the issuing window to come forward and checks
that ChatGPT selected the conversation from the alert. It uses Windows UI Automation to
invoke ChatGPT's **Scroll to bottom** button and checks again while replies finish loading.
It sends no keystrokes and leaves the draft alone. Switching windows or conversations
stops the check. If the conversation cannot be confirmed or ChatGPT doesn't expose a
unique supported button, the manager leaves the scroll position alone. Test alerts only
raise the account window.

If ChatGPT finishes a local task without requesting a desktop banner, the manager checks
the running profile's recent Codex execution records and its completed turn index. The thread
and turn IDs must match. A synchronized copy of the conversation alone cannot trigger an alert.
The manager waits briefly for the normal banner and suppresses duplicates. This also covers
resumed conversations stored in a second file. These alerts can appear while ChatGPT is in
the foreground. Disable **Show clickable account alerts** to stop the checks and banners.

For cloud conversations the manager looks for a completed explicit update in the issuing
window's desktop log and a recent matching entry in that profile's ChatGPT catalog. This
works even with a hidden window. History reloads and updates for ongoing tasks are ignored.
These banners can show a conversation title and raise the issuing window. They scroll
only if that cloud conversation is already selected. They don't include cloud message
text or navigate to another conversation. If the desktop app omits
the update or the catalog entry, the manager cannot confirm the reply.

To avoid opening an extra default ChatGPT window from a Windows banner, keep account alerts enabled
and turn off **ChatGPT** under **Windows Settings → System → Notifications**. Leave notifications
enabled inside ChatGPT so that the desktop app can still report events. This Windows preference affects
every account and all native ChatGPT notifications for the current Windows user. The manager only shows
supported local account events while it is running. To undo the change, turn **ChatGPT** back on
in Windows Settings.

The manager also handles clicks on native ChatGPT notifications while it is running. It matches a click
to its sender using a temporary digest of the notification ID in memory. A click can also start a separate
default ChatGPT browser through Windows. For up to eight seconds the manager checks for that window taking
focus and tries to bring the original account back. It never clicks approval buttons, closes a browser
or disables Windows notifications.

If ChatGPT omits the click record, the manager can check the existing Windows push notification event log
for the ChatGPT package after the notification service opens a new default window. A unique delivery record
and an open sender are required. The manager leaves ambiguous activations alone. Windows may still open
the default browser or limit foreground activation to flashing a taskbar button. In that case click the
account alert shown by the manager.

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
| Bringing a copy forward | `NSRunningApplication.activate` | Focus the profile's visible, interactive window by process ID. For a hidden or minimized window, let ChatGPT restore it through the same profile launcher. |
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
dotnet run --project windows\CoreTests -- --notice-focus  # focus, clicks and concurrent row actions on an isolated test desktop
dotnet run --project windows\CoreTests -- --real    # adds, opens, brings forward, closes and removes two throwaway accounts
```

Needs the .NET 8 SDK. NuGet packages: `System.Management` (reading ChatGPT's command lines) and `ZstdSharp.Port` (MIT;
reading the chats ChatGPT compresses). `windows\scripts\make-icon.ps1` makes `AppIcon.ico` from
`assets/icon/AppIcon-1024.png`.

```powershell
powershell -ExecutionPolicy Bypass -File windows\scripts\inspect-codex.ps1   # how ChatGPT keeps local projects and chats here (read-only)
```
