using System.Text.Json.Nodes;
using BackgroundTools.Outbound;
using WinBackground;

namespace AssistantTasks.Tests;

/// <summary>A made-up owner's folder (config/, team/, assistant/tasks/), a fake md-inbox holding the tasks' list, a fake
/// claude-headless, and the command line run against them. Made-up names only.</summary>
internal sealed class Rig
{
    public const string Term = "Bluebell";
    public const string Alias = "code name A";

    public string Root { get; } = TestTemp.NewFolder("owner");
    public string ConfigDir => Path.Combine(Root, "config");
    public string ConfigFile => Path.Combine(ConfigDir, "assistant-tasks.toml");
    public string Work => Path.Combine(Root, "local", "assistant-tasks");
    public string ReviewFile => Path.Combine(Root, "local", "pending.json");
    public string PauseFile => Path.Combine(Root, "local", "pause.json");
    public string LogFile => Path.Combine(Root, "local", "assistant-tasks.log");
    public string UsageFile => Path.Combine(Root, "local", "usage.json");
    public string Tasks => Path.Combine(Root, "assistant", "tasks");
    public FakeInbox Inbox { get; } = new();
    public FakeHeadless Headless { get; } = new();
    public DateTime Now { get; set; } = new(2026, 12, 14, 10, 42, 0);   // a Monday
    public List<string> Notes { get; } = [];
    public ITask? Task { get; set; }
    public string Extra { get; set; } = "";

    public Rig(bool on = true)
    {
        Directory.CreateDirectory(ConfigDir);
        Directory.CreateDirectory(Tasks);
        Directory.CreateDirectory(Path.Combine(Root, "team", "alex-morgan"));
        Directory.CreateDirectory(Path.Combine(Root, "research", "quotes"));
        Directory.CreateDirectory(Path.Combine(Root, "local"));
        On = on;
        Headless.Rig = this;
    }

    public bool On { get; set; }

    public void WriteSettings()
    {
        string P(string path) => path.Replace('\\', '/');
        File.WriteAllText(ConfigFile, $"""
            on = {(On ? "true" : "false")}
            folder = ".."
            work_folder = "{P(Work)}"
            log_file = "{P(LogFile)}"
            pause_file = "{P(PauseFile)}"
            direct_reports = ["Sam Rivers"]
            {Extra}

            [tools]
            md_inbox = "C:/nowhere/md-inbox.exe"
            claude_headless = "C:/nowhere/claude-headless.exe"
            claude_headless_config = "claude-headless.toml"

            [limits]
            usage_file = "{P(UsageFile)}"

            [review]
            file = "{P(ReviewFile)}"
            """);
    }

    /// <summary>The guard's tiers: the kit's, and the owner's with the made-up term.</summary>
    public void Guard(bool broken = false)
    {
        File.WriteAllText(Path.Combine(ConfigDir, "outbound-guard-kit.toml"), OutboundGuard.KitTierText);
        File.WriteAllText(Path.Combine(ConfigDir, "outbound-guard.toml"), broken
            ? "[[term]]\nalias = \"x\"\nnot_a_key = 1\n"
            : $"[[term]]\nalias = \"{Alias}\"\nterm = \"{Term}\"\nheard = [\"blue bell\"]\nwhy = \"Made up for tests\"\n");
    }

    public (int Code, string Out, string Err) Run(params string[] args) => RunAs(true, args);

    public (int Code, string Out, string Err) RunAs(bool background, params string[] args)
    {
        if (!File.Exists(ConfigFile))
            WriteSettings();
        var output = new StringWriter();
        var error = new StringWriter();
        var host = new CliHost
        {
            Out = output, Err = error, Now = () => Now, Background = background, Inbox = _ => Inbox, Headless = _ => Headless,
            Notify = (title, _) => Notes.Add(title), Task = () => Task ?? throw new InvalidOperationException("no task"), Lock = false,
            Settle = new SettleOptions { Window = TimeSpan.Zero }, Env = name => name switch
            {
                "LOCALAPPDATA" => Path.Combine(Root, "local"),
                "APPDATA" => Path.Combine(Root, "appdata"),
                _ => null,
            },
        };
        var code = Cli.Run(["--config", ConfigFile, .. args], host);
        return (code, output.ToString(), error.ToString());
    }

    public string Output(string name) => Path.Combine(Tasks, name + ".md");

    public string Input(string name) => Path.Combine(Work, "running", name + ".json");

    public JsonObject InputJson(string name) => (JsonObject)JsonNode.Parse(File.ReadAllText(Input(name)))!;

    public List<JsonObject> Review() => File.Exists(ReviewFile)
        ? ((JsonArray)JsonNode.Parse(File.ReadAllText(ReviewFile))!["items"]!).Select(i => (JsonObject)i!).ToList()
        : [];

    public string Log => File.Exists(LogFile) ? File.ReadAllText(LogFile) : "";

    public State State => AssistantTasks.State.Load(Path.Combine(Work, "state.json"));

    /// <summary>The job "ran": its output written and its input deleted, as claude-headless does.</summary>
    public void Finish(string name, string output)
    {
        File.WriteAllText(Output(name), output);
        if (File.Exists(Input(name)))
            File.Delete(Input(name));
        Headless.Pending.Remove(Path.GetFullPath(Input(name)));
    }

    public void AddReview(string type, JsonObject fields) => new ReviewQueue.QueueFile(ReviewFile).Add("tasks", type, fields);

    public void Pause(bool hard)
    {
        WinBackground.PauseFile.Pause(PauseFile, null, new DateTimeOffset(Now.AddHours(-1)), until: null, reason: "leave", hard: hard);
    }

    public void Usage(double used, DateTime? read = null, DateTime? next = null) =>
        File.WriteAllText(UsageFile, new JsonObject
        {
            ["limit_week"] = new JsonObject
            {
                ["used"] = used, ["used_read"] = (read ?? Now.AddHours(-2)).ToString("yyyy-MM-ddTHH:mm:ss"),
                ["next"] = (next ?? Now.AddDays(3)).ToString("yyyy-MM-ddTHH:mm"),
            },
        }.ToJsonString());
}

/// <summary>md-inbox, in memory: items with sections, numbered across the list as md-inbox numbers them, moved with a
/// dated note as a sub-bullet.</summary>
internal sealed class FakeInbox : IInbox
{
    public static readonly string[] SectionNames = ["Queued", "Running", "Needs you", "Check it"];

    public sealed class Entry
    {
        public required string Section;
        public required string Date;
        public string? Tag;
        public required string Title;
        public required string Text;
        public List<string> Subitems = [];
    }

    public List<Entry> Entries { get; } = [];
    public List<(string Title, string Section, string Note)> Moves { get; } = [];
    public Queue<int> MoveExits { get; } = new();
    public int Lists { get; private set; }
    public DateOnly Today { get; set; } = new(2026, 12, 14);

    public Entry Add(string section, string headline, string detail = "", string date = "2026-12-11", string? wanted = null)
    {
        var tag = wanted is null ? "Task" : $"Task, {wanted}";
        var entry = new Entry
        {
            Section = section, Date = date, Tag = tag, Title = headline,
            Text = $"**{date}:** **[{tag}] {headline}.** {detail}".TrimEnd(),
        };
        Entries.Add(entry);
        return entry;
    }

    public Entry? Find(string title) => Entries.FirstOrDefault(e => e.Title == title);

    private List<(int N, Entry E)> Numbered()
    {
        var n = 0;
        return SectionNames.SelectMany(s => Entries.Where(e => e.Section == s)).Select(e => (++n, e)).ToList();
    }

    public InboxList List()
    {
        Lists++;
        var items = Numbered().Select(x => new InboxItem(x.N, x.E.Section, x.E.Date, x.E.Tag, x.E.Title, x.E.Text, x.E.Subitems.ToList(),
            "- " + x.E.Text + string.Concat(x.E.Subitems.Select(s => "\n  - " + s)))).ToList();
        return new InboxList("assistant", "inbox/assistant.md", SectionNames, items);
    }

    public MoveResult Move(int n, string section, string note)
    {
        var exit = MoveExits.Count > 0 ? MoveExits.Dequeue() : 0;
        if (exit is not (0 or 3))
            return new MoveResult(exit, "md-inbox: error: a made-up failure");
        var entry = Numbered().First(x => x.N == n).E;
        entry.Section = section;
        entry.Subitems.Add($"**{Today:d MMM yyyy}: moved to {section}.** {note}");
        Moves.Add((entry.Title, section, note));
        return new MoveResult(exit, $"Moved assistant {n} to {section}");
    }
}

/// <summary>claude-headless, in memory: queue calls recorded, inputs pending until the test finishes them.</summary>
internal sealed class FakeHeadless : IHeadless
{
    public Rig? Rig { get; set; }
    public List<(string Job, string Input, bool Now, bool Force, JsonObject Fields)> Queued { get; } = [];
    public HashSet<string> Pending { get; } = new(StringComparer.OrdinalIgnoreCase);
    public int Exit { get; set; }

    public Completed Queue(string job, string input, bool now, bool force)
    {
        if (Exit != 0)
            return new Completed(Exit, "", "No job called 'x' in claude-headless.toml");
        Queued.Add((job, input, now, force, (JsonObject)JsonNode.Parse(File.ReadAllText(input))!));
        Pending.Add(Path.GetFullPath(input));
        return new Completed(0, $"Queued {job} for {input}.", "");
    }

    public IReadOnlySet<string> PendingInputs() => Pending;
}
