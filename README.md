# assistant-tasks

Work handed to the assistant, run in the background. **A task is an item in one md-inbox list** (`inbox/assistant.md`
by default) with four sections, **Queued, Running, Needs you, Check it**: you (or anything that writes to the list)
add an item to Queued; every 15 minutes a pass starts it as a [claude-headless](https://github.com/gareth-jones-zen/claude-headless)
job, and when the job's output lands in `assistant/tasks/<name>.md` it runs **mechanical checks** on it and moves the
item to **Check it**, or to **Needs you** when the job asked questions or something is wrong. Nothing is sent or
published: the output is a draft in your folder for you to check.

```
assistant-tasks status
```

```
Tasks: 1 to check, 1 needs you, 1 running, 1 queued
Today: 2 of 6 unattended starts; limit week 41% used (claude-usage, read Mon 09:12)
Queued
    1. 2026-12-14-compare-the-two-quotes  (compare; wanted by 2026-12-16; from phone; waits: the next pass)
Running
    2. 2026-12-12-research-heat-pumps  (research; task-research, queued 10:42)
Needs you
    3. 2026-12-11-draft-the-welcome-note  (draft; 2 question(s), round 1 of 2)
Check it
    4. 2026-12-10-tidy-the-project-page  (tidy; assistant/tasks/2026-12-10-tidy-the-project-page.md)
```

## Install

Windows (x64) only. It runs [md-inbox](https://github.com/gareth-jones-zen/md-inbox) (0.9.5 or later) and
claude-headless (0.14.0 or later), each installed on its own.

1. Download `assistant-tasks-<version>-win-x64.zip` from [Releases](https://github.com/gareth-jones-zen/assistant-tasks/releases).
2. Unzip it to a folder that will stay put, such as `%LOCALAPPDATA%\Programs\assistant-tasks`.
3. `assistant-tasks config` creates the settings file (switched off: `on = false`); set `on = true` when the jobs below
   are in claude-headless's settings.
4. `assistant-tasks status` shows the list as it reads it; `assistant-tasks run --dry-run` what a pass would do;
   `assistant-tasks autostart on` runs a pass every 15 minutes and at logon (`[schedule]`).

## What a pass does

**One pass reads the list** (`md-inbox list <list> --json`), then:

1. **Running items (and Needs you ones whose job failed) are settled.** Still on claude-headless's queue: left alone.
   An output at `<tasks_folder>/<name>.md`: **landed** (below). A `tasks/failed` or `tasks/skipped` review item the job
   raised for it: moved to Needs you with the reason, and the rerun (`assistant-tasks start <name>`). The input gone,
   no output and no item: moved to Needs you, and a `tasks/failed` item raised. Otherwise (being run now) left alone.
2. **Queued items are started**, those wanted soonest first (then oldest): the input written, the job queued with
   `claude-headless queue`, and the item moved to Running with the note `queued 10:42 as task-research.` (with
   `, no web: <why>.` when the web is off).
3. **A task whose item was closed or edited away while its job ran** is an orphan: a `tasks/orphan` item, the output
   kept. One already checked, then closed, is forgotten quietly.

**Its name** is the item's date and its headline as a slug: `**2026-12-14:** **[Task, Wed 16 Dec 2026] Compare the
two quotes.** kind: compare · from: phone` is `2026-12-14-compare-the-two-quotes`. In the item's text, **`kind:`** is
one of `[kinds] names` (none: the `unspecified` job, `task-auto`; one not in the list: Needs you, and `tasks/skipped`),
**`from:`** where it came from, and **the tag's date** (after the comma) when it's wanted by. Two open items with one
name: the second is left, and logged.

**The web is off** (`"web": false` in the input) for a kind not in `[kinds] web` (only research and compare have it),
and for any task whose item:

- names a direct report: a folder in `team_folder` (`team/alex-morgan` is Alex Morgan, and "Alex" with
  `match_first_names`), or a name in `direct_reports`;
- names a file in a `sensitive_folders` folder (`team/`, `me/`), or one marked `data-sensitivity:` in its front matter;
- names a need-to-know term from the outbound guard's settings (`outbound-guard*.toml` beside this tool's settings,
  read with background-tools-lib's [Outbound](https://github.com/gareth-jones-zen/background-tools-lib)); **the term
  is never printed, logged or raised**, only its alias. Guard settings that don't read turn the web off for every task.

### Landed: the checks

**When an output lands, it's checked**, and the item moved on with the checks in its note:

| Check | Line on the note (and the check item's `checks`) |
|---|---|
| Each `sources:` entry that names a folder path exists, inside the folder | `3 source(s): 2 folder file(s) found, 1 URL(s)`; `not in the folder: research/gone.md` |
| Research: every source a folder file or a URL | `1 source(s) with neither a folder file nor a URL` |
| A quoted passage (in quotation marks, or a blockquote, of 15 characters or more) attributed to a folder file is in that file, word for word (ignoring case, punctuation and the kind of quote mark) | `2 quote(s) found word for word`; `1 of 2 quote(s) not found word for word: notes/x.md: "..."` |
| No credential patterns (the outbound guard's; without its settings, the kit's own set) | `no credentials`; `a credential pattern: a GitHub token` (the value never shown) |
| A direct report or a need-to-know term named in it: its `data-sensitivity:` line is set, and committed with `[git]` | `data-sensitivity set: personnel` (or `need-to-know`, both comma-joined) |

**Then:**

- **Questions** (a non-empty `questions:` in its front matter, or a `## Questions` section): **Needs you**, `N
  question(s), round 1 of 2, at the top of <file>: answer with assistant-tasks answer <name> "..."`, and a
  `tasks/question` item. **A further set after `question_rounds`** (2): Needs you as one for a session, `session: true`.
- **A credential pattern:** Needs you (take it out first).
- **Otherwise: Check it**, `Ready to check: <file>. Checks: ...`.

`answer <name> "<text>"` moves the item back to Queued with the note `Answer: <text>` (a dated sub-bullet: the answers
are read back from these), and queues `task-continue` (with `--force` and `--now`), `"continue": true`, the round, and
the answers in the input; the job rewrites the output. A continue job that ends without changing the output is Needs
you.

### The limits

- **6 unattended starts a day** (`starts_per_day`): the rest wait for tomorrow (logged once a day). `start <name>`
  starts one now, past the limits, and isn't counted.
- **None past 75% of the limit week** (`week_percent`), unless wanted within a working day (by the next weekday, or
  overdue). The week is read from claude-usage's report file (`usage_file`) and, if set, a statusline record
  (`statusline_file`; `claude-usage statusline` writes one at claude-usage's `limits_file`): the latest reading whose
  week hasn't reset. No reading: the guard is skipped. **Both are opened with share-delete (0.1.1)**, as claude-usage's reader is,
  so a read never blocks a writer's rename or delete outright (claude-usage replaces its report, the status line its
  record each minute; each retries a replace that lands mid-read), and the record's `read_at` may carry a fraction
  (`1797238777.24`), as a status line writes it.

## The jobs: what claude-headless needs

One job per kind, `task-<kind>` (`task-research`, `task-compare`, `task-draft`, `task-tidy`, `task-prep`), plus
`task-auto` (no kind) and `task-continue` (after an answer). A pass queues
`claude-headless --config <claude_headless_config> queue task-<kind> --input <work_folder>/running/<name>.json`
(`--force` for `task-continue`, which replaces the output; `--now` when you ran it by hand, with `answer` or `start`). **The input file's name is the task's name**,
claude-headless's `{input.name}`; it holds:

```json
{
  "task": "- **2026-12-14:** **[Task, Wed 16 Dec 2026] Compare the two quotes.** kind: compare · from: phone\n  Detail.",
  "headline": "Compare the two quotes",
  "kind": "compare",
  "wanted_by": "2026-12-16",
  "from": "phone",
  "web": true,
  "data_sensitivity": "",
  "list": "assistant",
  "web_off": "",
  "job": "task-compare",
  "output": "assistant/tasks/2026-12-14-compare-the-two-quotes.md",
  "round": 1,
  "answers": [],
  "answers_text": "",
  "continue": false,
  "previous": "",
  "queued": "2026-12-14T10:42:00",
  "by": "auto"
}
```

`task` is the item verbatim (its sub-bullets too); `wanted_by` is `""` with no date; `web_off` says why the web is off
(empty when it's on, or the kind never has it); `data_sensitivity` is `personnel`, `need-to-know`, both comma-joined,
or `""`, from the item's text; `answers` are the item's answers, oldest first; `previous` is the output to continue.

**Each job, in claude-headless's settings:**

- writes `{input.output}` (front matter `status: draft`, `kind:`, `sources:` as a list, `questions:` as a list when it
  has any, `data-sensitivity:` when it knows) and reads `{input.web}` to give the web or not (a `pick`);
- has `priority = -10` and `wanted_by = "{input.wanted_by}"`;
- raises `tasks/failed` and `tasks/skipped` (its `failed` and `skipped` tables) with `task = "{input.name}"`, source
  `tasks` (`[review] source`): a pass finds them by that;
- raises `tasks/check` itself, `unless = "{QUESTIONS}"`, with what its after-step printed as `checks`;
- has an after-step (`[[job.after]]`) `assistant-tasks --config <settings> landed --output {input.output}`.

### landed

```
assistant-tasks landed --output FILE
```

**The job's after-step**: the same as a pass finding the output, at once. `FILE` is the output, absolute or relative to
the folder. It prints **only the checks, one a line** (for the check item's `checks`); everything else goes to the error
output and the log.

```
2 source(s): 1 folder file(s) found, 1 URL(s)
1 quote(s) found word for word
no credentials
```

- **Idempotent:** an item already moved on (Check it, or Needs you for questions) isn't moved again, and the checks are
  printed again; the next scheduled pass finding the same output does nothing.
- **Run as `auto`** (unattended), whichever exe runs it: a soft pause holds the move (the next pass makes it), and the
  checks are still printed.
- **Never raises `tasks/check`** (the job does); a question item is raised, as from a pass.
- **No open task with the file's name:** the checks printed, nothing moved, logged (the next pass sees to it).
- **Exit 0** (paused or switched off included); **2** for a file that isn't `<tasks_folder>/<name>.md` in the folder, or
  missing `--output`; 1 failed.

## Review items

Raised in the review queue (`[review]`, usually from the base file) as source `tasks`, each with `task` (its name),
`by = "assistant-tasks"`, and a `title`:

| Type | When | Fields |
|---|---|---|
| `tasks/question` | an output with questions | `file`, `round`, `questions` (list), `answer` (the command), `session` (true after `question_rounds`) |
| `tasks/check` | an output to check, when the job hasn't raised one (the job's own is updated with `checks`, `problems`, `section`) | `file`, `kind`, `checks` (list), `problems` (count), `section` |
| `tasks/failed` | the job couldn't be queued, or ended with no output and no item | `job`, `reason`, `rerun` |
| `tasks/skipped` | a kind that isn't one | `reason` |
| `tasks/orphan` | an item gone while its job ran | `file` (when there's an output), `reason` |
| `tasks/uncommitted` | md-inbox exit 3: saved, not committed (once; **never run again**) | `file`, `fix` |

Names and need-to-know terms are redacted in every field; a question item's questions are redacted too.

## Pause

**Every write goes through the pause gate first** (background-tools-lib's WriteDoor): the input, the queueing, each
move, the data-sensitivity line, each review item. It reads `pause_file` (top level, usually from the base file) afresh
before each.

| Command | Who | Soft pause | Hard pause, or a pause file that won't read |
|---|---|---|---|
| `run` (the task), `landed` | `auto` | Held: the pass stops writing at the first held write; `paused: held` on its done line | The same |
| `run`, `answer`, `start` by hand | `hand` | Goes, with one line saying so | Refused, exit 2, nothing written |
| `status`, `run --dry-run` | | Write nothing | The same |

**No review item for a held pass**: nothing is lost, as the next pass reads the list afresh. **`assistant-tasks
capabilities`** prints `pause`.

## Commands

```
assistant-tasks run [--dry-run] [--by auto|hand]   one pass
assistant-tasks landed --output FILE [--by ...]    a job's output is written: check it, move its task on
assistant-tasks status [--json]                    the tasks by section, and what each waits on
assistant-tasks answer NAME TEXT [--by ...]        answer a task's questions: back to Queued, task-continue queued
assistant-tasks start NAME [--by ...]              start a Queued (or Needs you) task now, past the limits
assistant-tasks autostart on                       run every 15 minutes and at logon (off, restart, status)
assistant-tasks config                             create the settings file (if missing) and say where it is
assistant-tasks capabilities                       what it honours, one per line (pause)
```

`NAME` may be a name's start, when only one task starts with it. **Exit codes:** 0 done (a pass held by a pause, or
switched off, included); 1 failed (notified on the third failure in a row); 2 settings or arguments, a task that can't
be answered or started (unknown, still running), or a hard pause by hand; 3 md-inbox saved the move but didn't commit
it (`answer`, `start`: commit the list by hand, don't run it again). **A pass's md-inbox exit 3** is logged and raised
once, and the move never re-run.

### status --json

```json
{
  "tool": "assistant-tasks",
  "on": true,
  "list": "assistant",
  "file": "inbox/assistant.md",
  "summary": "1 to check, 1 needs you, 1 running, 1 queued",
  "counts": { "queued": 1, "running": 1, "needs_you": 1, "check_it": 1 },
  "paused": null,
  "today": { "started": 2, "limit": 6 },
  "week": { "used": 41.0, "limit": 75, "read": "2026-12-14T09:12:00", "resets": "2026-12-17T08:00:00", "from": "claude-usage", "holding": false },
  "tasks": [
    { "name": "2026-12-14-compare-the-two-quotes", "section": "Queued", "n": 1, "headline": "Compare the two quotes",
      "kind": "compare", "wanted_by": "2026-12-16", "source": "phone", "answers": 0, "job": null, "queued": null,
      "by": null, "web": null, "why": null, "output": "assistant/tasks/2026-12-14-compare-the-two-quotes.md",
      "output_exists": false, "waits": "the next pass" }
  ],
  "problems": []
}
```

`summary` is `none` with no tasks. `paused` is the pause's line when one is in force. `week` is null with no reading.
`waits` (Queued only): `the next pass`, `switched off (on = false)`, `paused`, `the daily limit (6 unattended starts)`,
`the limit week is past 75%`, `kind <x> isn't known`, or that its move didn't land. `why` (Needs you): `questions`,
`session`, `credentials`, `failed`, `skipped`, `vanished`. `problems`: the list or the guard not reading (exit 0 still).

## Settings

`%APPDATA%\assistant-tasks\config.toml` by default (`--config` or `ASSISTANT_TASKS_CONFIG` for another); in an
assistant folder, `config/assistant-tasks.toml`. Read strictly: an unknown setting, or one of the wrong type, is an
error that names it. Paths are relative to the settings file.

```toml
base = "base-config.toml"         # optional: settings shared with other tools ([paths], pause_file, [git], [review])
on = false                        # true: each pass picks up Queued tasks and checks finished ones
folder = ".."                     # the owner's folder (the repository's top)
list = "assistant"                # md-inbox's list of tasks
tasks_folder = "assistant/tasks"  # where the jobs write their outputs, in the folder
team_folder = "team"              # one folder per direct report: their names turn the web off
direct_reports = []               # more names that do the same
match_first_names = true          # "Alex" alone counts for Alex Morgan
sensitive_folders = ["team/", "me/"]   # a file named in these turns the web off
work_folder = "..."               # default %LOCALAPPDATA%\assistant-tasks: running\<name>.json, state.json
log_file = "..."                  # default <work_folder>\assistant-tasks.log
state_file = "..."                # default <work_folder>\state.json
notify = true                     # a toast on the third failed run in a row
time_zone = "GMT Standard Time"   # optional (a Windows name); default this PC's
settle_minutes = 5                # optional (usually from the base file): retry quietly after a wake or logon
pause_file = "..."                # optional (usually from the base file): right-hand's pause file

[sections]
queued = "Queued"
running = "Running"
needs_you = "Needs you"
check_it = "Check it"

[tools]
md_inbox = "%LOCALAPPDATA%/Programs/md-inbox/md-inbox.exe"
md_inbox_config = "md-inbox.toml"           # optional
claude_headless = "%LOCALAPPDATA%/Programs/claude-headless/claude-headless.exe"
claude_headless_config = "claude-headless.toml"   # optional

[kinds]
names = ["research", "draft", "compare", "tidy", "prep"]
unspecified = "auto"              # the job for an item with no kind: task-auto
web = ["research", "compare"]     # kinds that may have the web
prefix = "task-"
no_web_suffix = ""                # set (e.g. "-no-web") to queue a task without the web as its own job instead
continue = "continue"             # task-continue

[limits]
starts_per_day = 6
week_percent = 75                 # 0 to 100; 100 off
usage_file = "%LOCALAPPDATA%/claude-usage/usage.json"   # claude-usage's report; "" none
statusline_file = ""              # optional: a statusline record with rate_limits.seven_day
question_rounds = 2

[schedule]
every_minutes = 15
at_logon = true
after_unlock_minutes = 0

[review]                          # the review queue (file and lock usually from the base)
source = "tasks"

[git]                             # optional (usually from the base): commit the data-sensitivity line a check adds
```

### [schedule]

When the task runs, in the keys every background-tools-lib tool shares (`every_minutes`, `daily_at`, `hours`, `days`,
`at_logon`, `after_unlock_minutes`, `end_date`): see background-tools-lib's README, "[schedule]: the shared scheduling
settings". `autostart on` registers the task (`assistant-tasks run`, a 5-minute time limit) from it and records it;
`autostart status` says when the settings have changed since. A run outside `hours` or `days`, or after `end_date`,
does nothing.

## Building

.NET 11 (see `global.json`), with the shared libraries from
[background-tools-lib](https://github.com/gareth-jones-zen/background-tools-lib) checked out beside this repo:

```
dotnet test -c Release
dotnet publish src/AssistantTasks.Console -c Release -r win-x64 -o out       # Native AOT
dotnet publish src/AssistantTasks.Background -c Release -r win-x64 -o out    # the scheduled task's exe, no window
```

A tag `vX.Y.Z` builds a release (`.github/workflows/release.yml`), against the library commit pinned there.
