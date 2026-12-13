---
name: memory
description: Write to the claude_memory database - session notes, memories, user observations, session close, and Rule 11 back-pointers - through a bundled script instead of hand-written SQL. Use for EVERY write to memories / session_notes / user_observations / sessions, which per the global rules means: logging a decision, attempt, discovery, blocker or milestone as work happens; recording completed work, a preference, an architecture decision or a limitation; noting a passive observation about the user; closing a session; or attaching a transcript span to something you just promoted. Also runs as /memory. Do NOT hand-write INSERT INTO memories / session_notes / user_observations - the escaping is fragile, and every literal command mints a single-use permission rule. READS are not here: use /recall or the reference_queries.
argument-hint: [what you want to record]
---

Every write to `claude_memory` (SQLite, through memdb) goes through the bundled script. Reads do
not - `/recall` and the `reference_queries` table already cover those.

```
powershell -NoProfile -ExecutionPolicy Bypass -File "{{CLAUDE_HOME_WIN}}\skills\memory\scripts\mem.ps1" -Action note -SessionId <id> -Type decision -Title "..." -ContentFile <path>
```

`-ExecutionPolicy Bypass` is required wherever the machine's policy is `Restricted` (the Windows
default): a script launched from a fresh shell is blocked without it. It is a per-process flag and
changes no system setting.

## Actions

| Action | Writes | Required |
|---|---|---|
| `note` | `session_notes` (Rule 4) | `-SessionId`, `-Title`, body; `-Type` defaults to `context` |
| `memory` | `memories` (Rule 5) | `-Type` (user\|feedback\|project\|reference), `-Title`, body; `-Category`, `-ProjectId` or `-Project`, `-SessionId` optional (defaults to the current Claude Code session); for a preference `-Consent` approved\|unasked and `-Circumstance` (Rule 9) |
| `observe` | `user_observations`, upserting (Rule 6) | `-Category`, `-Title`, body |
| `close` | `sessions` (Rule 7) | `-SessionId`; `-Summary`, `-Files`, `-Topics` optional |
| `source` | `memory_sources` (Rule 11) | `-MemoryId` or `-NoteId`, `-TranscriptId`, `-StartUuid`; `-EndUuid` optional |
| `project` | `projects`, `project_paths`, `session_projects`, `sessions.project_id` | `-Project` (slug or name); `-SessionId` (defaults to the current Claude Code session), `-Name`, `-Description`, `-Path` with `-PathKind` root\|data\|link and `-MovePath`, `-NoSession` optional |
| `scope` | `behaviour_scope_asks`, and `memories` on widen | `-AskId`, `-Outcome` widen\|keep, `-Answer`; on widen also `-Title`, body, `-Type`, `-Category` |

`-ProjectId 0` (the default) writes NULL - a global memory. Pass the real project id, or
`-Project <slug>`, for anything project-scoped. `observe` upserts on the unique title: re-observing bumps `observed_count` and
raises `confidence`, so record the same pattern again rather than inventing a near-duplicate title.

Every action prints the inserted id. `-DryRun` prints the SQL and writes nothing.

## Naming the project a session works on

Boot files the session under the project of the folder it started in, registering a git repository,
an SVN working copy or a folder directly under a projects folder the first time it sees one. What a
folder cannot tell is work on one project done from another project's folder or from a scratch
folder: Concept Core began as a conversation in AgenticMemory and ran there for two weeks. When the
work turns out to be another project, or boot matched none, name it:

```
mem.ps1 -Action project -SessionId <id> -Project concept-core
mem.ps1 -Action project -SessionId <id> -Project "Claims Ledger" -Description "<one line>"
```

A new name is registered with no folder. Name it as soon as the work has a name and documents or
code of its own; a passing topic or a feature of the current project is not a project. The session
is filed under it as its primary project (the digest puts the session's line there), and the
project's folders, behaviours and recent work are printed. A project with no folder whose files
start going into another project's folder is {{USER_NAME}}'s call: ask whether it should get one, then
give it with `-Path`. A folder another project owns moves only with `-MovePath`; when boot had
registered that folder as a project of its own, the two are merged.

## Pass the body as a file, not a string

```
Write the body to the scratchpad, then: -ContentFile "<abs path>"
```

Use an absolute path - the script's working directory is not the shell's. `-Content` exists for
one-liners; anything with an apostrophe, a newline, a Windows path or an em dash should go through
a file. That is most memory content.

This is not a style preference. The script handles the escaping, but a long body on the command
line is also what mints a 3,000-character single-use permission rule, and what made hand-written
SQL fail often enough that sessions kept writing throwaway `.sql` files first.

## What to write, and when

The script is the mechanism; deciding what deserves storing is the part that needs judgment.

**Notes, as work happens** - not batched at the end. A `decision` when you choose an approach over
an alternative, an `attempt` when something did not work, a `discovery` when you learn something
non-obvious about the codebase, a `blocker`, a `milestone` when a piece lands. Write the reasoning,
not just the outcome: "chose X" is nearly worthless later; "chose X over Y because Y breaks Z" is
what a future session actually needs.

**Memories, for what outlives the session** - completed work, architecture decisions, limitations,
references. The test is whether a session three months from now would be worse off not knowing it.
Include enough specifics to act on: file paths, commit SHAs, the failure mode, what was verified.

**Observations, silently** - no permission needed, and no announcement. Communication style,
decision-making patterns, what the user pushes back on.

**Preferences: scope decides whether to ask (Rule 9).** Asking guards against a wrong guess that
would apply everywhere, so it is needed only for a preference that would:

```
mem.ps1 -Action memory -Type feedback -Category design -Consent unasked -Project cornerstone -Title "..." -ContentFile m.txt
mem.ps1 -Action memory -Type feedback -Category workflow -Consent unasked -Circumstance "when training a model" -Title "When training a model, ..." -ContentFile m.txt
mem.ps1 -Action memory -Type user -Category ui -Consent approved -Title "..." -ContentFile m.txt
```

- Bound to this project, or to a circumstance you can write into it: save it unasked, and say in
  one line that you saved it and where it applies. The script refuses `-Consent unasked` with
  neither `-Project` nor `-Circumstance`. The consolidation pass weighs it as a habit until the
  user confirms it or it recurs.
- Would apply everywhere: ask first, then `-Consent approved`.
- Do not quietly turn an offhand remark into a standing rule, and save nothing the user said is
  not a preference, only a reminder, or not to be saved.

**Scope questions.** When a preference turns up in a second project, the consolidation pass asks
whether it should apply everywhere; boot lists the open questions under SCOPE QUESTIONS. Put one to
the user at a natural pause, then record the answer:

```
mem.ps1 -Action scope -AskId 3 -Outcome keep -Answer "no, only for the renderers"
mem.ps1 -Action scope -AskId 4 -Outcome widen -Answer "yes, everywhere" -Type feedback -Category ui -Title "..." -ContentFile m.txt
```

`widen` also saves the preference for everywhere (written as it should now read, with no project
in it); the next consolidation pass makes the behaviour global.

**Back-pointers when you compress (Rule 11).** Promoting a note to a memory, or summarising an
exchange, loses the verbatim record. Attach the span with `-Action source` so it can be recovered:
find the transcript id and message uuids via the `search-transcripts` reference query.

## Do not

- Hand-write `INSERT INTO memories` / `session_notes` / `user_observations`. That is the thing this
  replaces.
- Store memory in `.md` files. The database is the only destination.
- Use this for reads. `/recall <topic>` searches transcripts, notes and memories together and
  returns back-pointers.
