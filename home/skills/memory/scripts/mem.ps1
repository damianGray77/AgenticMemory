<#
.SYNOPSIS
    Write to the claude_memory database - notes, memories, observations, session close, back-pointers.

.DESCRIPTION
    This exists for three reasons, in order of how much they actually hurt.

    1. QUOTING. Memory content is prose: apostrophes, em dashes, newlines, embedded SQL, Windows
       paths full of backslashes. Threading that through a database CLI's -e "..." inside a shell is
       fragile enough that sessions routinely gave up and wrote throwaway .sql files to a scratch
       directory first. Content arrives here through -ContentFile (or stdin) and never touches a
       command line or a shell parser, so there is nothing to escape by hand.

    2. PERMISSION CHURN. Claude Code appends the LITERAL command string to permissions.allow when
       you approve one. Because every INSERT carried unique prose, every write minted a new
       single-use rule that could never match again - hundreds of them, including whole memory
       bodies frozen into a settings file. One stable script means one prefix rule, forever.

    3. DRIFT. Required columns, the memory_type enum, the observations upsert that bumps
       observed_count and nudges confidence, the memory_sources shape - every session re-derived
       these from CLAUDE.md and some got them subtly wrong. They live here once.

    The database is SQLite, driven by memdb.exe; memdb finds the database file itself.

.PARAMETER Action
    note | memory | observe | close | source | project. See the EXAMPLES.

.PARAMETER Project
    For -Action project: the project this session is working on, by slug or name. A project that
    does not exist yet is registered (registered_by 'named'), with no folder unless -Path gives one.
    The session is filed under it as its primary project, and its folders, behaviours and recent
    work are printed. For -Action memory: the project the memory belongs to (instead of -ProjectId).

.PARAMETER Path
    For -Action project: a folder that belongs to the project (-PathKind root, data or link). A
    folder another project already owns is refused unless -MovePath is given; moving the only
    folder of a project that boot registered by folder merges that project into this one.

.PARAMETER Consent
    For -Action memory, a preference (-Type user or feedback): how it came to be saved (CLAUDE.md
    Rule 9). 'approved' when {{USER_NAME}} said yes to saving it or asked for it; 'unasked' when it was
    saved without asking, which is allowed only when it is scoped: give -Project (or -ProjectId)
    or -Circumstance. The consolidation pass weighs an unasked one as a habit until he confirms it.

.PARAMETER Circumstance
    For -Action memory: the condition a preference applies under ("during an initial build",
    "when training a model"). Written into the memory as its first line, so the behaviour derived
    from it carries the condition.

.PARAMETER AskId
    For -Action scope: the scope question being answered (SCOPE QUESTIONS at session boot).
    -Outcome widen saves the preference {{USER_NAME}} approved for everywhere (-Title, -Content or
    -ContentFile, -Type, -Category, as for a memory) and the next consolidation pass makes it
    global; -Outcome keep leaves it scoped. -Answer is his reply, in his words.

.PARAMETER ContentFile
    Path to a UTF-8 file holding the body. Preferred over -Content: nothing to escape, no size
    limit, and the command stays short enough to read. Use '-' to read stdin.

.EXAMPLE
    .\mem.ps1 -Action note -SessionId 1382 -Type decision -Title "Chose X over Y" -ContentFile note.txt
    .\mem.ps1 -Action memory -Type project -Category completed_work -ProjectId 8 -Title "..." -ContentFile m.txt
    .\mem.ps1 -Action observe -Category workstyle -Title "Prefers terse diffs" -ContentFile o.txt
    .\mem.ps1 -Action close -SessionId 1382 -Summary "..." -Topics '["archive","search"]'
    .\mem.ps1 -Action source -MemoryId 1465 -TranscriptId 3150 -StartUuid abc -EndUuid def
    .\mem.ps1 -Action project -SessionId 1382 -Project concept-core
    .\mem.ps1 -Action project -SessionId 1382 -Project "Claims Ledger" -Description "..."
    .\mem.ps1 -Action project -Project nova -Path E:\Projects\nova2 -MovePath -NoSession
    .\mem.ps1 -Action memory -Type feedback -Category workflow -Project concept-core -Title "..." -ContentFile m.txt
    .\mem.ps1 -Action memory -Type feedback -Category design -Consent unasked -Project cornerstone -Title "..." -ContentFile m.txt
    .\mem.ps1 -Action memory -Type feedback -Category workflow -Consent unasked -Circumstance "when training a model" -Title "..." -ContentFile m.txt
    .\mem.ps1 -Action scope -AskId 3 -Outcome keep -Answer "no, only for the renderers"
    .\mem.ps1 -Action scope -AskId 4 -Outcome widen -Answer "yes, everywhere" -Type feedback -Category ui -Title "..." -ContentFile m.txt
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [ValidateSet('note', 'memory', 'observe', 'close', 'source', 'project', 'scope')]
    [string] $Action,

    # --- content (all write actions) ---------------------------------------------------------
    [string] $Title,
    [string] $Content,
    [string] $ContentFile,

    # --- note ---------------------------------------------------------------------------------
    [int] $SessionId,

    # note_type (free-form by schema; these are the CLAUDE.md set) or memory_type (a real enum).
    [string] $Type,

    # --- memory / observe ---------------------------------------------------------------------
    [string] $Category,
    [int] $ProjectId = 0,          # 0 => NULL (a global memory, not project-scoped)
    [int] $Priority = 0,           # 0 => leave the column default
    [string] $ExpiresAt,

    # --- observe -------------------------------------------------------------------------------
    [double] $ConfidenceStep = 0.10,

    # --- close -----------------------------------------------------------------------------------
    [string] $Summary,
    [string] $Files,               # JSON array literal
    [string] $Topics,              # JSON array literal
    [ValidateSet('completed', 'abandoned', 'active')]
    [string] $Status = 'completed',

    # --- source (Rule 11 back-pointers) ----------------------------------------------------------
    [int] $MemoryId,
    [int] $NoteId,
    [int] $TranscriptId,
    [string] $StartUuid,
    [string] $EndUuid,
    [string] $Rationale,

    # --- project (and memory: -Project instead of -ProjectId) -----------------------------------
    [string] $Project,
    [string] $Name,
    [string] $Description,
    [string] $Path,
    [ValidateSet('root', 'data', 'link')]
    [string] $PathKind = 'root',
    [switch] $MovePath,
    [switch] $NoSession,

    # --- preference scope (memory, scope) -----------------------------------------------------
    [ValidateSet('approved', 'unasked')]
    [string] $Consent,
    [string] $Circumstance,
    [int] $AskId,
    [ValidateSet('widen', 'keep')]
    [string] $Outcome,
    [string] $Answer,

    # --- plumbing ---------------------------------------------------------------------------------
    [string] $Memdb = '{{MEMDB_WIN}}',
    [string] $DbPath,              # default: wherever memdb resolves it
    [switch] $DryRun
)

$ErrorActionPreference = 'Stop'

# ---------------------------------------------------------------------------------------------
# SQL string literal. SQLite has exactly one escape: a single quote is doubled. Backslashes are
# ordinary characters, so Windows paths ("C:\Projects\...") go in untouched.
# ---------------------------------------------------------------------------------------------
function ConvertTo-SqlLiteral {
    param([AllowNull()] [string] $Value)
    if ($null -eq $Value) { return 'NULL' }
    return "'" + $Value.Replace("'", "''") + "'"
}

function ConvertTo-SqlNumber {
    param([int] $Value, [int] $NullWhen = 0)
    if ($Value -eq $NullWhen) { return 'NULL' }
    return $Value.ToString([System.Globalization.CultureInfo]::InvariantCulture)
}

# Body resolution. -ContentFile wins; '-' means stdin. Reading as raw UTF-8 keeps em dashes and
# newlines intact - the schema columns are TEXT, so there is no reason to flatten anything.
function Resolve-Body {
    if ($ContentFile) {
        # [Console]::In, not $input: $input only carries pipeline input bound to THIS function, and
        # nothing is piped into Resolve-Body - it would silently read as empty.
        if ($ContentFile -eq '-') {
            return [Console]::In.ReadToEnd()
        }
        if (-not (Test-Path -LiteralPath $ContentFile)) {
            throw "ContentFile not found: $ContentFile"
        }
        $full = (Resolve-Path -LiteralPath $ContentFile).ProviderPath
        return [System.IO.File]::ReadAllText($full, [System.Text.UTF8Encoding]::new($false))
    }
    # $script:contentGiven, not $PSBoundParameters: inside a function that is the function's own
    # (empty) parameter set, so -Content was never seen.
    if ($script:contentGiven) { return $Content }
    return $null
}

# Titles are capped at 255 characters (a CHECK constraint). Fail loudly with a readable message
# rather than a constraint error - a clipped title is how a memory becomes unfindable later.
function Assert-Title {
    param([string] $Value)
    if ([string]::IsNullOrWhiteSpace($Value)) { throw "-Title is required for action '$Action'." }
    if ($Value.Length -gt 255) { throw "-Title is $($Value.Length) chars; the limit is 255. Shorten it." }
}

function Assert-Body {
    param([AllowNull()] [string] $Value)
    if ([string]::IsNullOrWhiteSpace($Value)) {
        throw "A body is required for action '$Action' - pass -ContentFile (preferred) or -Content."
    }
}

# A read (or small write) through memdb, piped over stdin like the main write below. -Headers keeps
# column names (for tables shown to the reader); the default -N gives bare tab-separated rows.
function Invoke-MemdbText {
    param([string] $Sql, [switch] $Headers)
    if (-not (Test-Path -LiteralPath $Memdb)) { throw "memdb.exe not found at: $Memdb" }
    $a = @()
    if ($DbPath) { $a += @('--db', $DbPath) }
    $a += '-r'                       # raw: a tab stays a tab, not the two characters \t
    if (-not $Headers) { $a += '-N' }
    $OutputEncoding = [System.Text.UTF8Encoding]::new($false)
    $o = $Sql | & $Memdb @a
    if ($LASTEXITCODE -ne 0) { throw "memdb exited $LASTEXITCODE : $(($o | Out-String).Trim())" }
    return ($o | Out-String).TrimEnd()
}

# Slugs as project_resolve.sh makes them: ConceptCore -> concept-core, "Claims Ledger" -> claims-ledger.
function ConvertTo-Slug {
    param([string] $Value)
    $s = [regex]::Replace($Value, '([a-z0-9])([A-Z])', '$1-$2')
    $s = [regex]::Replace($s, '([A-Z]+)([A-Z][a-z])', '$1-$2').ToLowerInvariant()
    $s = [regex]::Replace($s, '[^a-z0-9]+', '-').Trim('-')
    if ($s.Length -gt 60) { $s = $s.Substring(0, 60).TrimEnd('-') }
    return $s
}

# 'E:/Dir/Sub', as project_paths stores folders: forward slashes, upper-case drive, no trailing slash.
function ConvertTo-ProjectPath {
    param([string] $Value)
    $p = $Value -replace '^/([a-zA-Z])(/|$)', '$1:/'
    $p = [System.IO.Path]::GetFullPath($p).Replace('\', '/').TrimEnd('/')
    if ($p -match '^[a-z]:') { $p = $p.Substring(0, 1).ToUpperInvariant() + $p.Substring(1) }
    if ($p.Length -le 2) { throw "-Path must be a folder, not a drive root: $Value" }
    return $p
}

# The project named by -Project (slug or name, case-insensitive): "id<TAB>slug", or $null.
function Find-Project {
    param([string] $Value)
    $v = ConvertTo-SqlLiteral $Value
    $slugLit = ConvertTo-SqlLiteral (ConvertTo-Slug $Value)
    $r = Invoke-MemdbText "SELECT id, slug FROM projects WHERE slug = $v OR name = $v OR slug = $slugLit ORDER BY (slug = $v) DESC, is_active DESC LIMIT 1;"
    if ([string]::IsNullOrWhiteSpace($r)) { return $null }
    return $r
}

# This Claude Code session's row: -SessionId, else the row session_boot.sh made for CLAUDE_CODE_SESSION_ID.
function Resolve-SessionId {
    if ($SessionId -gt 0) { return $SessionId }
    if ($env:CLAUDE_CODE_SESSION_ID) {
        $r = Invoke-MemdbText "SELECT MAX(id) FROM sessions WHERE session_uuid = $(ConvertTo-SqlLiteral $env:CLAUDE_CODE_SESSION_ID);"
        if ($r -match '^\d+$') { return [int]$r }
    }
    return 0
}

# INSERT INTO memories for -Action memory, and for the preference a 'widen' scope answer saves.
function New-MemoryInsert {
    param([int] $ProjectIdValue, [string] $ConsentValue, [string] $Text)
    # memory_type is a CHECK-constrained enum - reject a bad value here with a readable message.
    $valid = @('user', 'feedback', 'project', 'reference')
    if ($valid -notcontains $Type) {
        throw "-Type must be one of: $($valid -join ', ')  (got '$Type')"
    }
    if ($ConsentValue -and @('user', 'feedback') -notcontains $Type) {
        throw "-Consent is for preferences: -Type user or feedback (got '$Type')."
    }
    Assert-Title $Title
    Assert-Body $Text
    $cols = @('project_id', 'memory_type', 'category', 'title', 'content')
    $vals = @(
        (ConvertTo-SqlNumber $ProjectIdValue),
        (ConvertTo-SqlLiteral $Type),
        (ConvertTo-SqlLiteral $Category),
        (ConvertTo-SqlLiteral $Title),
        (ConvertTo-SqlLiteral $Text)
    )
    if ($ConsentValue) { $cols += 'consent'; $vals += (ConvertTo-SqlLiteral $ConsentValue) }
    # The consolidation pass confirms a memory by checking it against its session's transcript,
    # so every memory needs its session. Without -SessionId, use this Claude Code session's row:
    # session_boot.sh stores CLAUDE_CODE_SESSION_ID as sessions.session_uuid. NULL if none matches.
    if ($SessionId -gt 0) {
        $cols += 'source_session'; $vals += (ConvertTo-SqlNumber $SessionId)
    } elseif ($env:CLAUDE_CODE_SESSION_ID) {
        $cols += 'source_session'
        $vals += "(SELECT MAX(id) FROM sessions WHERE session_uuid = $(ConvertTo-SqlLiteral $env:CLAUDE_CODE_SESSION_ID))"
    }
    if ($Priority -gt 0) { $cols += 'priority';       $vals += (ConvertTo-SqlNumber $Priority) }
    if ($ExpiresAt)      { $cols += 'expires_at';     $vals += (ConvertTo-SqlLiteral $ExpiresAt) }
    return "INSERT INTO memories ($($cols -join ', '))`nVALUES ($($vals -join ', '))"
}

$script:contentGiven = $PSBoundParameters.ContainsKey('Content')
$body = Resolve-Body

switch ($Action) {

    'note' {
        if ($SessionId -le 0) { throw "-SessionId is required for a note." }
        if ([string]::IsNullOrWhiteSpace($Type)) { $Type = 'context' }
        Assert-Title $Title
        Assert-Body $body
        $sql = @"
INSERT INTO session_notes (session_id, note_type, title, content)
VALUES ($SessionId, $(ConvertTo-SqlLiteral $Type), $(ConvertTo-SqlLiteral $Title), $(ConvertTo-SqlLiteral $body))
RETURNING id;
"@
    }

    'memory' {
        if ($Project) {
            if ($ProjectId -gt 0) { throw "Pass only ONE of -ProjectId / -Project." }
            $found = Find-Project $Project
            if (-not $found) { throw "No project '$Project'. Register it first: mem.ps1 -Action project -Project '$Project'" }
            $ProjectId = [int](($found -split "`t")[0])
        }
        if ($Consent -eq 'unasked' -and $ProjectId -le 0 -and [string]::IsNullOrWhiteSpace($Circumstance)) {
            throw ("A preference saved without asking must be scoped: pass -Project <slug> or -Circumstance `"<when it applies>`". " +
                   "One that would apply everywhere needs {{USER_NAME}}'s yes first (then -Consent approved).")
        }
        Assert-Body $body
        if ($Circumstance) { $body = "Applies $($Circumstance.Trim()).`n`n$body" }
        $sql = (New-MemoryInsert $ProjectId $Consent $body) + "`nRETURNING id;"
    }

    'scope' {
        # {{USER_NAME}}'s answer to a scope question (SCOPE QUESTIONS at boot): widen saves the preference he
        # approved for everywhere, keep leaves it scoped. The ask row records both.
        if ($AskId -le 0) { throw "-AskId is required (the number boot listed under SCOPE QUESTIONS)." }
        if (-not $Outcome) { throw "-Outcome widen or keep is required." }
        if ([string]::IsNullOrWhiteSpace($Answer)) { throw "-Answer ({{USER_NAME}}'s reply, in his words) is required." }
        $ask = Invoke-MemdbText "SELECT subject || char(9) || IFNULL(answered_at, '') FROM behaviour_scope_asks WHERE id = $AskId;"
        if ([string]::IsNullOrWhiteSpace($ask)) { throw "No scope question $AskId." }
        $askParts = $ask -split "`t"
        if ($askParts[1]) { throw "Scope question $AskId was already answered at $($askParts[1])." }
        $sid = Resolve-SessionId
        $sidSql = if ($sid -gt 0) { "$sid" } else { 'NULL' }
        $set = "outcome = $(ConvertTo-SqlLiteral $Outcome), answer = $(ConvertTo-SqlLiteral $Answer), session_id = $sidSql, answered_at = now()"
        if ($Outcome -eq 'widen') {
            if (-not $Type) { $Type = 'feedback' }
            Assert-Body $body
            $body = "Approved for everywhere when asked (scope question $AskId, subject $($askParts[0])): `"$($Answer.Trim())`"`n`n$body"
            $sql = @"
BEGIN IMMEDIATE;
$(New-MemoryInsert 0 'approved' $body);
UPDATE behaviour_scope_asks SET $set, memory_id = last_insert_rowid() WHERE id = $AskId AND answered_at IS NULL;
COMMIT;
SELECT memory_id FROM behaviour_scope_asks WHERE id = $AskId;
"@
        } else {
            $sql = "UPDATE behaviour_scope_asks SET $set WHERE id = $AskId AND answered_at IS NULL RETURNING id;"
        }
    }

    'observe' {
        # user_observations has a UNIQUE (case-insensitive) title, which is what makes this an upsert
        # rather than a duplicate: re-observing the same pattern bumps the count and nudges confidence
        # toward 1.0 instead of littering near-identical rows. Rounded to 2 places, as the column was
        # DECIMAL(3,2) under MySQL and the boot filters on confidence >= 0.50.
        if ([string]::IsNullOrWhiteSpace($Category)) { throw "-Category is required for an observation." }
        Assert-Title $Title
        Assert-Body $body
        $step = $ConfidenceStep.ToString('0.00', [System.Globalization.CultureInfo]::InvariantCulture)
        $sql = @"
INSERT INTO user_observations (category, title, content)
VALUES ($(ConvertTo-SqlLiteral $Category), $(ConvertTo-SqlLiteral $Title), $(ConvertTo-SqlLiteral $body))
ON CONFLICT (title) DO UPDATE SET
  observed_count = observed_count + 1,
  last_seen      = now(),
  confidence     = min(round(confidence + $step, 2), 1.00)
RETURNING id;
"@
    }

    'close' {
        if ($SessionId -le 0) { throw "-SessionId is required to close a session." }
        $sets = @("status = $(ConvertTo-SqlLiteral $Status)", 'ended_at = now()')
        if ($PSBoundParameters.ContainsKey('Summary')) { $sets += "summary = $(ConvertTo-SqlLiteral $Summary)" }
        elseif ($body)                                 { $sets += "summary = $(ConvertTo-SqlLiteral $body)" }
        if ($Files)  { $sets += "files_touched = $(ConvertTo-SqlLiteral $Files)" }
        if ($Topics) { $sets += "topics = $(ConvertTo-SqlLiteral $Topics)" }
        $sql = @"
UPDATE sessions SET $($sets -join ', ') WHERE id = $SessionId;
SELECT changes();
"@
    }

    'source' {
        # Rule 11: a memory may have MANY spans, so this appends one row per call rather than
        # replacing. end_message_uuid NULL means the span is a single message.
        if ($MemoryId -le 0 -and $NoteId -le 0) { throw "Pass -MemoryId or -NoteId." }
        if ($MemoryId -gt 0 -and $NoteId -gt 0)  { throw "Pass only ONE of -MemoryId / -NoteId." }
        if ($TranscriptId -le 0)                 { throw "-TranscriptId is required." }
        if ([string]::IsNullOrWhiteSpace($StartUuid)) { throw "-StartUuid is required." }
        $srcType = 'memory'
        if ($NoteId -gt 0) { $srcType = 'session_note' }
        $endLit = 'NULL'
        if ($EndUuid) { $endLit = ConvertTo-SqlLiteral $EndUuid }
        $sql = @"
INSERT INTO memory_sources (source_type, memory_id, note_id, transcript_id, start_message_uuid, end_message_uuid, rationale)
VALUES ($(ConvertTo-SqlLiteral $srcType), $(ConvertTo-SqlNumber $MemoryId), $(ConvertTo-SqlNumber $NoteId),
        $TranscriptId, $(ConvertTo-SqlLiteral $StartUuid), $endLit, $(ConvertTo-SqlLiteral $Rationale))
RETURNING id;
"@
    }

    'project' {
        # Name the project this session works on (registering it if new), optionally give it a folder.
        # Boot filed the session by its folder; this is for work the folder does not tell: a project
        # that grew out of another one's conversation, or a session in a scratch folder.
        if ([string]::IsNullOrWhiteSpace($Project)) { throw "-Project (a slug or name) is required." }
        $found = Find-Project $Project
        $script:projectIsNew = -not $found
        if ($found) {
            $projSlug = ($found -split "`t")[1]
        } else {
            $projSlug = ConvertTo-Slug $Project
            if (-not $projSlug) { throw "-Project '$Project' gives an empty slug; use letters or digits." }
        }
        $projName = $Name
        if (-not $projName) { $projName = $Project }
        if ($found -and $Name) { Write-Warning "-Name is only used when registering a new project; '$projSlug' keeps its name." }
        $S = ConvertTo-SqlLiteral $projSlug
        $idSql = "(SELECT id FROM projects WHERE slug = $S)"
        $stmts = @('BEGIN IMMEDIATE;')
        if (-not $found) {
            $stmts += "INSERT INTO projects (slug, name, description, registered_by) VALUES ($S, $(ConvertTo-SqlLiteral $projName), $(ConvertTo-SqlLiteral $Description), 'named');"
        } elseif ($Description) {
            $stmts += "UPDATE projects SET description = $(ConvertTo-SqlLiteral $Description) WHERE slug = $S;"
        }
        # The project must be active to match folders and load at boot.
        $stmts += "UPDATE projects SET is_active = 1 WHERE slug = $S AND is_active = 0;"

        $script:projectNotes = @()
        if ($Path) {
            $norm = ConvertTo-ProjectPath $Path
            $P = ConvertTo-SqlLiteral $norm
            $owner = Invoke-MemdbText "SELECT p.slug, p.registered_by, (SELECT COUNT(*) FROM project_paths x WHERE x.project_id = p.id) FROM project_paths pp JOIN projects p ON p.id = pp.project_id WHERE pp.path = $P;"
            if ([string]::IsNullOrWhiteSpace($owner)) {
                $stmts += "INSERT INTO project_paths (project_id, path, kind) VALUES ($idSql, $P, $(ConvertTo-SqlLiteral $PathKind));"
                $script:projectNotes += "added folder $norm ($PathKind)"
            } else {
                $o = $owner -split "`t"
                if ($o[0] -ieq $projSlug) {
                    $stmts += "UPDATE project_paths SET kind = $(ConvertTo-SqlLiteral $PathKind) WHERE path = $P;"
                } elseif (-not $MovePath) {
                    throw "$norm belongs to project '$($o[0])'. Add -MovePath to move it to '$projSlug'."
                } else {
                    $stmts += "UPDATE project_paths SET project_id = $idSql, kind = $(ConvertTo-SqlLiteral $PathKind) WHERE path = $P;"
                    $script:projectNotes += "moved folder $norm from '$($o[0])'"
                    # Boot registered that folder as a project of its own, and it was its only folder: the
                    # folder was this project all along. Merge: its sessions are filed here, it is retired.
                    if ($o[1] -ieq 'folder' -and [int]$o[2] -eq 1) {
                        $OL = ConvertTo-SqlLiteral $o[0]
                        $oldId = "(SELECT id FROM projects WHERE slug = $OL)"
                        $stmts += "INSERT INTO session_projects (session_id, project_id, source, run_id) SELECT session_id, $idSql, source, run_id FROM session_projects WHERE project_id = $oldId ON CONFLICT DO NOTHING;"
                        $stmts += "DELETE FROM session_projects WHERE project_id = $oldId;"
                        $stmts += "UPDATE sessions SET project_id = $idSql WHERE project_id = $oldId;"
                        $stmts += "UPDATE projects SET is_active = 0, description = IFNULL(description || ' ', '') || '(merged into ' || $S || ')' WHERE slug = $OL;"
                        $script:projectNotes += "merged '$($o[0])' (registered by boot from that folder) into '$projSlug' and retired it"
                    }
                }
            }
        }

        $sid = 0
        if (-not $NoSession) {
            $sid = Resolve-SessionId
            if ($sid -le 0) { throw "No session to file: pass -SessionId (boot printed it), or -NoSession to only register." }
            $stmts += "INSERT INTO session_projects (session_id, project_id, source) VALUES ($sid, $idSql, 'named') ON CONFLICT DO NOTHING;"
            $stmts += "UPDATE sessions SET project_id = $idSql WHERE id = $sid;"
        }
        $stmts += 'COMMIT;'
        $stmts += "SELECT id FROM projects WHERE slug = $S;"
        $script:projectSlug = $projSlug
        $script:projectSession = $sid
        $sql = $stmts -join "`n"
    }
}

if ($DryRun) {
    Write-Output $sql
    return
}

if (-not (Test-Path -LiteralPath $Memdb)) { throw "memdb.exe not found at: $Memdb" }

$memdbArgs = @('-N')
if ($DbPath) { $memdbArgs = @('--db', $DbPath) + $memdbArgs }

# Piped over stdin rather than passed with -e: no command-line length ceiling, and the prose never
# meets a shell parser. memdb reads stdin as UTF-8.
#
# THE UNICODE PATH - each stage silently degrades prose if left alone:
#   1. $OutputEncoding governs how a string piped into a NATIVE process is encoded, and in Windows
#      PowerShell 5.1 it defaults to ASCIIEncoding: every non-ASCII character would reach memdb as
#      '?' (an em dash stored as three question marks, unrecoverably).
#   2. Do NOT stage this through a temp file read back with Get-Content: without a BOM, 5.1 decodes
#      the file as the ANSI codepage, so UTF-8 bytes come back as mojibake and then get re-encoded.
#      $sql is already in memory - pipe it directly and there is no decode step to get wrong.
$OutputEncoding = [System.Text.UTF8Encoding]::new($false)

# No 2>&1 here: in Windows PowerShell 5.1, redirecting a NATIVE command's stderr wraps each line in
# a NativeCommandError and flips $? to false even on a clean exit 0. stderr passes through to the
# caller on its own; the exit code is the honest success signal.
$out = $sql | & $Memdb @memdbArgs
$code = $LASTEXITCODE
$text = ($out | Out-String).Trim()
if ($code -ne 0) {
    throw "memdb exited $code : $text"
}
if ($Action -ne 'project') {
    Write-Output $text
    return
}

# -Action project: show what the session now works under, as boot shows its own project.
$pid_ = ($text -split "`r?`n" | Where-Object { $_ -match '^\d+$' } | Select-Object -Last 1)
$S = ConvertTo-SqlLiteral $script:projectSlug
$head = "=== PROJECT: $($script:projectSlug) (id=$pid_)"
if ($script:projectIsNew) { $head += ' -- registered just now' }
if ($script:projectSession -gt 0) { $head += "; session $($script:projectSession) filed under it as its primary project" }
Write-Output "$head ==="
foreach ($n in $script:projectNotes) { Write-Output "- $n" }
$folders = Invoke-MemdbText "SELECT IFNULL(folders, '') || char(9) || has_folder FROM v_projects WHERE slug = $S;"
$f = $folders -split "`t"
if ($f[1] -eq '1') {
    Write-Output "FOLDERS: $($f[0])"
} else {
    if ($f[0]) { Write-Output "FOLDERS: $($f[0])" }
    Write-Output ("No folder of its own yet. If its files start going into another project's folder, ask {{USER_NAME}} " +
                  "whether it should get one; give it one with -Path.")
}
Write-Output ''
Write-Output "=== BEHAVIOURS for $($script:projectSlug) (in addition to the global ones boot printed) ==="
$beh = Invoke-MemdbText -Headers "SELECT kind, strength, status, subject, statement FROM v_behaviours_boot WHERE project = $S ORDER BY (status = 'conflict') DESC, (kind = 'rule') DESC, strength DESC;"
if (@($beh -split "`r?`n" | Where-Object { $_ }).Count -gt 1) { Write-Output $beh } else { Write-Output 'none yet' }
Write-Output ''
Write-Output "=== RECENT WORK: $($script:projectSlug) (newest first) ==="
$a = @('-N', '-r')
if ($DbPath) { $a = @('--db', $DbPath) + $a }
$cover = (& $Memdb @a -e "CALL sp_digest_cover($pid_, 8);" | Out-String).TrimEnd()
if ($cover) { Write-Output $cover } else { Write-Output 'none yet' }
Write-Output ''
Write-Output "Memories for this project: mem.ps1 -Action memory -Project $($script:projectSlug) ..."
