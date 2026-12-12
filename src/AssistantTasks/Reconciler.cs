using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using BackgroundTools.WriteDoor;
using ReviewQueue;
using WinBackground;

namespace AssistantTasks;

/// <summary>A by-hand command the pause refused (hard, or a pause file that won't read): exit 2, nothing done after it.</summary>
public sealed class HeldException(int exitCode) : Exception("held by the pause")
{
    public int ExitCode { get; } = exitCode;
}

/// <summary>What a pass did, for its done line.</summary>
public sealed class PassCounts
{
    public int Started;
    public int ToCheck;
    public int NeedsYou;
    public int Waiting;
    public int Orphans;
    public bool Held;
    public bool Uncommitted;
}

/// <summary>The reconciler: one pass over the tasks' list. Queued items are started (an input written, the job queued,
/// the item moved to Running); Running items whose job has finished are checked and moved to Check it or Needs you;
/// outputs whose item has gone are raised as orphans. Every write asks the pause first.</summary>
public sealed class Reconciler
{
    private static readonly CultureInfo En = CultureInfo.InvariantCulture;

    private readonly Config config;
    private readonly IInbox inbox;
    private readonly IHeadless headless;
    private readonly Sensitivity sensitivity;
    private readonly State state;
    private readonly QueueFile? review;
    private readonly WriteDoor? door;
    private readonly Action<string> log;
    private readonly Func<DateTime> now;
    private readonly TextWriter output;
    private readonly TextWriter error;
    private readonly Actor actor;
    private readonly bool dryRun;
    private IReadOnlyList<JsonObject> reviewItems = [];
    private IReadOnlySet<string> pending = new HashSet<string>();
    private bool saidPause;

    public PassCounts Counts { get; } = new();

    public Reconciler(Config config, IInbox inbox, IHeadless headless, Sensitivity sensitivity, State state, QueueFile? review,
        WriteDoor? door, Action<string> log, Func<DateTime> now, TextWriter output, TextWriter error, Actor actor, bool dryRun)
    {
        this.config = config;
        this.inbox = inbox;
        this.headless = headless;
        this.sensitivity = sensitivity;
        this.state = state;
        this.review = review;
        this.door = door;
        this.log = log;
        this.now = now;
        this.output = output;
        this.error = error;
        this.actor = actor;
        this.dryRun = dryRun;
    }

    private string Source => config.Review?.Source ?? "tasks";

    // ---- the pass ---------------------------------------------------------------------------------------------

    /// <summary>One pass: what's finished first, then orphans, then starts. Throws InboxException when the list can't be read.</summary>
    public PassCounts Pass()
    {
        var list = inbox.List();
        var tasks = Named(list, report: true);
        Refresh();

        foreach (var task in tasks.Where(t => Is(t, config.Sections.Running)
                                              || Is(t, config.Sections.NeedsYou) && state.Tasks.TryGetValue(t.Name, out var s) && s is { Phase: "needs-you", Why: "failed" }))
            Settle(task);

        Orphans(tasks);

        WeekReading? week = null;
        var weekRead = false;
        var today = DateOnly.FromDateTime(now());
        var queued = tasks.Where(t => Is(t, config.Sections.Queued))
            .OrderBy(t => t.WantedBy ?? DateOnly.MaxValue).ThenBy(t => t.Item.Date, StringComparer.Ordinal).ThenBy(t => t.Item.N).ToList();
        var weekSaid = false;
        foreach (var task in queued)
        {
            if (Counts.Held)
                break;
            if (state.Tasks.TryGetValue(task.Name, out var st) && st is { Phase: "running", MovePending: true })
            {
                RetryMove(task, st);
                continue;
            }
            if (!KindKnown(task))
                continue;
            if (state.AutoStartsOn(today) >= config.Limits.StartsPerDay)
            {
                Counts.Waiting++;
                if (state.CapLogged != today.ToString("yyyy-MM-dd", En))
                {
                    log($"daily limit: {config.Limits.StartsPerDay} unattended start(s) today; the rest wait for tomorrow (or `assistant-tasks start <name>`)");
                    if (!dryRun)
                        state.CapLogged = today.ToString("yyyy-MM-dd", En);
                }
                continue;
            }
            if (!weekRead)
            {
                week = Usage.Read(config.Limits, now(), log);
                weekRead = true;
            }
            if (week is { } w && w.Used >= config.Limits.WeekPercent && !Usage.WithinAWorkingDay(task.WantedBy, today))
            {
                Counts.Waiting++;
                if (!weekSaid)
                    log($"weekly headroom: {w.Used.ToString("0", En)}% of the limit week used ({w.From}, read {w.Read:ddd HH:mm}), past {config.Limits.WeekPercent}%: "
                        + "tasks not wanted within a working day wait for the reset");
                weekSaid = true;
                continue;
            }
            Start(task, counted: true, startRunner: false);
        }
        return Counts;
    }

    // ---- by hand: answer and start ------------------------------------------------------------------------------

    /// <summary><c>answer NAME TEXT</c>: a dated "Answer:" line on the item and back to Queued (one md-inbox move with
    /// a note), then its continue job queued at once, by hand. Returns the exit code.</summary>
    public int Answer(string nameArg, string text)
    {
        var tasks = Named(inbox.List(), report: false);
        var task = Find(tasks, nameArg, out var problem);
        if (task is null)
        {
            error.WriteLine(problem);
            return 2;
        }
        if (Is(task, config.Sections.Running))
        {
            error.WriteLine($"{Shown(task.Name)} is still running: answer it once it's back (Needs you).");
            return 2;
        }
        Refresh();
        if (!Allowed("answer"))
            return 2;
        var moved = Move(task.Name, config.Sections.Queued, "Answer: " + OneLine(text));
        if (moved is null)
            return 1;
        output.WriteLine($"Answered {Shown(task.Name)}: back in {config.Sections.Queued}.");
        var again = Named(inbox.List(), report: false).FirstOrDefault(t => t.Name == task.Name);
        if (again is null)
        {
            error.WriteLine($"{Shown(task.Name)} isn't in the list after the move: nothing queued.");
            return 1;
        }
        var started = Start(again, counted: false, startRunner: true);
        if (started)
            output.WriteLine($"Queued {state.Tasks[again.Name].Job} for it; it runs as soon as the queue gets to it.");
        return Counts.Uncommitted ? 3 : started ? 0 : 1;
    }

    /// <summary><c>start NAME</c>: a Queued (or Needs you) task started now, by hand, past the daily and weekly limits.</summary>
    public int StartByHand(string nameArg)
    {
        var tasks = Named(inbox.List(), report: false);
        var task = Find(tasks, nameArg, out var problem);
        if (task is null)
        {
            error.WriteLine(problem);
            return 2;
        }
        if (!Is(task, config.Sections.Queued) && !Is(task, config.Sections.NeedsYou))
        {
            error.WriteLine($"{Shown(task.Name)} is in {task.Item.Section}: only a task in {config.Sections.Queued} or {config.Sections.NeedsYou} can be started.");
            return 2;
        }
        Refresh();
        if (pending.Contains(Path.GetFullPath(config.InputPath(task.Name))))
        {
            output.WriteLine($"{Shown(task.Name)} is queued already.");
            return 0;
        }
        if (File.Exists(config.OutputPath(task.Name)) && task.Answers.Count == 0)
        {
            error.WriteLine($"{config.OutputRelative(Shown(task.Name))} is already there, and a job won't write over it: answer it "
                            + "(`assistant-tasks answer`), or move the output aside first.");
            return 2;
        }
        if (!KindKnown(task))
            return 2;
        var started = Start(task, counted: false, startRunner: true);
        if (started)
            output.WriteLine($"Queued {state.Tasks[task.Name].Job} for {Shown(task.Name)}.");
        return Counts.Uncommitted ? 3 : started ? 0 : 1;
    }

    // ---- finding tasks ------------------------------------------------------------------------------------------

    private List<TaskItem> Named(InboxList list, bool report)
    {
        var tasks = new List<TaskItem>();
        foreach (var item in list.Items)
        {
            if (!new[] { config.Sections.Queued, config.Sections.Running, config.Sections.NeedsYou, config.Sections.CheckIt }
                    .Contains(item.Section, StringComparer.OrdinalIgnoreCase))
                continue;
            var task = TaskItem.From(item);
            if (task is null)
            {
                if (report)
                    log($"item {item.N} in {item.Section} has no date or headline to name it by: left alone");
                continue;
            }
            if (tasks.Any(t => t.Name == task.Name))
            {
                if (report)
                    log($"two items are named {Shown(task.Name)} (same date and headline): item {item.N} left alone until one is renamed");
                continue;
            }
            tasks.Add(task);
        }
        return tasks;
    }

    private TaskItem? Find(IReadOnlyList<TaskItem> tasks, string nameArg, out string problem)
    {
        var arg = nameArg.Trim();
        if (arg.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
            arg = Path.GetFileNameWithoutExtension(arg);
        var exact = tasks.FirstOrDefault(t => t.Name == arg || Shown(t.Name) == arg);
        if (exact is not null)
        {
            problem = "";
            return exact;
        }
        var prefix = tasks.Where(t => t.Name.StartsWith(arg, StringComparison.OrdinalIgnoreCase)).ToList();
        if (prefix.Count == 1)
        {
            problem = "";
            return prefix[0];
        }
        problem = prefix.Count == 0
            ? $"No open task in {config.List} is named {arg}."
            : $"{arg} could be any of: {string.Join(", ", prefix.Select(t => Shown(t.Name)))}.";
        return null;
    }

    private static bool Is(TaskItem task, string section) => task.Item.Section.Equals(section, StringComparison.OrdinalIgnoreCase);

    /// <summary>A name as it may be printed or put in a review item: any need-to-know term as [alias].</summary>
    private string Shown(string name) => sensitivity.Redact(name);

    private void Refresh()
    {
        reviewItems = review is null ? [] : review.Items(Source);
        pending = headless.PendingInputs();
    }

    private bool KindKnown(TaskItem task)
    {
        if (task.Kind.Length == 0 || config.Kinds.Names.Contains(task.Kind))
            return true;
        if (state.Tasks.TryGetValue(task.Name, out var st) && st is { Phase: "needs-you", Why: "kind" })
            return false;
        var note = $"kind: {task.Kind} isn't one of {string.Join(", ", config.Kinds.Names)}: change it (or take it out to let the job pick), then move it back to {config.Sections.Queued}.";
        if (!Allowed("status move"))
            return false;
        if (Move(task.Name, config.Sections.NeedsYou, note) is null)
            return false;
        Raise("skipped", new JsonObject
        {
            ["title"] = $"Task skipped: {sensitivity.Redact(task.Headline)}", ["task"] = Shown(task.Name), ["reason"] = $"kind '{task.Kind}' isn't a kind of task here",
            ["by"] = Cli.Prog,
        });
        Remember(task.Name, new TaskState { Phase = "needs-you", Why = "kind", Kind = task.Kind });
        Counts.NeedsYou++;
        return false;
    }

    // ---- starting -----------------------------------------------------------------------------------------------

    /// <summary>Why a task goes without the web, or null when it may use it (or its kind doesn't).</summary>
    internal string? WebOff(TaskItem task)
    {
        var text = task.Item.Markdown.Length > 0 ? task.Item.Markdown : task.Item.Text;
        if (sensitivity.Problem is not null)
            return "the outbound guard's settings don't read, so need-to-know terms can't be ruled out";
        if (sensitivity.ReportsIn(text).Count > 0)
            return "it names a direct report";
        if (sensitivity.TermsIn(text) is { Count: > 0 } aliases)
            return $"it names a need-to-know term ({string.Join(", ", aliases)})";
        if (text.Contains("data-sensitivity", StringComparison.OrdinalIgnoreCase))
            return "it mentions data-sensitivity content";
        foreach (var (path, exists, inside) in Checks.PathsIn(text, config.Folder))
        {
            if (!inside)
                continue;
            var rel = path.Replace('\\', '/').TrimStart('/');
            if (config.SensitiveFolders.Any(f => (rel + (rel.EndsWith('/') ? "" : "/")).StartsWith(f, StringComparison.OrdinalIgnoreCase)))
                return "it names a personnel file";
            var full = Path.Combine(config.Folder, rel.Replace('/', '\\'));
            if (exists && File.Exists(full) && full.EndsWith(".md", StringComparison.OrdinalIgnoreCase)
                && TaskOutput.Read(File.ReadAllText(full)).DataSensitivity is { Length: > 0 } ds
                && !ds.Equals("none", StringComparison.OrdinalIgnoreCase) && !ds.Equals("public", StringComparison.OrdinalIgnoreCase))
                return "it names a file marked data-sensitivity";
        }
        return null;
    }

    /// <summary>Starts a task: its input written, its job queued, the item moved to Running. False if it didn't start.</summary>
    private bool Start(TaskItem task, bool counted, bool startRunner)
    {
        var outputPath = config.OutputPath(task.Name);
        var continuing = task.Answers.Count > 0 && File.Exists(outputPath);
        var webAllowed = config.Kinds.MayUseWeb(task.Kind);
        var off = webAllowed ? WebOff(task) : null;
        var web = webAllowed && off is null;
        var job = continuing
            ? config.Kinds.Prefix + config.Kinds.Continue + (webAllowed && !web ? config.Kinds.NoWebSuffix : "")
            : config.Kinds.Job(task.Kind, web);
        var at = now();
        var by = counted ? "auto" : "hand";
        var note = $"queued {at:HH:mm} as {job}"
                   + (webAllowed && !web ? $", no web: {off}" : "")
                   + (continuing ? $", with {task.Answers.Count} answer(s)" : "") + ".";
        if (dryRun)
        {
            Say($"would start {Shown(task.Name)}: {sensitivity.Redact(note)}");
            Counts.Started++;
            return true;
        }
        if (!Allowed("task start"))
            return false;

        // The file's name is the task's name: claude-headless's {input.name} (0.14.0), so there's no name field.
        var input = config.InputPath(task.Name);
        var itemText = task.Item.Markdown.Length > 0 ? task.Item.Markdown : task.Item.Text;
        var marks = new List<string>();
        if (sensitivity.TermsIn(itemText).Count > 0)
            marks.Add("need-to-know");
        if (sensitivity.ReportsIn(itemText).Count > 0)
            marks.Add("personnel");
        var fields = new JsonObject
        {
            ["task"] = task.Item.Markdown,
            ["headline"] = task.Headline,
            ["kind"] = task.Kind,
            ["wanted_by"] = task.WantedBy?.ToString("yyyy-MM-dd", En) ?? "",
            ["from"] = task.Source,
            ["web"] = web,
            ["data_sensitivity"] = string.Join(", ", marks),
            ["list"] = config.List,
            ["web_off"] = webAllowed && !web ? off : "",
            ["job"] = job,
            ["output"] = config.OutputRelative(task.Name),
            ["round"] = task.Answers.Count + 1,
            ["answers"] = new JsonArray(task.Answers.Select(a => (JsonNode)a).ToArray()),
            ["answers_text"] = string.Join("\n", task.Answers.Select((a, i) => $"{i + 1}. {a}")),
            ["continue"] = continuing,
            ["previous"] = continuing ? config.OutputRelative(task.Name) : "",
            ["queued"] = at.ToString("yyyy-MM-ddTHH:mm:ss", En),
            ["by"] = by,
        };
        Directory.CreateDirectory(config.RunningFolder);
        AtomicFile.Write(input, Encoding.UTF8.GetBytes(fields.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true })), "a task's input");
        var done = headless.Queue(job, input, startRunner, force: continuing);
        if (done.ExitCode != 0)
        {
            var why = MdInbox.FirstLine(done.StandardError, done.StandardOutput);
            log($"{Shown(task.Name)}: claude-headless queue {job} exited {done.ExitCode}: {sensitivity.Redact(why)}; left in {config.Sections.Queued}");
            error.WriteLine($"Couldn't queue {job}: {sensitivity.Redact(why)}");
            TryDelete(input);
            Raise("failed", new JsonObject
            {
                ["title"] = $"Couldn't queue a task: {sensitivity.Redact(task.Headline)}", ["task"] = Shown(task.Name), ["job"] = job,
                ["reason"] = $"claude-headless queue exited {done.ExitCode}: {sensitivity.Redact(why)}", ["rerun"] = $"assistant-tasks start {Shown(task.Name)}",
                ["by"] = Cli.Prog,
            });
            return false;
        }
        var st = new TaskState
        {
            Phase = "running", Kind = task.Kind, Job = job, Web = web, Queued = at.ToString("yyyy-MM-ddTHH:mm:ss", En), By = by,
            Round = task.Answers.Count + 1, PreviousHash = continuing ? Hash(outputPath) : null, MovePending = true,
        };
        Remember(task.Name, st);
        state.Starts.Add((at, task.Name, by));
        Save();
        log($"{Shown(task.Name)}: {sensitivity.Redact(note)}");
        Counts.Started++;
        if (Move(task.Name, config.Sections.Running, note) is not null)
        {
            st.MovePending = false;
            Save();
        }
        return true;
    }

    private void RetryMove(TaskItem task, TaskState st)
    {
        if (dryRun || !Allowed("status move"))
            return;
        if (Move(task.Name, config.Sections.Running, $"queued {st.Queued[11..16]} as {st.Job} (moved now).") is not null)
        {
            st.MovePending = false;
            Save();
        }
    }

    // ---- what's finished ----------------------------------------------------------------------------------------

    private bool Mine(JsonObject item, string name) =>
        (string?)item["task"] is { } t && (t == name || t == Shown(name));

    private JsonObject? JobItem(string type, string name, TaskState? st) => reviewItems.FirstOrDefault(i =>
        (string?)i["type"] == type && Mine(i, name) && (string?)i["by"] != Cli.Prog
        && !(st?.Handled.Contains((string?)i["id"] ?? "") ?? false));

    private void Settle(TaskItem task)
    {
        state.Tasks.TryGetValue(task.Name, out var st);
        var input = config.InputPath(task.Name);
        if (pending.Contains(Path.GetFullPath(input)))
            return;   // still on the queue
        var outputPath = config.OutputPath(task.Name);
        var inputThere = File.Exists(input);
        var fresh = File.Exists(outputPath) && (st?.PreviousHash is null || Hash(outputPath) != st.PreviousHash);
        var failed = JobItem("failed", task.Name, st);
        var skipped = JobItem("skipped", task.Name, st);
        if (!inputThere && fresh)
            Landed(task, st ?? new TaskState { Kind = task.Kind }, failed);
        else if (failed is not null)
            Failed(task, st ?? new TaskState { Kind = task.Kind }, failed);
        else if (skipped is not null)
            Skipped(task, st ?? new TaskState { Kind = task.Kind }, skipped);
        else if (!inputThere && Is(task, config.Sections.Running) && st is not null)
            Vanished(task, st);
        // else: being run now (it has left the queue), or a failed job whose settings raise no item: the watchdog's
        // age check on running\ finds one that stays.
    }

    /// <summary>An output that has landed: checked, marked, and its item moved on with a note; the review items raised.
    /// From the job's after-step (<paramref name="fromJob"/>), no check item is raised or changed: the job raises it
    /// with what <c>landed</c> printed. Returns the checks' lines.</summary>
    private IReadOnlyList<string> Landed(TaskItem task, TaskState st, JsonObject? failed, bool fromJob = false)
    {
        var path = config.OutputPath(task.Name);
        var rel = config.OutputRelative(task.Name);
        var text = File.ReadAllText(path);
        var result = TaskOutput.Read(text);
        var kind = result.Kind.Length > 0 ? result.Kind : st.Kind.Length > 0 ? st.Kind : task.Kind;
        var checks = Checks.Run(result, kind, kind == "research", config.Folder, sensitivity);
        if (Checks.SensitivityWanted(checks) is { } value && !dryRun)
        {
            if (!Allowed("data-sensitivity line"))
                return checks.Lines();
            Mark(path, rel, value, text);
            checks = checks with { SensitivitySet = value };
        }
        var lines = checks.Lines();
        var round = Math.Max(st.Round, task.Answers.Count + 1);
        string section, why, note;
        if (result.Questions.Count > 0 && round > config.Limits.QuestionRounds)
        {
            (section, why) = (config.Sections.NeedsYou, "session");
            note = $"A further set of questions after {config.Limits.QuestionRounds} round(s): one for a session now, with you in the room ({rel}).";
        }
        else if (result.Questions.Count > 0)
        {
            (section, why) = (config.Sections.NeedsYou, "questions");
            note = $"{result.Questions.Count} question(s), round {round} of {config.Limits.QuestionRounds}, at the top of {rel}: "
                   + $"answer with `assistant-tasks answer {Shown(task.Name)} \"...\"`.";
        }
        else if (checks.HasCredentials)
        {
            (section, why) = (config.Sections.NeedsYou, "credentials");
            note = $"A credential pattern in {rel}: take it out before anything else. Checks: {string.Join("; ", lines)}.";
        }
        else
        {
            (section, why) = (config.Sections.CheckIt, "");
            note = $"Ready to check: {rel}. Checks: {string.Join("; ", lines)}.";
        }
        if (failed is not null)
            note += $" (An after-step failed: {sensitivity.Redact((string?)failed["error"] ?? (string?)failed["reason"] ?? "see claude-headless's log")}.)";
        if (dryRun)
        {
            Say($"would move {Shown(task.Name)} to {section}: {sensitivity.Redact(note)}");
            return lines;
        }
        if (!Allowed("status move") || Move(task.Name, section, sensitivity.Redact(note)) is null)
            return lines;
        log($"{Shown(task.Name)}: to {section} ({string.Join("; ", lines)})");
        var check = reviewItems.FirstOrDefault(i => (string?)i["type"] == "check" && Mine(i, task.Name));
        if (why is "questions" or "session")
        {
            if (check is not null)
                review?.Done([(string)check["id"]!]);
            Raise("question", new JsonObject
            {
                ["title"] = (why == "session" ? "Needs you in a session: " : "Task questions: ") + sensitivity.Redact(task.Headline),
                ["task"] = Shown(task.Name), ["file"] = Shown(rel), ["round"] = round,
                ["questions"] = new JsonArray(result.Questions.Select(q => (JsonNode)sensitivity.Redact(q)).ToArray()),
                ["answer"] = $"assistant-tasks answer {Shown(task.Name)} \"...\"",
                ["session"] = why == "session",
                ["by"] = Cli.Prog,
            });
            Counts.NeedsYou++;
        }
        else
        {
            var fields = new JsonObject
            {
                ["checks"] = new JsonArray(lines.Select(l => (JsonNode)l).ToArray()), ["problems"] = checks.Problems,
                ["section"] = section,
            };
            if (fromJob)
            {
                // the job raises its own check item, with these lines
            }
            else if (check is not null)
                review?.Update(Source, new JsonObject { ["id"] = (string)check["id"]! }, fields);
            else
            {
                fields["title"] = (why == "credentials" ? "Task output holds a credential: " : "Check it: ") + sensitivity.Redact(task.Headline);
                fields["task"] = Shown(task.Name);
                fields["file"] = Shown(rel);
                fields["kind"] = kind;
                fields["by"] = Cli.Prog;
                Raise("check", fields);
            }
            if (section == config.Sections.CheckIt)
                Counts.ToCheck++;
            else
                Counts.NeedsYou++;
        }
        if (failed is not null)
            st.Handled.Add((string)failed["id"]!);
        st.Phase = section == config.Sections.CheckIt ? "check-it" : "needs-you";
        st.Why = why;
        st.PreviousHash = null;
        st.Round = round;
        Remember(task.Name, st);
        Save();
        return lines;
    }

    /// <summary><c>landed --output FILE</c>: the job's after-step, once its output is written. The same as a pass finding it:
    /// the checks, the data-sensitivity line, the move to Check it or Needs you, a question item. Prints the checks'
    /// lines (only them) for the job's check item. Idempotent: an item already moved on is left, and its checks printed.
    /// Exit 0 (also when paused, or when no open task has the name: the next pass sees to it); 2 for a file that isn't
    /// a task's output.</summary>
    public int LandedOutput(string file, TextWriter print)
    {
        var full = Path.GetFullPath(Path.IsPathRooted(file) ? file : Path.Combine(config.Folder, file));
        var name = Path.GetFileNameWithoutExtension(full);
        if (!full.EndsWith(".md", StringComparison.OrdinalIgnoreCase) || !File.Exists(full)
            || !Path.GetFullPath(config.OutputPath(name)).Equals(full, StringComparison.OrdinalIgnoreCase))
        {
            error.WriteLine($"{sensitivity.Redact(file)} isn't a task's output in {config.TasksFolder}/.");
            return 2;
        }
        var tasks = Named(inbox.List(), report: false);
        var task = tasks.FirstOrDefault(t => t.Name == name);
        Refresh();
        state.Tasks.TryGetValue(name, out var st);
        IReadOnlyList<string> lines;
        if (task is not null && (Is(task, config.Sections.Running)
                                 || Is(task, config.Sections.NeedsYou) && st is { Phase: "needs-you", Why: "failed" or "vanished" }))
            lines = Landed(task, st ?? new TaskState { Kind = task.Kind }, JobItem("failed", name, st), fromJob: true);
        else
        {
            var output = TaskOutput.Read(File.ReadAllText(full));
            var kind = output.Kind.Length > 0 ? output.Kind : st?.Kind ?? task?.Kind ?? "";
            lines = Checks.Run(output, kind, kind == "research", config.Folder, sensitivity).Lines();
            log($"{Shown(name)}: landed, {(task is null ? $"but no open task in {config.List} has its name: left for the next pass" : $"already in {task.Item.Section}: nothing moved")}");
        }
        foreach (var line in lines)
            print.WriteLine(line);
        return 0;
    }

    /// <summary>The data-sensitivity line written into the output, and committed with [git] (only that file).</summary>
    private void Mark(string path, string rel, string value, string text)
    {
        var marked = Checks.WithSensitivity(text, value);
        AtomicFile.Write(path, new UTF8Encoding(false).GetBytes(marked), "a task's output");
        log($"{Shown(Path.GetFileNameWithoutExtension(path))}: data-sensitivity: {value} added");
        if (config.Git is { Commit: true } git)
        {
            var result = git.Open(log).Commit($"Mark {Shown(rel)} data-sensitivity: {value}", [path], trailers: git.Trailers, push: git.Push);
            if (result.Error is not null)
                log($"git: the data-sensitivity line isn't committed: {result.Error}");
        }
    }

    private void Failed(TaskItem task, TaskState st, JsonObject item)
    {
        if (Is(task, config.Sections.NeedsYou))
            return;   // already there for this failure
        var reason = sensitivity.Redact((string?)item["error"] ?? (string?)item["reason"] ?? "the job failed");
        var note = $"The job failed: {reason}. Rerun: `assistant-tasks start {Shown(task.Name)}`.";
        if (dryRun)
        {
            Say($"would move {Shown(task.Name)} to {config.Sections.NeedsYou}: {note}");
            return;
        }
        if (!Allowed("status move") || Move(task.Name, config.Sections.NeedsYou, note) is null)
            return;
        log($"{Shown(task.Name)}: failed ({reason}); to {config.Sections.NeedsYou}");
        if (item["rerun"] is null)
            review?.Update(Source, new JsonObject { ["id"] = (string)item["id"]! }, new JsonObject { ["rerun"] = $"assistant-tasks start {Shown(task.Name)}" });
        st.Handled.Add((string)item["id"]!);
        st.Phase = "needs-you";
        st.Why = "failed";
        Remember(task.Name, st);
        Save();
        Counts.NeedsYou++;
    }

    private void Skipped(TaskItem task, TaskState st, JsonObject item)
    {
        var reason = sensitivity.Redact((string?)item["reason"] ?? (string?)item["skip"] ?? "not one for a background job");
        var note = $"Skipped by the job: {reason}. Change it if it can be done (or split it), then `assistant-tasks start {Shown(task.Name)}`.";
        if (dryRun)
        {
            Say($"would move {Shown(task.Name)} to {config.Sections.NeedsYou}: {note}");
            return;
        }
        if (!Allowed("status move") || Move(task.Name, config.Sections.NeedsYou, note) is null)
            return;
        log($"{Shown(task.Name)}: skipped ({reason}); to {config.Sections.NeedsYou}");
        st.Handled.Add((string)item["id"]!);
        st.Phase = "needs-you";
        st.Why = "skipped";
        Remember(task.Name, st);
        Save();
        Counts.NeedsYou++;
    }

    private void Vanished(TaskItem task, TaskState st)
    {
        var reason = st.PreviousHash is not null
            ? "the continue job ended without writing a new output (does its job replace the output?)"
            : "the job ended with no output and no item (claude-headless's log says why)";
        var note = $"{char.ToUpperInvariant(reason[0])}{reason[1..]}. Rerun: `assistant-tasks start {Shown(task.Name)}`.";
        if (dryRun)
        {
            Say($"would move {Shown(task.Name)} to {config.Sections.NeedsYou}: {note}");
            return;
        }
        if (!Allowed("status move") || Move(task.Name, config.Sections.NeedsYou, note) is null)
            return;
        log($"{Shown(task.Name)}: {reason}; to {config.Sections.NeedsYou}");
        Raise("failed", new JsonObject
        {
            ["title"] = $"Task failed: {sensitivity.Redact(task.Headline)}", ["task"] = Shown(task.Name), ["job"] = st.Job, ["reason"] = reason,
            ["rerun"] = $"assistant-tasks start {Shown(task.Name)}", ["by"] = Cli.Prog,
        });
        st.Phase = "needs-you";
        st.Why = "vanished";
        st.PreviousHash = null;
        Remember(task.Name, st);
        Save();
        Counts.NeedsYou++;
    }

    /// <summary>Tasks the reconciler started whose item has gone (closed, or its headline or date edited): once the job
    /// is done, a tasks/orphan item says the output is kept. Finished tasks whose item was closed are forgotten.</summary>
    private void Orphans(IReadOnlyList<TaskItem> tasks)
    {
        var open = tasks.Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var (name, st) in state.Tasks.ToList())
        {
            if (open.Contains(name))
                continue;
            var input = config.InputPath(name);
            var running = st.Phase == "running" || st is { Phase: "needs-you", Why: "failed" };
            if (!running)
            {
                if (!dryRun)
                    state.Tasks.Remove(name);
                continue;
            }
            if (pending.Contains(Path.GetFullPath(input)) || File.Exists(input) && JobItem("failed", name, st) is null && st.Phase == "running")
                continue;   // its job hasn't finished
            var outputPath = config.OutputPath(name);
            var there = File.Exists(outputPath);
            if (dryRun)
            {
                Say($"would raise an orphan: {Shown(name)}");
                continue;
            }
            Raise("orphan", new JsonObject
            {
                ["title"] = $"A task's item has gone: {Shown(name)}", ["task"] = Shown(name),
                ["file"] = there ? config.OutputRelative(Shown(name)) : null,
                ["reason"] = there ? "its item was closed or edited away while it ran; the output is kept" : "its item was closed or edited away while it ran; there's no output",
                ["by"] = Cli.Prog,
            });
            log($"{Shown(name)}: its item has gone; orphan raised{(there ? " (the output is kept)" : "")}");
            state.Tasks.Remove(name);
            Counts.Orphans++;
            Save();
        }
    }

    // ---- writes -------------------------------------------------------------------------------------------------

    /// <summary>The pause, asked before each write. Unattended: a hold stops the rest of the pass's writes (logged once,
    /// nothing raised: nothing is lost, as the next pass picks it up). By hand: a soft pause goes, said once; a hard one
    /// throws HeldException (exit 2).</summary>
    private bool Allowed(string what)
    {
        if (dryRun || door is null)
            return true;
        if (Counts.Held)
            return false;
        var pass = door.Check(actor, what);
        if (pass.Go)
        {
            if (!saidPause && pass.Lines.Count > 0)
                pass.Say(output);
            saidPause = true;
            return true;
        }
        if (actor == Actor.Hand)
        {
            pass.Say(error);
            throw new HeldException(pass.ExitCode);
        }
        pass.Say(output);
        Counts.Held = true;
        return false;
    }

    /// <summary>Moves a task's item (found again by name: numbers change as items move), with a note. Null when it
    /// didn't move; exit 3 (saved, not committed) counts as moved, is logged and raised once, and is never re-run.</summary>
    private MoveResult? Move(string name, string section, string note)
    {
        var list = inbox.List();
        var item = list.Items.Select(TaskItem.From).FirstOrDefault(t => t?.Name == name);
        if (item is null)
        {
            log($"{Shown(name)}: not in {config.List} any more; not moved to {section}");
            return null;
        }
        var result = inbox.Move(item.Item.N, section, note);
        if (result.ExitCode == 3)
        {
            log($"md-inbox: {list.File} saved but not committed ({sensitivity.Redact(result.Output)}): not run again; commit it by hand");
            Counts.Uncommitted = true;
            if (!reviewItems.Concat(review?.Items(Source) ?? []).Any(i => (string?)i["type"] == "uncommitted"))
                Raise("uncommitted", new JsonObject
                {
                    ["title"] = $"{list.File}: a task's move is saved but not committed (md-inbox exit 3)", ["file"] = list.File,
                    ["fix"] = "commit the list's file by hand; don't run the move again", ["by"] = Cli.Prog,
                });
            return result;
        }
        if (result.ExitCode != 0)
        {
            log($"{Shown(name)}: md-inbox move to {section} exited {result.ExitCode}: {sensitivity.Redact(result.Output)}");
            error.WriteLine($"md-inbox couldn't move {Shown(name)} to {section}: {sensitivity.Redact(result.Output)}");
            return null;
        }
        return result;
    }

    private void Raise(string type, JsonObject fields)
    {
        if (dryRun || review is null)
            return;
        foreach (var key in fields.Where(f => f.Value is null).Select(f => f.Key).ToList())
            fields.Remove(key);
        try
        {
            review.Add(Source, type, fields);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or TimeoutException)
        {
            log($"review queue: couldn't add a {Source}/{type} item ({error.Message})");
        }
    }

    private void Remember(string name, TaskState st)
    {
        if (!dryRun)
            state.Tasks[name] = st;
    }

    private void Save()
    {
        if (!dryRun)
            state.Save(config.StateFile, now());
    }

    private void Say(string line)
    {
        output.WriteLine(line);
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // left for the watchdog's age check
        }
    }

    private static string OneLine(string text) => string.Join(" ", text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim())).Trim();

    internal static string Hash(string path) => Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));
}
