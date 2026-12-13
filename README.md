# AgenticMemory

Database-backed long-term memory for Claude Code, in one SQLite file. Every session boots from
the database and writes back to it as it works; every raw transcript is archived (verbatim apart
from content that carries no information) and indexed for full-text search; and a scheduled consolidation pass distils session notes into
memories, checks each memory against the conversation it came from, works out the current
guidance ("behaviours"), and keeps a per-project digest of recent work that each new session
opens with.

Guidance is scoped. A preference that belongs to one project, or to a circumstance written into it
("when training a model"), is saved without interrupting you, loads only where it applies, and
starts as a habit until you confirm it. Claude asks first only for a preference that would apply
everywhere, and when the same preference turns up in a second project, the next session asks you
whether it should become global.

**No database server and nothing to download.** Windows 10 and 11 ship SQLite
(`winsqlite3.dll`, with full-text search) and a C# compiler (.NET Framework 4.8). The installer
compiles a small command-line tool, `memdb.exe`, from the source in this repo, and that is the
whole database stack.

The repo holds the system, not anyone's data: the database it creates starts empty apart from a
few rows of configuration (see [What's in the database](#whats-in-the-database)).

## How it works

```
 Claude Code session
 ├─ SessionStart ─► archive_transcripts.ps1   sweep ~/.claude/projects/**/*.jsonl into `transcripts` +
 │                                            `transcript_blobs` (trimmed, compressed) +
 │                                            `transcript_messages` (FTS5)
 ├─ SessionStart ─► session_boot.sh           match the project (SVN UUID or folder; a new git repo,
 │  (startup)                                 SVN working copy or projects-folder child registers
 │                                            itself), open a `sessions` row, run the daily
 │                                            mechanical tier, print behaviours and the rules
 ├─ SessionStart ─► session_boot.sh --part 2  print recent work, the latest reflection and
 │  (startup)                                 status; writes nothing. Two hooks because Claude
 │                                            Code takes at most 10,000 characters from each:
 │                                            each part trims to fit and says what it left out
 ├─ during work ──► memory skill / mem.ps1    session notes, memories, observations, back-pointers
 │                  recall skill              search transcripts + notes + memories, cite verbatim
 │                  claude_scanner.sh         code index: files, entities, dependencies
 └─ SessionEnd ───► archive_transcripts.ps1   capture the finished transcript
                    session_close.sh          (optional) mark the session row completed

 Scheduled (on by default)
 ├─ Task ClaudeMemoryConsolidation           every 3 h at :07: `claude -p /consolidate-memory-db` promotes
 │                                           or dismisses notes, merges duplicates, confirms memories
 │                                           against transcripts, resolves behaviours, writes the digest
 └─ Task ClaudeReflection                    every 3 h at :37, once a day: `claude -p /reflect` re-reads
                                             recent work and writes one reflection that the next
                                             session's boot prints
```

Consolidation and reflection are what turn a pile of session notes into memory that later sessions
can use, so the installer sets both up unless told not to.

The consolidation pass never writes tables directly. It calls procedures (`CALL sp_promote_note(...)`
and 20 others) that `memdb` implements: each runs in one transaction and enforces a kill switch,
dry-run mode, confidence thresholds and per-run caps from `consolidation_config`, logging every
action with before/after JSON to `consolidation_log` so any run can be reverted. The mechanical
tier (decay stale observations, expire past-TTL memories) is pure SQL and runs from session boot,
at most once a day.

`CLAUDE.md` holds the rules that make Claude use all of this. Read it before installing: it is the
original author's global instruction file, so it also carries a rule that is not about memory
(Rule 10 plays a sound at the end of long responses).

### memdb

`memdb.exe` replaces a database server's command-line client:

```
memdb -e "SELECT ..."         run statements          -N  no header row
memdb -f script.sql           run a file              -r  raw values (no \t \n \\ escaping)
memdb < script.sql            run stdin               -E  one field per line
memdb --path | --procs | --version
```

It finds the database itself (`--db`, else `%CLAUDE_MEMORY_DB%`, else `bin\memdb.dbpath`, else
`claude_memory.db` beside `bin\`), turns on foreign keys, waits up to 30 s for a lock, and adds the
SQL functions the system relies on: `now()` (local time; the Windows SQLite build has no
`localtime`), `to_utc()` / `to_local()`, `fts_any()` (natural-language full-text queries),
`compress()` / `uncompress()` (MySQL's COMPRESS format, so archives from a MySQL-era install copy
across byte for byte), `sha256()`, `readfile()` / `writefile()`, math functions, and MySQL
compatibility helpers (`LEFT`, `LOCATE`, `DATE_FORMAT`, `TIMESTAMPDIFF`, `REGEXP`). It ignores
`USE <db>;` so old habits do not fail.

## What's in the repo

| Path | Installs to | What it is |
|---|---|---|
| `memdb/` | `~/.claude/bin/memdb.exe` | C# 5 source + build script for the database tool and the 21 procedures |
| `home/CLAUDE.md` | `~/.claude/CLAUDE.md` | The global rules (Rules 1-11) |
| `home/session_boot.sh` | `~/.claude/` | SessionStart boot (two hooks: part 1 and `--part 2`) |
| `home/session_close.sh` | `~/.claude/` | SessionEnd close of this session's row (opt-in) |
| `home/archive_transcripts.ps1` | `~/.claude/` | Transcript archive + message index; `-Retrim` trims older archives |
| `home/transcript_trim.cs` | `~/.claude/` | What the archive trims (content that carries no information), compiled by the script |
| `home/claude_scanner.sh`, `scanner_awk.sh` | `~/.claude/` | Code index scanner (C#, PHP, JS/TS, Python, C++) |
| `home/claude_memory_schema.sql` | `~/.claude/` | Tables, full-text indexes, triggers |
| `home/consolidator/*.sql` | `~/.claude/consolidator/` | Views for each consolidation stage, and the design notes for each |
| `home/skills/memory/` | `~/.claude/skills/memory/` | `/memory` skill + `mem.ps1`, the only write path |
| `home/skills/recall/` | `~/.claude/skills/recall/` | `/recall` skill |
| `home/skills/consolidate-memory-db/` | `~/.claude/skills/consolidate-memory-db/` | The consolidation pass |
| `home/skills/reflect/` | `~/.claude/skills/reflect/` | The daily reflection pass |
| `home/skills/dwell/` | `~/.claude/skills/dwell/` | `/dwell` skill: one unhurried moment of idle time, run as `/loop /dwell` in a session of its own |
| `consolidator-runner/` | `C:\Tools\consolidator\` | Headless runner for the consolidation task + its scoped permissions |
| `reflector-runner/` | `C:\Tools\reflector\` | Headless runner for the reflection task + its scoped permissions |
| `listener/` | `C:\Tools\listener\` | **Optional, off by default** (`-WithListener`). The voice listener daemon (C#), and its voice identification library and labelling window (`voiceid/`, C++); see `listener/README.md` |
| `db/seed.sql` | the database | Reference queries, consolidation config, evidence weight scale |
| `install.ps1` | | Builds memdb, renders the templates, creates the database, wires the hooks |
| `tools/export-from-live.ps1` | | Refreshes this repo from a live install |
| `manifest.psd1` | | The file list both scripts share |

Files under `home/`, `consolidator-runner/`, `reflector-runner/` and `db/seed.sql` are **templates**: paths and the
user's name appear as `{{TOKENS}}` that `install.ps1` fills in.

## What's in the database

A new database contains the schema and three small configuration tables, nothing else:
`reference_queries` (15 query templates), `consolidation_config` (the rails: kill switch, dry-run,
caps, thresholds) and `behaviour_evidence_kinds` (the weight scale). Sessions, notes, memories,
observations, behaviours, the digest and the transcript archive all start empty and fill as you
work. The database file is never committed (`*.db` is git-ignored).

## Requirements

- Windows 10 (1903 or later) or Windows 11, with Windows PowerShell 5.1 (built in)
- **Git for Windows**, for Git Bash: the boot hook and the scanner are bash scripts
- **Claude**: the desktop app (its Code tab) or Claude Code in a terminal, for everyday work
- **The `claude` command-line program**, installed on its own and signed in once. The scheduled
  consolidation and reflection tasks run it while nobody is watching, and they cannot use the copy
  that lives inside the desktop app
- Optional: `svn` on the PATH, so boot can match projects by repository UUID wherever they are checked out
- Optional, only for the voice listener: the **.NET 10 SDK**; and for its voice identification
  (`voiceid.dll`, the `VoiceLabeller.exe` labelling window), **Visual Studio or the Build Tools with
  "Desktop development with C++"**

## Install, step by step

No programming needed. Each step says what to paste and what you should see. Where a step says
**open PowerShell**: click Start, type `PowerShell`, and click **Windows PowerShell**. To paste
into it, right-click inside the window, then press Enter.

**1. Install Git for Windows.** Download it from <https://git-scm.com/download/win>, run it, and
click Next through every screen (the defaults are right). Skip this if Git is already installed.

**2. Install the Claude desktop app** and sign in, if you haven't already.

**3. Install the `claude` command-line program.** Open PowerShell and paste:

```powershell
irm https://claude.ai/install.ps1 | iex
```

It ends by saying Claude Code was installed. Close that PowerShell window.

**4. Sign the command-line program in.** Open a **new** PowerShell window and paste:

```powershell
& "$env:USERPROFILE\.local\bin\claude.exe"
```

If it asks you to sign in, follow it: a browser page opens, you approve, and you come back. When
you see Claude's prompt (a box to type in), type `/exit` and press Enter. This sign-in is what lets
the scheduled tasks run Claude later, so it has to happen in a window you opened yourself, not
inside the Claude app.

**5. Download AgenticMemory.** In the same PowerShell window, paste:

```powershell
git clone https://github.com/damianGray77/AgenticMemory.git "$env:USERPROFILE\AgenticMemory"
```

**6. Run the installer.** Paste this, with your first name in place of `YourName`:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File "$env:USERPROFILE\AgenticMemory\install.ps1" -UserName "YourName"
```

It prints a list of steps, each ending with `== Done`. The last lines should read:

```
   Consolidation (ClaudeMemoryConsolidation) and reflection (ClaudeReflection) run every 3 hours while you are logged on.
```

If a yellow `WARNING` appears instead, it says what to do. The usual one, "no claude command-line
program was found", means step 3 or 4 didn't finish: redo them, then run step 6 again. Running the
installer again is always safe.

**7. Check it works.** Open the Claude desktop app, start a **new** session in the Code tab, and ask:

> Did this session boot from claude_memory? What is the session ID?

Claude should answer with a session number. Then ask:

> Run the ClaudeMemoryConsolidation and ClaudeReflection scheduled tasks now with Start-ScheduledTask,
> wait for each to finish, and show me the end of their newest logs in C:\Tools\consolidator\logs and
> C:\Tools\reflector\logs.

Each log should end with `run END (claude exit 0)`. A brand-new memory has little to consolidate,
so a short run is normal. If the log mentions signing in or logging in, redo step 4.

**8. Projects register themselves.** The first session in a git repository, an SVN working copy or a
folder beside one you already have (`E:\Projects\Other` once `E:\Projects\One` is known) registers it
as a project, and every later session there starts with what was done there before. Work that
grows out of another project's conversation is named by the session (`mem.ps1 -Action project`),
and the consolidation pass files sessions that ran in the wrong folder. To also index a project's
code (files, functions, dependencies), ask Claude:

> Onboard my project in C:\path\to\the\project into claude_memory as "Project Name".

### Installing with Claude's help

Steps 1-4 are yours: they install programs and sign you in, which Claude should not do on your
behalf. After that, Claude can do the rest. Start a new session in the desktop app's Code tab and
paste:

> Install AgenticMemory for me. Clone https://github.com/damianGray77/AgenticMemory.git into my user
> folder if it is not there yet, read its README, and follow "Install, step by step" from step 5,
> with my first name as the user name. Leave out the voice listener. After installing, do step 7's
> checks yourself and tell me in plain words whether everything worked and anything I need to do.

Notes for the Claude doing this:

- Run the installer as step 6 shows; do not add `-WithListener`. The listener is a separate,
  personal voice system that needs large model downloads, and a memory install doesn't use it.
- Do not smoke-test the CLI by running `claude -p` from your own shell. A `claude` started from
  inside a Claude Code session inherits its sandbox and can fail to sign in even when it is set
  up correctly. Test through Task Scheduler (`Start-ScheduledTask`) as step 7 does: that is how the
  real runs start.
- If the installer reports that Windows refused to create a task, ask the person to run step 6
  themselves in a PowerShell window they open, then do step 7's checks.
- The rules and hooks take effect from the next new session, not the one that ran the install.

### Installer options

| Option | Default | |
|---|---|---|
| `-UserName` | (required) | Your name as the skills refer to you |
| `-ClaudeHome` | `%USERPROFILE%\.claude` | |
| `-DbPath` | `<ClaudeHome>\claude_memory.db` | Anywhere local; written to `bin\memdb.dbpath` when not the default |
| `-ConsolidatorRoot` | `C:\Tools\consolidator` | Where the consolidation runner lives |
| `-ReflectorRoot` | `C:\Tools\reflector` | Where the reflection runner lives |
| `-ClaudeCli` | found automatically | The `claude` program the tasks run: `claude.exe`/`claude.cmd` on the PATH, else `%USERPROFILE%\.local\bin\claude.exe` |
| `-BackupRoot` | `<ClaudeHome>\backups` | Where each run's backups go (the database copy is as big as the database) |
| `-WireSessionClose` | off | Also add `session_close.sh` as a SessionEnd hook |
| `-SkipScheduledTasks` | off | Leave out the consolidation and reflection tasks |
| `-WithListener` | off | Also install the voice listener. A machine that already has it keeps it updated without this |
| `-RegisterListenerTask` | off | Start the listener at logon (implies `-WithListener`) |
| `-SkipListener` | off | Never touch the listener, even if it is already installed |
| `-SkipFiles` `-SkipDatabase` `-SkipSettings` | | Run only part of the install |

`-RegisterConsolidationTask` and `-RegisterReflectionTask` from older versions are still accepted
and do nothing: both tasks are on by default now.

### What the installer changes

- **memdb**: compiled into `~/.claude/bin/memdb.exe`.
- **Files**: writes the rendered templates. Any existing file it would change is first copied to
  `~/.claude/backups/claude-memory-install-<timestamp>/`.
- **`CLAUDE.md`**: if you already have one with your own instructions, they are kept and the rules
  are appended inside a `<!-- BEGIN claude-memory rules -->` block that a re-install replaces in place.
- **`settings.json`**: adds the hooks (skipping any already there), leaves everything else alone,
  and sets `"autoMemoryEnabled": false` so Claude Code's own file-based memory does not compete
  with the database (Rule 1).
- **Database**: creates the file if missing, otherwise first saves a consistent copy
  (`VACUUM INTO`) beside the file backups; then creates missing tables and indexes, refreshes the
  reference queries, adds missing config rows, and replaces the views.

Re-running it is safe and is how you upgrade. It does **not** alter existing tables: if a new
version adds a column, apply that `ALTER TABLE` by hand (the schema file shows the target).

### The scheduled consolidation and reflection tasks

Every install registers two Windows scheduled tasks (`-SkipScheduledTasks` leaves them out):

| Task | Runs | Does | Logs |
|---|---|---|---|
| `ClaudeMemoryConsolidation` | every 3 hours at :07 | `claude -p "/consolidate-memory-db"` | `C:\Tools\consolidator\logs\` |
| `ClaudeReflection` | every 3 hours at :37 | `claude -p "/reflect"`; only the day's first run reflects, later runs see that and stop after one query | `C:\Tools\reflector\logs\` |

How they run headless:

- **Hidden, as you.** Each starts `conhost.exe --headless`, so no window flashes. They run only
  while you are logged on, under your own account and Claude sign-in, with no admin rights.
- **Missed runs catch up.** A slot that falls while the PC sleeps runs when it wakes. Each run has
  a 30-minute limit, and a second copy never starts while one is still going.
- **Narrow permissions.** The runner passes `runner-settings.json`, which only lets the headless
  Claude run `memdb` and write in its own `runs` folder. The runner also sets
  `CLAUDE_MEMORY_SKIP_BOOT=1`, so a maintenance run doesn't open a session row of its own.
- **The `claude` program must be one a scheduled task can reach.** That is why install step 3 uses
  Anthropic's installer, which puts `claude.exe` in `%USERPROFILE%\.local\bin`. The desktop app
  hides its own files and anything installed into `AppData\Roaming` from inside it (an `npm`
  install there, for example) from programs it didn't start. To use another copy, pass `-ClaudeCli`.
- **They cost usage.** Each run is a Claude conversation billed to the signed-in account. On a quiet
  day most runs find little to do and finish quickly.

Run one now, to check it: `Start-ScheduledTask ClaudeMemoryConsolidation` (or `ClaudeReflection`),
then read the newest log. It ends `run END (claude exit <n>)`, and `0` means it worked.

**They run live.** `db/seed.sql` carries settings where every stage is on and `dry_run = 0`. To
watch a few runs first:
`"%USERPROFILE%\.claude\bin\memdb.exe" -e "UPDATE consolidation_config SET cfg_value = '1' WHERE cfg_key IN ('dry_run', 'confirm_dry_run');"`
Proposals then land in `consolidation_log` without changing anything. The kill switches are
`enabled = 0` (consolidation) and `reflection_enabled = 0` (reflection), in the same table.

## Moving to another machine

The whole memory is one file. Close Claude Code sessions, copy `claude_memory.db` (plus any
`-wal`/`-shm` files beside it) to the new machine, install, and point projects at their new folders:
`memdb -e "UPDATE project_paths SET path = 'D:/Code/X' WHERE path = 'E:/Projects/X';"`
(forward slashes, no trailing slash; `SELECT slug, folders FROM v_projects;` lists them). A project
left pointing at an old folder does no harm: the first session in the new folder registers it as a
new project, which `mem.ps1 -Action project -Project x -Path D:\Code\X -MovePath` merges back.
The transcript archive makes the file large over time (about 1 GB after a few months of daily use).

## Keeping this repo up to date

The live system changes as it is worked on. To pull the live versions back into the repo:

```
powershell -NoProfile -ExecutionPolicy Bypass -File .\tools\export-from-live.ps1 -UserName Alex
git diff
```

The export applies the reverse substitutions, regenerates `db/seed.sql` from the live configuration
tables (never from sessions, memories or transcripts), and then scans every exported file for
anything still machine- or work-specific: your Windows user name, your name, the real paths, and
every term in `tools/leak-terms.local.txt` (git-ignored; list client names, project names and ticket
prefixes there). It exits 1 if it finds one. To add a file to the system, list it in
`manifest.psd1`, re-export, commit. memdb's source lives only here, in `memdb/src`.

## Troubleshooting

- **No `=== SESSION` block at startup**: run `bash ~/.claude/session_boot.sh` in a terminal. A
  `claude_memory UNAVAILABLE` line names the problem (usually a missing database: re-run the
  installer). The boot hooks only fire on a fresh `startup`, not on resume.
- **Boot shows `Output too large` and a 2 KB preview**: a part went over Claude Code's
  10,000-character hook limit, which its own trimming should prevent; check `BOOT_BUDGET` in
  `session_boot.sh`. `bash ~/.claude/session_boot.sh --preview --part 1` (or `2`) prints exactly
  what that hook prints, and `--preview` alone prints both parts uncut; neither writes anything.
- **First sessions are slow to start**: the first transcript sweep on a machine with a lot of
  history can exceed the hook's 120 s timeout. It is incremental and finishes over the next starts.
- **`database is locked`**: memdb waits 30 s for another writer. A long transcript ingest can hold
  the lock longer on a first sweep; the failed write is retried by the next hook.
- **`mem.ps1` is blocked**: always call it with `-ExecutionPolicy Bypass`, as the rules do.
- **A task log ends with a non-zero `claude exit`, or mentions signing in**: the `claude` program
  isn't signed in. Do install step 4 again, then `Start-ScheduledTask` the task and check the log.
- **No new logs in `C:\Tools\consolidator\logs`**: check that the task exists with
  `Get-ScheduledTask ClaudeMemoryConsolidation`. If it doesn't, run the installer again (step 6).
  Runs happen only while you are logged on.
- **The installer says Windows refused to create a task**, or `kept ... could not update it`: run
  the installer from a PowerShell window you opened yourself. If the task was first created from an
  elevated (Run as administrator) window, update it from an elevated window too.

## Known limits

- Windows only as written: Windows PowerShell 5.1, Git Bash, Windows paths, Windows' own SQLite.
- One transcript must be under ~900 MB (SQLite's value size limit); larger ones are skipped with a warning.
- `claude_scanner.sh migrate-history` needs a Python helper that is not included.
- Not part of this bundle: secret-scanning and delete-guard hooks, ticket-system skills, and
  integrations for other agents (the boot and close scripts work for any agent that runs
  SessionStart/SessionEnd hooks with `CLAUDE_CODE_SESSION_ID` set).
