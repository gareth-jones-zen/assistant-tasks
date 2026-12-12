using System.Text.Json.Nodes;

namespace AssistantTasks.Tests;

/// <summary>A pass: Queued tasks started, finished ones checked and moved on, the limits, and what's raised.</summary>
public class PassTests
{
    private const string Compare = "2026-12-11-compare-the-two-quotes";

    private static string Output(string body = "The answer.", string sources = "[]", string questions = "", string extra = "", string kind = "compare") =>
        "---\nstatus: draft\ntask: x\nkind: " + kind + "\nsources: " + sources + "\n" + (questions.Length > 0 ? "questions: " + questions + "\n" : "") + extra
        + "---\n\n[DRAFT]\n\n" + body + "\n";

    [Fact]
    public void A_queued_task_is_started_and_moved_to_running()
    {
        var rig = new Rig();
        rig.Inbox.Add("Queued", "Compare the two quotes", "kind: compare · from: phone", wanted: "Wed 16 Dec 2026");
        var (code, output, error) = rig.Run("run");
        Assert.True(code == 0, error);

        var (job, input, now, force, fields) = Assert.Single(rig.Headless.Queued);
        Assert.Equal("task-compare", job);
        Assert.False(now);
        Assert.False(force);
        Assert.Equal(Path.GetFullPath(rig.Input(Compare)), Path.GetFullPath(input));   // its name is {input.name}
        Assert.Null(fields["name"]);
        Assert.Equal("compare", (string?)fields["kind"]);
        Assert.Equal("2026-12-16", (string?)fields["wanted_by"]);
        Assert.Equal("phone", (string?)fields["from"]);
        Assert.True((bool)fields["web"]!);
        Assert.Equal("", (string?)fields["data_sensitivity"]);
        Assert.Equal("assistant/tasks/" + Compare + ".md", (string?)fields["output"]);
        Assert.StartsWith("- **2026-12-11:** **[Task, Wed 16 Dec 2026] Compare the two quotes.**", (string?)fields["task"]);
        Assert.Equal(1, (int)fields["round"]!);
        Assert.Equal("auto", (string?)fields["by"]);

        var move = Assert.Single(rig.Inbox.Moves);
        Assert.Equal("Running", move.Section);
        Assert.Equal("queued 10:42 as task-compare.", move.Note);
        Assert.Contains("1 started", output);
        var st = rig.State.Tasks[Compare];
        Assert.Equal("running", st.Phase);
        Assert.False(st.MovePending);
        Assert.Equal(1, rig.State.AutoStartsOn(new DateOnly(2026, 12, 14)));

        // The next pass leaves it: still on the queue.
        rig.Run("run");
        Assert.Single(rig.Headless.Queued);
        Assert.Single(rig.Inbox.Moves);
    }

    [Fact]
    public void Switched_off_by_default_a_pass_does_nothing()
    {
        var rig = new Rig(on: false);
        rig.Inbox.Add("Queued", "Compare the two quotes");
        var (code, output, _) = rig.Run("run");
        Assert.Equal(0, code);
        Assert.Contains("Switched off", output);
        Assert.Empty(rig.Headless.Queued);
        Assert.Equal(2, rig.Run("start", Compare).Code);
    }

    [Fact]
    public void A_task_naming_a_direct_report_goes_without_the_web()
    {
        var rig = new Rig();
        rig.Inbox.Add("Queued", "Research ramp-up plans for Alex", "kind: research");   // team/alex-morgan, first name
        rig.Inbox.Add("Queued", "Research ramp-up plans for new joiners", "kind: research", date: "2026-12-12");
        rig.Inbox.Add("Queued", "Draft a note to Sam Rivers", "kind: draft", date: "2026-12-13");   // direct_reports; a draft never has the web
        Assert.Equal(0, rig.Run("run").Code);
        var jobs = rig.Headless.Queued.ToDictionary(q => Path.GetFileNameWithoutExtension(q.Input));
        var alex = jobs["2026-12-11-research-ramp-up-plans-for-alex"];
        Assert.Equal("task-research", alex.Job);   // one job per kind: it reads web
        Assert.False((bool)alex.Fields["web"]!);
        Assert.Equal("it names a direct report", (string?)alex.Fields["web_off"]);
        Assert.Equal("personnel", (string?)alex.Fields["data_sensitivity"]);
        Assert.Contains(rig.Inbox.Moves, m => m.Note == "queued 10:42 as task-research, no web: it names a direct report.");
        Assert.Equal("task-research", jobs["2026-12-12-research-ramp-up-plans-for-new-joiners"].Job);
        var draft = jobs["2026-12-13-draft-a-note-to-sam-rivers"];
        Assert.Equal("task-draft", draft.Job);
        Assert.False((bool)draft.Fields["web"]!);
        Assert.Equal("", (string?)draft.Fields["web_off"]);
    }

    [Fact]
    public void A_task_naming_a_personnel_file_or_a_marked_file_goes_without_the_web()
    {
        var rig = new Rig();
        Directory.CreateDirectory(Path.Combine(rig.Root, "projects"));
        File.WriteAllText(Path.Combine(rig.Root, "projects", "example.md"), "---\ndata-sensitivity: confidential\n---\nBody\n");
        rig.Inbox.Add("Queued", "Summarise the folder notes", "kind: research. Read me/goals.md first");
        rig.Inbox.Add("Queued", "Compare against the project page", "kind: compare. projects/example.md", date: "2026-12-12");
        rig.Run("run");
        Assert.All(rig.Headless.Queued, q => Assert.False((bool)q.Fields["web"]!));
        Assert.Contains(rig.Headless.Queued, q => (string?)q.Fields["web_off"] == "it names a personnel file");
        Assert.Contains(rig.Headless.Queued, q => (string?)q.Fields["web_off"] == "it names a file marked data-sensitivity");
    }

    [Fact]
    public void A_need_to_know_term_turns_the_web_off_and_is_never_printed()
    {
        var rig = new Rig();
        rig.Guard();
        rig.Inbox.Add("Queued", $"Research the {Rig.Term} rollout", "kind: research");
        var (code, output, error) = rig.Run("run");
        Assert.True(code == 0, error);
        var q = Assert.Single(rig.Headless.Queued);
        Assert.False((bool)q.Fields["web"]!);
        Assert.Equal($"it names a need-to-know term ({Rig.Alias})", (string?)q.Fields["web_off"]);
        Assert.Equal("need-to-know", (string?)q.Fields["data_sensitivity"]);
        // The input is the work itself and keeps the words; nothing printed, logged or raised does.
        Assert.Contains(Rig.Term, (string?)q.Fields["task"]);
        var name = "2026-12-11-research-the-bluebell-rollout";
        rig.Finish(name, Output($"About {Rig.Term}.", questions: $"[\"Which {Rig.Term} phase?\"]"));
        (code, output, error) = rig.Run("run");
        Assert.True(code == 0, error);
        var status = rig.Run("status", "--json").Out + rig.Run("status").Out;
        foreach (var text in new[] { output, error, rig.Log, File.ReadAllText(rig.ReviewFile), status })
            Assert.DoesNotContain("bluebell", text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains($"[{Rig.Alias}]", rig.Log);
        // A term in the output marks it need-to-know.
        Assert.Contains("data-sensitivity: need-to-know", File.ReadAllText(rig.Output(name)));
    }

    [Fact]
    public void Guard_settings_that_dont_read_turn_the_web_off_for_every_task()
    {
        var rig = new Rig();
        rig.Guard(broken: true);
        rig.Inbox.Add("Queued", "Research heat pumps", "kind: research");
        Assert.Equal(0, rig.Run("run").Code);
        var q = Assert.Single(rig.Headless.Queued);
        Assert.False((bool)q.Fields["web"]!);
        Assert.Contains("don't read", (string?)q.Fields["web_off"]);
        Assert.Contains("outbound guard: its settings don't read", rig.Log);
    }

    [Fact]
    public void No_kind_queues_the_unspecified_job_and_an_unknown_kind_needs_you()
    {
        var rig = new Rig();
        rig.Inbox.Add("Queued", "Look into the printer", "from: phone");
        rig.Inbox.Add("Queued", "Make a banana", "kind: banana", date: "2026-12-12");
        Assert.Equal(0, rig.Run("run").Code);
        Assert.Equal("task-auto", Assert.Single(rig.Headless.Queued).Job);
        Assert.Equal("Needs you", rig.Inbox.Find("Make a banana")!.Section);
        var skipped = Assert.Single(rig.Review(), i => (string?)i["type"] == "skipped");
        Assert.Equal("2026-12-12-make-a-banana", (string?)skipped["task"]);
        // Raised once: the next pass leaves it (it's in Needs you now).
        rig.Run("run");
        Assert.Single(rig.Review(), i => (string?)i["type"] == "skipped");
    }

    [Fact]
    public void Six_unattended_starts_a_day_then_the_rest_wait_but_start_goes_past()
    {
        var rig = new Rig();
        for (var i = 1; i <= 8; i++)
            rig.Inbox.Add("Queued", $"Task number {i}", "kind: draft", date: $"2026-12-0{i}");
        var (code, output, _) = rig.Run("run");
        Assert.Equal(0, code);
        Assert.Equal(6, rig.Headless.Queued.Count);
        Assert.Contains("2 waiting (limits)", output);
        Assert.Contains("daily limit: 6 unattended start(s) today", rig.Log);
        rig.Run("run");
        Assert.Equal(6, rig.Headless.Queued.Count);
        Assert.Single(rig.Log.Split('\n'), l => l.Contains("daily limit:"));   // logged once a day

        // By hand, past the limit, and not counted.
        (code, output, var error) = rig.Run("start", "2026-12-07-task-number-7");
        Assert.True(code == 0, error);
        Assert.Equal(7, rig.Headless.Queued.Count);
        Assert.True(rig.Headless.Queued[^1].Now);
        Assert.Equal("hand", (string?)rig.Headless.Queued[^1].Fields["by"]);
        Assert.Equal(6, rig.State.AutoStartsOn(new DateOnly(2026, 12, 14)));

        // Tomorrow the last one starts.
        rig.Now = rig.Now.AddDays(1);
        rig.Run("run");
        Assert.Equal(8, rig.Headless.Queued.Count);
    }

    [Fact]
    public void Past_the_weekly_headroom_only_a_task_wanted_within_a_working_day_starts()
    {
        var rig = new Rig();
        rig.Usage(80);
        rig.Inbox.Add("Queued", "Not urgent", "kind: draft", wanted: "Fri 18 Dec 2026");
        rig.Inbox.Add("Queued", "Wanted tomorrow", "kind: draft", wanted: "15 Dec 2026");
        rig.Inbox.Add("Queued", "No date at all", "kind: draft");
        var (_, output, _) = rig.Run("run");
        Assert.Equal("Wanted tomorrow", ((string?)Assert.Single(rig.Headless.Queued).Fields["headline"]));
        Assert.Contains("2 waiting", output);
        Assert.Contains("weekly headroom: 80% of the limit week used", rig.Log);

        // A reading from a week that's over isn't used.
        rig.Usage(80, read: rig.Now.AddDays(-8), next: rig.Now.AddDays(-1));
        rig.Run("run");
        Assert.Equal(3, rig.Headless.Queued.Count);
    }

    [Fact]
    public void No_usage_reading_skips_the_weekly_guard()
    {
        var rig = new Rig();
        rig.Inbox.Add("Queued", "Not urgent", "kind: draft", wanted: "Fri 18 Dec 2026");
        rig.Run("run");
        Assert.Single(rig.Headless.Queued);
    }

    [Theory]
    [InlineData("2026-12-14", "2026-12-15", true)]    // Monday: Tuesday is within a working day
    [InlineData("2026-12-14", "2026-12-16", false)]
    [InlineData("2026-12-18", "2026-12-21", true)]    // Friday: Monday is
    [InlineData("2026-12-19", "2026-12-21", true)]    // Saturday: Monday is
    [InlineData("2026-12-14", "2026-12-01", true)]    // overdue
    public void Within_a_working_day(string today, string wanted, bool within) =>
        Assert.Equal(within, Usage.WithinAWorkingDay(DateOnly.Parse(wanted), DateOnly.Parse(today)));

    [Fact]
    public void A_finished_task_is_checked_and_moved_to_check_it()
    {
        var rig = new Rig();
        File.WriteAllText(Path.Combine(rig.Root, "research", "quotes", "report.md"), "# Quotes\n\nExample Ltd said the price holds until the end of March, firmly.\n");
        rig.Inbox.Add("Queued", "Compare the two quotes", "kind: compare");
        rig.Run("run");
        rig.AddReview("check", new JsonObject { ["title"] = "Check it", ["task"] = Compare, ["file"] = "assistant/tasks/" + Compare + ".md" });
        rig.Finish(Compare, Output(
            "Example Ltd: \"the price holds until the end of March\" (research/quotes/report.md).",
            sources: "[\"research/quotes/report.md: the quote\", \"https://example.com/prices\"]"));
        var (code, output, error) = rig.Run("run");
        Assert.True(code == 0, error);
        Assert.Equal("Check it", rig.Inbox.Find("Compare the two quotes")!.Section);
        var note = rig.Inbox.Moves[^1].Note;
        Assert.StartsWith($"Ready to check: assistant/tasks/{Compare}.md. Checks: 2 source(s): 1 folder file(s) found, 1 URL(s); 1 quote(s) found word for word; no credentials.", note);
        // The job's own check item is given the checks, not a second item.
        var check = Assert.Single(rig.Review(), i => (string?)i["type"] == "check");
        Assert.Equal(0, (int)check["problems"]!);
        Assert.Contains("1 quote(s) found word for word", check["checks"]!.ToJsonString());
        Assert.Equal("check-it", rig.State.Tasks[Compare].Phase);
        Assert.Contains("1 to check", output);
        rig.Run("run");
        Assert.Equal(2, rig.Inbox.Moves.Count);
    }

    [Fact]
    public void Problems_found_are_on_the_note_and_the_item()
    {
        var rig = new Rig();
        File.WriteAllText(Path.Combine(rig.Root, "research", "quotes", "report.md"), "Example Ltd said the price holds until March.\n");
        rig.Inbox.Add("Running", "Research heat pumps", "kind: research");
        rig.Finish("2026-12-11-research-heat-pumps", Output(
            "They said \"the price will certainly fall next year\" (research/quotes/report.md). Alex Morgan agreed.",
            sources: "[\"research/quotes/report.md\", \"research/gone.md\", \"a conversation\"]", kind: "research"));
        var (code, _, error) = rig.Run("run");
        Assert.True(code == 0, error);
        var note = rig.Inbox.Moves[^1].Note;
        Assert.Contains("not in the folder: research/gone.md", note);
        Assert.Contains("1 source(s) with neither a folder file nor a URL", note);
        Assert.Contains("1 of 1 quote(s) not found word for word: research/quotes/report.md: \"the price will certainly fall next year\"", note);
        Assert.Contains("data-sensitivity set: personnel", note);
        Assert.Contains("data-sensitivity: personnel", File.ReadAllText(rig.Output("2026-12-11-research-heat-pumps")));
        var check = Assert.Single(rig.Review(), i => (string?)i["type"] == "check");
        Assert.Equal(3, (int)check["problems"]!);
        Assert.Equal("Check it: Research heat pumps", (string?)check["title"]);
    }

    [Fact]
    public void A_credential_in_the_output_needs_you()
    {
        var rig = new Rig();
        rig.Inbox.Add("Running", "Draft the setup note", "kind: draft");
        var token = "gh" + "p_" + new string('a', 20) + new string('B', 16);
        rig.Finish("2026-12-11-draft-the-setup-note", Output($"Use the token {token} to sign in."));
        rig.Run("run");
        Assert.Equal("Needs you", rig.Inbox.Find("Draft the setup note")!.Section);
        var note = rig.Inbox.Moves[^1].Note;
        Assert.Contains("A credential pattern", note);
        Assert.Contains("a GitHub token", note);
        Assert.DoesNotContain(token, note + rig.Log + File.ReadAllText(rig.ReviewFile));
        Assert.Equal("credentials", rig.State.Tasks["2026-12-11-draft-the-setup-note"].Why);
    }

    [Fact]
    public void Questions_need_you_and_the_answer_queues_the_continue_job()
    {
        var rig = new Rig();
        rig.Inbox.Add("Queued", "Compare the two quotes", "kind: compare");
        rig.Run("run");
        rig.AddReview("check", new JsonObject { ["title"] = "Check it", ["task"] = Compare });
        rig.Finish(Compare, Output("Partly done.", questions: "[\"Which year?\", \"Include VAT?\"]"));
        rig.Run("run");
        Assert.Equal("Needs you", rig.Inbox.Find("Compare the two quotes")!.Section);
        Assert.Equal($"2 question(s), round 1 of 2, at the top of assistant/tasks/{Compare}.md: answer with `assistant-tasks answer {Compare} \"...\"`.",
            rig.Inbox.Moves[^1].Note);
        var question = Assert.Single(rig.Review(), i => (string?)i["type"] == "question");
        Assert.Equal("[\"Which year?\",\"Include VAT?\"]", question["questions"]!.ToJsonString());
        Assert.DoesNotContain(rig.Review(), i => (string?)i["type"] == "check");   // the job's check item gives way

        var (code, output, error) = rig.Run("answer", "2026-12-11-compare", "2027, and without VAT");
        Assert.True(code == 0, error);
        Assert.Contains("Answered", output);
        var entry = rig.Inbox.Find("Compare the two quotes")!;
        Assert.Contains("**14 Dec 2026: moved to Queued.** Answer: 2027, and without VAT", entry.Subitems);
        Assert.Equal("Running", entry.Section);
        var (job, input, now, force, fields) = rig.Headless.Queued[^1];
        Assert.Equal("task-continue", job);
        Assert.True(now);
        Assert.True(force);                          // claude-headless 0.14.0: it replaces the output
        Assert.Equal(Path.GetFullPath(rig.Input(Compare)), Path.GetFullPath(input));
        Assert.True((bool)fields["continue"]!);
        Assert.Equal(2, (int)fields["round"]!);
        Assert.Equal("[\"2027, and without VAT\"]", fields["answers"]!.ToJsonString());
        Assert.Equal("assistant/tasks/" + Compare + ".md", (string?)fields["previous"]);
        Assert.Equal("hand", (string?)fields["by"]);

        // The old output is still there while the continue job runs: not taken for a new one.
        File.Delete(rig.Input(Compare));
        rig.Headless.Pending.Clear();
        rig.Run("run");
        Assert.Equal("Needs you", entry.Section);
        Assert.Contains("the continue job ended without writing a new output", rig.Inbox.Moves[^1].Note, StringComparison.OrdinalIgnoreCase);

        // Started again by hand (a continue: it has an answer); questions a second time are round 2; a third set makes
        // it a session task.
        Assert.Equal(0, rig.Run("start", Compare).Code);
        Assert.Equal("task-continue", rig.Headless.Queued[^1].Job);
        rig.Finish(Compare, Output("More done.", questions: "[\"One more?\"]"));
        rig.Run("run");
        Assert.Contains("round 2 of 2", rig.Inbox.Moves[^1].Note);
        rig.Run("answer", Compare, "No");
        rig.Finish(Compare, Output("Still more.", questions: "[\"And another?\"]"));
        rig.Run("run");
        Assert.Contains("one for a session now", rig.Inbox.Moves[^1].Note);
        Assert.Contains(rig.Review(), i => (string?)i["type"] == "question" && (bool?)i["session"] == true);
        Assert.Equal("session", rig.State.Tasks[Compare].Why);
    }

    [Fact]
    public void A_running_task_cant_be_answered()
    {
        var rig = new Rig();
        rig.Inbox.Add("Running", "Compare the two quotes");
        var (code, _, error) = rig.Run("answer", Compare, "x");
        Assert.Equal(2, code);
        Assert.Contains("still running", error);
        Assert.Equal(2, rig.Run("answer", "no-such-task", "x").Code);
    }

    [Fact]
    public void A_failed_job_needs_you_with_its_reason_and_the_rerun()
    {
        var rig = new Rig();
        rig.Inbox.Add("Queued", "Compare the two quotes", "kind: compare");
        rig.Run("run");
        rig.Headless.Pending.Clear();   // claude-headless kept the input and raised its failed item
        rig.AddReview("failed", new JsonObject { ["title"] = "Task failed", ["task"] = Compare, ["error"] = "a reply of the wrong shape" });
        rig.Run("run");
        Assert.Equal("Needs you", rig.Inbox.Find("Compare the two quotes")!.Section);
        Assert.Equal($"The job failed: a reply of the wrong shape. Rerun: `assistant-tasks start {Compare}`.", rig.Inbox.Moves[^1].Note);
        var failed = Assert.Single(rig.Review(), i => (string?)i["type"] == "failed");
        Assert.Equal($"assistant-tasks start {Compare}", (string?)failed["rerun"]);
        rig.Run("run");
        Assert.Equal(2, rig.Inbox.Moves.Count);   // not moved again

        // The rerun: started by hand from Needs you, and its output lands.
        var (code, _, error) = rig.Run("start", Compare);
        Assert.True(code == 0, error);
        Assert.Equal("Running", rig.Inbox.Find("Compare the two quotes")!.Section);
        rig.Finish(Compare, Output());
        rig.Run("run");
        Assert.Equal("Check it", rig.Inbox.Find("Compare the two quotes")!.Section);
    }

    [Fact]
    public void A_skipped_job_needs_you()
    {
        var rig = new Rig();
        rig.Inbox.Add("Queued", "Compare the two quotes", "kind: compare");
        rig.Run("run");
        File.Delete(rig.Input(Compare));
        rig.Headless.Pending.Clear();
        rig.AddReview("skipped", new JsonObject { ["title"] = "Skipped", ["task"] = Compare, ["reason"] = "too big: split it in two" });
        rig.Run("run");
        Assert.Equal("Needs you", rig.Inbox.Find("Compare the two quotes")!.Section);
        Assert.StartsWith("Skipped by the job: too big: split it in two.", rig.Inbox.Moves[^1].Note);
        Assert.Equal("skipped", rig.State.Tasks[Compare].Why);
    }

    [Fact]
    public void A_job_that_ends_with_nothing_is_raised_as_failed()
    {
        var rig = new Rig();
        rig.Inbox.Add("Queued", "Compare the two quotes", "kind: compare");
        rig.Run("run");
        File.Delete(rig.Input(Compare));
        rig.Headless.Pending.Clear();
        rig.Run("run");
        Assert.Equal("Needs you", rig.Inbox.Find("Compare the two quotes")!.Section);
        var failed = Assert.Single(rig.Review(), i => (string?)i["type"] == "failed");
        Assert.Equal("assistant-tasks", (string?)failed["by"]);
        Assert.Contains("no output", (string?)failed["reason"]);
    }

    [Fact]
    public void A_task_still_being_run_is_left_alone()
    {
        var rig = new Rig();
        rig.Inbox.Add("Queued", "Compare the two quotes", "kind: compare");
        rig.Run("run");
        rig.Headless.Pending.Clear();   // the runner took it off the queue: the input is still there, no item
        rig.Run("run");
        Assert.Equal("Running", rig.Inbox.Find("Compare the two quotes")!.Section);
        Assert.Single(rig.Inbox.Moves);
    }

    [Fact]
    public void An_item_closed_while_its_job_ran_is_an_orphan()
    {
        var rig = new Rig();
        rig.Inbox.Add("Queued", "Compare the two quotes", "kind: compare");
        rig.Run("run");
        rig.Inbox.Entries.Clear();                  // closed (or its headline edited)
        rig.Run("run");
        Assert.DoesNotContain(rig.Review(), i => (string?)i["type"] == "orphan");   // its job hasn't finished
        rig.Finish(Compare, Output());
        rig.Run("run");
        var orphan = Assert.Single(rig.Review(), i => (string?)i["type"] == "orphan");
        Assert.Equal($"assistant/tasks/{Compare}.md", (string?)orphan["file"]);
        Assert.False(rig.State.Tasks.ContainsKey(Compare));
        Assert.True(File.Exists(rig.Output(Compare)));
    }

    [Fact]
    public void A_checked_task_whose_item_is_closed_is_forgotten_quietly()
    {
        var rig = new Rig();
        rig.Inbox.Add("Queued", "Compare the two quotes", "kind: compare");
        rig.Run("run");
        rig.Finish(Compare, Output());
        rig.Run("run");
        rig.Inbox.Entries.Clear();
        rig.Run("run");
        Assert.DoesNotContain(rig.Review(), i => (string?)i["type"] == "orphan");
        Assert.Empty(rig.State.Tasks);
    }

    [Fact]
    public void Md_inbox_exit_3_is_logged_and_raised_once_and_never_run_again()
    {
        var rig = new Rig();
        rig.Inbox.Add("Queued", "Compare the two quotes", "kind: compare");
        rig.Inbox.Add("Queued", "Draft the note", "kind: draft", date: "2026-12-12");
        rig.Inbox.MoveExits.Enqueue(3);
        rig.Inbox.MoveExits.Enqueue(3);
        var (code, output, _) = rig.Run("run");
        Assert.Equal(0, code);
        Assert.Contains("didn't commit it (raised)", output);
        Assert.Equal(2, rig.Inbox.Moves.Count);
        Assert.Single(rig.Review(), i => (string?)i["type"] == "uncommitted");
        Assert.Contains("saved but not committed", rig.Log);
        rig.Run("run");
        Assert.Equal(2, rig.Inbox.Moves.Count);          // not moved again
        Assert.Equal(2, rig.Headless.Queued.Count);      // nor queued again
        Assert.All(rig.State.Tasks.Values, t => Assert.False(t.MovePending));
    }

    [Fact]
    public void A_move_that_fails_is_tried_again_without_queueing_twice()
    {
        var rig = new Rig();
        rig.Inbox.Add("Queued", "Compare the two quotes", "kind: compare");
        rig.Inbox.MoveExits.Enqueue(1);
        rig.Run("run");
        Assert.Single(rig.Headless.Queued);
        Assert.Equal("Queued", rig.Inbox.Find("Compare the two quotes")!.Section);
        Assert.True(rig.State.Tasks[Compare].MovePending);
        Assert.Contains("md-inbox move to Running exited 1", rig.Log);
        rig.Run("run");
        Assert.Single(rig.Headless.Queued);
        Assert.Equal("Running", rig.Inbox.Find("Compare the two quotes")!.Section);
        Assert.Equal("queued 10:42 as task-compare (moved now).", rig.Inbox.Moves[^1].Note);
    }

    [Fact]
    public void A_job_that_cant_be_queued_stays_queued_and_is_raised()
    {
        var rig = new Rig();
        rig.Headless.Exit = 2;
        rig.Inbox.Add("Queued", "Compare the two quotes", "kind: compare");
        var (code, _, error) = rig.Run("run");
        Assert.Equal(0, code);
        Assert.Contains("Couldn't queue task-compare", error);
        Assert.Equal("Queued", rig.Inbox.Find("Compare the two quotes")!.Section);
        Assert.False(File.Exists(rig.Input(Compare)));
        var failed = Assert.Single(rig.Review(), i => (string?)i["type"] == "failed");
        Assert.Contains("claude-headless queue exited 2", (string?)failed["reason"]);
        Assert.Empty(rig.State.Tasks);
        Assert.Empty(rig.State.Starts);
    }

    [Fact]
    public void A_dry_run_changes_nothing()
    {
        var rig = new Rig();
        rig.Inbox.Add("Queued", "Compare the two quotes", "kind: compare");
        rig.Inbox.Add("Running", "Draft the note", "kind: draft", date: "2026-12-12");
        File.WriteAllText(rig.Output("2026-12-12-draft-the-note"), Output());
        var (code, output, _) = rig.Run("run", "--dry-run");
        Assert.Equal(0, code);
        Assert.Contains("would start 2026-12-11-compare-the-two-quotes: queued 10:42 as task-compare.", output);
        Assert.Contains("would move 2026-12-12-draft-the-note to Check it", output);
        Assert.Empty(rig.Headless.Queued);
        Assert.Empty(rig.Inbox.Moves);
        Assert.False(File.Exists(rig.LogFile));
        Assert.Empty(rig.Review());
    }

    [Fact]
    public void Two_items_with_one_name_leave_the_second_alone()
    {
        var rig = new Rig();
        rig.Inbox.Add("Queued", "Compare the two quotes", "kind: compare");
        rig.Inbox.Add("Queued", "Compare the two quotes!", "kind: draft");
        rig.Run("run");
        Assert.Single(rig.Headless.Queued);
        Assert.Contains("two items are named", rig.Log);
    }

    [Fact]
    public void A_run_that_fails_is_notified_on_the_third_failure()
    {
        var rig = new Rig();
        rig.Inbox.Add("Queued", "x");
        var failing = new FailingInbox();
        for (var i = 0; i < 3; i++)
        {
            var output = new StringWriter();
            var host = new CliHost
            {
                Out = output, Err = output, Now = () => rig.Now, Background = true, Inbox = _ => failing, Headless = _ => rig.Headless,
                Notify = (title, _) => rig.Notes.Add(title), Lock = false, Settle = new WinBackground.SettleOptions { Window = TimeSpan.Zero },
            };
            if (!File.Exists(rig.ConfigFile))
                rig.WriteSettings();
            Assert.Equal(1, Cli.Run(["--config", rig.ConfigFile, "run"], host));
        }
        Assert.Equal(["assistant-tasks couldn't run"], rig.Notes);
        Assert.Contains("run failed: InboxException: md-inbox list assistant exited 2", rig.Log);
        Assert.Equal(0, rig.Run("run").Code);
        Assert.Equal(0, rig.State.Failures);
    }

    private sealed class FailingInbox : IInbox
    {
        public InboxList List() => throw new InboxException("md-inbox list assistant exited 2: no list called assistant");
        public MoveResult Move(int n, string section, string note) => throw new NotSupportedException();
    }
}
