-- projects.sql -- which project each session belongs to, and how projects get registered.
-- SQLite edition; run it through memdb after digest.sql (the worklist builds on v_digest_sessions).
-- Tables live in claude_memory_schema.sql (projects, project_paths, session_projects,
-- project_session_reviews). The procedures are built into memdb.exe (memdb\src\Procs.Projects.cs).
--
-- A project is a body of work with a name; it may or may not have a folder. Three ways in:
--   1. BY FOLDER, at boot. session_boot.sh asks project_resolve.sh for the project of the folder
--      the session started in. A project_paths row that is that folder or above it wins (the
--      longest). If none does, the folder is registered as a project when it is
--        * inside a git repository: its main working tree (a worktree counts as its repository),
--        * inside an SVN working copy: the working copy root, with its repository UUID, or
--        * directly under a "projects folder": a folder that already holds another project's
--          root, such as E:\Projects once one repository there is registered. A drive root or the
--          home folder is never a projects folder.
--      Never: the home folder, ~\.claude, anything under AppData (the app's scratch folders), a
--      drive root, or a path listed in project_exclude. No code scan: that stays
--      claude_scanner.sh scan <slug>, run by hand.
--   2. BY NAME, during a session. When the work turns out to be a project other than the one boot
--      matched (or none matched), the session names it: mem.ps1 -Action project -Project <slug>.
--      That registers it if it is new (with no folder, unless -Path gives one), files the session
--      under it as the primary project, and prints its behaviours and recent work. A project is
--      named as soon as the work has a name and documents or code of its own, before any folder.
--   3. BY THE CONSOLIDATION PASS, as a backstop (skill consolidate-memory-db, step "File sessions
--      under projects"). It reads each finished session in v_project_worklist, files it under the
--      projects it worked on, and registers a named body of work that keeps coming up with no
--      project. Procedures:
--        CALL sp_project_register('slug', 'Name', 'description', 'run');
--        CALL sp_project_file_session(session_id, 'slug', make_primary 0|1, 'why', 'run');
--        CALL sp_project_review_session(session_id, 'outcome', 'run');
--        CALL sp_digest_copy_leaf(leaf_id, 'slug', 'run');   -- digest_lines.id of a level-0 line
--      A resumed session has a leaf per resume: copy each, oldest first. A leaf that started before
--      the target tree's newest leaf is refused, since a tree is written in time order.
--
-- Rails, as in judgment_procs.sql: enabled (kill switch), projects_enabled (this layer), dry_run,
-- max_project_actions_per_run (register + file; reviews are not capped); sp_digest_copy_leaf
-- also honours digest_enabled and counts against max_digest_actions_per_run. Every action is in
-- consolidation_log; a bad call is logged as 'error' and the CALL still succeeds.
--
-- REVERTING A RUN (newest first):
--   project_register     -> DELETE FROM projects WHERE id = after_json.project_id (it has no
--                           paths or sessions unless later actions added them: revert those first)
--   project_file_session -> DELETE FROM session_projects WHERE session_id = target_id AND
--                           project_id = after_json.filed_under when after_json.added_link = 1;
--                           UPDATE sessions SET project_id = before_json.project_id WHERE id = target_id
--   project_review       -> DELETE FROM project_session_reviews WHERE session_id = target_id, or
--                           restore before_json
--   digest_copy_leaf     -> DELETE FROM digest_lines WHERE id = target_id (newest of its tree first),
--                           and sp_digest_forget any block built on it
-- Re-runnable: views are dropped and recreated; config rows use INSERT OR IGNORE.

-- ---------- config rows ----------

INSERT OR IGNORE INTO consolidation_config (cfg_key, cfg_value, note) VALUES
  ('projects_enabled',            '1',  'Switch for the consolidation pass''s project step (filing sessions, registering projects)'),
  ('max_project_actions_per_run', '20', 'Per-run cap on project mutations (register, file a session); reviews are not capped'),
  ('project_exclude',             '',   'Folders boot never registers as projects, separated by ;  (E:/Scratch;D:/Downloads). Subfolders included');

-- ---------- views ----------

-- Finished sessions the project step has not read yet: quiet for digest_quiet_hours, with notes,
-- not in project_session_reviews. filed_under lists every project the session is filed under,
-- primary first; folder is the transcript's folder name as Claude Code recorded it
-- (E--Projects-AgenticMemory = E:\Projects\AgenticMemory); has_leaf says whether the digest
-- already wrote its line, and so whether filing it under a new primary needs sp_digest_copy_leaf.
DROP VIEW IF EXISTS v_project_worklist;
CREATE VIEW v_project_worklist AS
SELECT d.session_id, d.started_at, d.last_activity_at, p.slug AS project,
       (SELECT group_concat(x.slug, ', ' ORDER BY (x.id = d.project_id) DESC, x.slug)
          FROM session_projects sp JOIN projects x ON x.id = sp.project_id
         WHERE sp.session_id = d.session_id) AS filed_under,
       -- the transcript file's parent folder name: drop the file name, then keep the last component
       (SELECT substr(f.dir, length(rtrim(f.dir, replace(f.dir, '/', ''))) + 1)
          FROM (SELECT rtrim(rtrim(x.p, replace(x.p, '/', '')), '/') AS dir
                  FROM (SELECT replace(t.source_path, '\', '/') AS p
                          FROM transcripts t JOIN sessions s ON s.session_uuid = t.session_uuid
                         WHERE s.id = d.session_id AND t.kind = 'main' ORDER BY t.id LIMIT 1) x) f) AS transcript_dir,
       d.note_count, d.note_titles,
       EXISTS (SELECT 1 FROM digest_lines l WHERE l.level = 0 AND l.session_id = d.session_id) AS has_leaf
FROM v_digest_sessions d
LEFT JOIN projects p ON p.id = d.project_id
CROSS JOIN v_digest_config c
WHERE d.last_activity_at <= datetime(now(), '-' || c.quiet_hours || ' hours')
  AND NOT EXISTS (SELECT 1 FROM project_session_reviews r WHERE r.session_id = d.session_id);

-- Every project, its folders and how many sessions it has: what the project step reads to
-- know which projects exist, and what mem.ps1 -Action project prints.
DROP VIEW IF EXISTS v_projects;
CREATE VIEW v_projects AS
SELECT p.id, p.slug, p.name, p.registered_by, p.description,
       (SELECT group_concat(pp.path || iif(pp.kind = 'root', '', ' (' || pp.kind || ')'), '; ' ORDER BY pp.kind = 'root' DESC, pp.id)
          FROM project_paths pp WHERE pp.project_id = p.id) AS folders,
       EXISTS (SELECT 1 FROM project_paths pp WHERE pp.project_id = p.id AND pp.kind = 'root') AS has_folder,
       (SELECT COUNT(*) FROM session_projects sp WHERE sp.project_id = p.id) AS sessions,
       p.created_at
FROM projects p
WHERE p.is_active = 1;
