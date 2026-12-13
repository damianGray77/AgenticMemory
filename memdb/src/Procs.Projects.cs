// Projects: the consolidation pass's backstop for registering projects and filing sessions under
// them (see home/consolidator/projects.sql for the design, the worklist view and how to revert).
// Sessions are filed by folder at boot (project_resolve.sh) and by name during a session
// (mem.ps1 -Action project); these procedures catch what both missed: a body of work that grew out
// of another project's conversation and never got a folder, as Concept Core did.
//
//   sp_project_register(slug, name, description, run_id)              a project with no folder yet
//   sp_project_file_session(session_id, slug, make_primary, why, run)  the session worked on that project
//   sp_project_review_session(session_id, outcome, run_id)            read; not offered again
//   sp_digest_copy_leaf(session_id, slug, run_id)                     the session's digest line, into that project's tree
//
// Rails, as in the other procedure files: `enabled` (kill switch), `projects_enabled` (this layer),
// `dry_run` (log only), max_project_actions_per_run (register + file; review is not capped), and
// every action in consolidation_log with before/after JSON. sp_digest_copy_leaf writes the digest,
// so it also honours digest_enabled and counts against max_digest_actions_per_run.
using System.Collections.Generic;

namespace MemDb
{
    public static partial class Procs
    {
        static partial void RegisterProjects()
        {
            Reg("sp_project_register", 4, ProjectRegister);
            Reg("sp_project_file_session", 5, ProjectFileSession);
            Reg("sp_project_review_session", 3, ProjectReviewSession);
            Reg("sp_digest_copy_leaf", 3, DigestCopyLeaf);
        }

        const string ProjectActedSql =
            "SELECT COUNT(*) FROM consolidation_log WHERE run_id = ? AND dry_run = 0 " +
            "AND action IN ('project_register','project_file_session')";

        /// <summary>The kill switch and this layer's switch; logs why and returns true when either is off.</summary>
        static bool ProjectsOff(Db db, string run, bool dry)
        {
            if (CfgLong(db, "enabled", 0) == 0)
            {
                Log(db, run, "skipped", null, null, null, null, "enabled=0 (kill switch)", dry);
                return true;
            }
            if (CfgLong(db, "projects_enabled", 0) == 0)
            {
                Log(db, run, "skipped", null, null, null, null, "projects_enabled=0", dry);
                return true;
            }
            return false;
        }

        static bool ProjectCapped(Db db, string run, string table, long? targetId)
        {
            long max = CfgLong(db, "max_project_actions_per_run", 20);
            long acted = db.ScalarLong(ProjectActedSql, run) ?? 0;
            if (acted < max) return false;
            Log(db, run, "capped", table, targetId, null, null, "max_project_actions_per_run=" + max + " reached", false);
            return true;
        }

        /// <summary>A slug as boot and mem.ps1 make them: lowercase letters, digits and single hyphens.</summary>
        static bool GoodSlug(string slug)
        {
            if (string.IsNullOrEmpty(slug) || slug.Length > 64) return false;
            if (slug[0] == '-' || slug[slug.Length - 1] == '-' || slug.Contains("--")) return false;
            foreach (char c in slug)
                if (!((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '-')) return false;
            return true;
        }

        // ---------------------------------------------------------------------------------
        // sp_project_register: a named body of work that keeps coming up with no project. It has
        // no folder; mem.ps1 -Action project -Path adds one when it gets one.
        // ---------------------------------------------------------------------------------
        static List<ResultSet> ProjectRegister(Db db, object[] a)
        {
            string slug = S(a, 0), name = S(a, 1), description = S(a, 2), run = S(a, 3);
            bool dry = CfgLong(db, "dry_run", 1) != 0;
            if (ProjectsOff(db, run, dry)) return None();

            if (!GoodSlug(slug) || string.IsNullOrWhiteSpace(name))
            {
                Log(db, run, "error", "projects", null, null, null,
                    "bad slug or name: want a slug of lowercase letters, digits and single hyphens, and a name (got '" +
                    slug + "', '" + name + "')", dry);
                return None();
            }
            long? existing = db.ScalarLong("SELECT id FROM projects WHERE slug = ? OR name = ?", slug, name);
            if (existing.HasValue)
            {
                Log(db, run, "error", "projects", existing, null, null,
                    "a project with slug '" + slug + "' or name '" + name + "' exists already (id " + existing.Value + ")", dry);
                return None();
            }

            long? id = null;
            if (!dry)
            {
                if (ProjectCapped(db, run, "projects", null)) return None();
                db.Exec("INSERT INTO projects (slug, name, description, registered_by) VALUES (?, ?, ?, 'consolidation')",
                        slug, name, description);
                id = db.LastInsertId;
            }
            Log(db, run, "project_register", "projects", id, null,
                Json(db, "project_id", id, "slug", slug, "name", name, "description", description),
                "register project '" + slug + "' (no folder yet)", dry);
            return None();
        }

        // ---------------------------------------------------------------------------------
        // sp_project_file_session: the session worked on this project. make_primary = 1 also makes
        // it the session's primary project (sessions.project_id), the tree its next digest leaf goes
        // to; a leaf already written stays where it is (sp_digest_copy_leaf copies it over).
        // ---------------------------------------------------------------------------------
        static List<ResultSet> ProjectFileSession(Db db, object[] a)
        {
            long? sessionId = L(a, 0);
            string slug = S(a, 1), reason = S(a, 3), run = S(a, 4);
            long? primary = L(a, 2);
            bool dry = CfgLong(db, "dry_run", 1) != 0;
            if (ProjectsOff(db, run, dry)) return None();

            long? projectId = db.ScalarLong("SELECT id FROM projects WHERE slug = ? AND is_active = 1", slug);
            Dictionary<string, object> s = db.Row("SELECT id, project_id FROM sessions WHERE id = ?", sessionId);
            if (s == null || !projectId.HasValue || !(primary == 0 || primary == 1))
            {
                Log(db, run, "error", "sessions", sessionId, null, null,
                    s == null ? "no such session" : !projectId.HasValue ? "no active project '" + slug + "'" : "make_primary must be 0 or 1",
                    dry);
                return None();
            }
            long? oldPrimary = Db.ToLong(s["project_id"]);
            bool linked = db.ScalarLong("SELECT EXISTS (SELECT 1 FROM session_projects WHERE session_id = ? AND project_id = ?)",
                                        sessionId, projectId) == 1;
            bool makePrimary = primary == 1 && oldPrimary != projectId;
            if (linked && !makePrimary)
            {
                Log(db, run, "noop", "sessions", sessionId, null, null,
                    "session " + sessionId + " is already filed under '" + slug + "'", dry);
                return None();
            }

            if (!dry)
            {
                if (ProjectCapped(db, run, "sessions", sessionId)) return None();
                if (!linked)
                    db.Exec("INSERT INTO session_projects (session_id, project_id, source, run_id) VALUES (?, ?, 'consolidation', ?)",
                            sessionId, projectId, run);
                if (makePrimary)
                    db.Exec("UPDATE sessions SET project_id = ? WHERE id = ?", projectId, sessionId);
            }
            Log(db, run, "project_file_session", "sessions", sessionId,
                Json(db, "project_id", oldPrimary, "linked", linked ? 1 : 0),
                Json(db, "project_id", makePrimary ? projectId : oldPrimary, "filed_under", projectId, "slug", slug,
                     "added_link", linked ? 0 : 1),
                reason, dry);
            return None();
        }

        // ---------------------------------------------------------------------------------
        // sp_project_review_session: the pass has read this session for projects. Not capped, like
        // sp_defer_note. outcome says what was decided, e.g. 'filed: concept-core' or
        // 'unfiled: claims ledger, 2 sessions' (later passes count those to decide on registering).
        // ---------------------------------------------------------------------------------
        static List<ResultSet> ProjectReviewSession(Db db, object[] a)
        {
            long? sessionId = L(a, 0);
            string outcome = Clip(S(a, 1), 500), run = S(a, 2);
            bool dry = CfgLong(db, "dry_run", 1) != 0;
            if (ProjectsOff(db, run, dry)) return None();

            if (db.ScalarLong("SELECT EXISTS (SELECT 1 FROM sessions WHERE id = ?)", sessionId) != 1)
            {
                Log(db, run, "error", "project_session_reviews", sessionId, null, null, "no such session", dry);
                return None();
            }
            Dictionary<string, object> before = db.Row("SELECT outcome, run_id, reviewed_at FROM project_session_reviews WHERE session_id = ?",
                                                       sessionId);
            if (!dry)
                db.Exec("INSERT INTO project_session_reviews (session_id, outcome, run_id) VALUES (?, ?, ?) " +
                        "ON CONFLICT (session_id) DO UPDATE SET outcome = excluded.outcome, run_id = excluded.run_id, reviewed_at = now()",
                        sessionId, outcome, run);
            Log(db, run, "project_review", "project_session_reviews", sessionId,
                before == null ? null : Json(db, "outcome", before["outcome"], "run_id", before["run_id"], "reviewed_at", before["reviewed_at"]),
                Json(db, "outcome", outcome), null, dry);
            return None();
        }

        // ---------------------------------------------------------------------------------
        // sp_digest_copy_leaf(leaf_id, slug, run): copy one digest leaf (digest_lines.id, level 0) into a
        // project's tree, as that tree's next leaf. For a session filed under a project after its leaf
        // was written, so the project's own history shows it. A resumed session has a leaf per resume;
        // copy them one at a time, oldest first. The tree is written in time order (by when each leaf's
        // stretch of work started), so a leaf that started before the tree's newest leaf is refused
        // (logged, not raised): leave it where it is. Copying a leaf the tree already has is a noop.
        // ---------------------------------------------------------------------------------
        static List<ResultSet> DigestCopyLeaf(Db db, object[] a)
        {
            long? leafId = L(a, 0);
            string slug = S(a, 1), run = S(a, 2);
            long dry = CfgLong(db, "dry_run", 1);
            long enabled = CfgLong(db, "enabled", 0);
            long digest = CfgLong(db, "digest_enabled", 0);
            long max = CfgLong(db, "max_digest_actions_per_run", 40);
            if (DigestSwitchedOff(db, run, enabled, digest, dry)) return None();

            long? projectId = db.ScalarLong("SELECT id FROM projects WHERE slug = ? AND is_active = 1", slug);
            if (!projectId.HasValue)
            {
                DigestLog(db, run, "error", "digest_lines", leafId, null, null, "no active project '" + slug + "'", dry);
                return None();
            }
            List<Dictionary<string, object>> rows = db.Rows(
                "SELECT id, project_id, seq_lo, session_id, first_at, last_at, line FROM digest_lines WHERE id = ? AND level = 0",
                leafId);
            if (rows.Count == 0)
            {
                DigestLog(db, run, "error", "digest_lines", leafId, null, null, "no digest leaf with id " + leafId, dry);
                return None();
            }
            Dictionary<string, object> leaf = rows[0];
            if (db.ScalarLong(
                    "SELECT EXISTS (SELECT 1 FROM digest_lines WHERE level = 0 AND scope_project_id = ? AND session_id = ? " +
                    "AND first_at = ? AND line = ?)", projectId.Value, leaf["session_id"], leaf["first_at"], leaf["line"]) == 1)
            {
                DigestLog(db, run, "noop", "digest_lines", leafId, null, null,
                    "'" + slug + "' already has leaf " + leafId + " (session " + Db.ToStr(leaf["session_id"]) + ")", dry);
                return None();
            }
            string newest = db.ScalarString("SELECT MAX(first_at) FROM digest_lines WHERE level = 0 AND scope_project_id = ?",
                                            projectId.Value);
            string started = Db.ToStr(leaf["first_at"]);
            if (newest != null && string.CompareOrdinal(started, newest) < 0)
            {
                DigestLog(db, run, "error", "digest_lines", leafId, null, null,
                    "would land out of order: leaf " + leafId + " (session " + Db.ToStr(leaf["session_id"]) + ") starts " +
                    started + ", before '" + slug + "''s newest leaf (" + newest + ")", dry);
                return None();
            }

            long? seq = null, id = null;
            if (dry == 0)
            {
                if (DigestCapped(db, run, max, "digest_lines", leafId)) return None();
                seq = db.ScalarLong("SELECT COALESCE(MAX(seq_lo) + 1, 0) FROM digest_lines WHERE scope_project_id = ? AND level = 0",
                                    projectId.Value);
                db.Exec("INSERT INTO digest_lines (project_id, level, seq_lo, session_id, first_session_id, last_session_id, " +
                        "session_count, first_at, last_at, line, run_id) VALUES (?, 0, ?, ?, ?, ?, 1, ?, ?, ?, ?)",
                        projectId, seq, leaf["session_id"], leaf["session_id"], leaf["session_id"],
                        leaf["first_at"], leaf["last_at"], leaf["line"], run);
                id = db.LastInsertId;
            }
            DigestLog(db, run, "digest_copy_leaf", "digest_lines", id,
                DigestJson(db, "from_id", leaf["id"], "from_project_id", leaf["project_id"], "from_seq_lo", leaf["seq_lo"]),
                DigestJson(db, "session_id", leaf["session_id"], "project_id", projectId, "seq_lo", seq, "line", leaf["line"]),
                null, dry);
            return None();
        }
    }
}
