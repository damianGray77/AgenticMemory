---
name: consolidate-memory-db
description: Run the autonomous consolidation pass over the claude_memory SQLite database — promote durable session notes to memories, dismiss ephemeral ones, normalize category drift, merge duplicate memories, stamp provenance back-pointers, check every new memory against the transcript it came from (correcting it if it is not faithful) and confirm it, resolve the behaviours derived from memories (current guidance, with newer statements superseding older ones), file sessions under the projects they worked on (registering a named body of work that has no project yet), and write the recent-work digest that session boot prints (one line per finished session, rolled up into older blocks). Every mutation goes through rail-enforcing procedures (run by memdb) that honor the enabled kill switch, dry_run, confidence thresholds, a per-run blast-radius cap, and a reversible audit log. Use for scheduled or manual memory consolidation.
---

# Memory Consolidation Pass

You are running the consolidation pass over the `claude_memory` database. **Your job is judgment; the procedures enforce safety.** Never write to `memories`, `session_notes`, `memory_sources`, `behaviours`, `behaviour_evidence`, `behaviour_source_reviews`, `digest_lines`, `digest_session_reviews`, `projects`, `session_projects` or `project_session_reviews` directly — only via the `sp_*` procedures below. They read the `enabled` kill switch, `dry_run`, thresholds, and the per-run cap from `consolidation_config`, and log every action (proposed or applied) to `consolidation_log` for reversibility.

Database CLI (SQLite; memdb runs `CALL sp_...` itself, one transaction per call):
`"{{MEMDB_POSIX}}" -e "<SQL>"`

**Mechanics — avoid shell-escaping bugs.** Note titles/content contain apostrophes, quotes, and backslashes. For any `sp_promote_note` call (free-text content), write the `CALL` statements to a temp file `{{CONSOLIDATOR_ROOT_WIN}}\runs\<RUN>.sql` (`{{CONSOLIDATOR_ROOT_POSIX}}/runs/<RUN>.sql` in Bash) and execute it with `"{{MEMDB_POSIX}}" -f {{CONSOLIDATOR_ROOT_POSIX}}/runs/<RUN>.sql`. Not under `~/.claude`: Claude Code protects that folder, so a headless run is denied there whatever the allow rules say. Inside SQL string literals escape `'` as `''`; backslashes are ordinary characters, so Windows paths need no escaping. Do not hand-build fragile `-e` strings for free text.

**`confirm-only`:** when this skill is invoked with the argument `confirm-only`, run step 0, step 5 and step 9 only.

## 0. Preflight
- `SELECT cfg_key,cfg_value FROM consolidation_config;` — if `enabled=0`, STOP. Note whether `dry_run=1` (propose-only) or `0` (applies).
- Generate a run id: `RUN="auto-$(date +%Y%m%d-%H%M)"`. Use this exact run_id for **every** proc call this pass.
- `SELECT * FROM v_consolidation_backlog;` — get the lay of the land.

## 1. Mechanical tier
`CALL sp_consolidate_mechanical('<RUN>');`
Decays stale observations and expires past-TTL memories (logged; throttled to once/day).

## 2. Normalize category drift
- `SELECT category, COUNT(*) FROM memories WHERE is_active=1 GROUP BY category ORDER BY 2 DESC;`
- Identify redundant/near-duplicate labels and pick one canonical name (e.g. `conventions`→`convention`; collapse the `planned_work`/`pending_work`/`deferred`/`future_work`/`in_progress_plan` cluster).
- For each: `CALL sp_normalize_category('<from>','<to>','<RUN>');`

## 3. Promote / dismiss the note backlog
- Pull a batch oldest-first, **skipping notes you already reviewed-and-kept recently**: `SELECT id,session_id,note_type,title,content FROM session_notes WHERE is_consolidated=0 AND (last_reviewed IS NULL OR last_reviewed < datetime(now(), '-' || (SELECT cfg_value FROM consolidation_config WHERE cfg_key='review_interval_days') || ' days')) ORDER BY created_at ASC LIMIT 60;` (the `last_reviewed` filter keeps you from re-reading notes already triaged as "leave"; ordering by `created_at` matches `ix_notes_consolidation`, no sort step).
- For each note, judge:
  - **Durable** (decision, preference, completed work, limitation, requirement, architecture, reusable discovery) → `CALL sp_promote_note(<note_id>,'<memory_type>','<category>','<title>','<content>','<RUN>');`. Choose `memory_type` ∈ (user|feedback|project|reference), a canonical `category`, a crisp `title`, and self-contained `content`. Provenance + back-pointer are stamped automatically.
  - **Ephemeral** (transient status, superseded progress, one-off chatter) → `CALL sp_dismiss_note(<note_id>,'<why>','<RUN>');`
  - **Uncertain** → `CALL sp_defer_note(<note_id>,'<why>','<RUN>');` — records that you reviewed it and chose to keep it for now, so it drops out of the batch for `review_interval_days` (default 30) instead of being re-read every run. Use this for genuinely ambiguous notes; promote the clear keepers and dismiss the clear chaff so the backlog actually shrinks.
- The per-run cap (`max_actions_per_run`) bounds applied actions; the backlog drains over successive daily runs. **Do not try to clear it all at once.**

## 4. Merge duplicate memories
- `SELECT id,category,title FROM memories WHERE is_active=1 ORDER BY category,title;`
- When two memories clearly state the same thing, pick the better/more-complete one as the survivor: `CALL sp_merge_memory(<keep_id>,<drop_id>,<confidence 0.00-1.00>,'<why>','<RUN>');`
- Be conservative — only true duplicates. Below `min_merge_confidence` the proc refuses. Distinct-but-related memories are NOT duplicates; leave them.

## 5. Confirm memories against their transcripts
Every new memory starts unconfirmed (`memories.confirmed = 0`). This step checks each one against the conversation it came from, corrects it if it is not faithful, and confirms it. **A confirmed memory is the append-only record and is never edited again; this step is the only place an unconfirmed one may change, and only to make it faithful.** Procedure and view: `~/.claude/consolidator/confirm.sql`; its header explains the model. It exists because the condition in "the admin app would expose card numbers and PINs *if* IIS allowed anonymous access" was dropped in the session's own notes (2775, 2771), copied faithfully into memories 2137 and 2140, and repeated as fact in a client email. So **never check a memory against its note**: the note is where that error happened.

- **Gate:** `SELECT cfg_value FROM consolidation_config WHERE cfg_key='confirm_enabled';` If `0`, skip this step. When `confirm_dry_run=1` the calls only log proposals.
- **Worklist** (oldest first): `SELECT memory_id, status, transcript_id, from_note_id, origin_at, memory_type, category, title, content FROM v_confirm_worklist WHERE status IN ('ready','no_source') ORDER BY created_at LIMIT 20;` (`waiting` rows are skipped: their transcript is not archived that far yet.)
- **`no_source`:** `CALL sp_confirm_memory(<id>, 'no_source', NULL, NULL, '<why>', '<RUN>');` It stays unconfirmed and session boot shows it.
- **Find the discussion** in the transcript (`origin_at` is local time; transcript `ts` is UTC):
  - Search: `SELECT seq, role, ts, LEFT(msg_text, 300) FROM transcript_messages WHERE transcript_id = <tid> AND id IN (SELECT rowid FROM transcript_messages_fts WHERE transcript_messages_fts MATCH fts_any('<distinctive terms from the memory>')) ORDER BY seq LIMIT 15;` then read around each hit: `SELECT seq, role, ts, msg_text FROM transcript_messages WHERE transcript_id = <tid> AND seq BETWEEN <a> AND <b> ORDER BY seq;`
  - Messages {{USER_NAME}} typed while Claude was working (mid-turn `queued_command` attachments) are indexed as `role = 'user'` messages, so the search above finds them.
  - `msg_text` holds {{USER_NAME}}'s messages, Claude's text to {{USER_NAME}} and subagent reports. Tool calls show only as `[tool_use: Name]` and tool results are not indexed. When a central claim rests on what a tool returned, read that message raw: `SELECT CAST(substr(uncompress(b.raw_jsonl), m.byte_offset + 1, m.byte_length) AS TEXT) FROM transcript_messages m JOIN transcript_blobs b ON b.transcript_id = m.transcript_id WHERE m.transcript_id = <tid> AND m.seq = <seq>;`
- **What counts as evidence:** {{USER_NAME}}'s messages, what tools returned, and what Claude told {{USER_NAME}}. **Not evidence:** the session's own note- and memory-writing (Write calls to note files, `mem.ps1` commands — reading them would let a bad memory confirm itself), `session_notes` rows, other memories. A subagent report is model output: a claim, not a verified fact.
- **Faithful means, checked in this order:**
  1. **Conditions and uncertainty survive.** Every "if", "unless", "depends on", "only when", "unverified", "likely", "unconfirmed", "from the code only" that the discussion attached to a claim is still attached in the memory, **title included**. A title that drops it is unfaithful even when the body keeps it (2140).
  2. **A combined conclusion keeps the conditions of everything it combines** (2137 joined "the databases are production restores" with the code review's findings and lost the review's "if").
  3. **Who said or decided it.** "{{USER_NAME}} decided X" must be {{USER_NAME}}'s words; Claude's inference or a subagent's report must not read as {{USER_NAME}}'s decision or as verified fact.
  4. **Status is not further along than it was:** proposed vs approved vs built vs committed vs sent.
  5. **Numbers, names, ids, paths and dates match.**
  6. **A correction made earlier in the same discussion is reflected.**
  Not a fidelity problem: wording, brevity, a minor detail left out, or a detail from tool output you could not locate. Do not correct what you cannot show to be wrong.
- **Faithful:** `CALL sp_confirm_memory(<id>, 'faithful', NULL, NULL, '<what you checked, with transcript seq numbers>', '<RUN>');`
- **Not faithful:** make the smallest change that makes it faithful (put the condition back, fix the attribution, the status or the number) and keep everything else word for word. Pass the full corrected title and/or content, `NULL` for whichever is unchanged: `CALL sp_confirm_memory(<id>, 'corrected', '<title or NULL>', '<content or NULL>', '<what was wrong, citing transcript seq numbers>', '<RUN>');` Free text goes through the `runs/<RUN>.sql` file, as for promotions.
- **Genuinely unsure:** make no call; it comes back next run. Name it in the report.
- **Check the log:** `SELECT action, LEFT(reason,150) FROM consolidation_log WHERE run_id='<RUN>' AND action IN ('error','capped') AND target_table = 'memories' ORDER BY id;` Fix and retry an `error`. After `capped`, stop this step.

## 6. Resolve behaviours
Behaviours are the current guidance worked out from memories. **Memories are an append-only record of what happened: never edit or deactivate one to change behaviour.** (Only confirmed memories reach the worklist below; step 5 is the one place an unconfirmed memory is corrected, and only for fidelity.) When {{USER_NAME}}'s guidance changes, the newer memory supersedes the older one *here*, in the evidence, and the older memory stays exactly as it was. Procedures and views are in `~/.claude/consolidator/behaviours.sql`; its header explains the model.

- **Gate:** `SELECT cfg_value FROM consolidation_config WHERE cfg_key='behaviours_enabled';` If `0`, skip this whole step. It stays off until {{USER_NAME}} has reviewed the supervised backfill.
- **Refresh** (applies habit decay): `CALL sp_refresh_behaviours('<RUN>');`
- **Load the scale and the existing subjects:**
  - `SELECT kind, anchor_weight, description FROM behaviour_evidence_kinds ORDER BY anchor_weight DESC;`
  - `SELECT subject, kind, strength, status, statement FROM behaviours WHERE status <> 'retired' ORDER BY subject;`
- **Worklist** (oldest first, so a newer statement is always handled after the evidence it may supersede): `SELECT source_type, source_id, type, category, title, content, dated, project, project_id, consent FROM v_behaviour_worklist LIMIT 40;`
- **For each source,** decide which subjects it bears on. It can be none, one or several: memory 1634 is both a "never use Python" statement and a record of two corrections about how files get edited, and those belong to different subjects.
  - **Subject:** reuse an existing one whenever it fits; create a new one only when nothing covers it. Dotted lowercase, area first: `tooling.scripting-languages`, `workflow.file-edits`, `communication.reasoning`. Pass a `project_id` only when the guidance is specific to one project.
  - **Kind and weight:** pick the kind from the scale. Pass `NULL` for the weight to use its anchor; move off the anchor (±0.05 at most, enforced) only for emphasis, such as "REQUIREMENT" or "never".
  - **`event_key`:** when one real event is recorded in several places (a note, a memory and an observation of the same correction), give all of them the same key, `event:<yyyy-mm-dd>:<short-slug>`, so it counts once. Otherwise pass `NULL`.
  - **`occurred_at`:** pass the date it happened when the source records an earlier one (a memory written on 09-17 that describes a correction on 08-28). Otherwise `NULL`.
  - **It agrees with the current statement:** `CALL sp_link_evidence('<subject>', NULL, '<source_type>', <id>, '<kind>', NULL, NULL, NULL, NULL, '<rationale>', '<RUN>');`
  - **No behaviour yet:** `CALL sp_upsert_behaviour('<subject>', NULL, '<statement>', '<reason>', '<RUN>');`, then link it.
  - **It is a newer statement from {{USER_NAME}} (kind at or above the rule threshold) that changes the guidance:** rewrite the statement with `sp_upsert_behaviour`, link the new evidence, then `CALL sp_supersede_evidence(<old_evidence_id>, <new_evidence_id>, '<reason>', '<RUN>');` for **each** older evidence row the change replaces, and only those. Evidence that still holds stays live. Find ids with `SELECT id, source_type, source_id, evidence_kind, weight, occurred_at, superseded_by FROM behaviour_evidence WHERE behaviour_id = <id>;`
  - **It is weaker and disagrees** (an inference or pattern against something {{USER_NAME}} said): link it with stance `'opposes'`. The behaviour becomes a `conflict` and is shown to {{USER_NAME}} at the next session boot. **Never resolve a conflict yourself, and never rewrite a statement on weaker evidence.**
  - **Finished with the source** (all of its links went in, or it bears on no behaviour): `CALL sp_mark_reviewed('<source_type>', <id>, '<outcome, e.g. linked to workflow.file-edits / no behaviour>', '<RUN>');`
- **Statements:** one or two sentences, imperative, self-contained, saying what to do *now* (not the history). For a rule with exceptions, name them.
- **Check the log before marking a source reviewed.** The procedures log problems instead of raising them: `SELECT action, LEFT(reason,150) FROM consolidation_log WHERE run_id='<RUN>' AND action IN ('error','capped','supersede_refused','review_deferred_capped') ORDER BY id;` Fix and retry an `error`. `supersede_refused` means the replacement was too weak or older, so link it as opposing instead. After `capped`, stop this step; the remaining sources stay queued for the next run.
- **Retire** a behaviour only when its subject no longer applies at all (a change goes through `sp_upsert_behaviour`): `CALL sp_retire_behaviour('<subject>', NULL, '<reason>', '<RUN>');`
- **Scope** (CLAUDE.md Rule 9; the SCOPE section of the behaviours.sql header). A behaviour is global (`NULL` project) or one project's; a circumstance lives in the statement ("When training a model, ...").
  - **A memory saved without asking** (`consent = 'unasked'`): link it as `unasked_scoped`, in its project when `project_id` is set (pass that id as the project argument to `sp_upsert_behaviour` and `sp_link_evidence`), otherwise global with its circumstance (the memory's first line, "Applies when ...") kept in the statement. Never weigh it as `stated_preference`: {{USER_NAME}} did not approve saving it.
  - **A later confirmation** of an unasked one (a memory with `consent = 'approved'`, or {{USER_NAME}} repeating it) links to the same behaviour at its own weight; a confirmation makes it a rule.
  - **The same preference in another project:** give it the *same subject* in each project, so `v_scope_widen_candidates` can see it is held in more than one.
  - **An answered scope question** (a memory whose content begins "Approved for everywhere when asked (scope question N, subject S)"): `CALL sp_rescope_behaviour('<S>', <project id of the strongest scoped copy>, NULL, 'widened on {{USER_NAME}}''s answer, scope question N', '<RUN>');`, link the memory to the now-global behaviour as `stated_preference`, rewrite its statement for everywhere with `sp_upsert_behaviour` if it names the project, and retire the other scoped copies: `CALL sp_retire_behaviour('<S>', <their project id>, 'widened to global, scope question N', '<RUN>');`.
  - **A global behaviour that belongs to one project** (it names the project or only makes sense there): `CALL sp_rescope_behaviour('<subject>', NULL, <project id>, '<why>', '<RUN>');`. It is refused when that project already holds the subject: link there and retire the global one instead.
- **Ask about widening**, once the worklist is done: `SELECT subject, project_slugs, projects, statements FROM v_scope_widen_candidates;`. For each, `CALL sp_scope_ask('<subject>', '<question>', '<RUN>');`. The question is one plain sentence of at most 300 characters that says the preference in its own words, names the projects, and ends by asking whether it should apply everywhere, e.g. `You asked for numbered, self-contained review findings in both Concept Core and Nova; should that hold for every review?` Never make a behaviour global without {{USER_NAME}}'s answer.

## 7. File sessions under projects
Boot files each session under the project of the folder it started in, and a session names its project when the work turns out to be another one (`mem.ps1 -Action project`). This step catches what both missed: work on one project done from another project's folder or a scratch folder, and a body of work that has a name but no project yet (Concept Core grew out of an AgenticMemory conversation and ran there for two weeks before it had a folder). It runs before the digest so each session's line lands in the right project. Procedures and views are in `~/.claude/consolidator/projects.sql`; its header explains the rules.

- **Gate:** `SELECT cfg_value FROM consolidation_config WHERE cfg_key='projects_enabled';` If `0`, skip this whole step.
- **The projects:** `SELECT slug, name, registered_by, folders, sessions, description FROM v_projects ORDER BY slug;`
- **The sessions, oldest first:** `SELECT session_id, project, filed_under, transcript_dir, note_count, note_titles, has_leaf FROM v_project_worklist ORDER BY session_id LIMIT 30;` Read the notes, and what {{USER_NAME}} asked when the titles do not settle it (the same queries as step 8).
- **Decide, per session:**
  - **Its work was on the project it is filed under** (or on nothing project-shaped: a question, a lookup, a setting): nothing to file.
  - **Its work was mostly on another registered project:** `CALL sp_project_file_session(<session_id>, '<slug>', 1, '<why>', '<RUN>');` (1 = make it the primary project, which the digest files the session's line under). Partly on another project: the same call with `0`, which adds the link and keeps the primary.
  - **Its work was on a named body of work with no project:** register it only when it is a project in its own right (something that would have its own folder if it were set up properly, not a feature of an existing project: the listener and voice ID are part of AgenticMemory, the wording bank part of Concept Core) **and** either it has documents or code of its own, or its name has come up in at least three sessions (`SELECT COUNT(DISTINCT session_id) FROM session_notes WHERE title LIKE '%<name>%' OR content LIKE '%<name>%';`). Then `CALL sp_project_register('<slug>', '<Name>', '<one-line description>', '<RUN>');` (slug: lowercase words joined by hyphens) and file the session under it. Otherwise record it in the review outcome (`unfiled: <name>`) so a later pass can count it.
  - **Mark it read** in every case: `CALL sp_project_review_session(<session_id>, '<outcome, e.g. filed: concept-core (primary) / own project / unfiled: claims ledger>', '<RUN>');`
- **A session already digested** (`has_leaf = 1`) that you gave a new primary project: copy its line into that project's history, one leaf at a time, oldest first (a resumed session has a leaf per resume): `SELECT id FROM digest_lines WHERE level = 0 AND session_id = <id> ORDER BY first_at;` then `CALL sp_digest_copy_leaf(<leaf id>, '<slug>', '<RUN>');` for each. It is refused (logged as `error`) when the leaf started before the project's newest line, since a tree is written in time order; leave those.
- **A project with no folder of its own** (`has_folder = 0` in `v_projects`) whose sessions keep writing code or documents into another project's folder: say so in the report, for {{USER_NAME}} to decide whether it gets a folder.
- **Check the log:** `SELECT action, LEFT(reason,150) FROM consolidation_log WHERE run_id='<RUN>' AND action IN ('error','capped') AND target_table IN ('projects','sessions','project_session_reviews','digest_lines') ORDER BY id;` After `capped`, stop this step.

## 8. Digest recent work
Session boot prints a per-project digest of recent work: one line per finished session, older work rolled up into blocks of 2, 4, 8 ... sessions (OptMem's merge tree). This step writes those lines. Procedures and views are in `~/.claude/consolidator/digest.sql`; its header explains the tree.

- **Gate:** `SELECT cfg_value FROM consolidation_config WHERE cfg_key='digest_enabled';` If `0`, skip this whole step.
- **Sessions first, oldest first** (positions follow the order leaves are written, so keep them chronological):
  `SELECT session_id, project, started_at, last_activity_at, note_count, reviewed_until, reviewed_until_utc FROM v_digest_session_worklist WHERE is_quiet = 1 ORDER BY started_at LIMIT 20;`
- **Read each session.** Its notes: `SELECT note_type, title, content FROM session_notes WHERE session_id = <id> ORDER BY id;` What {{USER_NAME}} asked: `SELECT LEFT(tm.msg_text, 800) FROM transcript_messages tm JOIN transcripts t ON t.id = tm.transcript_id JOIN sessions s ON s.session_uuid = t.session_uuid WHERE s.id = <id> AND t.kind = 'main' AND tm.role = 'user' AND tm.msg_text IS NOT NULL ORDER BY tm.seq;` (skip skill expansions that start "Base directory for this skill"). When `reviewed_until` is set, the session was resumed after its first line: read only notes with `created_at > reviewed_until` and messages with `tm.ts > reviewed_until_utc`, and describe only the new work.
- **Write one line** (`digest_line_chars`, 200 at most, one line): `CALL sp_digest_put_leaf(<session_id>, '<line>', '<RUN>');`
  - Lead with the ticket key(s), then what was built, decided or found, then where it stands: committed rN / uncommitted on branch X / waiting on {{USER_NAME}} or a named person / dropped. End with what was left open, if anything.
  - When it does not all fit, keep in this order: (1) {{USER_NAME}}'s decisions and corrections, with the reason when he gave one, close to his words; (2) what has lasting effect: what was built or changed, and what failed and why; (3) findings and open questions; (4) last, process: what was read, run or tried on the way.
  - Never make anything look further along than it was: a go-ahead is not a commit, a draft is not sent, a spec is not built, a diagnosis is not a fix. If the notes and messages do not say it was committed, do not say it was. Invent nothing.
  - Name a minor item in a word or two rather than drop it: the line is all boot shows of the session, and what it leaves out can only be found again with /recall.
  - No session id or date (boot adds both), no project name when the project is obvious, no filler ("worked on", "various"). Plain words; keep exact identifiers (branch names, revisions, procedure names).
  - Example: `PROJ-455 support report: shared SQL fn + stored-proc refactor proven identical, PROJ-270 finals fix; built on branch 20261016_support, uncommitted; data-label question flagged`
- **Nothing of lasting effect** (a probe, a test boot, a question with no outcome, a resume that changed nothing): `CALL sp_digest_skip(<session_id>, '<why>', '<RUN>');`
- **Then the blocks, smallest first.** `SELECT project_id, project, block_level, block_seq_lo, block_seq_hi, input_seq_lo, first_session_id, last_session_id, first_at, last_at, input_line FROM v_digest_pending ORDER BY block_level, project_id, block_seq_lo, input_seq_lo LIMIT 200;` returns one row per input line of each block that is ready. Write one line per block: `CALL sp_digest_put_block(<project_id or NULL>, <block_level>, <block_seq_lo>, '<line>', '<RUN>');`
  - Same 200-character limit and the same order of value as a leaf: {{USER_NAME}}'s decisions and corrections, then what shipped or changed, then what was still open at the end of the period; process last. Drop only what was superseded within the block (a bug found and fixed in the same block is one fix). Name tickets; keep a revision or branch only when it still matters.
  - Never further along than its lines say: "commit go-ahead" stays a go-ahead unless a later line in the block records the commit. Invent nothing.
  - A minor item gets a word or two rather than vanishing; the bigger the block, the more it is named by ticket or subject alone.
  - Writing a block can make its parent ready: query `v_digest_pending` again until it is empty or the run is capped.
- **A bad block line:** `CALL sp_digest_forget(<project_id or NULL>, <level>, <seq_lo>, '<why>', '<RUN>');` drops it and every block built on it; the next run rebuilds them. Leaves cannot be forgotten.
- **Check the log** after each batch: `SELECT action, LEFT(reason,150) FROM consolidation_log WHERE run_id='<RUN>' AND action IN ('error','capped') AND target_table IN ('digest_lines','digest_session_reviews') ORDER BY id;` Fix and retry an `error` (usually a line over 200 characters). After `capped`, stop this step; the rest stays queued.

## 9. Report
`SELECT action, COUNT(*) AS n, SUM(dry_run) AS proposed FROM consolidation_log WHERE run_id='<RUN>' GROUP BY action ORDER BY n DESC;`
Summarize what was applied (or, if `dry_run=1`, proposed — and remind that nothing was mutated; the proposals are in `consolidation_log` for review). List any behaviour that is now in `conflict`, or whose statement changed this run. List every memory corrected in step 5 (id, what was wrong), and any left unconfirmed because you were unsure. List any behaviour whose scope changed (`rescope_behaviour`) and any scope question added (`scope_ask`). List any project registered in step 7, and any project with no folder of its own whose files are going into another project's folder.

## Reversibility
Every action is in `consolidation_log` (before/after JSON, keyed by `run_id`). To revert a run: reactivate merged/expired rows (`is_active=1`), un-consolidate notes (`is_consolidated=0`), delete promoted memories by `after_json.new_memory_id`, and remove the `memory_sources` rows added that run. For `confirm_memory` actions, restore title, content and the confirm columns from `before_json` (see `~/.claude/consolidator/confirm.sql`). For behaviour actions, follow the REVERTING list in the header of `~/.claude/consolidator/behaviours.sql`; for digest actions, the one in `~/.claude/consolidator/digest.sql`; for project actions (including `digest_copy_leaf`), the one in `~/.claude/consolidator/projects.sql`.

The `memories` part of a revert is the one hand edit of memories there is, and the database refuses it unless memdb is started with `--allow-memory-edits "<reason>"` (memories are append-only outside the procedures; the trigger is `trg_memories_guard_update` / `_delete`). Revert only at {{USER_NAME}}'s request, put the whole revert in one `-f` script, and give the run id in the reason: `"{{MEMDB_POSIX}}" --allow-memory-edits "revert <RUN> at {{USER_NAME}}'s request" -f {{CONSOLIDATOR_ROOT_POSIX}}/runs/revert-<RUN>.sql`. memdb logs a `guard_override` row (reason and script) to `consolidation_log` before it runs. Never use the flag to change what a memory says.
