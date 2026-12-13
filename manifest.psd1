# The files that make up the claude_memory system, shared by install.ps1 and
# tools/export-from-live.ps1 so the two can never disagree about what belongs.
#
# Every file listed under Home and Runner is a TEMPLATE in this repo: machine-specific
# values are replaced by {{TOKENS}} on export and filled back in on install.
# memdb.exe is not listed: install.ps1 compiles it from memdb\src into <ClaudeHome>\bin.
@{
    # Relative to the Claude config folder (~\.claude). Stored in the repo under home\.
    Home = @(
        'CLAUDE.md'
        'claude_memory_schema.sql'
        'session_boot.sh'
        'project_resolve.sh'
        'session_close.sh'
        'archive_transcripts.ps1'
        'transcript_trim.cs'
        'claude_scanner.sh'
        'scanner_awk.sh'
        'consolidator\tier1_mechanical.sql'
        'consolidator\judgment_procs.sql'
        'consolidator\behaviours.sql'
        'consolidator\digest.sql'
        'consolidator\projects.sql'
        'consolidator\confirm.sql'
        'skills\memory\SKILL.md'
        'skills\memory\scripts\mem.ps1'
        'skills\recall\SKILL.md'
        'skills\consolidate-memory-db\SKILL.md'
        'skills\reflect\SKILL.md'
        'skills\dwell\SKILL.md'
    )

    # Relative to the consolidation runner folder (C:\Tools\consolidator by default).
    # Stored in the repo under consolidator-runner\.
    Runner = @(
        'run-consolidation.ps1'
        'runner-settings.json'
    )

    # Relative to the reflection runner folder (C:\Tools\reflector by default). Stored in the repo
    # under reflector-runner\. Fires the 'reflect' skill headless every 3 hours; the skill's
    # one-pass-per-day guard makes the first slot of each day the one that reflects.
    Reflector = @(
        'run-reflection.ps1'
        'runner-settings.json'
    )

    # Relative to the voice listener folder (C:\Tools\listener by default). Stored in the repo
    # under listener\. SOURCE ONLY: the downloaded speech models (~1.9 GB of ONNX/GGML binaries) and
    # the clips and labels (personal biometrics, in the database and ClipFolder) never enter the repo --
    # listener\README.md says where each model comes from. The one model the repo carries is our own
    # describer\describer.model. listener.json is not exported either (its
    # Prompt carries personal names and project jargon); install.ps1 seeds it once from the
    # hand-written listener\listener.template.json and never overwrites it. install.ps1 renders and
    # builds the listener (-SkipListener to leave it out); the downloaded models stay manual.
    Listener = @(
        'voice-settings.json'
        # The live view of what the listener hears (M mutes, D is do not disturb). install.ps1 also makes its
        # "Claude Listener Watch" shortcuts, in the Start menu and on the desktop.
        'watch-percepts.ps1'
        'src\Listener.csproj'
        'src\nuget.config'
        'src\Addressee.cs'
        'src\Brain.cs'
        'src\DesktopDriver.cs'
        'src\ClipStore.cs'
        'src\DesktopAudio.cs'
        'src\EchoBook.cs'
        'src\Embedder.cs'
        'src\Hotkey.cs'
        'src\Microphone.cs'
        'src\NowPlaying.cs'
        'src\PcmPlayer.cs'
        'src\Program.cs'
        'src\PronunciationLexicon.cs'
        'src\Responder.cs'
        'src\Salience.cs'
        'src\SessionHook.cs'
        'src\SoundTagger.cs'
        'src\SpokenNames.cs'
        'src\Transcriber.cs'
        'src\VoiceCheck.cs'
        'src\CutSuggest.cs'
        'src\VoiceHead.cs'
        'src\WhoSpoke.cs'
        'src\XttsTokenizer.cs'
        'src\XttsVoice.cs'
        # The XTTS-v2 voice's one-time model export (Python, run once with coqui-tts installed; the listener
        # itself runs the ONNX files it writes into models\xtts, with no Python). See listener\README.md.
        'tts\export_xtts_onnx.py'
        # Voice identification, native (C++, built with MSVC by voiceid\build.ps1 into bin\ beside
        # Listener.exe): VoiceLabeller.exe, the labelling window, with voiceid.cpp's arithmetic (its trust
        # ratings) linked in; voiceid.dll exports the same arithmetic. No tokens in these; copied as is.
        'voiceid\build.ps1'
        'voiceid\voiceid.h'
        'voiceid\voiceid.cpp'
        'voiceid\voiceid.def'
        'voiceid\labels_store.h'
        'voiceid\labels_store.cpp'
        'voiceid\labeller.cpp'
        'voiceid\voiceid_test.cpp'
        # The home-built describer (C++, CUDA for training, DirectML for the NPU): describer\build.ps1
        # -DllOnly builds describer.dll into bin\, which Listener.exe loads with models\describer.model
        # (trained with describer.exe; the repo carries the trained one, describer\describer.model,
        # which install.ps1 copies into models\ when missing). No tokens in these.
        'describer\build.ps1'
        'describer\api.cpp'
        'describer\backend.h'
        'describer\clips.cpp'
        'describer\cpu_backend.cpp'
        'describer\cuda_backend.cu'
        'describer\cuda_stub.cpp'
        'describer\features.h'
        'describer\features.cpp'
        'describer\flac.h'
        'describer\flac.cpp'
        'describer\main.cpp'
        'describer\net.h'
        'describer\net.cpp'
        'describer\npu.h'
        'describer\npu.cpp'
        'describer\prep.h'
        'describer\prep.cpp'
        'describer\train.h'
        'describer\train.cpp'
    )

    # Database build order, all run through memdb. 'db:' paths are under db\ in the repo,
    # 'home:' paths under home\. Every file is safe to re-run.
    Database = @(
        'home:claude_memory_schema.sql'
        'db:seed.sql'
        'home:consolidator\tier1_mechanical.sql'
        'home:consolidator\judgment_procs.sql'
        'home:consolidator\behaviours.sql'
        'home:consolidator\digest.sql'
        'home:consolidator\projects.sql'
        'home:consolidator\confirm.sql'
    )

    # Columns added to a table after it first shipped. home\claude_memory_schema.sql has them in the table, for a new
    # database; install.ps1 adds each to an existing database that lacks it. Definition matches the schema file.
    AddedColumns = @(
        @{ Table = 'voice_clips'; Column = 'claude_quiet_s'; Definition = 'REAL' }
        @{ Table = 'voice_clips'; Column = 'claude_echo';    Definition = 'INTEGER NOT NULL DEFAULT 0 CHECK (claude_echo IN (0,1))' }
        @{ Table = 'voice_clips'; Column = 'source';         Definition = "TEXT NOT NULL DEFAULT 'mic' CHECK (source IN ('mic','desktop'))" }
        @{ Table = 'transcripts'; Column = 'source_size';    Definition = 'INTEGER NOT NULL DEFAULT 0' }
        @{ Table = 'transcripts'; Column = 'trim_version';  Definition = 'INTEGER NOT NULL DEFAULT 0' }
        @{ Table = 'memories';    Column = 'consent';       Definition = "TEXT COLLATE NOCASE CHECK (consent IN ('approved','unasked'))" }
    )

    # Restructures an existing database needs that adding a column cannot do. install.ps1 runs each one's Sql, after
    # AddedColumns, on a database where When returns a non-zero count; every Sql leaves When at zero, so a re-install
    # skips it. The schema file already has the result, for a new database.
    Upgrades = @(
        @{
            Name = 'transcripts.raw_jsonl -> transcript_blobs'
            When = "SELECT count(*) FROM pragma_table_info('transcripts') WHERE name = 'raw_jsonl';"
            # The touch trigger goes first: it names is_compressed, which blocks DROP COLUMN, and it would
            # stamp updated_at on every row when source_size is filled in. Until the move, the stored bytes
            # are the file's own, so source_size = byte_size. archive_transcripts.ps1 -Retrim then trims them.
            Sql = @'
BEGIN IMMEDIATE;
DROP TRIGGER IF EXISTS trg_transcripts_touch;
INSERT INTO transcript_blobs (transcript_id, is_compressed, raw_jsonl)
  SELECT id, is_compressed, raw_jsonl FROM transcripts WHERE true
  ON CONFLICT (transcript_id) DO NOTHING;
UPDATE transcripts SET source_size = byte_size WHERE source_size = 0;
ALTER TABLE transcripts DROP COLUMN raw_jsonl;
ALTER TABLE transcripts DROP COLUMN is_compressed;
CREATE TRIGGER trg_transcripts_touch AFTER UPDATE ON transcripts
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
COMMIT;
'@
        }
        @{
            Name = 'projects.root_path -> project_paths'
            When = "SELECT count(*) FROM pragma_table_info('projects') WHERE name = 'root_path';"
            # A project gets any number of folders (project_paths) and records how it was registered
            # (registered_by). SQLite cannot drop a UNIQUE column, so the table is rebuilt. The views that
            # name projects would fail the rename's schema check while the table is missing, hence
            # legacy_alter_table around it; foreign keys are off so the drop cascades to nothing.
            Sql = @'
PRAGMA foreign_keys = OFF;
BEGIN IMMEDIATE;
DROP TRIGGER IF EXISTS trg_projects_touch;
CREATE TABLE projects_new (
  id               INTEGER PRIMARY KEY AUTOINCREMENT,
  slug             TEXT    NOT NULL COLLATE NOCASE UNIQUE,
  name             TEXT    NOT NULL COLLATE NOCASE,
  svn_uuid         TEXT    COLLATE NOCASE,
  svn_project_path TEXT    COLLATE NOCASE,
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
INSERT INTO projects_new (id, slug, name, svn_uuid, svn_project_path, primary_language, framework, description,
                          registered_by, last_scan_at, last_scan_commit, is_active, created_at, updated_at)
  SELECT id, slug, name, svn_uuid, svn_project_path, primary_language, framework, description,
         'manual', last_scan_at, last_scan_commit, is_active, created_at, updated_at FROM projects;
INSERT INTO project_paths (project_id, path, kind)
  SELECT id, rtrim(iif(r LIKE '/_/%', upper(substr(r, 2, 1)) || ':' || substr(r, 3), r), '/'), 'root'
  FROM (SELECT id, replace(trim(root_path), '\', '/') AS r FROM projects) WHERE length(r) > 2
  ON CONFLICT (path) DO NOTHING;
DROP TABLE projects;
PRAGMA legacy_alter_table = ON;
ALTER TABLE projects_new RENAME TO projects;
PRAGMA legacy_alter_table = OFF;
CREATE TRIGGER trg_projects_touch AFTER UPDATE ON projects
WHEN NEW.updated_at IS OLD.updated_at AND (
     NEW.slug IS NOT OLD.slug COLLATE BINARY OR NEW.name IS NOT OLD.name COLLATE BINARY
  OR NEW.svn_uuid IS NOT OLD.svn_uuid COLLATE BINARY
  OR NEW.svn_project_path IS NOT OLD.svn_project_path COLLATE BINARY OR NEW.primary_language IS NOT OLD.primary_language COLLATE BINARY
  OR NEW.framework IS NOT OLD.framework COLLATE BINARY OR NEW.description IS NOT OLD.description
  OR NEW.registered_by IS NOT OLD.registered_by COLLATE BINARY
  OR NEW.last_scan_at IS NOT OLD.last_scan_at OR NEW.last_scan_commit IS NOT OLD.last_scan_commit COLLATE BINARY
  OR NEW.is_active IS NOT OLD.is_active)
BEGIN UPDATE projects SET updated_at = now() WHERE id = NEW.id; END;
COMMIT;
PRAGMA foreign_keys = ON;
'@
        }
    )

    # Seed tables exported from a live database by tools\export-from-live.ps1 into db\seed.sql.
    # Upsert = refresh on re-install; Ignore = keep whatever the target already has.
    Seed = @(
        @{ Table = 'reference_queries';        Key = 'name';    Columns = @('name', 'description', 'sql_template', 'category'); Mode = 'Upsert' }
        @{ Table = 'consolidation_config';     Key = 'cfg_key'; Columns = @('cfg_key', 'cfg_value', 'note');                   Mode = 'Ignore' }
        @{ Table = 'behaviour_evidence_kinds'; Key = 'kind';    Columns = @('kind', 'anchor_weight', 'description');           Mode = 'Ignore' }
    )

    # What a complete install contains, checked at the end of install.ps1.
    Expect = @{ Tables = 45; FtsIndexes = 9; Views = 17; Procedures = 27 }
}
