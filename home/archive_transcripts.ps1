<#
  archive_transcripts.ps1 - Retention of Claude Code session transcripts.

  Sweeps ~/.claude/projects/**/*.jsonl and archives each transcript into the claude_memory
  database (SQLite, via memdb):
    - transcripts          : metadata, one row per .jsonl
    - transcript_blobs     : the transcript itself, compressed with compress() (MySQL COMPRESS format).
                             Kept apart from the metadata: SQLite stores a row's columns in order and
                             a big value spills into a chain of overflow pages, so a column stored
                             after the blob could only be read by walking that chain.
    - transcript_messages  : one row per user/assistant line (uuid + byte offset/length into the
                             UNCOMPRESSED stored bytes + extracted text, full-text indexed),
                             plus one role='user' row per message {{USER_NAME}} typed while Claude
                             was working (a queued_command attachment line, see Test-HumanQueued)

  What is stored is the .jsonl verbatim except for content that carries no information, removed
  by transcript_trim.cs (next to this script): Claude Code's api-request* log lines, the
  toolUseResult copy of each tool result, thinking signatures, attachment payloads that copy
  harness context (system prompt snapshots, tool/skill/agent/MCP listings), and (trim v2) image
  and video data: base64 screenshots and pasted photos become a stub giving the media type and
  size. Every other byte of every line is kept. transcripts.trim_version records which rules a
  stored copy has had.

  Idempotent: an unchanged file is skipped via a free byte-size comparison against source_size,
  the size of the .jsonl when it was archived (transcripts are append-only, so size is a reliable
  change signal). byte_size and content_sha256 describe the stored, trimmed bytes. A grown file
  is re-captured on the next sweep by UPDATING its rows IN PLACE (upsert on source_path) and
  re-indexing its messages. The id must stay stable across re-ingest: a DELETE+reinsert would
  mint a new id and ON DELETE CASCADE would silently destroy the memory_sources back-pointers
  referencing the old transcript_id.

  The bytes parsed are what gets archived: they are staged to a short %TEMP% path and read back
  by memdb's readfile(), because re-reading a live file could capture bytes the index never saw.

  Size limits: SQLite holds values up to ~1 GB, so a transcript whose TRIMMED copy is over 900 MB
  is skipped with a warning (the trimmed copy is what is stored; the .jsonl itself may be far
  larger). A .jsonl over 1,900 MB is skipped before it is read: one .NET array holds at most ~2 GB,
  so a file that size would need a streaming trim.

  -Reindex rebuilds transcript_messages for transcripts ALREADY archived, parsing the archived
  bytes (the .jsonl may be long gone) - use it after changing what Parse-Bytes indexes. It never
  touches the stored bytes or transcripts.id, and skips a transcript a concurrent sweep re-ingested
  after it was read (content_sha256 checked inside the write transaction).

  -Retrim applies the current trim rules to transcripts archived under older ones
  (trim_version below TranscriptTrim.Version), such as everything archived before trimming
  existed. Each message row moves to its line's new offset in place (ids, seq, msg_text and the
  full-text index are untouched), guarded like -Reindex and by a CHECK that every indexed message
  sits on a kept line; then VACUUM gives the freed pages back to the disk (-NoVacuum skips it).
  It rewrites the stored bytes: under trim v2 it deletes the image data of every older archive for
  good, including those whose .jsonl is gone. Nothing runs it automatically.

  Usage:
    powershell -NoProfile -File archive_transcripts.ps1
    powershell -NoProfile -File archive_transcripts.ps1 -Only ScratchProject -MaxFiles 2
    powershell -NoProfile -Command "& 'archive_transcripts.ps1' -Reindex -Ids 12,51"
    powershell -NoProfile -File archive_transcripts.ps1 -Retrim
#>
[CmdletBinding()]
param(
  [string]$ProjectsRoot = '{{CLAUDE_HOME_WIN}}\projects',
  [string]$Only        = $null,   # only process source paths containing this substring (testing)
  [int]   $MaxFiles    = 0,       # 0 = no limit (testing)
  [int]   $MsgTextCap  = 16000,   # cap stored msg_text length (raw blob keeps the full content)
  [int]   $BatchRows   = 500,     # transcript_messages rows per INSERT statement
  [switch]$Reindex,               # re-index archived transcripts from their DB copy instead of sweeping disk
  [switch]$Retrim,               # apply the current trim rules to transcripts archived under older ones
  [int]   $RetrimBatchMB = 256,  # -Retrim: archived bytes staged per memdb round trip
  [switch]$NoVacuum,              # -Retrim: leave the freed pages in the database file
  [int[]] $Ids         = @(),     # -Reindex/-Retrim: only these transcripts.id values (with -Only/-MaxFiles also honored)
  [string]$DbPath      = $null    # a database other than memdb's default (testing on a copy)
)

$ErrorActionPreference = 'Stop'
$OutputEncoding = New-Object System.Text.UTF8Encoding $false
[Console]::OutputEncoding = New-Object System.Text.UTF8Encoding $false   # decode memdb's output as UTF-8

$Memdb = '{{MEMDB_WIN}}'
if (-not (Test-Path -LiteralPath $Memdb)) { throw "memdb.exe not found at $Memdb" }
$MaxBytes = 900MB       # the trimmed copy, stored as one SQLite value (limit ~1 GB)
$MaxReadBytes = 1900MB  # the .jsonl, read whole into one .NET array (limit ~2 GB)
$TrimSource = Join-Path $PSScriptRoot 'transcript_trim.cs'

function Invoke-Memdb([string[]]$memdbArgs, [string]$stdin = $null) {
  if ($DbPath) { $memdbArgs = @('--db', $DbPath) + $memdbArgs }
  # PS 5.1: relax EAP around the native call so a stray stderr line is not promoted to a terminating error.
  $eap = $ErrorActionPreference; $ErrorActionPreference = 'Continue'
  try {
    if ($null -ne $stdin) { $out = $stdin | & $Memdb @memdbArgs 2>&1 }
    else                  { $out =          & $Memdb @memdbArgs 2>&1 }
  } finally { $ErrorActionPreference = $eap }
  if ($LASTEXITCODE -ne 0) { throw ("memdb failed (exit $LASTEXITCODE): " + (($out | ForEach-Object { $_.ToString() }) -join "`n")) }
  return $out
}
function Run-Sql([string]$sql) { return (Invoke-Memdb @('-N', '-r') $sql) }
function Run-SqlFile([string]$file) { return (Invoke-Memdb @('-N', '-r', '-f', $file)) }

function SqlStr($s) {
  # SQLite string literal: a single quote is doubled; backslashes are literal. NUL cannot appear in SQL text.
  if ($null -eq $s) { return 'NULL' }
  return "'" + ([string]$s).Replace([string][char]0, '').Replace("'", "''") + "'"
}
function SqlDate($s) { if ([string]::IsNullOrWhiteSpace($s)) { 'NULL' } else { "'" + ($s.Substring(0,[Math]::Min(19,$s.Length)).Replace('T',' ')) + "'" } }
function New-TempPath([string]$kind, [string]$ext) { return (Join-Path $env:TEMP ("cm_{0}_{1}.{2}" -f $kind, [guid]::NewGuid().ToString('N'), $ext)) }
function Write-Utf8File([string]$path, [string]$text) { [System.IO.File]::WriteAllText($path, $text, (New-Object System.Text.UTF8Encoding $false)) }

function Initialize-Trimmer {
  # Compiled on first use only (about half a second), so a sweep with nothing new never pays for it.
  if (-not ('TranscriptTrim' -as [type])) {
    if (-not (Test-Path -LiteralPath $TrimSource)) { throw "transcript_trim.cs not found at $TrimSource" }
    Add-Type -Path $TrimSource
  }
}

function Read-BytesShared([string]$path) {
  # Shared read so an actively-appending writer (a live session) cannot block the sweep.
  $fs = [System.IO.File]::Open($path, [System.IO.FileMode]::Open, [System.IO.FileAccess]::Read, [System.IO.FileShare]::ReadWrite)
  $ms = $null
  try { $ms = New-Object System.IO.MemoryStream; $fs.CopyTo($ms); return ,$ms.ToArray() }   # comma: stops PowerShell unrolling the array
  finally { $fs.Dispose(); if ($ms) { $ms.Dispose() } }
}
function Get-Sha256([byte[]]$bytes) {
  return [BitConverter]::ToString([System.Security.Cryptography.SHA256]::Create().ComputeHash($bytes)).Replace('-','').ToLowerInvariant()
}
function Get-MsgText($content) {
  if ($null -eq $content) { return $null }
  if ($content -is [string]) { return $content }
  $parts = New-Object System.Collections.Generic.List[string]
  foreach ($b in $content) {
    if ($null -eq $b) { continue }
    switch ($b.type) {
      'text'     { if ($b.text) { [void]$parts.Add([string]$b.text) } }
      'tool_use' { [void]$parts.Add("[tool_use: $($b.name)]") }
      # tool_result bodies and thinking are intentionally NOT indexed (raw blob keeps them).
    }
  }
  if ($parts.Count -eq 0) { return $null }
  return ($parts -join "`n")
}
function Test-HumanQueued($o) {
  # A message the user types while Claude is working is not a user line: Claude Code stores it as an
  # attachment line of type queued_command with the text in attachment.prompt. Task notifications and
  # messages from other sessions share that type but carry origin.kind task-notification/peer/coordinator
  # (or, in older versions, commandMode task-notification and no origin); only kind 'human' is the user.
  return ($o.type -eq 'attachment' -and $o.attachment -and $o.attachment.type -eq 'queued_command' -and
          $o.attachment.origin -and $o.attachment.origin.kind -eq 'human')
}

# Parse raw .jsonl bytes: byte offsets per line + extracted user/assistant messages.
function Parse-Bytes([byte[]]$bytes) {
  $nl = [byte]0x0A; $cr = [byte]0x0D
  $rows = New-Object System.Collections.Generic.List[object]
  $seen = New-Object System.Collections.Generic.HashSet[string]
  $pos = 0; $seq = 0; $total = 0
  while ($pos -lt $bytes.Length) {
    $idx = [Array]::IndexOf($bytes, $nl, $pos)
    if ($idx -lt 0) { $ce = $bytes.Length } else { $ce = $idx }
    if ($ce -gt $pos -and $bytes[$ce-1] -eq $cr) { $ce-- }   # trim a trailing CR if CRLF
    $len = $ce - $pos
    if ($len -gt 0) {
      $txt = [System.Text.Encoding]::UTF8.GetString($bytes, $pos, $len)
      $o = $null; try { $o = $txt | ConvertFrom-Json } catch {}
      $role = $null; $mt = $null
      if ($o -and $o.uuid) {
        if ($o.type -eq 'user' -or $o.type -eq 'assistant') {
          $role = if ($o.message -and $o.message.role) { [string]$o.message.role } else { [string]$o.type }
          $mt = if ($o.message) { Get-MsgText $o.message.content } else { $null }
        } elseif (Test-HumanQueued $o) {
          $role = 'user'; $mt = Get-MsgText $o.attachment.prompt
        }
      }
      if ($role -and $seen.Add([string]$o.uuid)) {
        if ($mt -and $mt.Length -gt $MsgTextCap) { $mt = $mt.Substring(0,$MsgTextCap) }
        $rows.Add([pscustomobject]@{
          seq = $seq; uuid = [string]$o.uuid
          parent = if ($o.parentUuid) { [string]$o.parentUuid } else { $null }
          role = $role; offset = $pos; length = $len; lineNo = $total + 1
          ts = if ($o.timestamp) { [string]$o.timestamp } else { $null }
          text = $mt
        })
        $seq++
      }
    }
    $total++
    if ($idx -lt 0) { break }
    $pos = $idx + 1
  }
  return [pscustomobject]@{ TotalLines = $total; Messages = $rows }
}

# Append batched INSERTs of parsed message rows into $table, with $tidExpr as transcript_id.
function Add-MessageInserts([System.Text.StringBuilder]$sb, [string]$table, [string]$tidExpr, $msgs) {
  for ($i=0; $i -lt $msgs.Count; $i++) {
    if ($i % $BatchRows -eq 0) {
      if ($i -gt 0) { [void]$sb.AppendLine(";") }
      [void]$sb.AppendLine("INSERT INTO $table (transcript_id, seq, message_uuid, parent_uuid, role, byte_offset, byte_length, line_number, ts, msg_text) VALUES")
    } else { [void]$sb.AppendLine(",") }
    $m = $msgs[$i]
    [void]$sb.Append("($tidExpr, $($m.seq), $(SqlStr $m.uuid), $(SqlStr $m.parent), $(SqlStr $m.role), $($m.offset), $($m.length), $($m.lineNo), $(SqlDate $m.ts), $(SqlStr $m.text))")
  }
  if ($msgs.Count -gt 0) { [void]$sb.AppendLine(";") }
}

# SQL expression for a transcript's stored, uncompressed bytes (b = its transcript_blobs row).
$UncompressedExpr = 'IIF(b.is_compressed, uncompress(b.raw_jsonl), b.raw_jsonl)'

function Read-ArchivedBytes([int]$id, [string]$sha) {
  # The archived, uncompressed bytes of one transcript: memdb writes them to a temp file, and the
  # SHA-256 check proves they round-tripped.
  $tmp = New-TempPath 'reindex' 'jsonl'
  try {
    Run-Sql ("SELECT writefile($(SqlStr $tmp), $UncompressedExpr) FROM transcript_blobs b WHERE b.transcript_id = $id;") | Out-Null
    $bytes = [System.IO.File]::ReadAllBytes($tmp)
  } finally { Remove-Item -LiteralPath $tmp -ErrorAction SilentlyContinue }
  $got = Get-Sha256 $bytes
  if ($got -ne $sha) { throw "archived bytes did not round-trip (got $($bytes.Length) bytes; sha mismatch)" }
  return ,$bytes
}

# -Retrim: one transcript's swap, as a self-contained script. Nothing changes unless the transcript
# still holds the bytes that were trimmed (content_sha256) under older rules (trim_version), and
# every indexed message sits on a line the trim kept - the CHECK on _cm_guard aborts the script,
# and memdb rolls the transaction back, if one does not.
function Get-RetrimSql($t, $r, [string]$trimmedPath, [int]$ver) {
  $sb = New-Object System.Text.StringBuilder
  [void]$sb.AppendLine("CREATE TEMP TABLE _cm_map (old_offset INTEGER PRIMARY KEY, new_offset INTEGER NOT NULL, new_length INTEGER NOT NULL, new_line INTEGER NOT NULL);")
  [void]$sb.Append([TranscriptTrim]::OffsetMapSql($r, '_cm_map', $BatchRows))
  [void]$sb.AppendLine(@"
CREATE TEMP TABLE _cm_raw AS SELECT compress(readfile($(SqlStr $trimmedPath))) AS c;
CREATE TEMP TABLE _cm_guard (ok INTEGER CHECK (ok = 1));
INSERT INTO _cm_guard SELECT c IS NOT NULL FROM _cm_raw;
BEGIN IMMEDIATE;
CREATE TEMP TABLE _cm_tid AS SELECT id, updated_at FROM transcripts
  WHERE id = $($t.Id) AND content_sha256 = $(SqlStr $t.Sha) AND trim_version < $ver;
INSERT INTO _cm_guard
  SELECT EXISTS (SELECT 1 FROM transcript_blobs WHERE transcript_id IN (SELECT id FROM _cm_tid))
     AND NOT EXISTS (SELECT 1 FROM transcript_messages m
                     WHERE m.transcript_id IN (SELECT id FROM _cm_tid)
                       AND NOT EXISTS (SELECT 1 FROM _cm_map p WHERE p.old_offset = m.byte_offset))
  WHERE EXISTS (SELECT 1 FROM _cm_tid);
UPDATE transcript_messages SET byte_offset = p.new_offset, byte_length = p.new_length, line_number = p.new_line
  FROM _cm_map p
  WHERE transcript_messages.transcript_id IN (SELECT id FROM _cm_tid) AND p.old_offset = transcript_messages.byte_offset;
UPDATE transcript_blobs SET is_compressed = 1, raw_jsonl = (SELECT c FROM _cm_raw)
  WHERE transcript_id IN (SELECT id FROM _cm_tid);
UPDATE transcripts SET byte_size = $($r.Bytes.Length), content_sha256 = $(SqlStr (Get-Sha256 $r.Bytes)),
       line_count = $($r.LinesOut), trim_version = $ver
  WHERE id IN (SELECT id FROM _cm_tid);
UPDATE transcripts SET updated_at = (SELECT updated_at FROM _cm_tid) WHERE id IN (SELECT id FROM _cm_tid);
COMMIT;
SELECT 'retrimmed ' || id FROM _cm_tid;
DROP TABLE _cm_map; DROP TABLE _cm_raw; DROP TABLE _cm_guard; DROP TABLE _cm_tid;
"@)
  return $sb.ToString()
}

try {
Write-Host "=== archive_transcripts: sweeping $ProjectsRoot ==="
if (-not (Test-Path -LiteralPath $ProjectsRoot)) { throw "Projects root not found: $ProjectsRoot" }

# Staged copies a killed run (hook timeout) left behind; an hour old so a concurrent sweep's are spared.
Get-ChildItem -LiteralPath $env:TEMP -File -Filter 'cm_*' -ErrorAction SilentlyContinue |
  Where-Object { $_.Name -match '^cm_(raw|ingest|reindex|retrim|trimmed)_[0-9a-f]{32}\.(jsonl|sql)$' -and $_.LastWriteTime -lt (Get-Date).AddHours(-1) } |
  Remove-Item -Force -ErrorAction SilentlyContinue

if ($Reindex) {
  # Rebuild the message index of already-archived transcripts from their archived bytes. The stored
  # bytes and transcripts.id are untouched, so memory_sources (keyed on message uuids) keep resolving;
  # seq values may shift. Only message_count is refreshed (updated_at is kept): first/last_message_at
  # feed the digest's "active again" check (v_digest_sessions) and stay as the last ingest set them.
  $where = New-Object System.Collections.Generic.List[string]
  if ($Ids.Count) { [void]$where.Add("id IN (" + ($Ids -join ',') + ")") }
  if ($Only)      { [void]$where.Add("instr(source_path, $(SqlStr $Only)) > 0") }
  $q = "SELECT id, content_sha256 FROM transcripts" + $(if ($where.Count) { " WHERE " + ($where -join ' AND ') } else { '' }) + " ORDER BY id;"
  $done=0; $skipped=0; $errors=0; $msgTotal=0
  foreach ($line in (Run-Sql $q)) {
    if ($line -isnot [string] -or [string]::IsNullOrWhiteSpace($line)) { continue }
    $id,$sha = $line.Trim() -split "`t",2
    try {
      $msgs = (Parse-Bytes (Read-ArchivedBytes ([int]$id) $sha)).Messages
      # Stage the rows, then swap them in only if the transcript still holds the bytes just parsed: a
      # concurrent sweep that re-ingested a grown file in the meantime has already indexed it.
      $sb = New-Object System.Text.StringBuilder
      [void]$sb.AppendLine("CREATE TEMP TABLE _cm_stage_msgs AS SELECT transcript_id, seq, message_uuid, parent_uuid, role, byte_offset, byte_length, line_number, ts, msg_text FROM transcript_messages LIMIT 0;")
      Add-MessageInserts $sb '_cm_stage_msgs' $id $msgs
      [void]$sb.AppendLine(@"
BEGIN IMMEDIATE;
CREATE TEMP TABLE _cm_tid AS SELECT id, updated_at FROM transcripts WHERE id = $id AND content_sha256 = $(SqlStr $sha);
DELETE FROM transcript_messages WHERE transcript_id IN (SELECT id FROM _cm_tid);
INSERT INTO transcript_messages (transcript_id, seq, message_uuid, parent_uuid, role, byte_offset, byte_length, line_number, ts, msg_text)
  SELECT transcript_id, seq, message_uuid, parent_uuid, role, byte_offset, byte_length, line_number, ts, msg_text
  FROM _cm_stage_msgs WHERE EXISTS (SELECT 1 FROM _cm_tid);
UPDATE transcripts SET message_count = $($msgs.Count) WHERE id IN (SELECT id FROM _cm_tid);
UPDATE transcripts SET updated_at = (SELECT updated_at FROM _cm_tid) WHERE id IN (SELECT id FROM _cm_tid);
COMMIT;
SELECT COUNT(*) FROM _cm_tid;
"@)
      $tmp = New-TempPath 'reindex' 'sql'
      Write-Utf8File $tmp $sb.ToString()
      try { $out = Run-SqlFile $tmp } finally { Remove-Item -LiteralPath $tmp -ErrorAction SilentlyContinue }
      if ((@($out | Where-Object { $_ -is [string] }) | Select-Object -Last 1) -eq '1') {
        $done++; $msgTotal += $msgs.Count
        Write-Host ("  ~ transcript {0}  msgs={1}" -f $id, $msgs.Count)
      } else {
        $skipped++
        Write-Host ("  = transcript {0}: re-ingested since it was read; left as the sweep indexed it" -f $id)
      }
    } catch {
      $errors++
      Write-Warning ("  ! transcript {0}: {1}" -f $id, $_.Exception.Message)
    }
    if ($MaxFiles -gt 0 -and $done -ge $MaxFiles) { break }
  }
  Write-Host ("=== reindex done: reindexed={0} skipped(changed)={1} errors={2} messages_indexed={3} ===" -f $done,$skipped,$errors,$msgTotal)
  return
}

if ($Retrim) {
  Initialize-Trimmer
  $ver = [TranscriptTrim]::Version
  $where = New-Object System.Collections.Generic.List[string]
  [void]$where.Add("trim_version < $ver")
  if ($Ids.Count) { [void]$where.Add("id IN (" + ($Ids -join ',') + ")") }
  if ($Only)      { [void]$where.Add("instr(source_path, $(SqlStr $Only)) > 0") }
  $todo = New-Object System.Collections.Generic.List[object]
  foreach ($line in (Run-Sql ("SELECT id, content_sha256, byte_size FROM transcripts WHERE " + ($where -join ' AND ') + " ORDER BY id;"))) {
    if ($line -isnot [string] -or [string]::IsNullOrWhiteSpace($line)) { continue }
    $id,$sha,$size = $line.Trim() -split "`t",3
    [void]$todo.Add([pscustomobject]@{ Id = [int]$id; Sha = $sha; Size = [long]$size })
    if ($MaxFiles -gt 0 -and $todo.Count -ge $MaxFiles) { break }
  }
  Write-Host ("=== retrim: {0} transcript(s) archived under rules older than v{1} ===" -f $todo.Count, $ver)
  $done=0; $skipped=0; $errors=0; $bytesIn=0L; $bytesOut=0L
  $i = 0
  while ($i -lt $todo.Count) {
    # A batch is as many transcripts as fit in -RetrimBatchMB of archived bytes (at least one): their
    # bytes come out in one memdb call and their swaps go back in another.
    $batch = New-Object System.Collections.Generic.List[object]
    $sum = 0L
    while ($i -lt $todo.Count -and ($batch.Count -eq 0 -or $sum + $todo[$i].Size -le $RetrimBatchMB * 1MB)) {
      $sum += $todo[$i].Size; [void]$batch.Add($todo[$i]); $i++
    }
    $temps = New-Object System.Collections.Generic.List[string]
    try {
      $exports = @{}
      foreach ($t in $batch) { $exports[$t.Id] = New-TempPath 'retrim' 'jsonl'; [void]$temps.Add($exports[$t.Id]) }
      $values = ($batch | ForEach-Object { "($($_.Id), $(SqlStr $exports[$_.Id]))" }) -join ', '
      Run-Sql ("SELECT writefile(v.column2, $UncompressedExpr) FROM (VALUES $values) v JOIN transcript_blobs b ON b.transcript_id = v.column1;") | Out-Null

      $swaps = New-Object System.Collections.Generic.List[object]
      foreach ($t in $batch) {
        try {
          if (-not (Test-Path -LiteralPath $exports[$t.Id])) { $skipped++; Write-Host ("  = transcript {0}: no stored bytes" -f $t.Id); continue }
          $bytes = [System.IO.File]::ReadAllBytes($exports[$t.Id])
          if ((Get-Sha256 $bytes) -ne $t.Sha) { throw "archived bytes did not round-trip (got $($bytes.Length) bytes; sha mismatch)" }
          $r = [TranscriptTrim]::Trim($bytes)
          $trimmedPath = New-TempPath 'trimmed' 'jsonl'; [void]$temps.Add($trimmedPath)
          [System.IO.File]::WriteAllBytes($trimmedPath, $r.Bytes)
          $sqlPath = New-TempPath 'retrim' 'sql'; [void]$temps.Add($sqlPath)
          Write-Utf8File $sqlPath (Get-RetrimSql $t $r $trimmedPath $ver)
          [void]$swaps.Add([pscustomobject]@{ T = $t; Sql = $sqlPath; In = $bytes.Length; Out = $r.Bytes.Length })
          $bytes = $null; $r = $null
        } catch {
          $errors++
          Write-Warning ("  ! transcript {0}: {1}" -f $t.Id, $_.Exception.Message)
        }
      }
      if ($swaps.Count -eq 0) { continue }

      # All of the batch's swaps in one memdb call. If one fails (memdb stops at the first error), run
      # them one by one so the culprit is named: those already done are skipped by their guard.
      $ok = @{}; $failed = @{}
      $all = New-TempPath 'retrim' 'sql'; [void]$temps.Add($all)
      Write-Utf8File $all (($swaps | ForEach-Object { [System.IO.File]::ReadAllText($_.Sql) }) -join "`n")
      $results = @()
      try { $results = @(Run-SqlFile $all) }
      catch {
        foreach ($s in $swaps) {
          try { $results += @(Run-SqlFile $s.Sql) }
          catch { $errors++; $failed[$s.T.Id] = $true; Write-Warning ("  ! transcript {0}: {1}" -f $s.T.Id, $_.Exception.Message) }
        }
      }
      foreach ($line in $results) { if ($line -is [string] -and $line -match '^retrimmed (\d+)$') { $ok[[int]$Matches[1]] = $true } }
      foreach ($s in $swaps) {
        if ($ok.ContainsKey($s.T.Id)) {
          $done++; $bytesIn += $s.In; $bytesOut += $s.Out
          Write-Host ("  ~ transcript {0}  {1:N0} -> {2:N0} bytes ({3:P0} kept)" -f $s.T.Id, $s.In, $s.Out, ($s.Out / [double][Math]::Max(1, $s.In)))
        } elseif (-not $failed.ContainsKey($s.T.Id)) {
          $skipped++
          Write-Host ("  = transcript {0}: re-ingested since it was read; left as the sweep stored it" -f $s.T.Id)
        }
      }
    } finally {
      foreach ($p in $temps) { Remove-Item -LiteralPath $p -ErrorAction SilentlyContinue }
    }
  }
  Write-Host ("=== retrim done: retrimmed={0} skipped={1} errors={2} uncompressed {3:N0} -> {4:N0} MB ===" -f $done, $skipped, $errors, ($bytesIn / 1MB), ($bytesOut / 1MB))
  if ($done -gt 0 -and -not $NoVacuum) {
    # The freed pages stay inside the file until VACUUM rewrites it (auto_vacuum is off).
    $before = (Run-Sql 'SELECT page_count * page_size FROM pragma_page_count(), pragma_page_size();' | Select-Object -Last 1)
    try {
      Run-Sql 'VACUUM;' | Out-Null
      $after = (Run-Sql 'SELECT page_count * page_size FROM pragma_page_count(), pragma_page_size();' | Select-Object -Last 1)
      Write-Host ("=== vacuum: database {0:N0} -> {1:N0} MB ===" -f ([long]$before / 1MB), ([long]$after / 1MB))
    } catch {
      Write-Warning ("VACUUM did not run (another connection may hold the database); the space is reused by later writes, and a later -Retrim or VACUUM returns it: " + $_.Exception.Message)
    }
  }
  return
}

# Existing (source_path -> size of the .jsonl when archived) for skip detection.
$existing = @{}
foreach ($line in (Run-Sql "SELECT source_path, source_size FROM transcripts;")) {
  if ($line -isnot [string] -or [string]::IsNullOrWhiteSpace($line)) { continue }
  $p,$sz = $line -split "`t",2
  $existing[$p] = [long]$sz
}

# Map Claude Code session UUID -> DB session id (session_boot.sh records session_uuid).
$sessByUuid = @{}
foreach ($line in (Run-Sql "SELECT session_uuid, id FROM sessions WHERE session_uuid IS NOT NULL;")) {
  if ($line -isnot [string] -or [string]::IsNullOrWhiteSpace($line)) { continue }
  $u,$sid = $line -split "`t",2
  $sessByUuid[$u] = [int]$sid
}

# A folder Windows PowerShell 5.1 cannot list (a path past the 260-character limit, e.g. the
# tool-results folder of a deeply nested scratch-workspace session) must not abort the whole sweep:
# skip it, say so, and archive everything else.
# Windows PowerShell 5.1's -Recurse does not descend into junctions or directory symlinks, and transcript
# folders get moved off C: behind them (seven were, on 19 Dec 2026, and went unseen). Each such folder is
# listed again from its own path, so its files keep their path under $ProjectsRoot and match the rows
# archived before the move. A link is followed once per target, so a link back up the tree cannot loop.
$files = New-Object System.Collections.Generic.List[System.IO.FileInfo]
$scanErrors = New-Object System.Collections.ArrayList
$seenFile = @{}; $seenLink = @{}
$pendingDirs = New-Object System.Collections.Generic.Queue[string]
$pendingDirs.Enqueue($ProjectsRoot)
while ($pendingDirs.Count -gt 0) {
  $dirErrors = $null
  foreach ($item in (Get-ChildItem -LiteralPath $pendingDirs.Dequeue() -Recurse -ErrorAction SilentlyContinue -ErrorVariable dirErrors)) {
    if ($item -is [System.IO.DirectoryInfo]) {
      if (-not $item.LinkType) { continue }
      $target = (@($item.Target) -join '|'); if (-not $target) { $target = $item.FullName }
      if (-not $seenLink.ContainsKey($target)) { $seenLink[$target] = $true; $pendingDirs.Enqueue($item.FullName) }
    } elseif ($item.Extension -eq '.jsonl' -and -not $seenFile.ContainsKey($item.FullName)) {
      $seenFile[$item.FullName] = $true; $files.Add($item)
    }
  }
  if ($dirErrors) { [void]$scanErrors.AddRange(@($dirErrors)) }
}
foreach ($e in @($scanErrors)) { Write-Warning ("archive_transcripts skipped an unreadable folder: " + $e.TargetObject) }
$seen=0; $skipped=0; $ingested=0; $msgTotal=0; $errors=0
foreach ($f in $files) {
  $fullFwd = $f.FullName.Replace('\','/')
  if ($Only -and ($fullFwd -notmatch [regex]::Escape($Only))) { continue }
  $seen++
  try {
    # Fast skip: transcripts are append-only, so an unchanged file keeps the same byte size.
    if ($existing.ContainsKey($fullFwd) -and $existing[$fullFwd] -eq $f.Length) { $skipped++; continue }
    if ($f.Length -gt $MaxReadBytes) {
      $errors++
      Write-Warning ("  ! {0}: {1:N0} MB is too large to read in one piece (limit {2:N0} MB); not archived" -f $f.Name, ($f.Length / 1MB), ($MaxReadBytes / 1MB))
      continue
    }
    $source = Read-BytesShared $f.FullName
    # Never replace archived content with nothing (a 0-byte file has nothing to retain).
    if ($source.Length -eq 0) { $skipped++; continue }

    # What is stored, indexed and hashed is the trimmed copy; source_size keeps the file's own size.
    Initialize-Trimmer
    $trim = [TranscriptTrim]::Trim($source)
    $bytes = $trim.Bytes
    if ($bytes.Length -gt $MaxBytes) {
      $errors++
      Write-Warning ("  ! {0}: trimmed to {1:N0} MB (from {2:N0} MB), over the {3:N0} MB limit for one SQLite value; not archived" -f $f.Name, ($bytes.Length / 1MB), ($f.Length / 1MB), ($MaxBytes / 1MB))
      continue
    }

    # Identity from the path.
    $rel  = $f.FullName.Substring($ProjectsRoot.Length).TrimStart('\','/')
    $segs = $rel -split '[\\/]'
    if ($rel -match '[\\/]subagents[\\/]') { $kind='subagent'; $parent=$segs[1]; $sessionUuid=$f.BaseName }
    else                                   { $kind='main';     $parent=$null;   $sessionUuid=$f.BaseName }
    $sessId = if ($kind -eq 'main' -and $sessByUuid.ContainsKey($sessionUuid)) { $sessByUuid[$sessionUuid] } else { 'NULL' }

    $parsed = Parse-Bytes $bytes
    $msgs   = $parsed.Messages
    $first  = if ($msgs.Count) { ($msgs | Where-Object { $_.ts } | Select-Object -First 1).ts } else { $null }
    $last   = if ($msgs.Count) { ($msgs | Where-Object { $_.ts } | Select-Object -Last  1).ts } else { $null }
    $pathLit = SqlStr $fullFwd
    $rawTmp  = New-TempPath 'raw' 'jsonl'
    $tmp     = New-TempPath 'ingest' 'sql'

    # Metadata + bytes + message index as ONE transaction. The trimmed bytes (the ones parsed above,
    # written to $rawTmp) are read back by readfile() and compressed inside SQLite - before the write
    # lock is taken, and checked by the CHECK on _cm_guard, so a failed read changes nothing - then
    # UPSERTed keyed on source_path: a re-ingested (grown) file UPDATES ITS ROWS IN PLACE, keeping
    # transcripts.id stable. Never DELETE+reinsert here - the cascade on memory_sources would
    # destroy back-pointers (message uuids survive a re-ingest, so surviving pointers stay valid).
    # transcript_messages have no inbound FKs and are simply re-indexed.
    $tidExpr = "(SELECT id FROM transcripts WHERE source_path = $pathLit)"
    $sb = New-Object System.Text.StringBuilder
    [void]$sb.AppendLine(@"
CREATE TEMP TABLE _cm_raw AS SELECT compress(readfile($(SqlStr $rawTmp))) AS c;
CREATE TEMP TABLE _cm_guard (ok INTEGER CHECK (ok = 1));
INSERT INTO _cm_guard SELECT c IS NOT NULL FROM _cm_raw;
BEGIN IMMEDIATE;
INSERT INTO transcripts
  (byte_size, source_size, trim_version, content_sha256, session_uuid, kind,
   parent_session_uuid, source_path, project_id, session_id, line_count,
   message_count, first_message_at, last_message_at)
SELECT $($bytes.Length), $($source.Length), $([TranscriptTrim]::Version), $(SqlStr (Get-Sha256 $bytes)), $(SqlStr $sessionUuid), '$kind',
       $(SqlStr $parent), $pathLit, NULL, $sessId, $($parsed.TotalLines),
       $($msgs.Count), $(SqlDate $first), $(SqlDate $last)
  FROM _cm_raw WHERE c IS NOT NULL
ON CONFLICT (source_path) DO UPDATE SET
  byte_size = excluded.byte_size, source_size = excluded.source_size,
  trim_version = excluded.trim_version, content_sha256 = excluded.content_sha256,
  session_uuid = excluded.session_uuid, kind = excluded.kind,
  parent_session_uuid = excluded.parent_session_uuid, session_id = excluded.session_id,
  line_count = excluded.line_count, message_count = excluded.message_count,
  first_message_at = excluded.first_message_at, last_message_at = excluded.last_message_at;
INSERT INTO transcript_blobs (transcript_id, is_compressed, raw_jsonl)
  SELECT $tidExpr, 1, c FROM _cm_raw WHERE c IS NOT NULL
ON CONFLICT (transcript_id) DO UPDATE SET is_compressed = excluded.is_compressed, raw_jsonl = excluded.raw_jsonl;
DELETE FROM transcript_messages WHERE transcript_id = $tidExpr;
"@)
    Add-MessageInserts $sb 'transcript_messages' $tidExpr $msgs
    [void]$sb.AppendLine("COMMIT;")
    try {
      [System.IO.File]::WriteAllBytes($rawTmp, $bytes)
      Write-Utf8File $tmp $sb.ToString()
      Run-SqlFile $tmp | Out-Null
    } finally { Remove-Item -LiteralPath $rawTmp, $tmp -ErrorAction SilentlyContinue }

    $ingested++; $msgTotal += $msgs.Count
    Write-Host ("  + {0}  [{1}]  lines={2} msgs={3} kept={4:P0}" -f $f.Name, $kind, $parsed.TotalLines, $msgs.Count, ($bytes.Length / [double]$source.Length))
    if ($MaxFiles -gt 0 -and $ingested -ge $MaxFiles) { break }
  } catch {
    $errors++
    Write-Warning ("  ! {0}: {1}" -f $f.Name, $_.Exception.Message)
  }
}

Write-Host ("=== done: seen={0} ingested={1} skipped(unchanged)={2} errors={3} messages_indexed={4} ===" -f $seen,$ingested,$skipped,$errors,$msgTotal)
} catch {
  # Never disrupt a session start/end: log and exit clean even if (e.g.) the database is locked.
  Write-Warning ("archive_transcripts aborted: " + $_.Exception.Message)
  exit 0
}
