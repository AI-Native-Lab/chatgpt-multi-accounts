# How ChatGPT Multi-Accounts works

The rules the app and the `chatgpt-multi` command follow, and what they read and write. Everything here was checked against ChatGPT 26.1013 (`com.openai.codex`, the ChatGPT desktop app that includes Codex) on macOS 26.

## The ChatGPT app

ChatGPT for macOS is an Electron app running on OpenAI's own Chromium-based runtime ("Owl"). Its main process is `ChatGPT.app/Contents/MacOS/ChatGPT`; renderers, the GPU process and the bundled `codex` app server run as helpers. It keeps its data in two folders:

| Folder | Holds | Chosen by |
|--------|-------|-----------|
| `~/.codex` | `auth.json` (the sign-in), `config.toml` (settings, including the app's own under `[desktop]`), local threads and history, plugins, sockets | `CODEX_HOME` |
| `~/Library/Application Support/Codex` | Chromium's profile: cookies, caches, local storage, `SingletonLock` | `CODEX_ELECTRON_USER_DATA_PATH` and `--user-data-dir` |

ChatGPT reads `CODEX_ELECTRON_USER_DATA_PATH` at startup and, when it is set, takes its single-instance lock in that folder and keeps the given `CODEX_HOME` even after it loads the login shell's environment. On macOS it holds no lock at all on its usual folders. So a copy started on other folders runs next to the main one.

One detail matters: Chromium's own process singleton runs before ChatGPT's code and uses the default folder unless it is given `--user-data-dir`. Without the switch, a second copy prints "Opening in existing browser session", hands its command line to the copy already running and exits.

## Opening an account

An account's copy is started through LaunchServices, so macOS treats it as ChatGPT (its permissions, its Dock icon), not as part of this app:

```bash
open -n -a /Applications/ChatGPT.app \
  --env CODEX_HOME=~/.chatgpt-multi-accounts/<id>/codex \
  --env CODEX_ELECTRON_USER_DATA_PATH=~/.chatgpt-multi-accounts/<id>/data \
  --env CODEX_SPARKLE_ENABLED=false \
  --args --user-data-dir=~/.chatgpt-multi-accounts/<id>/data
```

The paths are absolute in practice. `CODEX_SPARKLE_ENABLED=false` leaves update checks to the main ChatGPT. Variables this process inherited that start with `CODEX_`, `ELECTRON_` or `CMA_` are left out, so running the command inside a ChatGPT or editor terminal can't point a copy at the wrong folder (or, with `ELECTRON_RUN_AS_NODE`, stop it from opening a window).

The app then waits until the copy's process shows (up to 20 seconds) and reports it as open.

## Telling the copies apart

The app lists every process whose executable is `Contents/MacOS/ChatGPT` inside a bundle with the identifier `com.openai.codex`, and reads its command line and environment with `sysctl(KERN_PROCARGS2)`:

- no `--user-data-dir` and no `CODEX_ELECTRON_USER_DATA_PATH`: the **main ChatGPT**;
- `--user-data-dir` naming an account's `data` folder: **that account's copy**;
- anything else (a copy someone started on other folders, or one whose command line can't be read): left alone.

**Close** asks only that process to quit, through `NSRunningApplication.terminate()` (like ⌘Q in its window), falling back to `SIGTERM`, which Chromium also handles as a normal quit. It waits up to 30 seconds and never force-quits. The main ChatGPT is never asked to quit.

## Who an account is

ChatGPT saves its sign-in in `<CODEX_HOME>/auth.json` (`cli_auth_credentials_store = "file"`, its default): OAuth tokens and an ID token. The app decodes only the ID token's payload (the JWT's middle part, without checking its signature, since it only labels the list) for `email`, `name` and, under `https://api.openai.com/auth`, `chatgpt_plan_type`, `chatgpt_user_id` and `chatgpt_account_id` (the workspace). The tokens themselves are never copied, sent or shown.

Two folders with the same user and workspace are the same ChatGPT account; the app marks the later one ("Same as main", "Duplicate"), since that is rarely what was meant. The same person in two workspaces (say, personal and a Team workspace) counts as two accounts.

## Two app-wide ChatGPT settings

Every copy runs the same `ChatGPT.app`, and a few things ChatGPT does at startup act on the whole Mac. Two of them would let a new account's copy undo the main ChatGPT's choices, so the app looks after them.

### The Dock icon

ChatGPT's **Dock icon** setting (`dock-icon-preference` under `[desktop]` in `config.toml`) is applied to the app bundle itself, through its `launch-services-helper` and the `DockIconPreference` keys of `com.openai.codex` preferences. A copy on a new folder has no `config.toml`, so it would put the default icon back for every copy.

Before each start, the app copies the main ChatGPT's `dock-icon-preference` line into the account's `config.toml` (or removes it there when the main ChatGPT has none). Only that line changes; every other setting and table in the account's `config.toml` is kept as it is.

### The browser extension

ChatGPT's browser extension (ChatGPT for Chrome, also in Edge, Brave, Vivaldi, Opera and Chromium) reaches the app through a native-messaging host named `com.openai.codexextension`. About half a minute after it starts, every copy of ChatGPT:

- rewrites that host's manifest in each browser's `NativeMessagingHosts` folder to point at its own copy of the host, inside its `CODEX_HOME`;
- adds an entry for itself to the registry all copies share, `~/Library/Application Support/OpenAI/Codex/chrome-native-hosts-v2.json`.

The copy that started last would take the extension over. So, every two seconds while an account's copy runs (in the app), and for two minutes after `add` or `open` (in the command), the app:

1. reads the main ChatGPT's own registry, `~/.codex/chrome-native-hosts-v2.json`, for the main ChatGPT's host;
2. points every manifest of that host back at it, if the manifest points inside `~/.chatgpt-multi-accounts` (the rest of the manifest is kept);
3. takes the entries whose `codexHome` is inside `~/.chatgpt-multi-accounts` out of the shared registry.

Nothing else in those files changes, and nothing changes at all if the main ChatGPT never set the extension up. The activity log records each fix. `chatgpt-multi doctor` reports whether the extension is paired with the main ChatGPT.

## Socket paths

ChatGPT creates Unix sockets inside both folders; the longest is `<CODEX_HOME>/app-server-control/app-server-control.sock`. macOS allows 103 bytes for a socket path, so each account lives in `~/.chatgpt-multi-accounts/<id>`, with `<id>` six lowercase letters and digits. The app refuses to add an account whose folders would be too long and says so; `CMA_HOME` moves the accounts elsewhere.

## Sharing local Codex chats (Windows)

An option in Settings. Each copy of ChatGPT 26.1215 shows only the chats in its own database (`state_5.sqlite`, table
`threads`, with each chat file's full path). Each window keeps its own chat files. The manager copies missing chats
and projects, points database rows at local files and appends completed history where the prefixes match.

In 0.1.1 the serial background queue checks committed thread fields, rollout sizes, modification times and
the name index about every four seconds. It coalesces writes, retries busy conversations and periodically
performs a full scan. **Sync Now** requests an immediate pass. Profiles are also refreshed at startup and on exit
of a ChatGPT process. The manager can run in the notification area.

For running windows the manager takes committed snapshots and database backups with the SQLite online backup
API. It coordinates with [Codex thread writers](https://github.com/openai/codex/blob/main/codex-rs/rollout/src/writer_lock.rs)
using nonblocking locks under `thread-writer-locks`. A busy destination waits. A loaded source can publish a
completed turn. Inside the SQLite transaction the manager checks the expected row before committing the change.
The live name index is appended under its own lock. ChatGPT controls when its visible view reloads.

The manager checks all profiles for repeated imports before copying conversations. It reads
`external_agent_session_imports.json` to link different thread IDs to the same source, including sessions with
no first message in the database. For older imports without that record it checks the working directory and
first message. It reads plain and compressed histories, comparing user and assistant messages in order.

The longest matching continuation wins, with ties resolved by creation time and then ID. A shorter history must
contain both sides of the conversation and match the start of the longer history. Forks, divergent histories and
archived copies stay separate. Only after verifying the replacement in the receiving profile does the manager
remove the extra thread row and move the file to backups. ChatGPT manages its own import history. A new
import can briefly reappear until the next sync.

ChatGPT can leave removed IDs in the sidebar and skip imports that have an empty first message. The manager
backs up the separate SQLite catalog in `sqlite/codex.db` before updating the local host's rows in
`local_thread_catalog`. A transaction adds missing active chats with valid files and removes obsolete
IDs for verified replacements. A change to a thread name or its entry in `session_index.jsonl` updates
the database and sidebar even without a new message. The manager compares fingerprints between runs,
preferring the latest dated index entry at first sync. Other hosts and unrelated rows stay unchanged.

ChatGPT's indexed history query can skip a chat with an empty `threads.preview`. For an active top-level
import verified against the import index, the manager can fill an empty preview from its existing title.
The original messages, `first_user_message` and any nonempty preview stay intact.

The manager updates the catalog's activity and recency times in seconds and uses each profile's local
project IDs. It advances the local observation sequence and, where supported, the catalog revision in
the same transaction. For live copies the next native scan can confirm the published title even when
two replies have the same timestamp. Unchanged passes leave the revision alone. ChatGPT 26.1215 requests
a catalog scan when its window regains focus. That scan can refresh chat summaries, but only ChatGPT
can reload a transcript held in memory. The manager never changes focus or forces a window reload.

With live sharing enabled, the manager samples the foreground process ID and checks it against its
known ChatGPT profiles. Entering one of those windows requests an early check on the serial sync queue.
The foreground profile gets updates first. The order used to choose the source of a change stays the same.
An idle switch requires no writes. A pending writer lock gets an early retry even if no files changed.

Resuming a local chat may append a profile-specific `thread_settings_applied` event. For two plain
rollouts with the same session ID, a second comparison can skip these events when the ordinary byte
comparison fails. It accepts only a matching history followed by complete turns at a turn boundary.
If the receiving file has a newer timestamp, it must end in a settings record and keeps its timestamp.
The existing receiving file stays intact up to its original length. Restore and deletion checks still
require byte-for-byte matches.

Two opt-in settings extend sharing. Archiving moves the rollout between the dated sessions folder and
`archived_sessions`, updates the local path and archive fields, and reconciles the sidebar. Deletion sync
starts with a baseline for each profile. Missing databases, missing files alone, an empty multi-chat
profile after a reset, and old deletions do not signal a deletion. A live deletion needs a second observation
at least four seconds later, a released writer lock, a check of both rollout directories and a final row check.
Each replica removed by the manager has its own recovery copy and thread row. Disabling an option uses the journal
to undo propagated changes where possible. The original user deletion may be permanent. When both options are enabled,
the manager also propagates pins, project assignments and section order using local project and section IDs.

Some development builds shared the main profile's chat folders through directory junctions.
Users of those builds can [migrate back to separate folders](../windows/README.md#migrating-from-shared-folders)
and use **Clean Up After Sharing** to remove leftover copies.

## Files

```
~/.chatgpt-multi-accounts/                     (mode 700)
  accounts.json        {"version": 1, "accounts": [{"id": "k3f9q2", "name": "Work", "addedAt": "2026-10-22T15:30:00"}]}
  <id>/codex/          the account's CODEX_HOME
  <id>/data/           the account's Chromium profile
  activity.log         one line per change
  .lock                held while the app or the command changes something, so they never do so at once
  .guard.lock          held by the command's browser-extension guard; .guard-until is its deadline
  sharing/             Windows only, after sharing chats was used: backups, what each window had, chats set aside
    sync/<id>.json      known threads, replacement IDs, projects, removals and reported conflicts
    sync/messages.json  file paths, sizes, modification times and message hashes for duplicate checks
    changes.json        name and placement fingerprints, pending changes and per-profile recovery records
    backups/<id>/       last five database backups and copies of changed configuration files
      duplicates/       original files of repeated imports, under their relative sessions paths
      replaced/         compressed files saved when a chat continues in another window
      deleted/          retained rollouts and thread rows for deletion recovery
```

An account without a `name` is shown by its email. Removing an account moves its folder to the Trash.

## What this app never does

- quit, restart or change the main ChatGPT, or write to `~/.codex` or `~/Library/Application Support/Codex` (the one
  exception is sharing local Codex chats on Windows, which writes there only while the main ChatGPT isn't running, and
  cleaning up after the old way of sharing);
- copy, move or read the value of a token;
- send anything over the network;
- force-quit a process.

## Settings for tests

`CMA_HOME`, `CMA_MAIN_CODEX_HOME`, `CMA_MAIN_DATA`, `CMA_APP`, `CMA_APP_SUPPORT` and `CMA_TRASH` point the command at other folders. `CMA_FAKE_APP` replaces ChatGPT with a pretend one made of files (see `FileChatGPTControl`), which the end-to-end tests use.
