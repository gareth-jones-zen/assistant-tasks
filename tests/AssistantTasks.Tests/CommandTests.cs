using System.Text.Json.Nodes;
using WinBackground;

namespace AssistantTasks.Tests;

/// <summary>landed, status, the pause, the settings, autostart and the readers.</summary>
public class CommandTests
{
    private const string Compare = "2026-12-11-compare-the-two-quotes";

    private static string Output(string questions = "", string body = "The answer.") =>
        "---\nstatus: draft\nkind: compare\nsources: []\n" + (questions.Length > 0 ? "questions: " + questions + "\n" : "") + "---\n\n" + body + "\n";

    // ---- landed ---------------------------------------------------------------------------------------------------

    [Fact]
    public void Landed_checks_the_output_moves_the_item_and_prints_only_the_checks()
    {
        var rig = new Rig();
        rig.Inbox.Add("Queued", "Compare the two quotes", "kind: compare");
        rig.Run("run");
        File.WriteAllText(rig.Output(Compare), Output());   // the after-step runs before claude-headless deletes the input
        rig.Headless.Pending.Clear();
        var (code, output, error) = rig.Run("landed", "--output", rig.Output(Compare));
        Assert.True(code == 0, error);
        Assert.Equal("no SOURCES listed\nno credentials\n", output.Replace("\r\n", "\n"));
        Assert.Equal("Check it", rig.Inbox.Find("Compare the two quotes")!.Section);
        Assert.DoesNotContain(rig.Review(), i => (string?)i["type"] == "check");   // the job raises it, with what was printed
        Assert.Equal("check-it", rig.State.Tasks[Compare].Phase);

        // Idempotent: again, and the next pass, move nothing; the checks are printed again.
        var moves = rig.Inbox.Moves.Count;
        (code, output, _) = rig.Run("landed", "--output", "assistant/tasks/" + Compare + ".md");
        Assert.Equal(0, code);
        Assert.Contains("no credentials", output);
        File.Delete(rig.Input(Compare));
        rig.Run("run");
        Assert.Equal(moves, rig.Inbox.Moves.Count);
        Assert.Contains("already in Check it: nothing moved", rig.Log);
    }

    [Fact]
    public void Landed_with_questions_raises_the_question_item()
    {
        var rig = new Rig();
        rig.Inbox.Add("Running", "Compare the two quotes", "kind: compare");
        File.WriteAllText(rig.Output(Compare), Output("[\"Which year?\"]"));
        var (code, _, error) = rig.Run("landed", "--output", rig.Output(Compare));
        Assert.True(code == 0, error);
        Assert.Equal("Needs you", rig.Inbox.Find("Compare the two quotes")!.Section);
        Assert.Single(rig.Review(), i => (string?)i["type"] == "question");
    }

    [Fact]
    public void Landed_refuses_a_file_that_isnt_a_tasks_output_and_leaves_an_unknown_one_to_the_pass()
    {
        var rig = new Rig();
        var stray = Path.Combine(rig.Root, "research", "quotes", "x.md");
        File.WriteAllText(stray, "x");
        Assert.Equal(2, rig.Run("landed", "--output", stray).Code);
        Assert.Equal(2, rig.Run("landed").Code);
        File.WriteAllText(rig.Output("2026-12-01-gone"), Output());
        var (code, output, _) = rig.Run("landed", "--output", rig.Output("2026-12-01-gone"));
        Assert.Equal(0, code);
        Assert.Contains("no credentials", output);
        Assert.Contains("no open task in assistant has its name", rig.Log);
    }

    [Fact]
    public void Landed_while_paused_moves_nothing_and_still_exits_0()
    {
        var rig = new Rig();
        rig.Inbox.Add("Running", "Compare the two quotes", "kind: compare");
        File.WriteAllText(rig.Output(Compare), Output());
        rig.Pause(hard: false);
        var (code, output, error) = rig.Run("landed", "--output", rig.Output(Compare));
        Assert.Equal(0, code);
        Assert.Contains("no credentials", output);
        Assert.DoesNotContain("Paused", output);   // the pause line goes to the error output
        Assert.Contains("Paused", error);
        Assert.Equal("Running", rig.Inbox.Find("Compare the two quotes")!.Section);
    }

    // ---- the pause ------------------------------------------------------------------------------------------------

    [Fact]
    public void A_soft_pause_holds_the_scheduled_pass_and_the_pass_after_it_picks_up()
    {
        var rig = new Rig();
        rig.Inbox.Add("Queued", "Compare the two quotes", "kind: compare");
        rig.Pause(hard: false);
        var (code, output, _) = rig.Run("run");
        Assert.Equal(0, code);
        Assert.Contains("paused: held", output);
        Assert.Empty(rig.Headless.Queued);
        Assert.Empty(rig.Inbox.Moves);
        Assert.False(File.Exists(rig.Input(Compare)));
        Assert.DoesNotContain(rig.Review(), i => (string?)i["source"] == "pause");   // nothing lost, nothing raised
        PauseFile.Resume(rig.PauseFile, null, new DateTimeOffset(rig.Now));
        rig.Run("run");
        Assert.Single(rig.Headless.Queued);
    }

    [Fact]
    public void By_hand_a_soft_pause_goes_and_a_hard_one_refuses()
    {
        var rig = new Rig();
        rig.Inbox.Add("Queued", "Compare the two quotes", "kind: compare");
        rig.Pause(hard: false);
        var (code, output, error) = rig.RunAs(false, "start", Compare);
        Assert.True(code == 0, error);
        Assert.Contains("because you ran it by hand", output);
        Assert.Single(rig.Headless.Queued);

        rig.Inbox.Add("Queued", "Draft the note", "kind: draft", date: "2026-12-12");
        rig.Pause(hard: true);
        (code, _, error) = rig.RunAs(false, "start", "2026-12-12-draft-the-note");
        Assert.Equal(2, code);
        Assert.Contains("resume", error);
        Assert.Single(rig.Headless.Queued);
        Assert.Equal(2, rig.RunAs(false, "run").Code);
        rig.Inbox.Find("Compare the two quotes")!.Section = "Needs you";
        Assert.Equal(2, rig.RunAs(false, "answer", Compare, "Yes").Code);
        Assert.DoesNotContain(rig.Inbox.Find("Compare the two quotes")!.Subitems, s => s.Contains("Answer:"));
    }

    [Fact]
    public void Capabilities_and_version()
    {
        var rig = new Rig();
        Assert.Equal("pause\n", rig.Run("capabilities").Out.Replace("\r\n", "\n"));
        Assert.Matches(@"^\d+\.\d+\.\d+", rig.Run("--version").Out);
    }

    // ---- status ---------------------------------------------------------------------------------------------------

    [Fact]
    public void Status_gives_each_task_and_what_it_waits_on()
    {
        var rig = new Rig();
        rig.Usage(41);
        rig.Inbox.Add("Queued", "Compare the two quotes", "kind: compare · from: phone", wanted: "16 Dec 2026");
        rig.Inbox.Add("Queued", "Research heat pumps", "kind: research", date: "2026-12-12");
        rig.Inbox.Add("Check it", "Draft the note", "kind: draft", date: "2026-12-10");
        rig.Run("start", "2026-12-12-research-heat-pumps");
        var (code, json, _) = rig.Run("status", "--json");
        Assert.Equal(0, code);
        var status = (JsonObject)JsonNode.Parse(json)!;
        Assert.True((bool)status["on"]!);
        Assert.Equal("1 to check, 1 running, 1 queued", (string?)status["summary"]);
        Assert.Equal(1, (int)status["counts"]!["running"]!);
        Assert.Equal(0, (int)status["today"]!["started"]!);   // a start by hand isn't counted
        Assert.Equal(6, (int)status["today"]!["limit"]!);
        Assert.Equal(41, (double)status["week"]!["used"]!);
        Assert.False((bool)status["week"]!["holding"]!);
        Assert.Null(status["paused"]);
        var tasks = status["tasks"]!.AsArray().Select(t => (JsonObject)t!).ToList();
        var queued = tasks.Single(t => (string?)t["section"] == "Queued");
        Assert.Equal(Compare, (string?)queued["name"]);
        Assert.Equal("2026-12-16", (string?)queued["wanted_by"]);
        Assert.Equal("phone", (string?)queued["source"]);
        Assert.Equal("the next pass", (string?)queued["waits"]);
        var running = tasks.Single(t => (string?)t["section"] == "Running");
        Assert.Equal("task-research", (string?)running["job"]);
        Assert.Equal("hand", (string?)running["by"]);
        Assert.True((bool)running["web"]!);

        var text = rig.Run("status").Out;
        Assert.Contains("Tasks: 1 to check, 1 running, 1 queued", text);
        Assert.Contains("Today: 0 of 6 unattended starts; limit week 41% used (claude-usage", text);
        Assert.Contains("waits: the next pass", text);
    }

    [Fact]
    public void Status_says_when_its_switched_off_or_the_list_wont_read()
    {
        var rig = new Rig(on: false);
        rig.Inbox.Add("Queued", "Compare the two quotes");
        var status = (JsonObject)JsonNode.Parse(rig.Run("status", "--json").Out)!;
        Assert.False((bool)status["on"]!);
        Assert.Equal("switched off (on = false)", (string?)status["tasks"]![0]!["waits"]);
        Assert.Null(status["week"]);
    }

    // ---- settings -------------------------------------------------------------------------------------------------

    [Fact]
    public void The_settings_template_reads_and_is_off()
    {
        var rig = new Rig();
        var file = Config.CreateDefault(null, name => name == "APPDATA" ? Path.Combine(rig.Root, "appdata") : null);
        Assert.Equal(Path.Combine(rig.Root, "appdata", "assistant-tasks", "config.toml"), file);
        var config = Config.Load(file, name => name == "LOCALAPPDATA" ? Path.Combine(rig.Root, "local") : null);
        Assert.False(config.On);
        Assert.Equal("assistant", config.List);
        Assert.Equal(6, config.Limits.StartsPerDay);
        Assert.Equal(75, config.Limits.WeekPercent);
        Assert.Equal(2, config.Limits.QuestionRounds);
        Assert.Equal(15, config.Schedule.EveryMinutes);
        Assert.Null(config.Review);
        Assert.Equal("task-research", config.Kinds.Job("research", web: false));
        Assert.Equal("task-auto", config.Kinds.Job("", web: true));
        Assert.EndsWith(Path.Combine("claude-usage", "usage.json"), config.Limits.UsageFile);
    }

    [Theory]
    [InlineData("unknown_key = 1", "unknown setting 'unknown_key'")]
    [InlineData("[kinds]\nnames = [\"Research\", \"bad kind\"]", "kinds.names should be a list of kinds")]
    [InlineData("[schedule]\nevery_minutes = \"often\"", "every_minutes")]
    [InlineData("[kinds]\nweb = [\"banana\"]", "kinds.web names 'banana'")]
    [InlineData("tasks_folder = \"../outside\"", "tasks_folder should be a folder inside")]
    [InlineData("[sections]\nqueued = \"Running\"", "four different sections")]
    public void Bad_settings_are_named(string extra, string message)
    {
        var rig = new Rig { Extra = extra };
        var (code, _, error) = rig.Run("status");
        Assert.Equal(2, code);
        Assert.Contains(message, error);
    }

    [Fact]
    public void Settings_come_from_the_base()
    {
        var rig = new Rig();
        File.WriteAllText(Path.Combine(rig.ConfigDir, "base-config.toml"),
            $"pause_file = \"%EA_LOCAL%/pause.json\"\n[paths]\nEA_LOCAL = \"{rig.Root.Replace('\\', '/')}/ea\"\n[review]\nfile = \"%EA_LOCAL%/pending.json\"\n");
        File.WriteAllText(rig.ConfigFile, "base = \"base-config.toml\"\non = true\nwork_folder = \"%EA_LOCAL%/assistant-tasks\"\n[review]\n");
        var config = Config.Load(rig.ConfigFile, _ => null);
        Assert.Equal(Path.Combine(rig.Root, "ea", "pause.json"), config.PauseFile);
        Assert.Equal(Path.Combine(rig.Root, "ea", "pending.json"), config.Review!.File);
        Assert.Equal("tasks", config.Review.Source);
        Assert.Equal(Path.Combine(rig.Root, "ea", "assistant-tasks", "running"), config.RunningFolder);
        Assert.Equal(rig.Root, config.Folder);
    }

    // ---- autostart ------------------------------------------------------------------------------------------------

    private sealed class RecordingTask : ITask
    {
        public TaskSchedule? Schedule { get; private set; }
        public IReadOnlyList<string> Args { get; private set; } = [];
        public string Name => Cli.TaskName;
        public string Enable(string exe, IReadOnlyList<string> args, string? workingDir) => throw new NotSupportedException();
        public string Enable(string exe, IReadOnlyList<string> args, string? workingDir, TaskSchedule schedule)
        {
            Schedule = schedule;
            Args = args;
            return exe;
        }
        public bool Disable() => true;
        public bool Stop() => true;
        public IReadOnlyDictionary<string, string>? Status() => null;
    }

    [Fact]
    public void Autostart_runs_every_15_minutes_and_at_logon()
    {
        var rig = new Rig();
        var task = new RecordingTask();
        rig.Task = task;
        var (code, output, error) = rig.Run("autostart", "on");
        Assert.True(code == 0, error);
        Assert.Equal(TimeSpan.FromMinutes(15), task.Schedule!.Every);
        Assert.True(task.Schedule.AtLogon);
        Assert.Equal(TimeSpan.FromMinutes(5), task.Schedule.TimeLimit);
        Assert.Equal(["--config", rig.ConfigFile, "run"], task.Args);
        Assert.Contains("every 15 minutes, at logon", output);
    }

    // ---- reading the list and the queue ----------------------------------------------------------------------------

    [Fact]
    public void Md_inbox_json_is_read_and_closed_items_skipped()
    {
        const string json = """
            {"lists": [{"name": "assistant", "file": "inbox/assistant.md", "path": "C:\\x\\inbox\\assistant.md",
              "sections": ["Queued", "Running", "Needs you", "Check it"],
              "items": [
                {"n": 1, "ref": "1", "section": "Queued", "date": "2026-12-10", "tag": "Task, Mon 14 Dec 2026",
                 "title": "Compare the two quotes", "due": "2026-12-14", "who": null, "closed": false, "closedOn": null,
                 "text": "**2026-12-10:** **[Task, Mon 14 Dec 2026] Compare the two quotes.** kind: compare · from: phone",
                 "subitems": ["**11 Dec 2026: moved to Queued.** Answer: the 2027 prices"], "markdown": "- ...", "line": 5},
                {"n": 2, "ref": "c1", "section": "Recently closed", "date": "2026-12-01", "tag": "Task", "title": "Old",
                 "closed": true, "text": "x", "subitems": [], "markdown": "- x", "line": 9}
              ]}]}
            """;
        var list = MdInbox.Parse(json, "assistant");
        var item = Assert.Single(list.Items);
        var task = TaskItem.From(item)!;
        Assert.Equal("2026-12-10-compare-the-two-quotes", task.Name);
        Assert.Equal("compare", task.Kind);
        Assert.Equal("phone", task.Source);
        Assert.Equal(new DateOnly(2026, 12, 14), task.WantedBy);
        Assert.Equal(["the 2027 prices"], task.Answers);
        Assert.Equal("inbox/assistant.md", list.File);
    }

    [Fact]
    public void Md_inbox_is_run_with_the_lists_name_and_the_move_with_its_note()
    {
        var rig = new Rig();
        rig.WriteSettings();
        var config = Config.Load(rig.ConfigFile, _ => null);
        var calls = new List<IReadOnlyList<string>>();
        var inbox = new MdInbox(config, (program, args, folder) =>
        {
            calls.Add(args);
            Assert.Equal("C:\\nowhere\\md-inbox.exe", program);
            Assert.Equal(rig.ConfigDir, folder);
            return new Completed(args[0] == "move" ? 3 : 0, "{\"lists\": [{\"name\": \"assistant\", \"items\": []}]}", "");
        });
        Assert.Empty(inbox.List().Items);
        Assert.True(inbox.Move(4, "Running", "queued 10:42").Saved);
        Assert.Equal(["list", "assistant", "--json"], calls[0]);
        Assert.Equal(["move", "assistant", "4", "--section", "Running", "--note", "queued 10:42"], calls[1]);

        var heads = new List<IReadOnlyList<string>>();
        var headless = new ClaudeHeadlessProgram(config, (_, args, _) =>
        {
            heads.Add(args);
            return new Completed(0, "", "");
        }, new ClaudeHeadless.JobQueue(TestTemp.NewFolder("queue")));
        headless.Queue("task-continue", "C:\\x\\a.json", now: true, force: true);
        Assert.Equal(["--config", Path.Combine(rig.ConfigDir, "claude-headless.toml"), "queue", "task-continue", "--input", "C:\\x\\a.json", "--now", "--force"], heads[0]);
        Assert.Empty(headless.PendingInputs());
    }

    [Fact]
    public void The_queues_inputs_are_read_from_its_jobs_arguments()
    {
        var inputs = ClaudeHeadlessProgram.Inputs([
            ["C:\\p\\claude-headless-background.exe", "--config", "C:\\c.toml", "job", "task-research", "--input", "C:\\w\\running\\a.json"],
            ["x.exe", "run-queue"],
        ]);
        Assert.Equal(["C:\\w\\running\\a.json"], inputs);
    }

    [Theory]
    [InlineData("Task, Mon 14 Dec 2026", "2026-12-14")]
    [InlineData("Task, 14 December 2026", "2026-12-14")]
    [InlineData("Task, 2026-12-14", "2026-12-14")]
    [InlineData("Task, Tue 14 Dec 2026", "2026-12-14")]   // a day name that's wrong: the date wins
    [InlineData("Task", null)]
    [InlineData("Task, soon", null)]
    public void Wanted_by_is_the_tags_date(string tag, string? date) =>
        Assert.Equal(date is null ? null : DateOnly.Parse(date), TaskItem.WantedByOf(tag));

    [Theory]
    [InlineData("Compare the two Example-Ltd quotes", "compare-the-two-example-ltd-quotes")]
    [InlineData("Ask Sam's view: yes/no?", "ask-sams-view-yes-no")]
    [InlineData("A very long headline that goes on and on and on past fifty characters", "a-very-long-headline-that-goes-on-and-on-and-on-pa")]
    public void Slugs_are_claude_headless_slugs(string text, string slug) => Assert.Equal(slug, TaskItem.Slug(text));
}
