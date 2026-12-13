#!/bin/bash
# session_boot.sh — session startup for claude_memory (SQLite, via memdb)
#
#   bash ~/.claude/session_boot.sh [--part 1|2] [--preview] [--full] [working_directory]
#
# Claude Code puts at most 10,000 characters of one hook's output into context. Anything longer is
# saved to a file and replaced by a 2 KB preview, so the rest never reaches the session: every boot
# from Nov 27 to Dec 13 2026 lost its behaviours, reflection and rules that way. The limit is per
# hook, so boot is two SessionStart hooks, each held under BOOT_BUDGET:
#   part 1 (the default)  closes orphaned sessions, opens this session's row, runs the daily
#                         mechanical tier; prints project, session, behaviours, scope questions, rules
#   part 2 (--part 2)     writes nothing; prints recent work, the latest reflection and status
# Claude Code runs an event's hooks in parallel, so part 2 must not depend on part 1's writes: it
# resolves the project without registering it (the first session in a brand-new project folder
# shows the all-projects view in part 2).
# When a part is over budget its least important lines are left out (weakest habits; oldest
# recent work, then the reflection's paragraphs, then its threads) and a line says how many.
#   --preview           both parts uncut, writing nothing: safe to run in the middle of a session
#   --preview --part N  exactly what hook N prints, cut to fit, writing nothing
#   --full              --preview plus the memories / observations / limitations dump

# Headless pipeline guard: an automated worker (claude -p / codex exec run by a multi-agent pipeline)
# sets MAH_HEADLESS=1 and inherits it into this hook. Such workers must NOT boot a memory session:
# no human is there, and it only burns their limited turn. claude -p DOES fire SessionStart, so bail.
[ -n "$MAH_HEADLESS" ] && exit 0
# Maintenance-automation guard: headless passes over the memory database itself (the scheduled
# consolidation runner sets this) work ON the database but are not work sessions. Booting one
# created a session row that nothing ever closed.
[ -n "$CLAUDE_MEMORY_SKIP_BOOT" ] && exit 0

MEMDB="{{MEMDB_POSIX}}"

# Bytes, not characters (a multi-byte character only makes the count safer), kept clear of
# Claude Code's 10,000-character limit. The environment may lower it to test the trimming.
BOOT_BUDGET="${BOOT_BUDGET:-9500}"

PART=1; PART_GIVEN=0; PREVIEW=0; FULL=0
while [ $# -gt 0 ]; do
  case "$1" in
    --part)    PART="$2"; PART_GIVEN=1; shift 2 ;;
    --preview) PREVIEW=1; shift ;;
    --full)    FULL=1; PREVIEW=1; shift ;;
    *) break ;;
  esac
done
WORK_DIR="${1:-$(pwd)}"
# --preview: both parts, uncut. --preview --part N: exactly what hook N prints, cut to fit.
if [ "$PREVIEW" = "1" ] && [ "$PART_GIVEN" = "0" ]; then SHOW1=1; SHOW2=1; CAP=0
elif [ "$PART" = "2" ]; then SHOW1=0; SHOW2=1; CAP=1
else SHOW1=1; SHOW2=0; CAP=1
fi
# Only part 1 of a real boot writes: the session row, orphan closing, project registration, tier 1.
WRITES=0; [ "$PREVIEW" = "0" ] && [ "$SHOW1" = "1" ] && WRITES=1

run_sql() {
  "$MEMDB" -N -e "$1" 2>/dev/null
}

# -r keeps backslashes in lines (Windows paths) unescaped.
run_raw() {
  "$MEMDB" -N -r -e "$1" 2>/dev/null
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
  if [ "$SHOW1" = "1" ]; then
    echo "=== claude_memory UNAVAILABLE: $("$MEMDB" -N -e "SELECT 1" 2>&1 | head -1) ==="
    echo "memdb: $MEMDB -- database: $("$MEMDB" --path 2>/dev/null)"
  fi
  exit 0
fi

# --- Output: sections, held under the hook limit ---------------------------------------------
# fixed TEXT          always printed (an empty TEXT prints a blank line)
# trimmable R M W T   lines T may be left out from the end, lowest rank R first, down to M lines;
#                     W names them in the notice that says how many were left out
SEC_TEXT=(); SEC_RANK=(); SEC_MIN=(); SEC_WHAT=()
fixed()     { SEC_TEXT+=("$1"); SEC_RANK+=(0); SEC_MIN+=(0); SEC_WHAT+=(""); }
trimmable() { [ -n "$4" ] || return 0; SEC_TEXT+=("$4"); SEC_RANK+=("$1"); SEC_MIN+=("$2"); SEC_WHAT+=("$3"); }

NL=$'\n'
# Byte length of $1 into BLEN, without a subshell (forks are slow on Windows).
blen() { local LC_ALL=C; BLEN=${#1}; }
# First $2 bytes of $1, cut back to the last whole line, into CUT.
bcut() { local LC_ALL=C; CUT="${1:0:$2}"; CUT="${CUT%"$NL"*}"; }

SEE_ALL="bash ~/.claude/session_boot.sh --preview"
NOTICE_BYTES=200

emit() {
  local n=${#SEC_TEXT[@]} i r best t last total=0 out=""
  local -a lines cut
  for ((i = 0; i < n; i++)); do
    cut[i]=0
    t="${SEC_TEXT[i]//[!$NL]/}"; lines[i]=$(( ${#t} + 1 ))
    blen "${SEC_TEXT[i]}"; total=$((total + BLEN + 1))
  done
  if [ "$CAP" = "1" ]; then
    while [ "$total" -gt "$BOOT_BUDGET" ]; do
      best=-1
      for ((i = 0; i < n; i++)); do
        r=${SEC_RANK[i]}
        [ "$r" -gt 0 ] && [ "${lines[i]}" -gt "${SEC_MIN[i]}" ] || continue
        if [ "$best" -lt 0 ] || [ "$r" -lt "${SEC_RANK[best]}" ]; then best=$i; fi
      done
      [ "$best" -ge 0 ] || break
      t="${SEC_TEXT[best]}"
      if [ "${lines[best]}" -gt 1 ]; then last="${t##*"$NL"}"; SEC_TEXT[best]="${t%"$NL"*}"
      else last="$t"; SEC_TEXT[best]=""; fi
      lines[best]=$((lines[best] - 1))
      blen "$last"; total=$((total - BLEN - 1))
      [ "${cut[best]}" -eq 0 ] && total=$((total + NOTICE_BYTES))
      cut[best]=$((cut[best] + 1))
    done
  fi
  for ((i = 0; i < n; i++)); do
    if [ "${SEC_RANK[i]}" -eq 0 ] || [ -n "${SEC_TEXT[i]}" ]; then out+="${SEC_TEXT[i]}"$'\n'; fi
    if [ "${cut[i]}" -gt 0 ]; then
      out+="  [${cut[i]} ${SEC_WHAT[i]} left out to fit the hook limit; all of boot, writing nothing: $SEE_ALL]"$'\n'
    fi
  done
  # Last resort, when even the lines that are never trimmed are over budget: cut here and say so,
  # rather than let Claude Code swap everything after the first 2 KB for a preview.
  blen "$out"
  if [ "$CAP" = "1" ] && [ "$BLEN" -gt "$BOOT_BUDGET" ]; then
    bcut "$out" $((BOOT_BUDGET - NOTICE_BYTES))
    out="$CUT"$'\n'"[boot part $PART cut here to fit the hook limit; all of boot, writing nothing: $SEE_ALL]"$'\n'
  fi
  printf '%s' "$out"
}

# --- Step 1: Resolve the project from the working directory (~/.claude/project_resolve.sh) ---
# An SVN working copy matches by repository UUID + project path; otherwise the longest
# project_paths row at or above the folder wins. A folder nothing claims is registered as a project
# when it is a git repository, an SVN working copy or a folder directly under a projects folder
# (rules: consolidator/projects.sql), by part 1 of a real boot only. Work that turns out to be
# another project is named later in the session with mem.ps1 -Action project.
. "$(dirname "${BASH_SOURCE[0]}")/project_resolve.sh"
resolve_project "$WORK_DIR" "$WRITES"
SVN_BRANCH_SQL=$(printf '%s' "$SVN_BRANCH" | sed "s/'/''/g")
PROJECT_SQL=$(printf '%s' "$PROJECT_SLUG" | sed "s/'/''/g")

# =============================================================================================
# Part 1: project, session, behaviours, scope questions, rules
# =============================================================================================
if [ "$SHOW1" = "1" ]; then

case "$PROJECT_STATUS" in
  matched)
    HEAD="=== PROJECT: $PROJECT_SLUG (id=$PROJECT_ID) ===" ;;
  registered)
    HEAD="=== PROJECT: $PROJECT_SLUG (id=$PROJECT_ID) -- registered just now from $PROJECT_HOME ==="
    HEAD+=$'\n'"A new project from this folder. If it is part of another project, or not a project at all, fix it with"
    HEAD+=$'\n'"mem.ps1 -Action project (see RULES below)." ;;
  *)
    HEAD="=== PROJECT: none (working directory not matched) ==="
    HEAD+=$'\n'"DIR: $WORK_DIR" ;;
esac
if [ "$PROJECT_ID" != "NULL" ] && [ -n "$SVN_BRANCH" ]; then
  HEAD+=$'\n'"BRANCH: $SVN_BRANCH"
fi

if [ "$WRITES" = "1" ]; then
  # --- Step 2: Close orphaned active sessions ---
  ORPHANS=$(run_sql "SELECT COUNT(*) FROM sessions WHERE status = 'active';")
  if [ "${ORPHANS:-0}" -gt 0 ]; then
    run_sql "UPDATE sessions SET status = 'abandoned', ended_at = now() WHERE status = 'active';"
    HEAD+=$'\n'"Closed $ORPHANS orphaned session(s)"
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
  HEAD+=$'\n'"=== SESSION: $SESSION_ID ==="

  # --- Step 3b: Mechanical consolidation tier (~/.claude/consolidator/tier1_mechanical.sql) ---
  # Replaces MySQL's hourly event: decay stale observations, expire past-TTL memories. The procedure
  # does real work at most once a day, so every boot after the first one of the day is a no-op.
  run_sql "CALL sp_consolidate_mechanical('boot-$(date +%Y%m%d)');" >/dev/null
else
  # Preview: this session's row, if boot made one, found by the transcript's UUID.
  SESSION_UUID="${CLAUDE_CODE_SESSION_ID:-}"
  case "$SESSION_UUID" in *[!0-9a-zA-Z-]*) SESSION_UUID="" ;; esac
  SESSION_ID=""
  [ -n "$SESSION_UUID" ] && SESSION_ID=$(run_sql "SELECT id FROM sessions WHERE session_uuid = '$SESSION_UUID' ORDER BY id DESC LIMIT 1;")
  SESSION_ID="${SESSION_ID:-?}"
  HEAD+=$'\n'"=== SESSION: $SESSION_ID (preview: nothing written) ==="
fi
fixed "$HEAD"
fixed ""

# --- Step 4: Behaviours (every boot, slim or full) ---
# The current guidance the consolidation pass derives from memories: open conflicts first,
# then rules, then habits at or above behaviour_boot_min_strength. Loaded every session because
# slim boot never surfaced preferences, so a standing rule could be broken repeatedly without the
# memory that stated it ever reaching context. Conflicts and rules are never trimmed; habits are,
# weakest first. A project's own behaviours print in their own block, and override a global one
# on the same subject (which is then left out of the global block).
STATEMENT="replace(replace(statement, char(13), ''), char(10), ' ')"
CONFLICT_NOTE="replace(replace(conflict_note, char(13), ''), char(10), ' ')"
BEHAVIOUR_LINE="CASE
    WHEN status = 'conflict' THEN 'CONFLICT ' || kind || ' ' || subject || ': ' || $STATEMENT ||
                                  IFNULL(' [conflict: ' || $CONFLICT_NOTE || ']', '')
    WHEN kind = 'rule' THEN '- ' || subject || ': ' || $STATEMENT
    ELSE '- ' || subject || ' [' || printf('%.2f', strength) || ']: ' || $STATEMENT END"
BEHAVIOUR_ORDER="ORDER BY (status = 'conflict') DESC, (kind = 'rule') DESC, strength DESC, subject"
GLOBAL_ONLY="project IS NULL
    AND NOT EXISTS (SELECT 1 FROM v_behaviours_boot p WHERE p.project = '$PROJECT_SQL' AND p.subject = g.subject)"
FIRM="(status = 'conflict' OR kind = 'rule')"

FIRM_LINES=$(run_raw "SELECT $BEHAVIOUR_LINE FROM v_behaviours_boot g WHERE $GLOBAL_ONLY AND $FIRM $BEHAVIOUR_ORDER;")
HABIT_LINES=$(run_raw "SELECT $BEHAVIOUR_LINE FROM v_behaviours_boot g WHERE $GLOBAL_ONLY AND NOT $FIRM $BEHAVIOUR_ORDER;")
fixed "=== BEHAVIOURS (current guidance; outranks older memories on the same subject) ==="
if [ -z "$FIRM_LINES$HABIT_LINES" ]; then
  fixed "none yet"
else
  [ -n "$FIRM_LINES" ] && fixed "Rules (and open conflicts):"$'\n'"$FIRM_LINES"
  [ -n "$HABIT_LINES" ] && fixed "Habits (defaults; strength in brackets, strongest first):"
  trimmable 1 0 "weaker habit(s)" "$HABIT_LINES"
fi
fixed ""
if [ -n "$PROJECT_SLUG" ]; then
  PROJECT_LINES=$(run_raw "SELECT $BEHAVIOUR_LINE FROM v_behaviours_boot g WHERE project = '$PROJECT_SQL' $BEHAVIOUR_ORDER;")
  if [ -n "$PROJECT_LINES" ]; then
    fixed "=== BEHAVIOURS for $PROJECT_SLUG only (each overrides a global one on the same subject) ==="
    fixed "$PROJECT_LINES"
    fixed ""
  fi
fi

# Open questions about widening a scoped preference to everywhere (CLAUDE.md Rule 9). The
# consolidation pass adds them; the first session to get {{USER_NAME}}'s answer records it.
SCOPE_ASKS=$(run_sql_with_headers "
  SELECT id, subject, question FROM behaviour_scope_asks WHERE answered_at IS NULL ORDER BY id;")
if has_rows "$SCOPE_ASKS"; then
  fixed "=== SCOPE QUESTIONS for {{USER_NAME}} (ask one at a natural pause; record the answer: mem.ps1 -Action scope -AskId <id> -Outcome widen|keep -Answer \"<his words>\") ==="
  fixed "$SCOPE_ASKS"
  fixed ""
fi

# Only the rules that belong to boot itself: the CLAUDE.md rules are in context already, and
# repeating them here cost 1.5 KB of the hook limit.
fixed "=== RULES (boot's own; the CLAUDE.md rules apply as written) ===
- Session ID for this session: $SESSION_ID
- BEHAVIOURS above are the current guidance. NEVER edit or deactivate a memory to change behaviour: record a newer memory and let the consolidation pass supersede the old one. A behaviour in conflict is {{USER_NAME}}'s to settle -- raise it, do not pick a side.
- PROJECT: when the work turns out to be a project other than PROJECT above (or none matched), name it: mem.ps1 -Action project -SessionId $SESSION_ID -Project <slug> [-Name <name>] [-Path <folder>]. It registers the project if it is new, files this session under it and prints its behaviours and recent work. Name it as soon as the work has a name and documents or code of its own, before it has a folder. If its files start going into another project's folder, ask {{USER_NAME}} whether it should get a folder of its own.
- Boot part 2, a hook of its own, holds recent work, the latest reflection and status. If either part is missing or shows only a preview, run: $SEE_ALL"

fi

# =============================================================================================
# Part 2: recent work, reflection, status
# =============================================================================================
if [ "$SHOW2" = "1" ]; then

[ "$SHOW1" = "1" ] && fixed ""
fixed "=== BOOT PART 2: recent work, reflection, status (part 1 holds the session ID, behaviours and rules) ==="

# --- Step 5: Recent work (age-decayed digest, OptMem-style; ~/.claude/consolidator/digest.sql) ---
# One line per session, recent ones first; older work in rolled-up blocks [a-b] that the
# digest-zoom reference query opens. Sessions the consolidation pass has not digested yet
# show their note titles. Over budget, the oldest lines go first, down to six.
DIGEST_LINES=$(run_sql "SELECT cfg_value FROM consolidation_config WHERE cfg_key = 'digest_boot_lines';")
DIGEST_LINES="${DIGEST_LINES:-16}"
# A project with no history yet (just registered) shows the overview instead of an empty block.
PROJECT_COVER=""
if [ "$PROJECT_ID" != "NULL" ]; then
  PROJECT_COVER=$(run_raw "CALL sp_digest_cover($PROJECT_ID, $DIGEST_LINES);")
fi
if [ -n "$PROJECT_COVER" ]; then
  fixed "=== RECENT WORK: $PROJECT_SLUG (newest first) ==="
  trimmable 2 6 "older recent-work line(s)" "$PROJECT_COVER"
else
  if [ "$PROJECT_ID" != "NULL" ]; then
    fixed "=== RECENT WORK: $PROJECT_SLUG has none yet; all projects below ==="
    fixed ""
  fi
  fixed "=== RECENT WORK BY PROJECT (newest line of each) ==="
  trimmable 2 3 "older project line(s)" "$(run_raw "SELECT display FROM v_digest_project_heads ORDER BY at DESC LIMIT $((DIGEST_LINES / 2));")"
  fixed ""
  fixed "=== RECENT WORK: no project (newest first) ==="
  trimmable 2 3 "older recent-work line(s)" "$(run_raw "CALL sp_digest_cover(NULL, $((DIGEST_LINES / 2)));")"
fi
fixed ""

# --- Step 6: Latest reflection + open threads (sleep-time compute) ---
# The reflection pass (skill 'reflect', task ClaudeReflection) re-reads recent work and writes one
# thought + the open questions it is carrying. Printing it here is the point of the whole
# mechanism: the session starts having "slept on it". Over budget, its last paragraphs go before
# its threads, and the title and newest thread always stay.
REFLECTION_ID=$(run_sql "SELECT id FROM reflections WHERE is_active = 1 ORDER BY id DESC LIMIT 1;")
if [ -n "$REFLECTION_ID" ]; then
  fixed "=== REFLECTION (latest sleep-time pass) ==="
  fixed "$(run_raw "SELECT strftime('%Y-%m-%d', created_at) || ' [' || kind || '] ' || title FROM reflections WHERE id = $REFLECTION_ID;")"
  trimmable 3 0 "reflection line(s)" "$(run_raw "SELECT content FROM reflections WHERE id = $REFLECTION_ID;")"
  OPEN_THREADS=$(run_raw "
    SELECT '  #' || t.id || IFNULL(' [' || p.slug || ']', '') || ' ' || replace(t.question, char(10), ' ')
    FROM reflection_threads t LEFT JOIN projects p ON p.id = t.project_id
    WHERE t.status = 'open' ORDER BY t.updated_at DESC;")
  if [ -n "$OPEN_THREADS" ]; then
    fixed "--- open threads (questions being carried between passes) ---"
    trimmable 4 1 "older open thread(s)" "$OPEN_THREADS"
  fi
  fixed ""
fi

# --- Step 7: Ambient hearing ({{LISTENER_ROOT_WIN}} -> percepts; mute.ps1 toggles) ---
PERCEPTS=$(run_sql "
  SELECT COUNT(*) || ' speech percept(s) in last 24h (latest ' || IFNULL(MAX(heard_at), 'none') || ')'
  FROM percepts WHERE heard_at > datetime(now(), '-1 day');")
[ -n "$PERCEPTS" ] && fixed "=== PERCEPTS: $PERCEPTS -- query percepts/percepts_fts for ambient context ==="

[ "$FULL" = "1" ] || fixed "=== MEMORIES / OBSERVATIONS / LIMITATIONS: not loaded. Query them before decisions (Rule 3), or print them all, writing nothing: bash ~/.claude/session_boot.sh --full ==="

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
  fixed "=== CONSOLIDATION NEEDED: last judgment pass $CONSOL_WHEN; ${NOTES_DUE:-?} notes due, ${NOTES_HELD:-?} deferred ==="
else
  fixed "=== CONSOLIDATION: last judgment pass $CONSOL_WHEN; ${NOTES_DUE:-?} notes due, ${NOTES_HELD:-?} deferred ==="
fi

# --- Step 8b: Memory confirmation (~/.claude/consolidator/confirm.sql) ---
# New memories are drafts until the consolidation pass has checked them against their transcript.
CONFIRM=$(run_sql "
  SELECT COUNT(*) || ' unconfirmed: ' || COALESCE(SUM(status = 'ready'), 0) || ' ready to check, ' ||
         COALESCE(SUM(status = 'waiting'), 0) || ' waiting for their transcript, ' ||
         COALESCE(SUM(status = 'no_source'), 0) || ' with no source to check against'
  FROM v_confirm_worklist;")
fixed "=== MEMORY CONFIRMATION: $CONFIRM ==="

# --- Step 9: Transcript archive (lossless raw record, full-text searchable) ---
TX_COUNT=$(run_sql "SELECT COUNT(*) FROM transcripts;")
fixed "=== TRANSCRIPTS: $TX_COUNT archived (full-text searchable; recall skill: /recall <topic>) ==="

fi

emit

# --- Full memory context (--full only; never a hook, so never capped) ---
if [ "$FULL" = "1" ]; then
echo ""
# Global + project memories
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

# User observations
echo "=== OBSERVATIONS ==="
run_sql_with_headers "
  SELECT category, title, content, confidence, observed_count
  FROM user_observations
  WHERE is_active = 1 AND confidence >= 0.50
  ORDER BY confidence DESC;"
echo ""

# Limitations
echo "=== LIMITATIONS ==="
run_sql_with_headers "
  SELECT id, title, LEFT(content, 150) AS content
  FROM memories
  WHERE category = 'limitation' AND is_active = 1;"
fi
