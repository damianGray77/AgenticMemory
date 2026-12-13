-- claude_memory schema, SQLite edition. Run through memdb (it needs memdb's now() function).
--
-- Conventions, chosen so behaviour matches the MySQL original:
--   * Timestamps are LOCAL time as TEXT 'YYYY-MM-DD HH:MM:SS', defaulting to memdb's now().
--     (The Windows build of SQLite omits 'localtime'; memdb supplies now(), to_utc(), to_local().)
--     transcript_messages.ts is the exception: UTC, straight from Claude Code's JSONL.
--   * Short text columns are COLLATE NOCASE: MySQL's utf8mb4_unicode_ci compared them
--     case-insensitively, and upserts such as the observation-title one rely on it.
--   * ids are AUTOINCREMENT, so like MySQL they are never reused (back-pointers depend on that).
--   * ENUMs are CHECK constraints; MySQL FULLTEXT indexes are FTS5 tables named <table>_fts,
--     kept in sync by triggers. Search them with:  ... WHERE <table>_fts MATCH fts_any('words')
--   * ON UPDATE CURRENT_TIMESTAMP is a trigger: it stamps updated_at when another column
--     changed and the statement did not set updated_at itself.
--   * Foreign keys are enforced: memdb turns PRAGMA foreign_keys on for every connection.
--
-- Safe to re-run: everything is IF NOT EXISTS. The views live in consolidator/*.sql and the
-- consolidation procedures inside memdb.exe.

PRAGMA journal_mode = WAL;   -- readers never block the writer; hooks and sessions overlap

-- ---------------------------------------------------------------------------
-- Projects, sessions, notes, memories, observations
-- ---------------------------------------------------------------------------

-- A project is a body of work with a name. It need not have a folder: work that grows out of a
-- conversation (Concept Core began as one inside AgenticMemory) is a project from the moment it
-- has a name and documents or code of its own, and gets a folder later, if ever. So the folders
-- are rows in project_paths, not a column here. How projects come to be registered:
--   folder        session_boot.sh (project_resolve.sh): a session started in a git repository, an
--                 SVN working copy, or a folder directly under a projects root (consolidation_config
--                 project_roots) that no project claims yet registers that folder as a project
--   named         a session names its project: mem.ps1 -Action project (registers it if new)
--   consolidation the consolidation pass registers a named body of work that keeps coming up with
--                 no project (CALL sp_project_register; consolidator/projects.sql)
--   manual        claude_scanner.sh onboard, or anything older
CREATE TABLE IF NOT EXISTS projects (
  id               INTEGER PRIMARY KEY AUTOINCREMENT,
  slug             TEXT    NOT NULL COLLATE NOCASE UNIQUE,
  name             TEXT    NOT NULL COLLATE NOCASE,
  svn_uuid         TEXT    COLLATE NOCASE,          -- SVN repository UUID, for path-independent matching
  svn_project_path TEXT    COLLATE NOCASE,          -- project folder within the SVN repository
  primary_language TEXT    COLLATE NOCASE,
  framework        TEXT    COLLATE NOCASE,
  description      TEXT,
  registered_by    TEXT    NOT NULL DEFAULT 'manual' COLLATE NOCASE
                           CHECK (registered_by IN ('manual','folder','named','consolidation')),
  last_scan_at     TEXT,
  last_scan_commit TEXT    COLLATE NOCASE,
  is_active        INTEGER NOT NULL DEFAULT 1,
  created_at       TEXT    NOT NULL DEFAULT (now()),
  updated_at       TEXT    NOT NULL DEFAULT (now())
);

-- The folders that belong to a project. A session started in a folder, or anywhere below it,
-- belongs to the project that owns the longest matching path. path is stored as 'E:/Dir/Sub':
-- forward slashes, no trailing slash; compared case-insensitively.
--   root  the project's own folder (the scanner scans the first one)
--   data  where its data lives (run outputs, models), outside its own folder
--   link  another path that leads into it, such as a junction left behind when it moved
CREATE TABLE IF NOT EXISTS project_paths (
  id         INTEGER PRIMARY KEY AUTOINCREMENT,
  project_id INTEGER NOT NULL REFERENCES projects (id) ON DELETE CASCADE,
  path       TEXT    NOT NULL COLLATE NOCASE UNIQUE
                     CHECK (length(path) > 2 AND instr(path, '\') = 0 AND substr(path, -1) <> '/'),
  kind       TEXT    NOT NULL DEFAULT 'root' COLLATE NOCASE CHECK (kind IN ('root','data','link')),
  created_at TEXT    NOT NULL DEFAULT (now())
);
CREATE INDEX IF NOT EXISTS ix_project_paths_project ON project_paths (project_id, kind);

CREATE TABLE IF NOT EXISTS sessions (
  id            INTEGER PRIMARY KEY AUTOINCREMENT,
  project_id    INTEGER REFERENCES projects (id) ON DELETE SET NULL,
  session_uuid  TEXT    COLLATE NOCASE,             -- Claude Code session UUID (transcript filename stem)
  branch        TEXT    COLLATE NOCASE,             -- SVN branch name (trunk, or branch folder name)
  status        TEXT    NOT NULL DEFAULT 'active' COLLATE NOCASE CHECK (status IN ('active','completed','abandoned')),
  started_at    TEXT    NOT NULL DEFAULT (now()),
  ended_at      TEXT,
  summary       TEXT,
  files_touched TEXT,                               -- JSON array
  topics        TEXT                                -- JSON array
);
CREATE INDEX IF NOT EXISTS ix_sessions_project ON sessions (project_id, started_at);
CREATE INDEX IF NOT EXISTS ix_sessions_status  ON sessions (status, started_at);
CREATE INDEX IF NOT EXISTS ix_sessions_uuid    ON sessions (session_uuid);

-- Every project a session worked on. A session can belong to several: Concept Core's first
-- session ran in the AgenticMemory folder. sessions.project_id is the primary one, the project
-- the session's digest leaf is filed under; naming a project makes it the primary.
--   folder         boot matched the folder the session started in
--   named          the session named it (mem.ps1 -Action project)
--   consolidation  the consolidation pass filed it (CALL sp_project_file_session)
--   backfill       filed after the fact from the folder the session's transcript was recorded under
CREATE TABLE IF NOT EXISTS session_projects (
  session_id INTEGER NOT NULL REFERENCES sessions (id) ON DELETE CASCADE,
  project_id INTEGER NOT NULL REFERENCES projects (id) ON DELETE CASCADE,
  source     TEXT    NOT NULL COLLATE NOCASE CHECK (source IN ('folder','named','consolidation','backfill')),
  run_id     TEXT    COLLATE NOCASE,
  created_at TEXT    NOT NULL DEFAULT (now()),
  PRIMARY KEY (session_id, project_id)
);
CREATE INDEX IF NOT EXISTS ix_session_projects_project ON session_projects (project_id);

-- Sessions the consolidation pass has read to decide which projects they belong to, so
-- v_project_worklist does not offer them again (consolidator/projects.sql).
CREATE TABLE IF NOT EXISTS project_session_reviews (
  session_id  INTEGER PRIMARY KEY REFERENCES sessions (id) ON DELETE CASCADE,
  outcome     TEXT,
  run_id      TEXT    COLLATE NOCASE,
  reviewed_at TEXT    NOT NULL DEFAULT (now())
);

CREATE TABLE IF NOT EXISTS session_notes (
  id              INTEGER PRIMARY KEY AUTOINCREMENT,
  session_id      INTEGER NOT NULL REFERENCES sessions (id) ON DELETE CASCADE,
  note_type       TEXT    NOT NULL COLLATE NOCASE,  -- decision, attempt, discovery, blocker, context, milestone
  title           TEXT    NOT NULL COLLATE NOCASE CHECK (length(title) <= 255),
  content         TEXT    NOT NULL,
  created_at      TEXT    NOT NULL DEFAULT (now()),
  is_consolidated INTEGER NOT NULL DEFAULT 0,
  last_reviewed   TEXT                              -- reviewed and kept (deferred); skipped for review_interval_days
);
CREATE INDEX IF NOT EXISTS ix_notes_session       ON session_notes (session_id, note_type);
CREATE INDEX IF NOT EXISTS ix_notes_consolidation ON session_notes (is_consolidated, created_at);

CREATE TABLE IF NOT EXISTS memories (
  id                 INTEGER PRIMARY KEY AUTOINCREMENT,
  project_id         INTEGER REFERENCES projects (id) ON DELETE SET NULL,
  memory_type        TEXT    NOT NULL COLLATE NOCASE CHECK (memory_type IN ('user','feedback','project','reference')),
  category           TEXT    COLLATE NOCASE,
  title              TEXT    NOT NULL COLLATE NOCASE CHECK (length(title) <= 255),
  content            TEXT    NOT NULL,
  source_session     INTEGER REFERENCES sessions (id) ON DELETE SET NULL,
  is_active          INTEGER NOT NULL DEFAULT 1,
  -- Confirmation (consolidator/confirm.sql): a new memory is a draft that the consolidation pass
  -- checks against its source transcript, correcting it only to make it faithful; once confirmed
  -- it is the append-only record.
  confirmed          INTEGER NOT NULL DEFAULT 0,    -- 0 = draft; 1 = append-only record
  confirm_outcome    TEXT    COLLATE NOCASE CHECK (confirm_outcome IN ('backfill','faithful','corrected','no_source')),
  confirm_checked_at TEXT,
  -- How a preference (user/feedback memory) came to be saved (CLAUDE.md Rule 9): 'approved' when
  -- {{USER_NAME}} said yes to saving it or asked for it, 'unasked' when it was saved without asking
  -- because it is scoped to one project (project_id) or to a circumstance written into it. The
  -- behaviour step weighs an unasked one as a habit until he confirms it or it recurs. NULL for
  -- everything else, and for memories written before the column existed.
  consent            TEXT    COLLATE NOCASE CHECK (consent IN ('approved','unasked')),
  priority           INTEGER DEFAULT 3,
  expires_at         TEXT,
  last_accessed_at   TEXT,
  created_at         TEXT    NOT NULL DEFAULT (now()),
  updated_at         TEXT    NOT NULL DEFAULT (now())
);
CREATE INDEX IF NOT EXISTS ix_memories_project_type     ON memories (project_id, memory_type, is_active);
CREATE INDEX IF NOT EXISTS ix_memories_type_category    ON memories (memory_type, category, is_active);
CREATE INDEX IF NOT EXISTS ix_memories_project_category ON memories (project_id, category, is_active);
CREATE INDEX IF NOT EXISTS ix_memories_confirm          ON memories (confirmed, is_active);

CREATE TABLE IF NOT EXISTS user_observations (
  id             INTEGER PRIMARY KEY AUTOINCREMENT,
  category       TEXT    NOT NULL COLLATE NOCASE,   -- free-form: rapport, workstyle, communication, ...
  title          TEXT    NOT NULL COLLATE NOCASE UNIQUE CHECK (length(title) <= 255),
  content        TEXT    NOT NULL,
  observed_count INTEGER NOT NULL DEFAULT 1,
  confidence     REAL    NOT NULL DEFAULT 0.50,
  first_seen     TEXT    NOT NULL DEFAULT (now()),
  last_seen      TEXT    NOT NULL DEFAULT (now()),
  is_active      INTEGER NOT NULL DEFAULT 1
);
CREATE INDEX IF NOT EXISTS ix_obs_active_conf ON user_observations (is_active, confidence);

CREATE TABLE IF NOT EXISTS reference_queries (
  id           INTEGER PRIMARY KEY AUTOINCREMENT,
  name         TEXT NOT NULL COLLATE NOCASE UNIQUE, -- short lookup key, e.g. blast-radius
  description  TEXT NOT NULL,
  sql_template TEXT NOT NULL,                       -- SQL with <placeholders>
  category     TEXT NOT NULL DEFAULT 'query' COLLATE NOCASE   -- query, scanner, enrichment, maintenance
);

-- ---------------------------------------------------------------------------
-- Code index (claude_scanner.sh)
-- ---------------------------------------------------------------------------

CREATE TABLE IF NOT EXISTS source_files (
  id              INTEGER PRIMARY KEY AUTOINCREMENT,
  project_id      INTEGER NOT NULL REFERENCES projects (id) ON DELETE CASCADE,
  relative_path   TEXT    NOT NULL COLLATE NOCASE,
  file_type       TEXT    NOT NULL COLLATE NOCASE,
  line_count      INTEGER,
  purpose         TEXT,
  file_hash       TEXT    COLLATE NOCASE,
  last_scanned_at TEXT,
  is_deleted      INTEGER NOT NULL DEFAULT 0,
  created_at      TEXT    NOT NULL DEFAULT (now()),
  updated_at      TEXT    NOT NULL DEFAULT (now()),
  UNIQUE (project_id, relative_path)
);
CREATE INDEX IF NOT EXISTS ix_source_files_type   ON source_files (project_id, file_type);
CREATE INDEX IF NOT EXISTS ix_source_files_active ON source_files (project_id, is_deleted, relative_path);

CREATE TABLE IF NOT EXISTS code_entities (
  id               INTEGER PRIMARY KEY AUTOINCREMENT,
  file_id          INTEGER NOT NULL REFERENCES source_files (id) ON DELETE CASCADE,
  parent_entity_id INTEGER REFERENCES code_entities (id) ON DELETE SET NULL,
  entity_kind      TEXT    NOT NULL COLLATE NOCASE,
  name             TEXT    NOT NULL COLLATE NOCASE,
  qualified_name   TEXT    COLLATE NOCASE,
  signature        TEXT,
  line_start       INTEGER,
  line_end         INTEGER,
  visibility       TEXT    COLLATE NOCASE CHECK (visibility IN ('public','private','protected','internal','export','default')),
  is_static        INTEGER,
  purpose          TEXT,
  last_scanned_at  TEXT,
  is_deleted       INTEGER NOT NULL DEFAULT 0,
  created_at       TEXT    NOT NULL DEFAULT (now()),
  updated_at       TEXT    NOT NULL DEFAULT (now())
);
CREATE INDEX IF NOT EXISTS ix_entities_file           ON code_entities (file_id);
CREATE INDEX IF NOT EXISTS ix_entities_file_active    ON code_entities (file_id, is_deleted);
CREATE INDEX IF NOT EXISTS ix_entities_file_kind_line ON code_entities (file_id, entity_kind, line_start);
CREATE INDEX IF NOT EXISTS ix_entities_kind           ON code_entities (entity_kind, name);
CREATE INDEX IF NOT EXISTS ix_entities_parent         ON code_entities (parent_entity_id);

CREATE TABLE IF NOT EXISTS contextual_markers (
  id     INTEGER PRIMARY KEY AUTOINCREMENT,
  marker TEXT NOT NULL COLLATE NOCASE UNIQUE
);

CREATE TABLE IF NOT EXISTS entity_markers (
  entity_id  INTEGER NOT NULL REFERENCES code_entities (id) ON DELETE CASCADE,
  marker_id  INTEGER NOT NULL REFERENCES contextual_markers (id) ON DELETE CASCADE,
  confidence REAL    NOT NULL DEFAULT 1.00,
  PRIMARY KEY (entity_id, marker_id)
);
CREATE INDEX IF NOT EXISTS ix_entity_markers_marker ON entity_markers (marker_id);

CREATE TABLE IF NOT EXISTS file_markers (
  file_id    INTEGER NOT NULL REFERENCES source_files (id) ON DELETE CASCADE,
  marker_id  INTEGER NOT NULL REFERENCES contextual_markers (id) ON DELETE CASCADE,
  confidence REAL    NOT NULL DEFAULT 1.00,
  PRIMARY KEY (file_id, marker_id)
);
CREATE INDEX IF NOT EXISTS ix_file_markers_marker ON file_markers (marker_id);

CREATE TABLE IF NOT EXISTS entity_dependencies (
  id              INTEGER PRIMARY KEY AUTOINCREMENT,
  caller_id       INTEGER NOT NULL REFERENCES code_entities (id) ON DELETE CASCADE,
  callee_id       INTEGER NOT NULL REFERENCES code_entities (id) ON DELETE CASCADE,
  dependency_type TEXT    NOT NULL DEFAULT 'calls' COLLATE NOCASE
                  CHECK (dependency_type IN ('calls','imports','extends','implements','uses','hooks','overrides')),
  line_reference  INTEGER,
  UNIQUE (caller_id, callee_id, dependency_type)
);
CREATE INDEX IF NOT EXISTS ix_deps_callee ON entity_dependencies (callee_id);
CREATE INDEX IF NOT EXISTS ix_deps_type   ON entity_dependencies (dependency_type);

CREATE TABLE IF NOT EXISTS file_dependencies (
  id              INTEGER PRIMARY KEY AUTOINCREMENT,
  source_file_id  INTEGER NOT NULL REFERENCES source_files (id) ON DELETE CASCADE,
  target_file_id  INTEGER NOT NULL REFERENCES source_files (id) ON DELETE CASCADE,
  dependency_type TEXT    NOT NULL DEFAULT 'imports' COLLATE NOCASE,
  UNIQUE (source_file_id, target_file_id, dependency_type)
);
CREATE INDEX IF NOT EXISTS ix_file_deps_target ON file_dependencies (target_file_id);

-- ---------------------------------------------------------------------------
-- Transcript retention (the raw record beneath memories and notes) + back-pointers.
-- INVARIANT: transcripts.id is stable across re-ingest of a grown jsonl --
-- archive_transcripts.ps1 upserts the row in place (keyed on source_path,
-- 1:1 with session_uuid since the file basename IS the uuid). Ingest must never
-- DELETE+reinsert a transcripts row: memory_sources' ON DELETE CASCADE would
-- silently destroy back-pointers.
-- The stored bytes are the .jsonl verbatim except for content that carries no
-- information, which transcript_trim.cs removes as the transcript is archived
-- (api-request* log lines, toolUseResult copies, thinking signatures, copies of the
-- system prompt and tool/skill listings); trim_version says which rules a copy has had.
-- They live in transcript_blobs, not here: SQLite stores a row's columns in order and
-- a big value spills into a chain of overflow pages, so any column stored after the
-- blob could only be read by walking every transcript's chain.
-- raw_jsonl uses MySQL's COMPRESS() format (memdb's compress()/uncompress()), so
-- archives move between the two engines byte for byte.
-- ---------------------------------------------------------------------------

CREATE TABLE IF NOT EXISTS transcripts (
  id                  INTEGER PRIMARY KEY AUTOINCREMENT,
  project_id          INTEGER REFERENCES projects (id) ON DELETE SET NULL,
  session_id          INTEGER REFERENCES sessions (id) ON DELETE SET NULL,   -- via CLAUDE_CODE_SESSION_ID
  session_uuid        TEXT    NOT NULL COLLATE NOCASE,
  kind                TEXT    NOT NULL DEFAULT 'main' COLLATE NOCASE CHECK (kind IN ('main','subagent')),
  parent_session_uuid TEXT    COLLATE NOCASE,                                -- subagents: the parent session
  source_path         TEXT    NOT NULL COLLATE NOCASE UNIQUE,                -- original on-disk path of the .jsonl
  content_sha256      TEXT    NOT NULL COLLATE NOCASE,                       -- of the stored (uncompressed) bytes
  byte_size           INTEGER NOT NULL,                                      -- stored (uncompressed) size
  line_count          INTEGER NOT NULL,
  message_count       INTEGER NOT NULL,                                      -- indexed user/assistant messages
  first_message_at    TEXT,
  last_message_at     TEXT,
  captured_at         TEXT    NOT NULL DEFAULT (now()),
  updated_at          TEXT    NOT NULL DEFAULT (now()),
  source_size         INTEGER NOT NULL DEFAULT 0,                            -- size of the .jsonl when archived: the sweep's skip key
  trim_version       INTEGER NOT NULL DEFAULT 0                             -- TranscriptTrim rules applied; 0 = stored verbatim
);
CREATE INDEX IF NOT EXISTS ix_transcript_session_uuid ON transcripts (session_uuid);
CREATE INDEX IF NOT EXISTS ix_transcript_sha          ON transcripts (content_sha256);

CREATE TABLE IF NOT EXISTS transcript_blobs (
  transcript_id INTEGER PRIMARY KEY REFERENCES transcripts (id) ON DELETE CASCADE,
  is_compressed INTEGER NOT NULL DEFAULT 1,
  raw_jsonl     BLOB    NOT NULL                    -- the stored bytes; compress() when is_compressed = 1
);

CREATE TABLE IF NOT EXISTS transcript_messages (
  id            INTEGER PRIMARY KEY AUTOINCREMENT,
  transcript_id INTEGER NOT NULL REFERENCES transcripts (id) ON DELETE CASCADE,
  seq           INTEGER NOT NULL,                   -- position of the message within the transcript
  message_uuid  TEXT    NOT NULL COLLATE NOCASE,    -- stable per-message anchor (the back-pointer target)
  parent_uuid   TEXT    COLLATE NOCASE,
  role          TEXT    COLLATE NOCASE,             -- user, assistant
  byte_offset   INTEGER NOT NULL,                   -- offset of this line in the UNCOMPRESSED transcript_blobs.raw_jsonl
  byte_length   INTEGER NOT NULL,
  line_number   INTEGER NOT NULL,
  ts            TEXT,                               -- UTC
  msg_text      TEXT,                               -- extracted human-readable text, full-text indexed
  UNIQUE (transcript_id, message_uuid)
);
CREATE INDEX IF NOT EXISTS ix_msg_uuid ON transcript_messages (message_uuid);

CREATE TABLE IF NOT EXISTS memory_sources (
  id                 INTEGER PRIMARY KEY AUTOINCREMENT,
  source_type        TEXT    NOT NULL COLLATE NOCASE CHECK (source_type IN ('memory','session_note')),
  memory_id          INTEGER REFERENCES memories (id) ON DELETE CASCADE,
  note_id            INTEGER REFERENCES session_notes (id) ON DELETE CASCADE,
  transcript_id      INTEGER NOT NULL REFERENCES transcripts (id) ON DELETE CASCADE,
  start_message_uuid TEXT    NOT NULL COLLATE NOCASE,   -- first message of the span
  end_message_uuid   TEXT    COLLATE NOCASE,            -- last message; NULL = a single message
  rationale          TEXT,
  created_at         TEXT    NOT NULL DEFAULT (now())
);
CREATE INDEX IF NOT EXISTS ix_src_memory     ON memory_sources (memory_id);
CREATE INDEX IF NOT EXISTS ix_src_note       ON memory_sources (note_id);
CREATE INDEX IF NOT EXISTS ix_src_transcript ON memory_sources (transcript_id);

-- Mailbox for an MCP bridge between Claude Desktop (peer 'chat') and Claude Code (peer 'code').
-- Not part of the memory model; kept so a bridge server can share the database.
CREATE TABLE IF NOT EXISTS bridge_messages (
  id         INTEGER PRIMARY KEY AUTOINCREMENT,
  sender     TEXT NOT NULL COLLATE NOCASE,                  -- code | chat
  recipient  TEXT NOT NULL DEFAULT 'any' COLLATE NOCASE,    -- code | chat | any
  topic      TEXT COLLATE NOCASE,
  content    TEXT NOT NULL,
  created_at TEXT NOT NULL DEFAULT (now()),
  read_at    TEXT                                           -- NULL = unread
);
CREATE INDEX IF NOT EXISTS idx_bridge_inbox   ON bridge_messages (recipient, read_at);
CREATE INDEX IF NOT EXISTS idx_bridge_created ON bridge_messages (created_at);

-- ---------------------------------------------------------------------------
-- Autonomous consolidation: config / kill switch + reversible audit log.
-- Every consolidation procedure (in memdb) reads its rails here and logs here.
-- ---------------------------------------------------------------------------

CREATE TABLE IF NOT EXISTS consolidation_config (
  cfg_key    TEXT PRIMARY KEY COLLATE NOCASE,
  cfg_value  TEXT NOT NULL,
  note       TEXT,
  updated_at TEXT NOT NULL DEFAULT (now())
);

CREATE TABLE IF NOT EXISTS consolidation_log (
  id           INTEGER PRIMARY KEY AUTOINCREMENT,
  run_id       TEXT    NOT NULL COLLATE NOCASE,
  action       TEXT    NOT NULL COLLATE NOCASE,   -- decay_observation, expire_memory, promote_note, merge_memory, ...
  target_table TEXT    COLLATE NOCASE,
  target_id    INTEGER,
  before_json  TEXT,                              -- prior state, for reversibility
  after_json   TEXT,
  reason       TEXT,
  dry_run      INTEGER NOT NULL DEFAULT 0,
  reverted     INTEGER NOT NULL DEFAULT 0,
  reverted_at  TEXT,
  created_at   TEXT    NOT NULL DEFAULT (now())
);
CREATE INDEX IF NOT EXISTS idx_log_run    ON consolidation_log (run_id);
CREATE INDEX IF NOT EXISTS idx_log_action ON consolidation_log (action);
CREATE INDEX IF NOT EXISTS idx_log_target ON consolidation_log (target_table, target_id);

-- ---------------------------------------------------------------------------
-- Behaviours: the current guidance DERIVED from memories.
-- Memories are an append-only record of what happened and are never edited to change
-- behaviour; a behaviour is what to do now, worked out from all of the evidence linked to it.
-- Written only by the consolidation procedures (see consolidator/behaviours.sql for the model).
--   RULE  = at least one live piece of evidence at or above behaviour_rule_threshold
--           ({{USER_NAME}} said it, approved it, or corrected me). It never decays; only a
--           newer statement replaces it.
--   HABIT = everything weaker. Each piece fades with a half-life of
--           behaviour_habit_half_life_days; seeing it again adds fresh evidence.
--   strength = 1 - PRODUCT(1 - w) over live supporting events (noisy-OR).
-- ---------------------------------------------------------------------------

CREATE TABLE IF NOT EXISTS behaviour_evidence_kinds (
  kind          TEXT PRIMARY KEY COLLATE NOCASE,
  anchor_weight REAL NOT NULL,                     -- base weight; a link may move off it by behaviour_weight_tolerance
  description   TEXT NOT NULL
);

CREATE TABLE IF NOT EXISTS behaviours (
  id               INTEGER PRIMARY KEY AUTOINCREMENT,
  subject          TEXT    NOT NULL COLLATE NOCASE CHECK (length(subject) <= 100),  -- dotted lowercase key
  project_id       INTEGER REFERENCES projects (id),                                -- NULL = global
  scope_project_id INTEGER GENERATED ALWAYS AS (IFNULL(project_id, 0)) STORED,      -- NULLs never collide in a UNIQUE key
  statement        TEXT    NOT NULL,
  kind             TEXT    NOT NULL DEFAULT 'habit' COLLATE NOCASE CHECK (kind IN ('rule','habit')),
  strength         REAL    NOT NULL DEFAULT 0.000,
  status           TEXT    NOT NULL DEFAULT 'active' COLLATE NOCASE CHECK (status IN ('active','conflict','retired')),
  conflict_note    TEXT,
  resolved_at      TEXT,
  resolved_run_id  TEXT    COLLATE NOCASE,
  created_at       TEXT    NOT NULL DEFAULT (now()),
  updated_at       TEXT    NOT NULL DEFAULT (now()),
  UNIQUE (subject, scope_project_id)
);
CREATE INDEX IF NOT EXISTS ix_behaviour_boot ON behaviours (status, kind, strength);

CREATE TABLE IF NOT EXISTS behaviour_evidence (
  id            INTEGER PRIMARY KEY AUTOINCREMENT,
  behaviour_id  INTEGER NOT NULL REFERENCES behaviours (id) ON DELETE CASCADE,
  source_type   TEXT    NOT NULL COLLATE NOCASE CHECK (source_type IN ('memory','observation','session_note')),
  source_id     INTEGER NOT NULL,                  -- memories.id / user_observations.id / session_notes.id
  evidence_kind TEXT    NOT NULL COLLATE NOCASE REFERENCES behaviour_evidence_kinds (kind) ON UPDATE CASCADE,
  weight        REAL    NOT NULL,                  -- anchor for its kind, +/- behaviour_weight_tolerance
  stance        TEXT    NOT NULL DEFAULT 'supports' COLLATE NOCASE CHECK (stance IN ('supports','opposes')),
  occurred_at   TEXT    NOT NULL,                  -- when it happened; drives decay and supersession
  event_key     TEXT    NOT NULL COLLATE NOCASE,   -- rows sharing one count once per behaviour
  superseded_by INTEGER REFERENCES behaviour_evidence (id) ON DELETE SET NULL,
  rationale     TEXT,
  run_id        TEXT    COLLATE NOCASE,
  created_at    TEXT    NOT NULL DEFAULT (now()),
  UNIQUE (behaviour_id, event_key, source_type, source_id)
);
CREATE INDEX IF NOT EXISTS ix_evidence_source     ON behaviour_evidence (source_type, source_id);
CREATE INDEX IF NOT EXISTS ix_evidence_superseded ON behaviour_evidence (superseded_by);

-- Sources the behaviour step has already considered (including those bearing on no behaviour),
-- so v_behaviour_worklist does not re-read them. A source changed after review is queued again.
CREATE TABLE IF NOT EXISTS behaviour_source_reviews (
  source_type TEXT    NOT NULL COLLATE NOCASE CHECK (source_type IN ('memory','observation','session_note')),
  source_id   INTEGER NOT NULL,
  reviewed_at TEXT    NOT NULL DEFAULT (now()),
  run_id      TEXT    COLLATE NOCASE,
  outcome     TEXT,
  PRIMARY KEY (source_type, source_id)
);

-- Questions about widening a preference to everywhere (CLAUDE.md Rule 9). A preference bound to one
-- project or circumstance is saved without asking; making it global is {{USER_NAME}}'s call. When the same
-- subject is held in two or more projects (v_scope_widen_candidates), the consolidation pass adds a
-- row here (sp_scope_ask); session boot lists the open ones (SCOPE QUESTIONS) until a session puts
-- the question to {{USER_NAME}} and records his answer (mem.ps1 -Action scope). 'widen' saves the global
-- preference he approved (memory_id) and the next pass makes the behaviour global; 'keep' leaves it
-- scoped, and the same subject is asked again only when it turns up in another project.
CREATE TABLE IF NOT EXISTS behaviour_scope_asks (
  id          INTEGER PRIMARY KEY AUTOINCREMENT,
  subject     TEXT    NOT NULL COLLATE NOCASE CHECK (length(subject) <= 100),
  projects    TEXT,                                -- project ids holding the subject when asked, ascending, comma-separated
  question    TEXT    NOT NULL CHECK (length(question) <= 300),
  run_id      TEXT    COLLATE NOCASE,
  created_at  TEXT    NOT NULL DEFAULT (now()),
  outcome     TEXT    COLLATE NOCASE CHECK (outcome IN ('widen','keep')),
  answer      TEXT,                                -- {{USER_NAME}}'s reply, in his words
  memory_id   INTEGER REFERENCES memories (id) ON DELETE SET NULL,
  session_id  INTEGER REFERENCES sessions (id) ON DELETE SET NULL,
  answered_at TEXT,
  CHECK ((outcome IS NULL) = (answered_at IS NULL))
);
CREATE INDEX IF NOT EXISTS ix_scope_asks_open ON behaviour_scope_asks (answered_at, subject);

-- ---------------------------------------------------------------------------
-- Recent-work digest: an OptMem-style merge tree over sessions, one tree per project
-- plus one for sessions with no project. A LEAF (level 0) is one line for one finished
-- session; a BLOCK at level k rolls up the 2^k leaves from seq_lo into one line, written
-- once both halves exist. Session boot prints an age-decayed cover of the tree
-- (CALL sp_digest_cover). Leaves are append-only; blocks are a cache. See consolidator/digest.sql.
-- ---------------------------------------------------------------------------

CREATE TABLE IF NOT EXISTS digest_lines (
  id               INTEGER PRIMARY KEY AUTOINCREMENT,
  project_id       INTEGER REFERENCES projects (id),                                 -- NULL = the no-project stream
  scope_project_id INTEGER GENERATED ALWAYS AS (IFNULL(project_id, 0)) STORED,
  level            INTEGER NOT NULL,               -- 0 = one session; k = a block of 2^k leaves
  seq_lo           INTEGER NOT NULL,               -- first leaf position covered; a multiple of 2^level
  session_id       INTEGER REFERENCES sessions (id),                                 -- level 0 only
  first_session_id INTEGER NOT NULL,
  last_session_id  INTEGER NOT NULL,
  session_count    INTEGER NOT NULL DEFAULT 1,     -- distinct sessions; a resumed session can have two leaves
  first_at         TEXT    NOT NULL,               -- start of the earliest session covered (local)
  last_at          TEXT    NOT NULL,               -- last activity covered (local)
  line             TEXT    NOT NULL CHECK (length(line) <= 255),
  run_id           TEXT    COLLATE NOCASE,
  created_at       TEXT    NOT NULL DEFAULT (now()),
  UNIQUE (scope_project_id, level, seq_lo)
);
CREATE INDEX IF NOT EXISTS ix_digest_session ON digest_lines (session_id);

-- Which sessions the digest step has read, and up to when (local). New activity after
-- reviewed_until queues the session again, so a resumed session gets a second leaf.
CREATE TABLE IF NOT EXISTS digest_session_reviews (
  session_id     INTEGER PRIMARY KEY REFERENCES sessions (id) ON DELETE CASCADE,
  reviewed_until TEXT    NOT NULL,
  outcome        TEXT,                             -- leaf <seq>, or skipped: <why>
  run_id         TEXT    COLLATE NOCASE,
  reviewed_at    TEXT    NOT NULL DEFAULT (now())
);

-- ---------------------------------------------------------------------------
-- MySQL ON UPDATE CURRENT_TIMESTAMP: stamp updated_at when another column changed and the
-- statement left updated_at alone. (COLLATE BINARY so a case-only change still counts.)
-- ---------------------------------------------------------------------------

CREATE TRIGGER IF NOT EXISTS trg_projects_touch AFTER UPDATE ON projects
WHEN NEW.updated_at IS OLD.updated_at AND (
     NEW.slug IS NOT OLD.slug COLLATE BINARY OR NEW.name IS NOT OLD.name COLLATE BINARY
  OR NEW.svn_uuid IS NOT OLD.svn_uuid COLLATE BINARY
  OR NEW.svn_project_path IS NOT OLD.svn_project_path COLLATE BINARY OR NEW.primary_language IS NOT OLD.primary_language COLLATE BINARY
  OR NEW.framework IS NOT OLD.framework COLLATE BINARY OR NEW.description IS NOT OLD.description
  OR NEW.registered_by IS NOT OLD.registered_by COLLATE BINARY
  OR NEW.last_scan_at IS NOT OLD.last_scan_at OR NEW.last_scan_commit IS NOT OLD.last_scan_commit COLLATE BINARY
  OR NEW.is_active IS NOT OLD.is_active)
BEGIN UPDATE projects SET updated_at = now() WHERE id = NEW.id; END;

CREATE TRIGGER IF NOT EXISTS trg_memories_touch AFTER UPDATE ON memories
WHEN NEW.updated_at IS OLD.updated_at AND (
     NEW.project_id IS NOT OLD.project_id OR NEW.memory_type IS NOT OLD.memory_type COLLATE BINARY
  OR NEW.category IS NOT OLD.category COLLATE BINARY OR NEW.title IS NOT OLD.title COLLATE BINARY
  OR NEW.content IS NOT OLD.content OR NEW.source_session IS NOT OLD.source_session
  OR NEW.is_active IS NOT OLD.is_active OR NEW.confirmed IS NOT OLD.confirmed
  OR NEW.confirm_outcome IS NOT OLD.confirm_outcome COLLATE BINARY OR NEW.confirm_checked_at IS NOT OLD.confirm_checked_at
  OR NEW.priority IS NOT OLD.priority OR NEW.expires_at IS NOT OLD.expires_at
  OR NEW.last_accessed_at IS NOT OLD.last_accessed_at)
BEGIN UPDATE memories SET updated_at = now() WHERE id = NEW.id; END;

-- Memories are append-only outside consolidation: new information becomes a new memory that
-- names the related ids, and only the consolidation procedures (confirm, merge, normalize,
-- expire) change an existing row. memory_edits_allowed() is a memdb function that returns 1
-- only while a CALL sp_... is running, or under memdb --allow-memory-edits "<reason>" (logged
-- as guard_override in consolidation_log; for reverting a run). No SQL can turn it on. Every
-- column is guarded, so deleting a session or project a memory points at (ON DELETE SET NULL
-- is an UPDATE of the memory) is refused too. Outside memdb the function does not exist and the
-- UPDATE or DELETE fails either way; INSERTs never touch it.
CREATE TRIGGER IF NOT EXISTS trg_memories_guard_update BEFORE UPDATE ON memories
WHEN NOT memory_edits_allowed()
BEGIN SELECT RAISE(ABORT, 'memories are append-only outside consolidation: write a new memory that names the related ids (only the consolidation procedures edit one)'); END;

CREATE TRIGGER IF NOT EXISTS trg_memories_guard_delete BEFORE DELETE ON memories
WHEN NOT memory_edits_allowed()
BEGIN SELECT RAISE(ABORT, 'memories are append-only outside consolidation: they are never deleted by hand (only the consolidation procedures change one)'); END;

CREATE TRIGGER IF NOT EXISTS trg_source_files_touch AFTER UPDATE ON source_files
WHEN NEW.updated_at IS OLD.updated_at AND (
     NEW.project_id IS NOT OLD.project_id OR NEW.relative_path IS NOT OLD.relative_path COLLATE BINARY
  OR NEW.file_type IS NOT OLD.file_type COLLATE BINARY OR NEW.line_count IS NOT OLD.line_count
  OR NEW.purpose IS NOT OLD.purpose OR NEW.file_hash IS NOT OLD.file_hash COLLATE BINARY
  OR NEW.last_scanned_at IS NOT OLD.last_scanned_at OR NEW.is_deleted IS NOT OLD.is_deleted)
BEGIN UPDATE source_files SET updated_at = now() WHERE id = NEW.id; END;

CREATE TRIGGER IF NOT EXISTS trg_code_entities_touch AFTER UPDATE ON code_entities
WHEN NEW.updated_at IS OLD.updated_at AND (
     NEW.file_id IS NOT OLD.file_id OR NEW.parent_entity_id IS NOT OLD.parent_entity_id
  OR NEW.entity_kind IS NOT OLD.entity_kind COLLATE BINARY OR NEW.name IS NOT OLD.name COLLATE BINARY
  OR NEW.qualified_name IS NOT OLD.qualified_name COLLATE BINARY OR NEW.signature IS NOT OLD.signature
  OR NEW.line_start IS NOT OLD.line_start OR NEW.line_end IS NOT OLD.line_end
  OR NEW.visibility IS NOT OLD.visibility COLLATE BINARY OR NEW.is_static IS NOT OLD.is_static
  OR NEW.purpose IS NOT OLD.purpose OR NEW.last_scanned_at IS NOT OLD.last_scanned_at
  OR NEW.is_deleted IS NOT OLD.is_deleted)
BEGIN UPDATE code_entities SET updated_at = now() WHERE id = NEW.id; END;

CREATE TRIGGER IF NOT EXISTS trg_transcripts_touch AFTER UPDATE ON transcripts
WHEN NEW.updated_at IS OLD.updated_at AND (
     NEW.project_id IS NOT OLD.project_id OR NEW.session_id IS NOT OLD.session_id
  OR NEW.session_uuid IS NOT OLD.session_uuid COLLATE BINARY OR NEW.kind IS NOT OLD.kind COLLATE BINARY
  OR NEW.parent_session_uuid IS NOT OLD.parent_session_uuid COLLATE BINARY
  OR NEW.source_path IS NOT OLD.source_path COLLATE BINARY OR NEW.content_sha256 IS NOT OLD.content_sha256 COLLATE BINARY
  OR NEW.byte_size IS NOT OLD.byte_size OR NEW.source_size IS NOT OLD.source_size
  OR NEW.trim_version IS NOT OLD.trim_version
  OR NEW.line_count IS NOT OLD.line_count OR NEW.message_count IS NOT OLD.message_count
  OR NEW.first_message_at IS NOT OLD.first_message_at OR NEW.last_message_at IS NOT OLD.last_message_at)
BEGIN UPDATE transcripts SET updated_at = now() WHERE id = NEW.id; END;

CREATE TRIGGER IF NOT EXISTS trg_consolidation_config_touch AFTER UPDATE ON consolidation_config
WHEN NEW.updated_at IS OLD.updated_at AND (
     NEW.cfg_key IS NOT OLD.cfg_key COLLATE BINARY OR NEW.cfg_value IS NOT OLD.cfg_value OR NEW.note IS NOT OLD.note)
BEGIN UPDATE consolidation_config SET updated_at = now() WHERE cfg_key = NEW.cfg_key; END;

CREATE TRIGGER IF NOT EXISTS trg_behaviours_touch AFTER UPDATE ON behaviours
WHEN NEW.updated_at IS OLD.updated_at AND (
     NEW.subject IS NOT OLD.subject COLLATE BINARY OR NEW.project_id IS NOT OLD.project_id
  OR NEW.statement IS NOT OLD.statement OR NEW.kind IS NOT OLD.kind COLLATE BINARY
  OR NEW.strength IS NOT OLD.strength OR NEW.status IS NOT OLD.status COLLATE BINARY
  OR NEW.conflict_note IS NOT OLD.conflict_note OR NEW.resolved_at IS NOT OLD.resolved_at
  OR NEW.resolved_run_id IS NOT OLD.resolved_run_id COLLATE BINARY)
BEGIN UPDATE behaviours SET updated_at = now() WHERE id = NEW.id; END;

CREATE TRIGGER IF NOT EXISTS trg_digest_session_reviews_touch AFTER UPDATE ON digest_session_reviews
WHEN NEW.reviewed_at IS OLD.reviewed_at AND (
     NEW.reviewed_until IS NOT OLD.reviewed_until OR NEW.outcome IS NOT OLD.outcome
  OR NEW.run_id IS NOT OLD.run_id COLLATE BINARY)
BEGIN UPDATE digest_session_reviews SET reviewed_at = now() WHERE session_id = NEW.session_id; END;

-- ---------------------------------------------------------------------------
-- Full-text search (MySQL FULLTEXT -> FTS5). External-content tables: the text lives
-- once, in the base table; triggers keep each index in step.
-- Query:  SELECT m.* FROM memories m JOIN memories_fts f ON f.rowid = m.id
--         WHERE memories_fts MATCH fts_any('keywords') ORDER BY f.rank
-- ---------------------------------------------------------------------------

CREATE VIRTUAL TABLE IF NOT EXISTS memories_fts USING fts5(title, content, content='memories', content_rowid='id', tokenize='unicode61 remove_diacritics 2');
CREATE TRIGGER IF NOT EXISTS memories_fts_ai AFTER INSERT ON memories BEGIN
  INSERT INTO memories_fts (rowid, title, content) VALUES (NEW.id, NEW.title, NEW.content); END;
CREATE TRIGGER IF NOT EXISTS memories_fts_ad AFTER DELETE ON memories BEGIN
  INSERT INTO memories_fts (memories_fts, rowid, title, content) VALUES ('delete', OLD.id, OLD.title, OLD.content); END;
CREATE TRIGGER IF NOT EXISTS memories_fts_au AFTER UPDATE OF title, content ON memories BEGIN
  INSERT INTO memories_fts (memories_fts, rowid, title, content) VALUES ('delete', OLD.id, OLD.title, OLD.content);
  INSERT INTO memories_fts (rowid, title, content) VALUES (NEW.id, NEW.title, NEW.content); END;

CREATE VIRTUAL TABLE IF NOT EXISTS session_notes_fts USING fts5(title, content, content='session_notes', content_rowid='id', tokenize='unicode61 remove_diacritics 2');
CREATE TRIGGER IF NOT EXISTS session_notes_fts_ai AFTER INSERT ON session_notes BEGIN
  INSERT INTO session_notes_fts (rowid, title, content) VALUES (NEW.id, NEW.title, NEW.content); END;
CREATE TRIGGER IF NOT EXISTS session_notes_fts_ad AFTER DELETE ON session_notes BEGIN
  INSERT INTO session_notes_fts (session_notes_fts, rowid, title, content) VALUES ('delete', OLD.id, OLD.title, OLD.content); END;
CREATE TRIGGER IF NOT EXISTS session_notes_fts_au AFTER UPDATE OF title, content ON session_notes BEGIN
  INSERT INTO session_notes_fts (session_notes_fts, rowid, title, content) VALUES ('delete', OLD.id, OLD.title, OLD.content);
  INSERT INTO session_notes_fts (rowid, title, content) VALUES (NEW.id, NEW.title, NEW.content); END;

CREATE VIRTUAL TABLE IF NOT EXISTS user_observations_fts USING fts5(title, content, content='user_observations', content_rowid='id', tokenize='unicode61 remove_diacritics 2');
CREATE TRIGGER IF NOT EXISTS user_observations_fts_ai AFTER INSERT ON user_observations BEGIN
  INSERT INTO user_observations_fts (rowid, title, content) VALUES (NEW.id, NEW.title, NEW.content); END;
CREATE TRIGGER IF NOT EXISTS user_observations_fts_ad AFTER DELETE ON user_observations BEGIN
  INSERT INTO user_observations_fts (user_observations_fts, rowid, title, content) VALUES ('delete', OLD.id, OLD.title, OLD.content); END;
CREATE TRIGGER IF NOT EXISTS user_observations_fts_au AFTER UPDATE OF title, content ON user_observations BEGIN
  INSERT INTO user_observations_fts (user_observations_fts, rowid, title, content) VALUES ('delete', OLD.id, OLD.title, OLD.content);
  INSERT INTO user_observations_fts (rowid, title, content) VALUES (NEW.id, NEW.title, NEW.content); END;

CREATE VIRTUAL TABLE IF NOT EXISTS reference_queries_fts USING fts5(name, description, sql_template, content='reference_queries', content_rowid='id', tokenize='unicode61 remove_diacritics 2');
CREATE TRIGGER IF NOT EXISTS reference_queries_fts_ai AFTER INSERT ON reference_queries BEGIN
  INSERT INTO reference_queries_fts (rowid, name, description, sql_template) VALUES (NEW.id, NEW.name, NEW.description, NEW.sql_template); END;
CREATE TRIGGER IF NOT EXISTS reference_queries_fts_ad AFTER DELETE ON reference_queries BEGIN
  INSERT INTO reference_queries_fts (reference_queries_fts, rowid, name, description, sql_template) VALUES ('delete', OLD.id, OLD.name, OLD.description, OLD.sql_template); END;
CREATE TRIGGER IF NOT EXISTS reference_queries_fts_au AFTER UPDATE OF name, description, sql_template ON reference_queries BEGIN
  INSERT INTO reference_queries_fts (reference_queries_fts, rowid, name, description, sql_template) VALUES ('delete', OLD.id, OLD.name, OLD.description, OLD.sql_template);
  INSERT INTO reference_queries_fts (rowid, name, description, sql_template) VALUES (NEW.id, NEW.name, NEW.description, NEW.sql_template); END;

CREATE VIRTUAL TABLE IF NOT EXISTS code_entities_fts USING fts5(name, qualified_name, purpose, content='code_entities', content_rowid='id', tokenize='unicode61 remove_diacritics 2');
CREATE TRIGGER IF NOT EXISTS code_entities_fts_ai AFTER INSERT ON code_entities BEGIN
  INSERT INTO code_entities_fts (rowid, name, qualified_name, purpose) VALUES (NEW.id, NEW.name, NEW.qualified_name, NEW.purpose); END;
CREATE TRIGGER IF NOT EXISTS code_entities_fts_ad AFTER DELETE ON code_entities BEGIN
  INSERT INTO code_entities_fts (code_entities_fts, rowid, name, qualified_name, purpose) VALUES ('delete', OLD.id, OLD.name, OLD.qualified_name, OLD.purpose); END;
CREATE TRIGGER IF NOT EXISTS code_entities_fts_au AFTER UPDATE OF name, qualified_name, purpose ON code_entities BEGIN
  INSERT INTO code_entities_fts (code_entities_fts, rowid, name, qualified_name, purpose) VALUES ('delete', OLD.id, OLD.name, OLD.qualified_name, OLD.purpose);
  INSERT INTO code_entities_fts (rowid, name, qualified_name, purpose) VALUES (NEW.id, NEW.name, NEW.qualified_name, NEW.purpose); END;

CREATE VIRTUAL TABLE IF NOT EXISTS transcript_messages_fts USING fts5(msg_text, content='transcript_messages', content_rowid='id', tokenize='unicode61 remove_diacritics 2');
CREATE TRIGGER IF NOT EXISTS transcript_messages_fts_ai AFTER INSERT ON transcript_messages BEGIN
  INSERT INTO transcript_messages_fts (rowid, msg_text) VALUES (NEW.id, NEW.msg_text); END;
CREATE TRIGGER IF NOT EXISTS transcript_messages_fts_ad AFTER DELETE ON transcript_messages BEGIN
  INSERT INTO transcript_messages_fts (transcript_messages_fts, rowid, msg_text) VALUES ('delete', OLD.id, OLD.msg_text); END;
CREATE TRIGGER IF NOT EXISTS transcript_messages_fts_au AFTER UPDATE OF msg_text ON transcript_messages BEGIN
  INSERT INTO transcript_messages_fts (transcript_messages_fts, rowid, msg_text) VALUES ('delete', OLD.id, OLD.msg_text);
  INSERT INTO transcript_messages_fts (rowid, msg_text) VALUES (NEW.id, NEW.msg_text); END;

CREATE VIRTUAL TABLE IF NOT EXISTS behaviours_fts USING fts5(subject, statement, content='behaviours', content_rowid='id', tokenize='unicode61 remove_diacritics 2');
CREATE TRIGGER IF NOT EXISTS behaviours_fts_ai AFTER INSERT ON behaviours BEGIN
  INSERT INTO behaviours_fts (rowid, subject, statement) VALUES (NEW.id, NEW.subject, NEW.statement); END;
CREATE TRIGGER IF NOT EXISTS behaviours_fts_ad AFTER DELETE ON behaviours BEGIN
  INSERT INTO behaviours_fts (behaviours_fts, rowid, subject, statement) VALUES ('delete', OLD.id, OLD.subject, OLD.statement); END;
CREATE TRIGGER IF NOT EXISTS behaviours_fts_au AFTER UPDATE OF subject, statement ON behaviours BEGIN
  INSERT INTO behaviours_fts (behaviours_fts, rowid, subject, statement) VALUES ('delete', OLD.id, OLD.subject, OLD.statement);
  INSERT INTO behaviours_fts (rowid, subject, statement) VALUES (NEW.id, NEW.subject, NEW.statement); END;

-- ---------------------------------------------------------------------------
-- Sleep-time reflection: a generative nightly pass (skill 'reflect', scheduled task
-- ClaudeNightlyReflection -> {{REFLECTOR_ROOT_WIN}}\run-reflection.ps1).
-- Consolidation compresses what happened; a reflection THINKS about it: cross-session
-- patterns, hypotheses, and open questions. reflection_threads is the continuity
-- mechanism -- each run begins by reading what the last run was wondering about, so
-- isolated nightly runs become a train of thought. Rumination guard: a thread that
-- produces nothing new twice in a row is retired (nothing_new_count).
-- Evidence is cited inline in content as Rule 11 tokens: [[transcript:<id>#<uuid>..<uuid>]]
-- or as session ids (S<id>). Config keys live in consolidation_config:
--   reflection_enabled (kill switch), reflection_lookback_days, reflection_max_open_threads.
-- ---------------------------------------------------------------------------

CREATE TABLE IF NOT EXISTS reflections (
  id         INTEGER PRIMARY KEY AUTOINCREMENT,
  run_id     TEXT    COLLATE NOCASE,                -- REFL-YYYYMMDD-HHMM
  title      TEXT    NOT NULL COLLATE NOCASE CHECK (length(title) <= 255),
  content    TEXT    NOT NULL,                      -- the thought itself, with inline back-pointers
  kind       TEXT    NOT NULL DEFAULT 'reflection' COLLATE NOCASE CHECK (kind IN ('reflection','quiet')),
  is_active  INTEGER NOT NULL DEFAULT 1,
  created_at TEXT    NOT NULL DEFAULT (now())
);
CREATE INDEX IF NOT EXISTS ix_reflections_active ON reflections (is_active, created_at);

CREATE TABLE IF NOT EXISTS reflection_threads (
  id                   INTEGER PRIMARY KEY AUTOINCREMENT,
  project_id           INTEGER REFERENCES projects (id) ON DELETE SET NULL,   -- NULL = global
  question             TEXT    NOT NULL,            -- what the reflector is carrying forward
  status               TEXT    NOT NULL DEFAULT 'open' COLLATE NOCASE CHECK (status IN ('open','closed','retired')),
  resolution           TEXT,                        -- set when closed (the answer) or retired (why)
  nothing_new_count    INTEGER NOT NULL DEFAULT 0,  -- consecutive runs with no progress; 2 retires it
  opened_reflection_id INTEGER REFERENCES reflections (id) ON DELETE SET NULL,
  closed_reflection_id INTEGER REFERENCES reflections (id) ON DELETE SET NULL,
  created_at           TEXT    NOT NULL DEFAULT (now()),
  updated_at           TEXT    NOT NULL DEFAULT (now())
);
CREATE INDEX IF NOT EXISTS ix_threads_status ON reflection_threads (status, updated_at);

CREATE TRIGGER IF NOT EXISTS trg_reflection_threads_touch AFTER UPDATE ON reflection_threads
WHEN NEW.updated_at IS OLD.updated_at AND (
     NEW.project_id IS NOT OLD.project_id OR NEW.question IS NOT OLD.question
  OR NEW.status IS NOT OLD.status COLLATE BINARY OR NEW.resolution IS NOT OLD.resolution
  OR NEW.nothing_new_count IS NOT OLD.nothing_new_count
  OR NEW.opened_reflection_id IS NOT OLD.opened_reflection_id
  OR NEW.closed_reflection_id IS NOT OLD.closed_reflection_id)
BEGIN UPDATE reflection_threads SET updated_at = now() WHERE id = NEW.id; END;

-- Questions the reflection pass wants {{USER_NAME}} to answer out loud. A pass adds a row when an
-- open thread turns on something only {{USER_NAME}} can settle (a decision that is theirs, a fact only
-- they know). The listener ({{LISTENER_ROOT_WIN}}, AskReflectionWhenQuiet) speaks the oldest waiting
-- row of an open thread at a quiet moment while {{USER_NAME}} is around, at most one per
-- ReflectionAskGapHours, stamps asked_at, and records the first reply it hears as answer; the next
-- pass reads that as evidence for the thread. A table of its own rather than columns on
-- reflection_threads: install.ps1 only creates missing tables (it never adds columns), and that
-- table's touch trigger calls now(), a memdb-only function the listener's own connection lacks.
CREATE TABLE IF NOT EXISTS reflection_asks (
  id          INTEGER PRIMARY KEY AUTOINCREMENT,
  thread_id   INTEGER NOT NULL REFERENCES reflection_threads (id) ON DELETE CASCADE,
  question    TEXT    NOT NULL CHECK (length(question) <= 300),   -- one natural spoken sentence
  asked_at    TEXT,                                -- when the listener spoke it (NULL = waiting)
  answer      TEXT,                                -- the first reply heard after it, as transcribed
  answered_at TEXT,
  created_at  TEXT    NOT NULL DEFAULT (now())
);
CREATE INDEX IF NOT EXISTS ix_reflection_asks_waiting ON reflection_asks (asked_at, thread_id);

CREATE VIRTUAL TABLE IF NOT EXISTS reflections_fts USING fts5(title, content, content='reflections', content_rowid='id', tokenize='unicode61 remove_diacritics 2');
CREATE TRIGGER IF NOT EXISTS reflections_fts_ai AFTER INSERT ON reflections BEGIN
  INSERT INTO reflections_fts (rowid, title, content) VALUES (NEW.id, NEW.title, NEW.content); END;
CREATE TRIGGER IF NOT EXISTS reflections_fts_ad AFTER DELETE ON reflections BEGIN
  INSERT INTO reflections_fts (reflections_fts, rowid, title, content) VALUES ('delete', OLD.id, OLD.title, OLD.content); END;
CREATE TRIGGER IF NOT EXISTS reflections_fts_au AFTER UPDATE OF title, content ON reflections BEGIN
  INSERT INTO reflections_fts (reflections_fts, rowid, title, content) VALUES ('delete', OLD.id, OLD.title, OLD.content);
  INSERT INTO reflections_fts (rowid, title, content) VALUES (NEW.id, NEW.title, NEW.content); END;

-- ---------------------------------------------------------------------------
-- Percepts: ambient sensory input ({{LISTENER_ROOT_WIN}}, task ClaudeListener).
-- A continuous local pipeline (WASAPI mic -> Silero VAD -> Whisper, reused from
-- EmailTodo's Transcriber) writes what it hears as timestamped rows; sessions and
-- the nightly reflection pass read them. The text is here; each speech clip's
-- audio is kept on disk for voice identification (voice_clips, below). kind 'sound' is what the room sounded like (YAMNet labels), and
-- 'sight' for what this machine is playing (NowPlaying: one row per change, by app and window title, or 'Nothing playing'; no pictures). A MUTE file in {{LISTENER_ROOT_WIN}} silences capture.
-- Retention: the listener prunes rows older than percept_retention_days
-- (consolidation_config, default 14) on start and daily.
-- ---------------------------------------------------------------------------

CREATE TABLE IF NOT EXISTS percepts (
  id         INTEGER PRIMARY KEY AUTOINCREMENT,
  kind       TEXT    NOT NULL DEFAULT 'speech' COLLATE NOCASE CHECK (kind IN ('speech','sound','sight')),
  heard_at   TEXT    NOT NULL,                  -- local time the stretch of speech started
  duration_s REAL,                              -- seconds of speech in the clip (VAD pieces, 0.2 s joins and 0.4 s lead-ins included)
  content    TEXT    NOT NULL,                  -- transcribed text (or sound/scene labels later)
  source     TEXT    COLLATE NOCASE DEFAULT 'listener',
  created_at TEXT    NOT NULL DEFAULT (now()),
  speaker    TEXT    COLLATE NOCASE             -- whose voice, lower case: a name ('claude' = Claude's own voice), 'other'
                                                -- (an unknown or unsure voice), 'not speech' (no voice: music, TV, noise),
                                                -- or NULL (under 1 s, or before the home-trained candidate is trained).
                                                -- Named by the home-trained candidate; 'claude' only while Claude speaks
);
CREATE INDEX IF NOT EXISTS ix_percepts_heard ON percepts (heard_at);
CREATE INDEX IF NOT EXISTS ix_percepts_kind  ON percepts (kind, heard_at);

CREATE VIRTUAL TABLE IF NOT EXISTS percepts_fts USING fts5(content, content='percepts', content_rowid='id', tokenize='unicode61 remove_diacritics 2');
CREATE TRIGGER IF NOT EXISTS percepts_fts_ai AFTER INSERT ON percepts BEGIN
  INSERT INTO percepts_fts (rowid, content) VALUES (NEW.id, NEW.content); END;
CREATE TRIGGER IF NOT EXISTS percepts_fts_ad AFTER DELETE ON percepts BEGIN
  INSERT INTO percepts_fts (percepts_fts, rowid, content) VALUES ('delete', OLD.id, OLD.content); END;
CREATE TRIGGER IF NOT EXISTS percepts_fts_au AFTER UPDATE OF content ON percepts BEGIN
  INSERT INTO percepts_fts (percepts_fts, rowid, content) VALUES ('delete', OLD.id, OLD.content);
  INSERT INTO percepts_fts (rowid, content) VALUES (NEW.id, NEW.content); END;

-- ---------------------------------------------------------------------------
-- Voice clips: the kept audio behind speech percepts, for teaching voice
-- identification ({{LISTENER_ROOT_WIN}}, ClipStore.cs; labelled in
-- VoiceLabeller.exe). Every speech percept's clip is saved as a 16 kHz mono
-- 16-bit WAV (listener.json ClipFolder, default {{LISTENER_ROOT_WIN}}\clips) and gets a
-- row here; its home-built voiceprint goes in voice_prints, so the trained
-- layers can be retrained without the audio. voiceprint/describer hold the
-- retired WeSpeaker ResNet34 print of clips heard before 2026-11-29 (unused).
-- Clips under 1 s get no voice guess (only the speech gate's).
-- percept_id is not a foreign key: percepts are pruned at the retention age,
-- labelled clips are kept. Unidentified clips (and their files) go after
-- ClipRetentionDays; identified clips with their text checked lose their audio
-- after ClipCheckedAudioHours (wav_path NULL), keeping the row and prints.
-- is_score_clip: a random share (ClipScoreShare, provisionally 1 in 10) picked
-- at capture, offered as its own list in the labelling window. Every label
-- trains; a candidate's trust rating counts every labelled clip it guessed
-- before the label existed (each such guess is an honest test).
-- ---------------------------------------------------------------------------

CREATE TABLE IF NOT EXISTS voice_clips (
  id             INTEGER PRIMARY KEY AUTOINCREMENT,
  percept_id     INTEGER UNIQUE,                -- percepts.id (gone once the percept is pruned)
  heard_at       TEXT    NOT NULL,              -- = percepts.heard_at
  duration_s     REAL    NOT NULL,              -- length of the clip
  wav_path       TEXT,                          -- absolute path; NULL once the audio is deleted
  heard_text     TEXT    NOT NULL,              -- the text as transcribed
  voiceprint     BLOB,                          -- float32[] unit vector; NULL under 1 s
  describer      TEXT    COLLATE NOCASE,        -- which describer made the voiceprint
  is_score_clip  INTEGER NOT NULL DEFAULT 0 CHECK (is_score_clip IN (0,1)),
  owner          TEXT    COLLATE NOCASE,        -- whose voice, as labelled: a name, or the reserved Other, Not speech
                                                -- (no voice at all), Unclear (speech, but whose cannot be told) or
                                                -- Split (cut into parts: voice_splits)
  corrected_text TEXT,                          -- the text as corrected; NULL = heard_text was right
  identified_at  TEXT,                          -- when marked identified; NULL = not yet
  identified_seq INTEGER,                       -- the order clips were identified in: a rebuild replays it exactly
  created_at     TEXT    NOT NULL DEFAULT (now()),
  -- What Claude's own voice was doing when the clip was heard, for replaying the speaking-window rules
  -- (listener WhoSpoke.cs; Listener.exe voice-check). Added 2026-11-29: older clips have NULL and 0.
  claude_quiet_s REAL,                          -- seconds since Claude's voice last stopped; 0 while it spoke,
                                                -- NULL when it had not spoken (or not recorded)
  claude_echo    INTEGER NOT NULL DEFAULT 0 CHECK (claude_echo IN (0,1)),  -- 1: the text matched Claude's own recent words
  -- Where the clip was heard. Added 2026-12-01: older clips are all 'mic'. Desktop clips are what the machine
  -- played (listener DesktopAudio.cs): the far end of a call, a video, music. They are never run through
  -- WhoSpoke, and a desktop clip heard as not speech has no percept.
  source         TEXT    NOT NULL DEFAULT 'mic' CHECK (source IN ('mic','desktop'))
);
CREATE INDEX IF NOT EXISTS ix_voice_clips_open  ON voice_clips (identified_at, heard_at);
CREATE INDEX IF NOT EXISTS ix_voice_clips_seq   ON voice_clips (identified_seq);
CREATE INDEX IF NOT EXISTS ix_voice_clips_heard ON voice_clips (heard_at);

-- One row per clip per candidate model, written when the clip arrives, before
-- any label exists (test first, then train). Models: 'home-trained' (a softmax
-- layer over the home-built describer's voice_prints, VoiceHead.cs), 'gate' (the
-- speech gate: Speech or Not speech), 'live' (the tag actually stored in
-- percepts.speaker, after the self-bias, echo and voice-continuity rules).
-- Rows from before 2026-11-29 also hold the retired WeSpeaker candidates
-- ('wespeaker-enrolled', 'wespeaker-learned', 'wespeaker-trained'), kept as history.
-- A guess is right when it equals the label, ignoring case; Other and Not speech
-- count as one answer ("not a known voice").
CREATE TABLE IF NOT EXISTS voice_guesses (
  id         INTEGER PRIMARY KEY AUTOINCREMENT,
  clip_id    INTEGER NOT NULL REFERENCES voice_clips(id) ON DELETE CASCADE,
  model      TEXT    NOT NULL COLLATE NOCASE,
  guess      TEXT    NOT NULL COLLATE NOCASE,   -- a name, or 'other'
  score      REAL,                              -- cosine to the guessed (or nearest) voice
  guessed_at TEXT    NOT NULL,
  UNIQUE (clip_id, model)
);
CREATE INDEX IF NOT EXISTS ix_voice_guesses_model ON voice_guesses (model, clip_id);

-- Learned per-voice profiles (one running average per owner per model): the
-- retired 'wespeaker-learned' candidate's, no longer read or written since
-- 2026-11-29 (kept as history; the listener still checks the table exists).
-- They were updated by the labelling window the moment a clip was identified, and
-- rebuilt from voice_clips.voiceprint when an identified clip changed. hit_* = cosine
-- of each new clip of this owner to the mean as it stood (how close its own
-- voice lands); miss_* = the same for clips of anyone else (who it is NOT).
-- m2 = Welford's running sum of squared deviations; spread and bar are derived
-- (standard deviation of the hits, and the cosine a clip must reach) for readers.
-- 'Other' has no profile: it only feeds the misses. See listener\voiceid\voiceid.h.
CREATE TABLE IF NOT EXISTS voice_profiles (
  id          INTEGER PRIMARY KEY AUTOINCREMENT,
  model       TEXT    NOT NULL COLLATE NOCASE,
  owner       TEXT    NOT NULL COLLATE NOCASE,
  clip_count  INTEGER NOT NULL,
  mean_vector BLOB    NOT NULL,                 -- float32[] mean of unit voiceprints
  hit_count   INTEGER NOT NULL DEFAULT 0,
  hit_mean    REAL    NOT NULL DEFAULT 0,
  hit_m2      REAL    NOT NULL DEFAULT 0,
  miss_count  INTEGER NOT NULL DEFAULT 0,
  miss_mean   REAL    NOT NULL DEFAULT 0,
  miss_m2     REAL    NOT NULL DEFAULT 0,
  spread      REAL,
  bar         REAL,
  updated_at  TEXT    NOT NULL,
  UNIQUE (model, owner)
);

-- A clip with two voices in it, cut by hand in the labelling window: each part is
-- a clip of its own in voice_clips (its own WAV beside the parent's, no
-- percept_id, never a score clip; Listener.exe clip-prints gives it its home-built
-- print, and the listener's guesses follow within a minute), linked here to the
-- clip it was cut from, which is marked identified with the reserved owner 'Split'
-- (a speech gate's Speech, never a voice class, never scored). Un-identifying the parent deletes its parts and undoes the split.
CREATE TABLE IF NOT EXISTS voice_splits (
  part_id    INTEGER PRIMARY KEY REFERENCES voice_clips(id) ON DELETE CASCADE,
  parent_id  INTEGER NOT NULL REFERENCES voice_clips(id) ON DELETE CASCADE,
  start_s    REAL    NOT NULL,                  -- where the part starts in the parent's audio
  end_s      REAL    NOT NULL,
  created_at TEXT    NOT NULL DEFAULT (now())
);
CREATE INDEX IF NOT EXISTS ix_voice_splits_parent ON voice_splits (parent_id);

-- Clips whose voice is known but whose words are not (the labelling window's
-- Words unclear): the clip is identified and teaches the voice candidates, but
-- its text, heard or corrected, is never to be taken as checked. A row goes when
-- the clip's text is changed or the clip is un-identified.
CREATE TABLE IF NOT EXISTS voice_unclear_text (
  clip_id    INTEGER PRIMARY KEY REFERENCES voice_clips(id) ON DELETE CASCADE,
  marked_at  TEXT    NOT NULL
);

-- Clips that are a person's voice with no words in it: a laugh, a cough, a
-- cleared throat (the labelling window's Voice, no words). The clip is
-- identified and its owner is whoever made the sound, but the speech gate
-- learns it as Not speech and the voice candidates leave it out (it is neither
-- that person's speech nor background noise). A row goes when the clip is
-- identified any other way, or un-identified.
CREATE TABLE IF NOT EXISTS voice_no_words (
  clip_id    INTEGER PRIMARY KEY REFERENCES voice_clips(id) ON DELETE CASCADE,
  marked_at  TEXT    NOT NULL
);

-- Voiceprints from describers other than the installed one (voice_clips.voiceprint):
-- the home-built describer (listener\describer, describer.dll) gives each clip of a
-- second or more its own print, made live or backfilled from the clip's audio. The
-- "home-trained" candidate learns over these. describer names the model file that
-- made the print ('home-' + the start of its SHA-256), so a retrained model's prints
-- never mix with an older one's: prints of a model no longer installed are ignored.
CREATE TABLE IF NOT EXISTS voice_prints (
  clip_id    INTEGER NOT NULL REFERENCES voice_clips(id) ON DELETE CASCADE,
  describer  TEXT    NOT NULL COLLATE NOCASE,
  voiceprint BLOB    NOT NULL,                  -- float32[] unit vector
  made_at    TEXT    NOT NULL,
  PRIMARY KEY (clip_id, describer)
);

-- ---------------------------------------------------------------------------
-- Addressee events: the continually-learning "was that said TO Claude?" detector
-- ({{LISTENER_ROOT_WIN}}, Addressee.cs). Every judged {{USER_NAME_LOWER}}/unidentified speech
-- utterance gets a row: the model's score, what was decided, and -- once life
-- reveals it -- the label. Labels are harvested, not annotated: a wake-worded
-- utterance is a positive ('wake'), speech while another voice is active is a
-- negative ('other_interleave'), speech that drew no wake retry is a weak
-- negative ('timeout'). decision 'wake'/'conversation' = the responder consumed
-- it; 'shadow_yes'/'shadow_no' = the detector's silent call while it is still
-- earning speaking rights; 'respond'/'suppress' = live-mode outcomes. Model
-- weights live in {{LISTENER_ROOT_WIN}}\addressee-weights.json, not here. The
-- precision of shadow_yes rows against later 'wake' labels is the detector's
-- readiness report -- reflection-pass material.
-- ---------------------------------------------------------------------------

CREATE TABLE IF NOT EXISTS addressee_events (
  id           INTEGER PRIMARY KEY AUTOINCREMENT,
  percept_id   INTEGER,                -- percepts.id of the judged utterance
  heard_at     TEXT NOT NULL,
  score        REAL NOT NULL,          -- sigmoid probability it was addressed to Claude
  decision     TEXT NOT NULL COLLATE NOCASE CHECK (decision IN ('wake','conversation','shadow_yes','shadow_no','respond','suppress')),
  label        INTEGER CHECK (label IN (0,1)),
  label_source TEXT COLLATE NOCASE CHECK (label_source IN ('wake','followup','other_interleave','timeout','correction','manual')),
  label_weight REAL,                   -- SGD sample weight (timeout negatives are weak, ~0.15)
  labeled_at   TEXT,
  created_at   TEXT NOT NULL DEFAULT (now())
);
CREATE INDEX IF NOT EXISTS ix_addressee_heard ON addressee_events (heard_at);
CREATE INDEX IF NOT EXISTS ix_addressee_label ON addressee_events (label, heard_at);

-- ---------------------------------------------------------------------------
-- Voice tasks: the hand-off from the voice channel to a working session. When
-- {{USER_NAME}} asks the voice responder for real work (code changes, commits, jobs,
-- tickets -- anything beyond conversation and quick lookups), the voice brain
-- answers [TASK] <restatement>, the listener inserts a row here and says so
-- aloud, and a working Claude Code session watching this table picks it up:
-- UPDATE status='picked_up', picked_up_by='S<session_id>', then 'done' (or
-- 'dismissed') with notes. The voice channel never does the work itself.
-- ---------------------------------------------------------------------------

CREATE TABLE IF NOT EXISTS voice_tasks (
  id           INTEGER PRIMARY KEY AUTOINCREMENT,
  requested_at TEXT NOT NULL,
  request      TEXT NOT NULL,                 -- the voice brain's one-line restatement of the ask
  status       TEXT NOT NULL COLLATE NOCASE DEFAULT 'new' CHECK (status IN ('new','picked_up','done','dismissed')),
  picked_up_by TEXT,                          -- 'S<session_id>' of the session doing the work
  completed_at TEXT,
  notes        TEXT,
  created_at   TEXT NOT NULL DEFAULT (now())
);
CREATE INDEX IF NOT EXISTS ix_voice_tasks_status ON voice_tasks (status, requested_at);

-- ---------------------------------------------------------------------------
-- Session reports: Claude Code sessions said aloud by the listener, and answered by
-- voice. A hook in every session (Listener.exe session-hook, wired by install.ps1)
-- writes a row when a turn ends after real work (stop), when the session asks a
-- question (choice: AskUserQuestion), or when it waits for a permission. The
-- listener narrates it at a lull. When it asks something and the hook is still
-- waiting, the first reply heard is the answer: the hook hands it to the session
-- (a wake for a stop, the tool's answers for a choice). Permissions are only said.
-- ---------------------------------------------------------------------------
CREATE TABLE IF NOT EXISTS session_reports (
  id              INTEGER PRIMARY KEY AUTOINCREMENT,
  session_id      TEXT    NOT NULL,                -- the Claude Code session
  kind            TEXT    NOT NULL CHECK (kind IN ('stop','choice','permission')),
  cwd             TEXT,                            -- the session's folder: how it is named aloud
  transcript_path TEXT    NOT NULL,
  transcript_at   INTEGER NOT NULL,                -- transcript length when reported: a user line after it means the session moved on
  message         TEXT,                            -- its last message (stop), its questions and options (choice), or the notification (permission)
  recap           TEXT,                            -- the desktop app's next-step box: its recap,
  ask             TEXT,                            -- the question it asks, if any,
  options         TEXT,                            -- and the buttons that answer it ('; '-joined); a choice's option labels
  waiting_pid     INTEGER,                         -- the hook process waiting to hand an answer back (NULL: nobody waits)
  status          TEXT    NOT NULL DEFAULT 'new' CHECK (status IN
                    ('new','saying','asked','spoken','answered','delivered','passed','withdrawn')),
  spoken          TEXT,                            -- what the listener said
  spoken_at       TEXT,
  answer          TEXT,                            -- the reply heard, as transcribed
  answered_at     TEXT,
  created_at      TEXT    NOT NULL DEFAULT (now())
);
CREATE INDEX IF NOT EXISTS ix_session_reports_status ON session_reports (status, created_at);
CREATE INDEX IF NOT EXISTS ix_session_reports_session ON session_reports (session_id, status);

-- ---------------------------------------------------------------------------
-- Noticings: the day-mind's quiet observations (the fast half of the two-speed
-- mind; the reflection pass is the slow half). The listener scores every percept
-- for salience locally and for free -- embedding novelty against a running
-- centroid, speaker changes, re-engagement after silence, scene changes -- and
-- when enough salience accumulates it hands the window of percepts to a small
-- persistent model that writes ONE one-or-two-sentence observation here. The
-- daily reflection pass (ClaudeReflection task, 3-hourly opportunistic, one pass
-- a day) reads these first: the day already half-compressed, each row pointing
-- at its raw percepts (percept_from..percept_to). Noticing registers; it never
-- interprets -- meaning-making is reflection's job.
-- ---------------------------------------------------------------------------

CREATE TABLE IF NOT EXISTS noticings (
  id           INTEGER PRIMARY KEY AUTOINCREMENT,
  noticed_at   TEXT NOT NULL,
  content      TEXT NOT NULL,                 -- one quiet observation, plain prose
  salience     REAL,                          -- the accumulated score that pulled the trigger
  percept_from INTEGER,                       -- the window of percepts it covers
  percept_to   INTEGER,
  created_at   TEXT NOT NULL DEFAULT (now())
);
CREATE INDEX IF NOT EXISTS ix_noticings_at ON noticings (noticed_at);
