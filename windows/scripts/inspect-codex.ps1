# Shows how ChatGPT keeps local Codex projects and chats on this PC: the main ChatGPT's folder and every account's.
# Used to check that sharing chats between accounts (Settings > Data) matches this ChatGPT version.
#
# Read-only: it changes nothing. It never reads auth.json, and prints no chat, title, token or setting value: only
# file counts, sizes, key and column names, the shape of values, and a few of ChatGPT's own switches (such as
# history_mode). Accounts and ids are shown as short hashes, folders as <folder>, your user folder as %USERPROFILE%.
# To read ChatGPT's databases while it runs, it copies each one to a temporary folder and deletes the copy after.
#
# Run in PowerShell, from the repository folder:
#   powershell -ExecutionPolicy Bypass -File windows\scripts\inspect-codex.ps1 > codex-inspect.txt
param(
    [string]$MainCodexHome = $(if ($env:CMA_MAIN_CODEX_HOME) { $env:CMA_MAIN_CODEX_HOME } else { Join-Path $env:USERPROFILE '.codex' }),
    [string]$AccountsHome = $(if ($env:CMA_HOME) { $env:CMA_HOME } else { Join-Path $env:USERPROFILE '.chatgpt-multi-accounts' }),
    # SQLite comes with Windows 10 and 11 as winsqlite3.dll.
    [string]$SqliteLibrary = 'winsqlite3.dll'
)
$ErrorActionPreference = 'Continue'
$pathPattern = '^([A-Za-z]:[\\/]|\\\\|/)'
$idPattern = '^[0-9A-Za-z_-]*[0-9a-f]{8}-?[0-9a-f]{4}-?[0-9a-f]{4}-?[0-9a-f]{4}-?[0-9a-f]{12}$'
# Keys whose values are worth showing in more depth: where ChatGPT may keep projects and their chats.
$deepPattern = 'project|workspace|thread|root|pinned|atom|owner|order|recent|sidebar|folder'

function Mask([string]$text) {
    if ($null -eq $text) { return '' }
    if ($env:USERPROFILE) { $text = $text -replace [regex]::Escape($env:USERPROFILE), '%USERPROFILE%' }
    if ($env:USERNAME) { $text = $text -replace [regex]::Escape($env:USERNAME), '<user>' }
    if ($AccountsHome -and $text.Contains('.chatgpt-multi-accounts')) {
        $text = $text -replace '(\.chatgpt-multi-accounts[\\/])[a-z0-9]{6}([\\/])', '$1<account>$2'
    }
    # Accounts are often named after their email.
    $text = $text -replace '[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}', '<email>'
    return $text
}

function Say([string]$text) { Write-Output (Mask $text) }

# A short, stable stand-in for an id: the same id shows the same six characters in every folder.
function Hash6([string]$text) {
    $sha = [System.Security.Cryptography.SHA256]::Create()
    try { $bytes = $sha.ComputeHash([Text.Encoding]::UTF8.GetBytes($text)) }
    finally { $sha.Dispose() }
    return '#' + (($bytes[0..2] | ForEach-Object { $_.ToString('x2') }) -join '')
}

# A key or name with folders, ids and hashes in it replaced, so only its kind shows.
function MaskName([string]$name) {
    if ($name -match '^\s*[\[{]' -or $name -match '[\r\n]') { return Hash6 $name }
    $n = $name -replace '[A-Za-z]:[\\/][^"''\s,;]*', '<folder>'
    $n = $n -replace '[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}', '<id>'
    $n = $n -replace '[0-9a-fA-F]{24,}', '<hash>'
    # Account ids such as user-AbC123…: letters and digits mixed, 16 or more of them.
    $n = $n -replace '(?<![A-Za-z0-9])(?=[A-Za-z0-9]*[0-9])(?=[A-Za-z0-9]*[A-Za-z])[A-Za-z0-9]{16,}(?![A-Za-z0-9])', '<id>'
    return $n
}

# The shape of a JSON value, without its contents.
function Shape($value, [int]$depth) {
    if ($null -eq $value) { return 'null' }
    if ($value -is [string]) {
        if ($value -match $pathPattern) { return 'string(folder)' }
        if ($value -match $idPattern) { return 'string(id)' }
        return "string($($value.Length))"
    }
    if ($value -is [bool]) { return 'bool' }
    if ($value -is [ValueType]) { return 'number' }
    if ($value -is [System.Array]) {
        if ($value.Count -eq 0) { return 'list(0)' }
        if ($depth -le 0) { return "list($($value.Count))" }
        return "list($($value.Count)) of " + (Shape $value[0] ($depth - 1))
    }
    if ($value -is [System.Management.Automation.PSCustomObject]) {
        $props = @($value.PSObject.Properties)
        if ($props.Count -eq 0) { return 'object(0)' }
        if ($depth -le 0) { return "object($($props.Count))" }
        # An object whose keys are all folders or ids is a map: show one entry's shape.
        $byFolder = @($props | Where-Object { $_.Name -match $pathPattern }).Count
        $byId = @($props | Where-Object { $_.Name -match $idPattern }).Count
        if ($byFolder -eq $props.Count) { return "map($($props.Count)) folder -> " + (Shape $props[0].Value ($depth - 1)) }
        if ($byId -eq $props.Count) { return "map($($props.Count)) id -> " + (Shape $props[0].Value ($depth - 1)) }
        $shown = $props | Select-Object -First 20 | ForEach-Object { "$(MaskName $_.Name): " + (Shape $_.Value ($depth - 1)) }
        $more = if ($props.Count -gt 20) { ", ...($($props.Count) keys)" } else { '' }
        return '{ ' + ($shown -join ', ') + $more + ' }'
    }
    return $value.GetType().Name
}

# A switch's value as it is when it is short and plain (true, rollout, user...), else its shape.
function Small($value) {
    if ($null -eq $value) { return '(missing)' }
    if ($value -is [bool] -or $value -is [ValueType]) { return "$value" }
    if ($value -is [string] -and $value.Length -le 24 -and $value -match '^[A-Za-z0-9_. -]*$' -and $value -notmatch $idPattern -and $value -notmatch '[A-Za-z0-9]{16,}') { return $value }
    return Shape $value 1
}

function Tally([hashtable]$counts, [string]$key) {
    if ($counts.ContainsKey($key)) { $counts[$key]++ } else { $counts[$key] = 1 }
}

function SayTally([string]$indent, [string]$label, [hashtable]$counts) {
    if ($counts.Count -eq 0) { return }
    $parts = $counts.GetEnumerator() | Sort-Object Value -Descending | Select-Object -First 10 | ForEach-Object { "$($_.Key) $($_.Value)" }
    $more = if ($counts.Count -gt 10) { ", ...($($counts.Count) values)" } else { '' }
    Say "$indent${label}: $($parts -join ', ')$more"
}

function LinkInfo([string]$path) {
    $item = Get-Item -LiteralPath $path -Force -ErrorAction SilentlyContinue
    if ($null -eq $item) { return 'missing' }
    if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) {
        $target = $item.Target
        if ($target -is [System.Array]) { $target = $target[0] }
        return "link ($($item.LinkType)) to $target"
    }
    return 'folder'
}

function ChatFolder([string]$codexHome, [string]$name) {
    $path = Join-Path $codexHome $name
    $info = LinkInfo $path
    if ($info -eq 'missing') { Say "    ${name}: missing"; return }
    $files = @(Get-ChildItem -LiteralPath $path -Recurse -File -Force -ErrorAction SilentlyContinue)
    $chats = @($files | Where-Object { $_.Name -like 'rollout-*.jsonl' })
    $compressed = @($files | Where-Object { $_.Name -like 'rollout-*.jsonl.zst' })
    $mb = [math]::Round((($files | Measure-Object -Property Length -Sum).Sum) / 1MB, 1)
    Say "    ${name}: $info; $($chats.Count) chat files, $($compressed.Count) compressed (.zst), $($files.Count) files, $mb MB"
    $other = @($files | Where-Object { $_.Name -notlike 'rollout-*.jsonl' -and $_.Name -notlike 'rollout-*.jsonl.zst' } |
        Select-Object -ExpandProperty Extension -Unique)
    if ($other.Count -gt 0) { Say "      other files: $($other -join ', ')" }
    # The same chat both plain and compressed.
    $plainNames = @{}
    foreach ($c in $chats) { $plainNames[$c.FullName] = $true }
    $both = @($compressed | Where-Object { $plainNames.ContainsKey($_.FullName.Substring(0, $_.FullName.Length - 4)) }).Count
    if ($both -gt 0) { Say "      $both chats are there both plain and compressed" }
    $sample = if ($chats.Count -gt 0) { $chats[0] } elseif ($compressed.Count -gt 0) { $compressed[0] } else { $null }
    if ($sample) {
        $parts = @($sample.FullName.Substring($path.Length) -split '[\\/]' | Where-Object { $_ })
        $folders = @($parts | Select-Object -First ($parts.Count - 1) | ForEach-Object { if ($_ -match '^\d{2,4}$') { $_ } else { '<folder>' } })
        Say "      layout: $($folders.Count) folders deep, e.g. $(($folders + 'rollout-<time>-<id>.jsonl') -join '\')"
    }
    if ($chats.Count -eq 0) { return }

    # The first line of every plain chat file: what kind of chat it is and which account made it.
    $keys = @{}; $scoped = @{}; $mode = @{}; $threadSource = @{}; $source = @{}; $creatorAccount = @{}; $creatorUser = @{}; $versions = @{}
    foreach ($chat in $chats) {
        try {
            $line = Get-Content -LiteralPath $chat.FullName -TotalCount 1 -ErrorAction Stop
            $meta = $line | ConvertFrom-Json -ErrorAction Stop
            $payload = $meta.payload
            Tally $keys ((@($payload.PSObject.Properties.Name)) -join ', ')
            Tally $scoped (Small $payload.account_scoped)
            Tally $mode (Small $payload.history_mode)
            Tally $threadSource (Small $payload.thread_source)
            Tally $source "$(Small $payload.source)/$(Small $payload.originator)"
            Tally $versions (Small $payload.cli_version)
            Tally $creatorAccount $(if ($payload.creator_account_id) { Hash6 ([string]$payload.creator_account_id) } else { '(missing)' })
            Tally $creatorUser $(if ($payload.creator_user_id) { Hash6 ([string]$payload.creator_user_id) } else { '(missing)' })
        } catch { Tally $keys 'not readable as JSON' }
    }
    Say "      first lines ($($chats.Count) chats):"
    foreach ($k in $keys.Keys) { Say "        payload keys ($($keys[$k])): $k" }
    SayTally '        ' 'account_scoped' $scoped
    SayTally '        ' 'history_mode' $mode
    SayTally '        ' 'thread_source' $threadSource
    SayTally '        ' 'source/originator' $source
    SayTally '        ' 'cli_version' $versions
    SayTally '        ' 'creator_account_id' $creatorAccount
    SayTally '        ' 'creator_user_id' $creatorUser
}

$sqliteSource = @'
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

public sealed class CmaBlob { public long Length; public CmaBlob(long length) { Length = length; } }

public static class CmaSqlite
{
    const string Lib = "LIBRARY";
    [DllImport(Lib, CallingConvention = CallingConvention.Winapi)] static extern int sqlite3_open_v2(byte[] name, out IntPtr db, int flags, IntPtr vfs);
    [DllImport(Lib, CallingConvention = CallingConvention.Winapi)] static extern int sqlite3_close(IntPtr db);
    [DllImport(Lib, CallingConvention = CallingConvention.Winapi)] static extern int sqlite3_prepare16_v2(IntPtr db, [MarshalAs(UnmanagedType.LPWStr)] string sql, int bytes, out IntPtr stmt, IntPtr tail);
    [DllImport(Lib, CallingConvention = CallingConvention.Winapi)] static extern int sqlite3_step(IntPtr stmt);
    [DllImport(Lib, CallingConvention = CallingConvention.Winapi)] static extern int sqlite3_finalize(IntPtr stmt);
    [DllImport(Lib, CallingConvention = CallingConvention.Winapi)] static extern int sqlite3_column_count(IntPtr stmt);
    [DllImport(Lib, CallingConvention = CallingConvention.Winapi)] static extern int sqlite3_column_type(IntPtr stmt, int i);
    [DllImport(Lib, CallingConvention = CallingConvention.Winapi)] static extern long sqlite3_column_int64(IntPtr stmt, int i);
    [DllImport(Lib, CallingConvention = CallingConvention.Winapi)] static extern double sqlite3_column_double(IntPtr stmt, int i);
    [DllImport(Lib, CallingConvention = CallingConvention.Winapi)] static extern IntPtr sqlite3_column_text16(IntPtr stmt, int i);
    [DllImport(Lib, CallingConvention = CallingConvention.Winapi)] static extern int sqlite3_column_bytes(IntPtr stmt, int i);
    [DllImport(Lib, CallingConvention = CallingConvention.Winapi)] static extern IntPtr sqlite3_errmsg16(IntPtr db);

    // Rows of a query on a copy of a database. Opened for writing only so SQLite can apply the copied
    // write-ahead log (-wal) to the copy.
    public static List<object[]> Query(string file, string sql)
    {
        IntPtr db;
        int rc = sqlite3_open_v2(Encoding.UTF8.GetBytes(file + "\0"), out db, 2, IntPtr.Zero);
        try
        {
            if (rc != 0) throw new Exception("can't open: " + Error(db));
            IntPtr stmt;
            if (sqlite3_prepare16_v2(db, sql, -1, out stmt, IntPtr.Zero) != 0) throw new Exception(Error(db));
            var rows = new List<object[]>();
            try
            {
                while (true)
                {
                    int step = sqlite3_step(stmt);
                    if (step == 101) break;
                    if (step != 100) throw new Exception(Error(db));
                    int n = sqlite3_column_count(stmt);
                    var row = new object[n];
                    for (int i = 0; i < n; i++)
                    {
                        switch (sqlite3_column_type(stmt, i))
                        {
                            case 1: row[i] = sqlite3_column_int64(stmt, i); break;
                            case 2: row[i] = sqlite3_column_double(stmt, i); break;
                            case 3: row[i] = Marshal.PtrToStringUni(sqlite3_column_text16(stmt, i)); break;
                            case 4: row[i] = new CmaBlob(sqlite3_column_bytes(stmt, i)); break;
                            default: row[i] = null; break;
                        }
                    }
                    rows.Add(row);
                }
            }
            finally { sqlite3_finalize(stmt); }
            return rows;
        }
        finally { if (db != IntPtr.Zero) sqlite3_close(db); }
    }

    static string Error(IntPtr db) { return db == IntPtr.Zero ? "no database" : Marshal.PtrToStringUni(sqlite3_errmsg16(db)); }
}
'@

$script:sqliteTried = $false
$script:sqliteReady = $false
$script:sqliteError = ''
# Whether SQLite can be used here. Prints nothing: a function's output is its result.
function SqliteReady {
    if ($script:sqliteTried) { return $script:sqliteReady }
    $script:sqliteTried = $true
    try {
        if (-not ('CmaSqlite' -as [type])) { Add-Type -TypeDefinition ($sqliteSource.Replace('"LIBRARY"', '"' + $SqliteLibrary + '"')) -ErrorAction Stop }
        [void][CmaSqlite]::Query(':memory:', 'SELECT 1')
        $script:sqliteReady = $true
    } catch { $script:sqliteError = $_.Exception.Message }
    return $script:sqliteReady
}

function Quote([string]$name) { return '"' + $name.Replace('"', '""') + '"' }

# What a stored value is, without the value: JSON is shown by its shape.
function ValueShape($value, [int]$depth) {
    if ($null -eq $value) { return 'null' }
    if ($value -is [CmaBlob]) { return "blob($($value.Length))" }
    if ($value -is [ValueType]) { return 'number' }
    $text = [string]$value
    if ($text -match '^\s*[\[{]') {
        try { return 'json ' + (Shape ($text | ConvertFrom-Json -ErrorAction Stop) $depth) } catch { }
    }
    if ($text -match $pathPattern) { return 'text(folder)' }
    if ($text -match $idPattern) { return 'text(id)' }
    return "text($($text.Length))"
}

# Where a folder stored in a database is: in this window's folder, the main ChatGPT's, an account's or elsewhere.
function PlaceOf([string]$value, [string]$codexHome) {
    $v = $value -replace '^\\\\\?\\', ''
    if ($v.StartsWith($codexHome, [StringComparison]::OrdinalIgnoreCase)) { return 'this folder' }
    if ($v.StartsWith($MainCodexHome, [StringComparison]::OrdinalIgnoreCase)) { return "main ChatGPT's" }
    if ($v.StartsWith($AccountsHome, [StringComparison]::OrdinalIgnoreCase)) { return "an account's" }
    if ($v -match $pathPattern) { return 'elsewhere' }
    return 'not a folder'
}

function ImportCount($value) {
    if ($value -is [ValueType]) { return "$value" }
    if ($value -is [string] -and $value.TrimStart().StartsWith('[')) {
        try {
            # PS 5.1 and PS 7 enumerate a top-level JSON array differently.
            $wrapper = ('{"items":' + $value + '}') | ConvertFrom-Json -ErrorAction Stop
            return $wrapper.items.Count
        } catch { }
    }
    return ValueShape $value 0
}

function Database([string]$codexHome, [string]$relative, [hashtable]$catalog) {
    $file = Join-Path $codexHome $relative
    if (-not (Test-Path -LiteralPath $file)) { return }
    if (-not (SqliteReady)) { Say "    ${relative}: can't be read here ($script:sqliteError)"; return }
    $folder = Join-Path ([IO.Path]::GetTempPath()) ('cma-inspect-' + [guid]::NewGuid().ToString('N'))
    try {
        New-Item -ItemType Directory -Path $folder -ErrorAction Stop | Out-Null
        $copy = Join-Path $folder 'copy.sqlite'
        Copy-Item -LiteralPath $file -Destination $copy -ErrorAction Stop
        if (Test-Path -LiteralPath "$file-wal") { Copy-Item -LiteralPath "$file-wal" -Destination "$copy-wal" -ErrorAction Stop }
        $tables = [CmaSqlite]::Query($copy, "SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%' ORDER BY name")
        Say "    ${relative}: $($tables.Count) tables"
        foreach ($t in $tables) {
            $table = [string]$t[0]
            $q = Quote $table
            $count = [CmaSqlite]::Query($copy, "SELECT COUNT(*) FROM $q")[0][0]
            $columns = @([CmaSqlite]::Query($copy, "PRAGMA table_info($q)") | ForEach-Object { [string]$_[1] })
            Say "      $(MaskName $table) ($count rows): $($columns -join ', ')"
            if ($table -eq 'threads' -and $relative -like 'state_*.sqlite' -and $columns -contains 'id') {
                $catalog.ids = @{}
                foreach ($row in [CmaSqlite]::Query($copy, 'SELECT id FROM threads')) { $catalog.ids[[string]$row[0]] = $true }
                if ($columns -contains 'archived' -and $columns -contains 'source') {
                    $catalog.active = @{}
                    foreach ($row in [CmaSqlite]::Query($copy, "SELECT id FROM threads WHERE archived = 0 AND ltrim(source) NOT LIKE '{%'")) {
                        $catalog.active[[string]$row[0]] = $true
                    }
                }
                if ($columns -contains 'cwd' -and $columns -contains 'first_user_message') {
                    $where = "trim(first_user_message) <> ''"
                    if ($columns -contains 'archived') { $where += ' AND archived = 0' }
                    if ($columns -contains 'source') { $where += " AND ltrim(source) NOT LIKE '{%'" }
                    $query = "SELECT COUNT(*), COALESCE(SUM(n), 0) FROM (SELECT COUNT(*) AS n FROM threads WHERE $where GROUP BY lower(cwd), trim(first_user_message) HAVING COUNT(*) > 1)"
                    $groups = [CmaSqlite]::Query($copy, $query)[0]
                    Say "        repeated first messages in the same folder (active, nonempty): $($groups[0]) groups, $($groups[1]) threads"
                }
            }
            if ($table -eq 'local_thread_catalog' -and $null -ne $catalog.ids -and $columns -contains 'host_id' -and $columns -contains 'thread_id') {
                try {
                    $local = [CmaSqlite]::Query($copy, "SELECT c.thread_id FROM local_thread_catalog c JOIN local_thread_catalog_hosts h ON c.host_id = h.host_id WHERE h.host_kind = 'local'")
                    $ghosts = 0
                    foreach ($row in $local) {
                        if (-not $catalog.ids.ContainsKey([string]$row[0])) { $ghosts++ }
                        if ($null -ne $catalog.active) { $catalog.active.Remove([string]$row[0]) }
                    }
                    Say "        local sidebar: $($local.Count) rows, $ghosts missing from threads"
                    if ($null -ne $catalog.active) { Say "        active chats missing from local sidebar: $($catalog.active.Count)" }
                } catch { Say '        local sidebar: unknown schema' }
            }
            if ($table -eq 'external_agent_config_imports' -and $columns -contains 'successes' -and $columns -contains 'failures' -and $columns -contains 'completed_at_ms') {
                foreach ($row in [CmaSqlite]::Query($copy, 'SELECT successes, failures, completed_at_ms FROM external_agent_config_imports ORDER BY completed_at_ms DESC')) {
                    $time = if ($row[2] -is [ValueType]) { $row[2] } else { 'unknown' }
                    Say "        import: successes=$(ImportCount $row[0]), failures=$(ImportCount $row[1]), completed_at_ms=$time"
                }
            }
            if ($count -eq 0) { continue }
            # Whether each chat file a window lists is there: as named, only in the other form (.jsonl or .jsonl.zst),
            # or not at all.
            if ($table -eq 'threads' -and $columns -contains 'rollout_path') {
                $found = @{}
                foreach ($row in [CmaSqlite]::Query($copy, 'SELECT rollout_path FROM threads')) {
                    if ($row[0] -isnot [string]) { continue }
                    $p = $row[0] -replace '^\\\\\?\\', ''
                    $other = if ($p.EndsWith('.zst')) { $p.Substring(0, $p.Length - 4) } else { $p + '.zst' }
                    $kind = if ($p.EndsWith('.zst')) { 'compressed' } else { 'plain' }
                    $state = if (Test-Path -LiteralPath $p) { 'there' } elseif (Test-Path -LiteralPath $other) { 'only in the other form' } else { 'missing' }
                    Tally $found "$state ($kind)"
                }
                SayTally '        ' 'listed chat files' $found
            }
            foreach ($column in $columns) {
                $c = Quote $column
                if ($column -match 'path|cwd|root|dir|folder') {
                    $places = @{}
                    foreach ($row in [CmaSqlite]::Query($copy, "SELECT $c FROM $q LIMIT 20000")) {
                        if ($row[0] -is [string]) { Tally $places (PlaceOf $row[0] $codexHome) }
                    }
                    SayTally '        ' "$column, where" $places
                } elseif ($column -match 'account|owner|creator|scope|user|workspace|provider|source|mode|kind|type|archived') {
                    $values = @{}
                    foreach ($row in [CmaSqlite]::Query($copy, "SELECT $c, COUNT(*) FROM $q GROUP BY $c ORDER BY 2 DESC LIMIT 12")) {
                        $v = $row[0]
                        $label = if ($null -eq $v) { 'null' }
                            elseif ($v -is [ValueType]) { "$v" }
                            elseif ($column -notmatch 'user|owner|creator|account|message|title|workspace' -and $v -is [string] -and $v.Length -le 24 -and $v -match '^[A-Za-z_.-]*$') { $v }
                            elseif ($v -is [string]) { Hash6 $v }
                            else { ValueShape $v 0 }
                        $values[$label] = $row[1]
                    }
                    SayTally '        ' $column $values
                }
            }
            # A table of keys and values, as ChatGPT's own state may be kept: every key, and each value's shape.
            $keyColumn = $columns | Where-Object { $_ -match '^(key|name|id|atom|atom_key)$' } | Select-Object -First 1
            if ($keyColumn -and $columns.Count -le 6 -and $relative -like '*global-state*') {
                $rest = @($columns | Where-Object { $_ -ne $keyColumn })
                $select = (@($keyColumn) + $rest | ForEach-Object { Quote $_ }) -join ', '
                foreach ($row in [CmaSqlite]::Query($copy, "SELECT $select FROM $q ORDER BY 1 LIMIT 150")) {
                    $key = MaskName ([string]$row[0])
                    $depth = if ($key -match $deepPattern) { 4 } else { 1 }
                    $shapes = for ($i = 1; $i -lt $row.Count; $i++) { "$($rest[$i - 1])=$(ValueShape $row[$i] $depth)" }
                    Say "        ${key}: $($shapes -join '; ')"
                }
            }
        }
    } catch { Say "    ${relative}: not readable ($($_.Exception.GetType().Name))" }
    finally { Remove-Item -LiteralPath $folder -Recurse -Force -ErrorAction SilentlyContinue }
}

function Inspect([string]$label, [string]$codexHome) {
    Say ''
    Say "== ${label}: $codexHome"
    if (-not (Test-Path -LiteralPath $codexHome)) { Say '  missing'; return }
    $entries = Get-ChildItem -LiteralPath $codexHome -Force -ErrorAction SilentlyContinue | Sort-Object Name |
        ForEach-Object { if ($_.PSIsContainer) { $_.Name + '\' } else { $_.Name } }
    Say "  contains: $($entries -join ', ')"

    Say '  chats:'
    ChatFolder $codexHome 'sessions'
    ChatFolder $codexHome 'archived_sessions'

    $imports = Join-Path $codexHome 'external_agent_session_imports.json'
    if (Test-Path -LiteralPath $imports) {
        try {
            $indexData = Get-Content -LiteralPath $imports -Encoding UTF8 -Raw -ErrorAction Stop | ConvertFrom-Json -ErrorAction Stop
            Say "  external_agent_session_imports.json: $(Shape $indexData 3)"
        } catch { Say '  external_agent_session_imports.json: not readable' }
    }

    $migrations = Join-Path $codexHome 'rollout-migrations'
    if (Test-Path -LiteralPath $migrations) {
        $names = @(Get-ChildItem -LiteralPath $migrations -Force -ErrorAction SilentlyContinue | ForEach-Object { MaskName $_.Name })
        Say "  rollout-migrations: $(if ($names.Count) { $names -join ', ' } else { 'empty' })"
    }

    $index = Join-Path $codexHome 'session_index.jsonl'
    if (Test-Path -LiteralPath $index) {
        $lines = @(Get-Content -LiteralPath $index -ErrorAction SilentlyContinue)
        $keys = ''
        try { $keys = (@(($lines[0] | ConvertFrom-Json -ErrorAction Stop).PSObject.Properties.Name)) -join ', ' } catch { $keys = 'not JSON' }
        Say "  session_index.jsonl: $($lines.Count) lines; keys: $keys"
    } else { Say '  session_index.jsonl: missing' }

    $config = Join-Path $codexHome 'config.toml'
    if (Test-Path -LiteralPath $config) {
        $text = @(Get-Content -LiteralPath $config -ErrorAction SilentlyContinue)
        $headers = @($text | Where-Object { $_ -match '^\s*\[\s*projects' })
        $inline = @($text | Where-Object { $_ -match '^\s*projects\s*[.=]' })
        $trusted = @($text | Where-Object { $_ -match 'trust_level\s*=\s*.trusted.' })
        Say "  config.toml: $($headers.Count) [projects...] headers, $($inline.Count) top-level projects lines, $($trusted.Count) trusted"
        if ($headers.Count -gt 0) {
            # Only how the key is written: the quote and whether backslashes are doubled.
            $h = $headers[0].Trim()
            $quote = if ($h -match "projects\.'") { "single quotes ('C:\...')" } elseif ($h -match 'projects\."') { 'double quotes' } else { 'other' }
            $doubled = if ($h -match '\\\\') { ', backslashes doubled' } else { '' }
            Say "    keys written with $quote$doubled"
        }
        $tables = @($text | Where-Object { $_ -match '^\s*\[' -and $_ -notmatch '^\s*\[\s*projects' } | ForEach-Object { MaskName $_.Trim() } | Select-Object -Unique)
        if ($tables.Count) { Say "    other tables: $($tables -join ', ')" }
    } else { Say '  config.toml: missing' }

    foreach ($name in '.codex-global-state.json', '.codex-global-state.json.bak') {
        $file = Join-Path $codexHome $name
        if (-not (Test-Path -LiteralPath $file)) { Say "  ${name}: missing"; continue }
        $size = [math]::Round((Get-Item -LiteralPath $file -Force).Length / 1KB, 1)
        if ($name.EndsWith('.bak')) { Say "  ${name}: $size KB"; continue }
        try {
            $state = Get-Content -LiteralPath $file -Raw -ErrorAction Stop | ConvertFrom-Json -ErrorAction Stop
            Say "  ${name}: $size KB, keys:"
            foreach ($p in $state.PSObject.Properties) {
                $deep = if ($p.Name -match $deepPattern) { 4 } else { 0 }
                Say "    $(MaskName $p.Name): $(Shape $p.Value $deep)"
            }
        } catch { Say "  ${name}: $size KB, not readable as JSON" }
    }

    $databases = @(Get-ChildItem -LiteralPath $codexHome -Recurse -Depth 1 -File -Force -ErrorAction SilentlyContinue |
        Where-Object { $_.Name -match '\.(sqlite|db)(-wal|-shm)?$' } |
        ForEach-Object { "$($_.FullName.Substring($codexHome.Length).TrimStart('\', '/')) ($([math]::Round($_.Length / 1KB)) KB)" })
    Say "  databases: $(if ($databases.Count) { $databases -join ', ' } else { 'none' })"
    $catalog = @{}
    $stateDb = Get-ChildItem -LiteralPath $codexHome -Filter 'state_*.sqlite' -File | Where-Object { $_.BaseName -match '^state_\d+$' } |
        Sort-Object { [int]$_.BaseName.Substring(6) } -Descending | Select-Object -First 1
    foreach ($db in '.codex-global-state.sqlite', $stateDb.Name, 'thread_history_1.sqlite', (Join-Path 'sqlite' 'codex.db'), 'turn_metadata_1.sqlite') {
        if ($db) { Database $codexHome $db $catalog }
    }
}

Say "Codex inspection, $(Get-Date -Format 'yyyy-MM-dd HH:mm')"
Say "Windows $([Environment]::OSVersion.Version), PowerShell $($PSVersionTable.PSVersion)"
$package = $null
try { $package = Get-AppxPackage -Name 'OpenAI.Codex' -ErrorAction Stop | Select-Object -First 1 } catch { }
Say "ChatGPT (OpenAI.Codex): $(if ($package) { $package.Version } else { 'not found' })"
$running = @(Get-Process -Name 'ChatGPT' -ErrorAction SilentlyContinue).Count
Say "ChatGPT processes running: $running"
# Which of them the app takes for the main ChatGPT: a process without --type= (not a helper) and without
# --user-data-dir. One whose command line can't be read counts as the main ChatGPT too.
try {
    $roles = @{}
    foreach ($p in @(Get-CimInstance Win32_Process -Filter "Name = 'ChatGPT.exe'" -ErrorAction Stop)) {
        $cmd = [string]$p.CommandLine
        $exe = [string]$p.ExecutablePath
        $kind = if (-not $cmd) { 'command line unreadable (taken for the main ChatGPT)' }
            elseif ($exe -and $exe -notmatch '\\OpenAI\.Codex_') { 'another ChatGPT app' }
            else {
                $data = $null
                if ($cmd -match '"--user-data-dir=([^"]+)"') { $data = $Matches[1] }
                elseif ($cmd -match '--user-data-dir="([^"]+)"') { $data = $Matches[1] }
                elseif ($cmd -match '--user-data-dir=(\S+)') { $data = $Matches[1] }
                $owner = if (-not $data) { 'main ChatGPT' }
                    elseif ($data.StartsWith($AccountsHome, [StringComparison]::OrdinalIgnoreCase)) { 'account ' + (Hash6 (Split-Path (Split-Path $data -Parent) -Leaf)) }
                    else { 'another folder' }
                if ($cmd -match '--type=') { "$owner, helper" } else { "$owner, window" }
            }
        Tally $roles $kind
    }
    SayTally '  ' 'processes' $roles
} catch { Say "  (couldn't list the processes: $($_.Exception.Message))" }

Inspect 'Main ChatGPT' $MainCodexHome

$accountsFile = Join-Path $AccountsHome 'accounts.json'
Say ''
Say "== ChatGPT Multi-Accounts: $AccountsHome"
if (Test-Path -LiteralPath $accountsFile) {
    try {
        $accounts = @((Get-Content -LiteralPath $accountsFile -Raw | ConvertFrom-Json -ErrorAction Stop).accounts)
        Say "  accounts.json: $($accounts.Count) accounts"
        $settings = Join-Path $AccountsHome 'settings.json'
        if (Test-Path -LiteralPath $settings) {
            # Only the yes/no settings are shown with their values.
            $props = @((Get-Content -LiteralPath $settings -Raw | ConvertFrom-Json -ErrorAction Stop).PSObject.Properties)
            Say "  settings.json: $(($props | ForEach-Object { if ($_.Value -is [bool]) { "$($_.Name)=$($_.Value)" } else { $_.Name } }) -join ', ')"
        }
        $sharing = Join-Path $AccountsHome 'sharing'
        Say "  sharing folder: $(if (Test-Path -LiteralPath $sharing) { 'present' } else { 'none' })"
        $syncFolder = Join-Path $sharing 'sync'
        $backupFolder = Join-Path $sharing 'backups'
        foreach ($profile in Get-ChildItem -LiteralPath $backupFolder -Directory -ErrorAction SilentlyContinue) {
            $duplicates = Join-Path $profile.FullName 'duplicates'
            $files = @(Get-ChildItem -LiteralPath $duplicates -Recurse -File -ErrorAction SilentlyContinue)
            Say "  duplicate backups, $(Hash6 $profile.Name): $($files.Count) files"
        }
        if (Test-Path -LiteralPath $syncFolder) {
            foreach ($file in Get-ChildItem -LiteralPath $syncFolder -Filter '*.json' -File) {
                if ($file.Name -eq 'messages.json') { continue }
                try {
                    $known = Get-Content -LiteralPath $file.FullName -Raw | ConvertFrom-Json -ErrorAction Stop
                    Say "  shared chats, $(Hash6 $file.BaseName): tracking $(@($known.Threads).Count) chats and $(@($known.Projects).Count) projects; $(@($known.Conflicts).Count) went different ways"
                } catch { Say "  shared chats, $(Hash6 $file.BaseName): not readable" }
            }
        }
        $log = Join-Path $AccountsHome 'activity.log'
        if (Test-Path -LiteralPath $log) {
            $lines = @(Get-Content -LiteralPath $log -Encoding UTF8 -ErrorAction SilentlyContinue | Where-Object { $_ -match 'shar|Kept |Couldn|Didn|chats back|Set .* aside|Pointed|Left |Put back|Gave ' } | Select-Object -Last 60)
            if ($lines.Count) {
                $errors = @($lines | Where-Object { $_ -match 'Couldn|Didn' }).Count
                Say "  activity log: $errors possible problems in the last $($lines.Count) sharing entries"
            }
        }
        $n = 0
        foreach ($account in $accounts) {
            $n++
            Inspect "Account $n ($(Hash6 $account.id))" (Join-Path (Join-Path $AccountsHome $account.id) 'codex')
        }
    } catch { Say '  accounts.json: not readable' }
} else { Say '  no accounts.json' }
