using System.Diagnostics;

namespace AssistantTasks.Tests;

/// <summary>The mechanical checks, one at a time.</summary>
public class CheckTests
{
    private readonly string folder = TestTemp.NewFolder("checks");

    private Sensitivity Plain() => new(["Alex Morgan"], true, null, null, true, null);

    public CheckTests()
    {
        Directory.CreateDirectory(Path.Combine(folder, "notes"));
        File.WriteAllText(Path.Combine(folder, "notes", "meeting.md"),
            "# Meeting\n\nSam Rivers: we’ll keep the Example Ltd contract until the end of March, and then review it.\n");
    }

    [Fact]
    public void Folder_paths_are_found_and_words_with_a_slash_arent_paths()
    {
        var paths = Checks.PathsIn("See notes/meeting.md:3, notes/ and/or notes/missing.md, ../outside.md and `CLAUDE.md`.", folder);
        Assert.Contains(paths, p => p is ("notes/meeting.md", true, true));
        Assert.Contains(paths, p => p is ("notes/", true, true));
        Assert.Contains(paths, p => p is ("notes/missing.md", false, true));
        Assert.Contains(paths, p => p is ("../outside.md", false, false));
        Assert.Contains(paths, p => p is ("CLAUDE.md", false, true));
        Assert.DoesNotContain(paths, p => p.Path == "and/or");
    }

    [Fact]
    public void Quotes_are_looked_for_in_the_file_they_name()
    {
        var output = TaskOutput.Read("""
            ---
            sources: []
            ---
            Sam said "we'll keep the Example Ltd contract until the end of March" (notes/meeting.md).
            Sam said "we will cancel the Example Ltd contract at once" (notes/meeting.md).
            A web quote "this is not checked at all, nothing names a file" stays unchecked.

            > keep the Example Ltd contract … and then review it
            — notes/meeting.md
            """);
        var (count, notFound) = Checks.QuoteCheck(output, folder, Plain());
        Assert.Equal(3, count);
        Assert.Equal(["notes/meeting.md: \"we will cancel the Example Ltd contract at once\""], notFound);
    }

    [Fact]
    public void Sources_and_questions_read_in_every_shape_a_job_writes()
    {
        Assert.Equal(["a.md", "b.md"], TaskOutput.Read("---\nsources: [a.md, b.md]\n---\nx").Sources);
        Assert.Equal(["a.md", "b.md"], TaskOutput.Read("---\nsources: a.md; b.md\n---\nx").Sources);
        Assert.Equal(["a.md: \"q\"", "https://example.com"], TaskOutput.Read("---\nsources: '[\"a.md: \\\"q\\\"\", \"https://example.com\"]'\n---\nx").Sources);
        Assert.Empty(TaskOutput.Read("---\nquestions: none\n---\nx").Questions);
        Assert.Equal(["Which year?"], TaskOutput.Read("---\nstatus: draft\n---\n## Questions\n\n- Which year?\n\n## Result\n\n- Not a question\n").Questions);
    }

    [Fact]
    public void A_data_sensitivity_line_is_added_or_filled_in_keeping_line_ends()
    {
        Assert.Equal("---\r\nstatus: draft\r\ndata-sensitivity: personnel\r\n---\r\nBody\r\n",
            Checks.WithSensitivity("---\r\nstatus: draft\r\n---\r\nBody\r\n", "personnel"));
        Assert.Equal("---\ndata-sensitivity: need-to-know, personnel\nstatus: draft\n---\nBody\n",
            Checks.WithSensitivity("---\ndata-sensitivity: none\nstatus: draft\n---\nBody\n", "need-to-know, personnel"));
        Assert.Equal("---\ndata-sensitivity: personnel\n---\nNo header\n", Checks.WithSensitivity("No header\n", "personnel"));
    }

    [Fact]
    public void A_report_named_in_the_output_wants_personnel_unless_its_marked_already()
    {
        var s = Plain();
        var marked = Checks.Run(TaskOutput.Read("---\ndata-sensitivity: confidential\n---\nAlex said so."), "draft", false, folder, s);
        Assert.Null(Checks.SensitivityWanted(marked));
        Assert.Contains("data-sensitivity: confidential (already marked)", marked.Lines());
        var plain = Checks.Run(TaskOutput.Read("---\nstatus: draft\n---\nAlex Morgan said so."), "draft", false, folder, s);
        Assert.Equal("personnel", Checks.SensitivityWanted(plain));
        Assert.Equal(["Alex Morgan"], plain.Reports);
        Assert.Null(Checks.SensitivityWanted(Checks.Run(TaskOutput.Read("Nobody named."), "draft", false, folder, s)));
    }

    [Fact]
    public void The_data_sensitivity_line_is_committed_alone()
    {
        if (!GitInstalled(folder))
            return;
        var rig = new Rig { Extra = "[git]\nrepo = \"..\"" };
        Git(rig.Root, "init", "-q", "-b", "main");
        Git(rig.Root, "config", "user.email", "test@example.com");
        Git(rig.Root, "config", "user.name", "Test");
        File.WriteAllText(Path.Combine(rig.Root, ".gitignore"), "local/\nconfig/\n");
        File.WriteAllText(Path.Combine(rig.Root, "other.md"), "x");
        Git(rig.Root, "add", "-A");
        Git(rig.Root, "commit", "-q", "-m", "start");
        File.WriteAllText(Path.Combine(rig.Root, "other.md"), "someone's own edit");
        rig.Inbox.Add("Running", "Draft a note for Alex", "kind: draft");
        var name = "2026-12-11-draft-a-note-for-alex";
        File.WriteAllText(rig.Output(name), "---\nstatus: draft\n---\nAlex Morgan, thanks.\n");
        Git(rig.Root, "add", "-A", "assistant");
        Git(rig.Root, "commit", "-q", "-m", "the job's commit");
        Assert.Equal(0, rig.Run("run").Code);
        Assert.Equal($"Mark assistant/tasks/{name}.md data-sensitivity: personnel", Git(rig.Root, "log", "-1", "--format=%s").Trim());
        Assert.Equal($"assistant/tasks/{name}.md", Git(rig.Root, "show", "--name-only", "--format=", "HEAD").Trim());
        Assert.Contains("other.md", Git(rig.Root, "status", "--porcelain"));
    }

    private static bool GitInstalled(string dir)
    {
        try
        {
            return Git(dir, "--version").StartsWith("git version", StringComparison.Ordinal);
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    private static string Git(string dir, params string[] args)
    {
        var info = new ProcessStartInfo("git") { WorkingDirectory = dir, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var a in args)
            info.ArgumentList.Add(a);
        using var p = Process.Start(info)!;
        var output = p.StandardOutput.ReadToEnd();
        p.StandardError.ReadToEnd();
        p.WaitForExit();
        return output;
    }
}
