#!/bin/bash
# session_boot.sh — One-command session startup for claude_memory (SQLite, via memdb)
# Usage: bash ~/.claude/session_boot.sh [--full] [working_directory]
# Returns: session_id, project context, recent work digest, behaviours, observations, limitations
# If working_directory not provided, uses current directory

# Headless pipeline guard: an automated worker (claude -p / codex exec run by a multi-agent pipeline)
# sets MAH_HEADLESS=1 and inherits it into this hook. Such workers must NOT boot a memory session:
# no human is there, and it only burns their limited turn. claude -p DOES fire SessionStart, so bail.
[ -n "$MAH_HEADLESS" ] && exit 0
# Maintenance-automation guard: headless passes over the memory database itself (the scheduled
# consolidation runner sets this) work ON the database but are not work sessions. Booting one
# created a session row that nothing ever closed.
[ -n "$CLAUDE_MEMORY_SKIP_BOOT" ] && exit 0

MEMDB="{{MEMDB_POSIX}}"

# Boot depth. Slim (default) creates the session row + minimal context so the
# automatic SessionStart hook stays cheap; --full also loads the complete
# memories/observations/limitations dump. In slim mode, query the DB (Rule 3)
# for the detail you need instead of loading everything up front.
FULL=0
if [ "$1" = "--full" ]; then FULL=1; shift; fi
WORK_DIR="${1:-$(pwd)}"

run_sql() {
  "$MEMDB" -N -e "$1" 2>/dev/null
}

# True when a run_sql_with_headers result holds a row, not just its header line (memdb prints the
# header even when nothing matches).
has_rows() {
  [ "$(printf '%s\n' "$1" | grep -c .)" -gt 1 ]
}

run_sql_with_headers() {
  "$MEMDB" -e "$1" 2>/dev/null
}

if ! "$MEMDB" -N -e "SELECT 1" >/dev/null 2>&1; then
  echo "=== claude_memory UNAVAILABLE: $("$MEMDB" -N -e "SELECT 1" 2>&1 | head -1) ==="
  echo "memdb: $MEMDB -- database: $("$MEMDB" --path 2>/dev/null)"
  exit 0
fi

# --- Step 1: Resolve the project from the working directory (~/.claude/project_resolve.sh) ---
# An SVN working copy matches by repository UUID + project path; otherwise the longest
# project_paths row at or above the folder wins. A folder nothing claims is registered as a project
# when it is a git repository, an SVN working copy or a folder directly under a projects folder
# (rules: consolidator/projects.sql). Work that turns out to be another project is named later in
# the session with mem.ps1 -Action project.
. "$(dirname "${BASH_SOURCE[0]}")/project_resolve.sh"
resolve_project "$WORK_DIR" 1
SVN_BRANCH_SQL=$(printf '%s' "$SVN_BRANCH" | sed "s/'/''/g")

case "$PROJECT_STATUS" in
  matched)
    echo "=== PROJECT: $PROJECT_SLUG (id=$PROJECT_ID) ===" ;;
  registered)
    echo "=== PROJECT: $PROJECT_SLUG (id=$PROJECT_ID) -- registered just now from $PROJECT_HOME ==="
    echo "A new project from this folder. If it is part of another project, or not a project at all, fix it with"
    echo "mem.ps1 -Action project (see RULES below)." ;;
  *)
    echo "=== PROJECT: none (working directory not matched) ==="
    echo "DIR: $WORK_DIR" ;;
esac
if [ "$PROJECT_ID" != "NULL" ] && [ -n "$SVN_BRANCH" ]; then
  echo "BRANCH: $SVN_BRANCH"
fi

# --- Step 2: Close orphaned active sessions ---
ORPHANS=$(run_sql "SELECT COUNT(*) FROM sessions WHERE status = 'active';")
if [ "${ORPHANS:-0}" -gt 0 ]; then
  run_sql "UPDATE sessions SET status = 'abandoned', ended_at = now() WHERE status = 'active';"
  echo "Closed $ORPHANS orphaned session(s)"
fi

# --- Step 3: Create new session ---
# Claude Code sets CLAUDE_CODE_SESSION_ID to the session UUID (== transcript filename stem).
# Recording it links this DB session to its archived raw transcript (transcripts.session_uuid).
SESSION_UUID="${CLAUDE_CODE_SESSION_ID:-}"
case "$SESSION_UUID" in *[!0-9a-zA-Z-]*) SESSION_UUID="" ;; esac
if [ -n "$SESSION_UUID" ]; then SUID_SQL="'$SESSION_UUID'"; else SUID_SQL="NULL"; fi
if [ -n "$SVN_BRANCH" ]; then BRANCH_SQL="'$SVN_BRANCH_SQL'"; else BRANCH_SQL="NULL"; fi
SESSION_ID=$(run_sql "
  INSERT INTO sessions (project_id, session_uuid, branch, started_at)
  VALUES ($PROJECT_ID, $SUID_SQL, $BRANCH_SQL, now()) RETURNING id;")
if [ "$PROJECT_ID" != "NULL" ] && [ -n "$SESSION_ID" ]; then
  run_sql "INSERT INTO session_projects (session_id, project_id, source) VALUES ($SESSION_ID, $PROJECT_ID, 'folder')
           ON CONFLICT DO NOTHING;" >/dev/null
fi
echo "=== SESSION: $SESSION_ID ==="
echo ""

# --- Step 3b: Mechanical consolidation tier (~/.claude/consolidator/tier1_mechanical.sql) ---
# Replaces MySQL's hourly event: decay stale observations, expire past-TTL memories. The procedure
# does real work at most once a day, so every boot after the first one of the day is a no-op.
run_sql "CALL sp_consolidate_mechanical('boot-$(date +%Y%m%d)');" >/dev/null

# --- Step 4: Recent work (age-decayed digest, OptMem-style; ~/.claude/consolidator/digest.sql) ---
# One line per session, recent ones first; older work in rolled-up blocks [a-b] that the
# digest-zoom reference query opens. Sessions the consolidation pass has not digested yet
# show their note titles. -r keeps backslashes in lines (Windows paths) unescaped.
DIGEST_LINES=$(run_sql "SELECT cfg_value FROM consolidation_config WHERE cfg_key = 'digest_boot_lines';")
DIGEST_LINES="${DIGEST_LINES:-16}"
# A project with no history yet (just registered) shows the overview instead of an empty block.
PROJECT_COVER=""
if [ "$PROJECT_ID" != "NULL" ]; then
  PROJECT_COVER=$("$MEMDB" -N -r -e "CALL sp_digest_cover($PROJECT_ID, $DIGEST_LINES);" 2>/dev/null)
fi
if [ -n "$PROJECT_COVER" ]; then
  echo "=== RECENT WORK: $PROJECT_SLUG (newest first) ==="
  echo "$PROJECT_COVER"
else
  [ "$PROJECT_ID" != "NULL" ] && echo "=== RECENT WORK: $PROJECT_SLUG has none yet; all projects below ===" && echo ""
  echo "=== RECENT WORK BY PROJECT (newest line of each) ==="
  "$MEMDB" -N -r -e "SELECT display FROM v_digest_project_heads ORDER BY at DESC LIMIT $((DIGEST_LINES / 2));" 2>/dev/null
  echo ""
  echo "=== RECENT WORK: no project (newest first) ==="
  "$MEMDB" -N -r -e "CALL sp_digest_cover(NULL, $((DIGEST_LINES / 2)));" 2>/dev/null
fi
echo ""

# --- Step 4b: Behaviours (every boot, slim or full) ---
# The current guidance the consolidation pass derives from memories: open conflicts first,
# then rules, then habits at or above behaviour_boot_min_strength. Small by design so it can
# load every session -- slim boot never surfaced preferences, so a standing rule could be broken
# repeatedly without the memory that stated it ever reaching context.
# A project's own behaviours print in their own block, and override a global one on the same
# subject (which is then left out of the global block).
echo "=== BEHAVIOURS (current guidance; outranks older memories on the same subject) ==="
PROJECT_SQL=$(printf '%s' "$PROJECT_SLUG" | sed "s/'/''/g")
BEHAVIOURS=$(run_sql_with_headers "
  SELECT kind, strength, status, subject, statement, IFNULL(conflict_note, '') AS conflict_note
  FROM v_behaviours_boot g
  WHERE g.project IS NULL
    AND NOT EXISTS (SELECT 1 FROM v_behaviours_boot p WHERE p.project = '$PROJECT_SQL' AND p.subject = g.subject)
  ORDER BY (status = 'conflict') DESC, (kind = 'rule') DESC, strength DESC, subject;")
if has_rows "$BEHAVIOURS"; then
  echo "$BEHAVIOURS"
else
  echo "none yet"
fi
echo ""
if [ -n "$PROJECT_SLUG" ]; then
  PROJECT_BEHAVIOURS=$(run_sql_with_headers "
    SELECT kind, strength, status, subject, statement, IFNULL(conflict_note, '') AS conflict_note
    FROM v_behaviours_boot WHERE project = '$PROJECT_SQL'
    ORDER BY (status = 'conflict') DESC, (kind = 'rule') DESC, strength DESC, subject;")
  if has_rows "$PROJECT_BEHAVIOURS"; then
    echo "=== BEHAVIOURS for $PROJECT_SLUG only (each overrides a global one on the same subject) ==="
    echo "$PROJECT_BEHAVIOURS"
    echo ""
  fi
fi

# Open questions about widening a scoped preference to everywhere (CLAUDE.md Rule 9). The
# consolidation pass adds them; the first session to get {{USER_NAME}}'s answer records it.
SCOPE_ASKS=$(run_sql_with_headers "
  SELECT id, subject, question FROM behaviour_scope_asks WHERE answered_at IS NULL ORDER BY id;")
if has_rows "$SCOPE_ASKS"; then
  echo "=== SCOPE QUESTIONS for {{USER_NAME}} (ask one at a natural pause; record the answer: mem.ps1 -Action scope -AskId <id> -Outcome widen|keep -Answer \"<his words>\") ==="
  echo "$SCOPE_ASKS"
  echo ""
fi

# --- Step 4c: Latest reflection + open threads (sleep-time compute) ---
# The nightly reflection pass (skill 'reflect', task ClaudeNightlyReflection) re-reads
# recent work and writes one thought + the open questions it is carrying. Printing it
# here is the point of the whole mechanism: the session starts having "slept on it".
REFLECTION=$("$MEMDB" -N -r -e "
  SELECT strftime('%Y-%m-%d', created_at) || ' [' || kind || '] ' || title || char(10) || content
  FROM reflections WHERE is_active = 1 ORDER BY id DESC LIMIT 1;" 2>/dev/null)
if [ -n "$REFLECTION" ]; then
  echo "=== REFLECTION (latest sleep-time pass) ==="
  echo "$REFLECTION"
  OPEN_THREADS=$("$MEMDB" -N -r -e "
    SELECT '  #' || t.id || IFNULL(' [' || p.slug || ']', '') || ' ' || t.question
    FROM reflection_threads t LEFT JOIN projects p ON p.id = t.project_id
    WHERE t.status = 'open' ORDER BY t.updated_at DESC;" 2>/dev/null)
  if [ -n "$OPEN_THREADS" ]; then
    echo "--- open threads (questions being carried between passes) ---"
    echo "$OPEN_THREADS"
  fi
  echo ""
fi

# --- Step 4d: Ambient hearing ({{LISTENER_ROOT_WIN}} -> percepts; mute.ps1 toggles) ---
PERCEPTS=$(run_sql "
  SELECT COUNT(*) || ' speech percept(s) in last 24h (latest ' || IFNULL(MAX(heard_at), 'none') || ')'
  FROM percepts WHERE heard_at > datetime(now(), '-1 day');" 2>/dev/null)
if [ -n "$PERCEPTS" ]; then
  echo "=== PERCEPTS: $PERCEPTS -- query percepts/percepts_fts for ambient context ==="
  echo ""
fi

# --- Steps 5-7: full memory context (loaded only with --full) ---
if [ "$FULL" = "1" ]; then

# --- Step 5: Global + project memories ---
echo "=== MEMORIES ==="
if [ "$PROJECT_ID" != "NULL" ]; then
  run_sql_with_headers "
    SELECT id, memory_type, category, title, LEFT(content, 100) AS content
    FROM memories
    WHERE is_active = 1 AND (expires_at IS NULL OR expires_at > now())
      AND (project_id IS NULL OR project_id = $PROJECT_ID)
    ORDER BY priority ASC, memory_type, category;"
else
  run_sql_with_headers "
    SELECT id, memory_type, category, title, LEFT(content, 100) AS content
    FROM memories
    WHERE is_active = 1 AND project_id IS NULL
      AND (expires_at IS NULL OR expires_at > now())
    ORDER BY priority ASC, memory_type, category;"
fi
echo ""

# --- Step 6: User observations ---
echo "=== OBSERVATIONS ==="
run_sql_with_headers "
  SELECT category, title, content, confidence, observed_count
  FROM user_observations
  WHERE is_active = 1 AND confidence >= 0.50
  ORDER BY confidence DESC;"
echo ""

# --- Step 7: Limitations ---
echo "=== LIMITATIONS ==="
run_sql_with_headers "
  SELECT id, title, LEFT(content, 150) AS content
  FROM memories
  WHERE category = 'limitation' AND is_active = 1;"
echo ""

else
  echo "=== MEMORIES / OBSERVATIONS / LIMITATIONS: not loaded (slim boot) ==="
  echo "Query the memories table for relevant items BEFORE decisions (Rule 3),"
  echo "or run: bash ~/.claude/session_boot.sh --full"
  echo ""
fi

# --- Step 8: Consolidation status ---
# The judgment pass (consolidate-memory-db; the optional ClaudeMemoryConsolidation task runs it
# every 3h) records every action in consolidation_log. The daily mechanical pass (mechanical_run,
# decay_observation) is not a judgment pass, so it does not count. Notes the pass deferred carry
# last_reviewed and are skipped for review_interval_days: they are counted apart from notes due.
# NEEDED = notes are due and the last pass is 6h+ old (two scheduled runs missed), or none ever ran.
IFS=$'\t' read -r LAST_CONSOL CONSOL_AGE NOTES_DUE NOTES_HELD <<< "$(run_sql "
  WITH last AS (
    SELECT MAX(created_at) AS at FROM consolidation_log
    WHERE dry_run = 0 AND reverted = 0
      AND action NOT IN ('mechanical_run', 'decay_observation', 'error')
  ), cfg AS (
    SELECT COALESCE((SELECT CAST(cfg_value AS INTEGER) FROM consolidation_config
                     WHERE cfg_key = 'review_interval_days'), 30) AS days
  )
  SELECT COALESCE(strftime('%Y-%m-%d %H:%M', last.at), 'never'),
         COALESCE(CAST((julianday(now()) - julianday(last.at)) * 24 AS INTEGER), -1),
         (SELECT COUNT(*) FROM session_notes WHERE is_consolidated = 0
            AND (last_reviewed IS NULL OR last_reviewed < datetime(now(), '-' || cfg.days || ' days'))),
         (SELECT COUNT(*) FROM session_notes WHERE is_consolidated = 0
            AND last_reviewed >= datetime(now(), '-' || cfg.days || ' days'))
  FROM last, cfg;")"
LAST_CONSOL=${LAST_CONSOL:-never}
if [ "$LAST_CONSOL" = "never" ]; then CONSOL_WHEN="never"; else CONSOL_WHEN="$LAST_CONSOL (${CONSOL_AGE}h ago)"; fi
if [ "$LAST_CONSOL" = "never" ] || { [ "${NOTES_DUE:-0}" -gt 0 ] && [ "${CONSOL_AGE:-0}" -ge 6 ]; }; then
  echo "=== CONSOLIDATION NEEDED: last judgment pass $CONSOL_WHEN; ${NOTES_DUE:-?} notes due, ${NOTES_HELD:-?} deferred ==="
else
  echo "=== CONSOLIDATION: last judgment pass $CONSOL_WHEN; ${NOTES_DUE:-?} notes due, ${NOTES_HELD:-?} deferred ==="
fi

# --- Step 8b: Memory confirmation (~/.claude/consolidator/confirm.sql) ---
# New memories are drafts until the consolidation pass has checked them against their transcript.
CONFIRM=$(run_sql "
  SELECT COUNT(*) || ' unconfirmed: ' || COALESCE(SUM(status = 'ready'), 0) || ' ready to check, ' ||
         COALESCE(SUM(status = 'waiting'), 0) || ' waiting for their transcript, ' ||
         COALESCE(SUM(status = 'no_source'), 0) || ' with no source to check against'
  FROM v_confirm_worklist;")
echo "=== MEMORY CONFIRMATION: $CONFIRM ==="

echo ""

# --- Step 9: Transcript archive (lossless raw record, full-text searchable) ---
TX_COUNT=$(run_sql "SELECT COUNT(*) FROM transcripts;")
echo "=== TRANSCRIPTS: $TX_COUNT archived (full-text searchable) ==="
echo "Recall prior work with the 'recall' skill (/recall <topic>) -- wraps search-transcripts / read-transcript-context / resolve-memory-sources over the archive."
echo ""

echo "=== RULES (follow every response) ==="
echo "- ALL storage goes to the database. NEVER write to .md files for memory/context/notes."
echo "- BEFORE decisions: query memories table for relevant preferences and past work."
echo "- DURING work: write session_notes in real time (memory skill). UPDATE code_entities after edits."
echo "- AFTER edits: UPDATE code_entities signatures, purposes, dependencies in the DB."
echo "- PREFERENCES (Rule 9): when {{USER_NAME}} expresses one, scope decides whether to ask. Bound to one project, or to a circumstance you can write into it (\"during an initial build\", \"when training a model\"): save it WITHOUT asking (mem.ps1 -Action memory -Consent unasked -Project <slug> | -Circumstance \"<when ...>\") and say in one line that you saved it and where it applies. Would apply everywhere: ask first, then -Consent approved. Never save what he says is not a preference or only a reminder."
echo "- NEVER rely on conversation context alone — query the database to verify."
echo "- BEHAVIOURS above are the current guidance. NEVER edit or deactivate a memory to change behaviour: record a newer memory and let the consolidation pass supersede the old one. A behaviour in conflict is {{USER_NAME}}'s to settle -- raise it, do not pick a side."
echo "- PROJECT: when the work turns out to be a project other than PROJECT above (or none matched), name it: mem.ps1 -Action project -SessionId $SESSION_ID -Project <slug> [-Name <name>] [-Path <folder>]. It registers the project if it is new, files this session under it and prints its behaviours and recent work. Name it as soon as the work has a name and documents or code of its own, before it has a folder. If its files start going into another project's folder, ask {{USER_NAME}} whether it should get a folder of its own."
echo "- RECALL past work with the 'recall' skill (/recall <topic>): when the user references a prior discussion/decision, it full-text searches transcripts + notes and returns the verbatim exchange with back-pointers -- do this BEFORE reconstructing from memory."
echo "- Session ID for this session: $SESSION_ID"
