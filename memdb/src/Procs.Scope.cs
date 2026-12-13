// Preference scope (CLAUDE.md Rule 9, consolidator\behaviours.sql "SCOPE"): a behaviour is global or
// belongs to one project. These two procedures change scope and ask Damian about widening it:
//
//   sp_rescope_behaviour(subject, from_project_id, to_project_id, reason, run)
//   sp_scope_ask(subject, question, run)
//
// Same rails as the other behaviour procedures: the enabled and behaviours_enabled switches,
// dry_run, max_behaviour_actions_per_run (both count against it), and consolidation_log with
// before/after JSON. Problems are logged as 'error' or 'noop' and the CALL succeeds.
using System.Collections.Generic;

namespace MemDb
{
    public static partial class Procs
    {
        static partial void RegisterScope()
        {
            Reg("sp_rescope_behaviour", 5, BhRescopeProc);
            Reg("sp_scope_ask", 3, BhScopeAskProc);
        }

        // ------------------------------------------------------------------------------------
        // sp_rescope_behaviour(p_subject, p_from_project_id, p_to_project_id, p_reason, p_run_id)
        // Move a behaviour, with its evidence, from one scope to another (NULL = global): narrow a
        // global behaviour that belongs to one project, or widen a project's behaviour to global
        // once Damian has said it applies everywhere. Refused when the target scope already holds
        // the subject (link to that one and retire this one instead).
        // ------------------------------------------------------------------------------------
        static List<ResultSet> BhRescopeProc(Db db, object[] a)
        {
            string subject = BhVarchar(a, 0, 100, "p_subject");
            long? from = BhUInt(a, 1, "p_from_project_id");
            long? to = BhUInt(a, 2, "p_to_project_id");
            string reason = BhVarchar(a, 3, 500, "p_reason");
            string run = BhVarchar(a, 4, 40, "p_run_id");

            long enabled = BhCfgInt(db, "enabled", 0);
            long dry = BhCfgInt(db, "dry_run", 1);
            long max = BhCfgInt(db, "max_behaviour_actions_per_run", 50);
            long beh = BhCfgInt(db, "behaviours_enabled", 0);
            if (BhSkipped(db, run, enabled, beh, dry)) return None();

            Dictionary<string, object> row = db.Row(
                "SELECT id, status FROM behaviours WHERE subject = ? AND scope_project_id = ?", BhPad(subject), from ?? 0);
            if (row == null || BhCiEq(Db.ToStr(row["status"]), "retired"))
            {
                BhLog(db, run, "error", "behaviours", null, null, null,
                    "no live behaviour \"" + (subject ?? "NULL") + "\" in " + BhScopeName(db, from), dry);
                return None();
            }
            long id = Db.ToLong(row["id"]).Value;
            if ((from ?? 0) == (to ?? 0))
            {
                BhLog(db, run, "noop", "behaviours", id, null, null, "already in " + BhScopeName(db, to), dry);
                return None();
            }
            if (to.HasValue && db.ScalarLong("SELECT COUNT(*) FROM projects WHERE id = ?", to.Value) == 0)
            {
                BhLog(db, run, "error", "behaviours", id, null, null, "no project with id " + BhId(to), dry);
                return None();
            }
            if (db.Row("SELECT id FROM behaviours WHERE subject = ? AND scope_project_id = ?", BhPad(subject), to ?? 0) != null)
            {
                BhLog(db, run, "error", "behaviours", id, null, null,
                    BhScopeName(db, to) + " already has \"" + subject + "\": link to that one and retire this one", dry);
                return None();
            }

            if (dry == 0)
            {
                if (BhCapped(db, run, max, "behaviours", id)) return None();
                db.Exec("UPDATE behaviours SET project_id = ?, resolved_at = now(), resolved_run_id = ? WHERE id = ?",
                        to, run, id);
            }
            BhLog(db, run, "rescope_behaviour", "behaviours", id,
                BhJson(db, "subject", subject, "project_id", from), BhJson(db, "subject", subject, "project_id", to),
                reason, dry);
            return None();
        }

        // ------------------------------------------------------------------------------------
        // sp_scope_ask(p_subject, p_question, p_run_id)
        // Queue a question for Damian: should this preference, held in some projects (or bound to
        // a circumstance), apply everywhere? Session boot lists open questions until a session
        // records his answer (mem.ps1 -Action scope). A noop while one is open for the subject, or
        // when he already said to keep it scoped for the same projects.
        // ------------------------------------------------------------------------------------
        static List<ResultSet> BhScopeAskProc(Db db, object[] a)
        {
            string subject = BhVarchar(a, 0, 100, "p_subject");
            string question = BhVarchar(a, 1, 300, "p_question");
            string run = BhVarchar(a, 2, 40, "p_run_id");

            long enabled = BhCfgInt(db, "enabled", 0);
            long dry = BhCfgInt(db, "dry_run", 1);
            long max = BhCfgInt(db, "max_behaviour_actions_per_run", 50);
            long beh = BhCfgInt(db, "behaviours_enabled", 0);
            if (BhSkipped(db, run, enabled, beh, dry)) return None();

            if (string.IsNullOrEmpty(subject) || string.IsNullOrEmpty(question))
            {
                BhLog(db, run, "error", "behaviour_scope_asks", null, null, null, "subject and question are required", dry);
                return None();
            }
            if (db.Row("SELECT id FROM behaviours WHERE subject = ? AND status <> 'retired'", BhPad(subject)) == null)
            {
                BhLog(db, run, "error", "behaviour_scope_asks", null, null, null, "no live behaviour \"" + subject + "\"", dry);
                return None();
            }
            string projects = db.ScalarString(
                "SELECT group_concat(project_id, ',' ORDER BY project_id) FROM behaviours " +
                "WHERE subject = ? AND status <> 'retired' AND project_id IS NOT NULL", BhPad(subject));
            Dictionary<string, object> open = db.Row(
                "SELECT id FROM behaviour_scope_asks WHERE subject = ? AND (answered_at IS NULL " +
                "OR (outcome = 'keep' AND projects IS ?)) ORDER BY id DESC LIMIT 1", BhPad(subject), projects);
            if (open != null)
            {
                BhLog(db, run, "noop", "behaviour_scope_asks", Db.ToLong(open["id"]), null, null,
                    "already asked about \"" + subject + "\" (open, or kept scoped for the same projects)", dry);
                return None();
            }

            long? id = null;
            if (dry == 0)
            {
                if (BhCapped(db, run, max, "behaviour_scope_asks", null)) return None();
                db.Exec("INSERT INTO behaviour_scope_asks (subject, projects, question, run_id) VALUES (?, ?, ?, ?)",
                        BhPad(subject), projects, question, run);
                id = db.LastInsertId;
            }
            BhLog(db, run, "scope_ask", "behaviour_scope_asks", id, null,
                BhJson(db, "subject", subject, "projects", projects, "question", question), null, dry);
            return None();
        }

        static string BhScopeName(Db db, long? projectId)
        {
            if (!projectId.HasValue) return "global scope";
            string slug = db.ScalarString("SELECT slug FROM projects WHERE id = ?", projectId.Value);
            return "project " + (slug ?? BhId(projectId));
        }
    }
}
