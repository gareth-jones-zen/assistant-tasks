using PyCompat;
using RepoCommit;
using ReviewQueue;
using Tomlyn;
using Tomlyn.Model;
using WinBackground;

namespace AssistantTasks;

/// <summary>Settings that can't be used, or a request that can't be met: the command line reports the message and
/// exits 2.</summary>
public class UsageException(string message) : Exception(message);

/// <summary>The list's sections, which are the tasks' status.</summary>
public sealed record Sections(string Queued, string Running, string NeedsYou, string CheckIt)
{
    public static Sections Defaults { get; } = new("Queued", "Running", "Needs you", "Check it");
}

/// <summary>The kinds of task, each a claude-headless job named prefix + kind ("task-research").</summary>
public sealed record Kinds(IReadOnlyList<string> Names, string Unspecified, IReadOnlyList<string> Web, string Prefix, string NoWebSuffix,
    string Continue)
{
    public static Kinds Defaults { get; } = new(["research", "draft", "compare", "tidy", "prep"], "auto", ["research", "compare"], "task-",
        "", "continue");

    /// <summary>The job for a kind ("" for unspecified): task-research, task-auto. One job per kind, which reads the
    /// input's <c>web</c>; with no_web_suffix set, a task without the web goes to its own job instead (task-research-no-web).</summary>
    public string Job(string kind, bool web) =>
        Prefix + (kind.Length == 0 ? Unspecified : kind) + (!web && MayUseWeb(kind) ? NoWebSuffix : "");

    /// <summary>Whether a kind may search the web at all (the unspecified kind may: its job picks one that does).</summary>
    public bool MayUseWeb(string kind) => kind.Length == 0 ? Web.Count > 0 : Web.Contains(kind, StringComparer.OrdinalIgnoreCase);
}

/// <summary>[limits]: how much unattended work a day and a limit week.</summary>
public sealed record Limits(int StartsPerDay, int WeekPercent, string? UsageFile, string? StatuslineFile, int QuestionRounds)
{
    public static Limits Defaults(Func<string, string?> env) =>
        new(6, 75, PyPath.Pure(Path.Combine(Config.LocalAppData(env), "claude-usage", "usage.json")), null, 2);
}

/// <summary>[tools]: the two programs a pass runs, and their settings files.</summary>
public sealed record Tools(string MdInbox, string? MdInboxConfig, string ClaudeHeadless, string? ClaudeHeadlessConfig);

/// <summary>The settings file. See the README and <see cref="Template"/>. Read strictly: an unknown key, or a value of
/// the wrong type, is an error that names it.</summary>
public sealed class Config
{
    public const string EnvConfig = "ASSISTANT_TASKS_CONFIG";

    // Explicit "\n" (a raw literal would take the .cs file's line endings), written with CRLF.
    public const string Template =
        "# assistant-tasks settings: delegated tasks' reconciler. See the README.\n" +
        "# base = \"base-config.toml\"        # settings shared with other tools ([paths], pause_file, [git], [review])\n" +
        "\n" +
        "on = false                         # true: each pass picks up Queued tasks and checks finished ones\n" +
        "folder = \"..\"                      # the owner's folder (the repository's top), relative to this file\n" +
        "list = \"assistant\"                 # md-inbox's list of tasks (inbox/assistant.md)\n" +
        "tasks_folder = \"assistant/tasks\"   # where the jobs write their outputs, in the folder\n" +
        "team_folder = \"team\"               # one folder per direct report: their names turn the web off\n" +
        "direct_reports = []                # more names that do the same\n" +
        "# work_folder = \"%EA_LOCAL%/assistant-tasks\"   # the jobs' inputs (running/) and the record of starts\n" +
        "# log_file = \"%EA_LOCAL%/assistant-tasks.log\"\n" +
        "\n" +
        "[tools]\n" +
        "md_inbox = \"%LOCALAPPDATA%/Programs/md-inbox/md-inbox.exe\"\n" +
        "md_inbox_config = \"md-inbox.toml\"\n" +
        "claude_headless = \"%LOCALAPPDATA%/Programs/claude-headless/claude-headless.exe\"\n" +
        "claude_headless_config = \"claude-headless.toml\"\n" +
        "\n" +
        "[limits]\n" +
        "starts_per_day = 6                 # unattended starts a day; more wait for tomorrow or `start`\n" +
        "week_percent = 75                  # no unattended start past this much of the limit week (unless wanted within a working day)\n" +
        "question_rounds = 2                # a further set of questions makes it a session task\n" +
        "\n" +
        "[schedule]                         # when the task runs (background-tools-lib's shared keys)\n" +
        "every_minutes = 15\n" +
        "at_logon = true\n" +
        "\n" +
        "# [review]                         # the review queue: tasks/question, tasks/failed... (file and lock usually from the base)\n" +
        "# source = \"tasks\"\n" +
        "\n" +
        "# [git]                            # commit the data-sensitivity line a check adds (repo, push, trailers: usually from the base)\n";

    public static readonly string[] KnownKeys =
    [
        "on", "folder", "list", "tasks_folder", "team_folder", "direct_reports", "match_first_names", "sensitive_folders",
        "work_folder", "log_file", "state_file", "notify", "time_zone", "sections", "tools", "kinds", "limits", "schedule",
        "review", "git", Settling.SettingName, Pause.SettingName,
    ];

    public static readonly string[] SectionKeys = ["queued", "running", "needs_you", "check_it"];
    public static readonly string[] ToolKeys = ["md_inbox", "md_inbox_config", "claude_headless", "claude_headless_config"];
    public static readonly string[] KindKeys = ["names", "unspecified", "web", "prefix", "no_web_suffix", "continue"];
    public static readonly string[] LimitKeys = ["starts_per_day", "week_percent", "usage_file", "statusline_file", "question_rounds"];

    /// <summary>Every 15 minutes and at logon: a pass is quick, and a task waits at most that long.</summary>
    public static readonly ScheduleSettings ScheduleDefaults = new() { EveryMinutes = 15, AtLogon = true, AfterUnlockMinutes = 0 };

    public required string Path { get; init; }
    public string Dir => System.IO.Path.GetDirectoryName(Path)!;
    public bool On { get; init; }
    /// <summary>The owner's folder: the repository's top, where inbox/, assistant/ and team/ are.</summary>
    public required string Folder { get; init; }
    public string List { get; init; } = "assistant";
    /// <summary>The outputs' folder, relative to <see cref="Folder"/>, with '/'.</summary>
    public string TasksFolder { get; init; } = "assistant/tasks";
    public string TeamFolder { get; init; } = "team";
    public IReadOnlyList<string> DirectReports { get; init; } = [];
    public bool MatchFirstNames { get; init; } = true;
    /// <summary>A task naming a file under these folders (or a file marked data-sensitivity) gets no web.</summary>
    public IReadOnlyList<string> SensitiveFolders { get; init; } = ["team/", "me/"];
    public required string WorkFolder { get; init; }
    public string RunningFolder => System.IO.Path.Combine(WorkFolder, "running");
    public required string LogFile { get; init; }
    public required string StateFile { get; init; }
    public bool Notify { get; init; } = true;
    public required TimeZoneInfo TimeZone { get; init; }
    public Sections Sections { get; init; } = Sections.Defaults;
    public required Tools Tools { get; init; }
    public Kinds Kinds { get; init; } = Kinds.Defaults;
    public required Limits Limits { get; init; }
    public ScheduleSettings Schedule { get; init; } = ScheduleDefaults;
    public ReviewSettings? Review { get; init; }
    public GitSettings? Git { get; init; }
    /// <summary>right-hand's pause file (pause_file, usually from the base): read before each write a pass makes. Null:
    /// never paused.</summary>
    public string? PauseFile { get; init; }

    /// <summary>The output for a task's name, in full.</summary>
    public string OutputPath(string name) => PyPath.Pure(System.IO.Path.Combine(Folder, TasksFolder.Replace('/', '\\'), name + ".md"));

    /// <summary>The output for a task's name, relative to the folder, with '/': what notes and review items show.</summary>
    public string OutputRelative(string name) => $"{TasksFolder.TrimEnd('/')}/{name}.md";

    public string InputPath(string name) => PyPath.Pure(System.IO.Path.Combine(RunningFolder, name + ".json"));

    public static string? Environment(string name) =>
        string.IsNullOrEmpty(name) || name.Contains('\0') ? null : System.Environment.GetEnvironmentVariable(name);

    public static string LocalAppData(Func<string, string?> env) =>
        env("LOCALAPPDATA") is { Length: > 0 } local ? local : PyPath.Home(env);

    public static string Local(Func<string, string?>? env = null) =>
        PyPath.Pure(System.IO.Path.Combine(LocalAppData(env ?? Environment), "assistant-tasks"));

    public static string DefaultPath(Func<string, string?>? env = null)
    {
        env ??= Environment;
        var appData = env("APPDATA");
        return PyPath.Pure(System.IO.Path.Combine(string.IsNullOrEmpty(appData) ? PyPath.Home(env) : appData, "assistant-tasks", "config.toml"));
    }

    public static Config Load(string? path = null, Func<string, string?>? env = null)
    {
        env ??= Environment;
        var given = !string.IsNullOrEmpty(path) ? path : env(EnvConfig) is { Length: > 0 } fromEnv ? fromEnv : DefaultPath(env);
        var full = PyPath.Resolve(given);
        if (!File.Exists(full))
            throw new UsageException($"No settings file at {full}. Run `assistant-tasks config` to create one.");
        TomlTable raw;
        try
        {
            var text = PyStr.ReadText(full);
            if (text.StartsWith('﻿'))
                text = text[1..];
            var read = BaseSettings.Read(text, full, env, KnownKeys);
            raw = read.Raw;
            env = read.Env;
        }
        catch (TomlException error)
        {
            throw new UsageException($"{full}: {error.Message.TrimEnd()}");
        }
        catch (FormatException error)
        {
            throw new UsageException(error.Message.TrimEnd());
        }
        catch (Exception error) when (error is not (IOException or UnauthorizedAccessException or UsageException))
        {
            throw new UsageException($"{full}: {error.Message.TrimEnd()}");
        }
        foreach (var key in raw.Keys)
            if (!KnownKeys.Contains(key))
                throw new UsageException($"{full}: unknown setting '{key}' (known: {string.Join(", ", KnownKeys)}).");
        try
        {
            Settling.Configure(raw, full);
        }
        catch (FormatException error)
        {
            throw new UsageException(error.Message);
        }

        var dir = System.IO.Path.GetDirectoryName(full)!;
        var expandWith = env;
        string PathSetting(string value)
        {
            var expanded = PyPath.ExpandVars(PyPath.ExpandUser(value, expandWith), expandWith);
            return PyPath.IsAbsolute(expanded) ? PyPath.Pure(expanded) : PyPath.ResolveAgainst(dir, expanded);
        }
        UsageException Bad(string message) => new($"{full}: {message}");
        string? Text(TomlTable table, string key, string where, bool allowEmpty = false) =>
            table.TryGetValue(key, out var v)
                ? v is string s && (allowEmpty || s.Trim().Length > 0) ? s : throw Bad($"{where} should be text{(allowEmpty ? "" : ", and not empty")}.")
                : null;
        bool Flag(TomlTable table, string key, string where, bool fallback) =>
            table.TryGetValue(key, out var v) ? v as bool? ?? throw Bad($"{where} should be true or false.") : fallback;
        int Whole(TomlTable table, string key, string where, int fallback, int min, int max) =>
            table.TryGetValue(key, out var v) ? v is long n && n >= min && n <= max ? (int)n : throw Bad($"{where} should be a whole number from {min} to {max}.") : fallback;
        IReadOnlyList<string> Texts(TomlTable table, string key, string where, IReadOnlyList<string> fallback) =>
            table.TryGetValue(key, out var v)
                ? v is TomlArray a && a.All(x => x is string s && s.Trim().Length > 0) ? a.Select(x => ((string)x!).Trim()).ToList() : throw Bad($"{where} should be a list of text.")
                : fallback;
        TomlTable Section(string key)
        {
            var table = raw.TryGetValue(key, out var t) ? t as TomlTable ?? throw Bad($"{key} should be a [{key}] section.") : [];
            return table;
        }
        void Known(TomlTable table, string name, string[] known)
        {
            foreach (var key in table.Keys)
                if (!known.Contains(key))
                    throw Bad($"[{name}] has an unknown setting '{key}' (known: {string.Join(", ", known)}).");
        }
        string Relative(string? value, string where, string fallback)
        {
            var text = (value ?? fallback).Replace('\\', '/').Trim().Trim('/');
            if (text.Length == 0 || text.Split('/').Any(p => p is ".." or "") || System.IO.Path.IsPathRooted(text) || text.Contains(':'))
                throw Bad($"{where} should be a folder inside the owner's folder, as \"{fallback}\".");
            return text;
        }

        TimeZoneInfo zone;
        var zoneName = Text(raw, "time_zone", "time_zone");
        try
        {
            zone = zoneName is null ? TimeZoneInfo.Local : TimeZoneInfo.FindSystemTimeZoneById(zoneName);
        }
        catch (Exception error) when (error is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            throw Bad($"time_zone '{zoneName}' isn't a time zone this PC knows (a Windows name, such as \"GMT Standard Time\").");
        }

        var sectionsTable = Section("sections");
        Known(sectionsTable, "sections", SectionKeys);
        var d = Sections.Defaults;
        var sections = new Sections(
            Text(sectionsTable, "queued", "sections.queued") ?? d.Queued,
            Text(sectionsTable, "running", "sections.running") ?? d.Running,
            Text(sectionsTable, "needs_you", "sections.needs_you") ?? d.NeedsYou,
            Text(sectionsTable, "check_it", "sections.check_it") ?? d.CheckIt);
        if (new[] { sections.Queued, sections.Running, sections.NeedsYou, sections.CheckIt }.Distinct(StringComparer.OrdinalIgnoreCase).Count() < 4)
            throw Bad("[sections] should name four different sections.");

        var toolsTable = Section("tools");
        Known(toolsTable, "tools", ToolKeys);
        var programs = PyPath.Pure(System.IO.Path.Combine(LocalAppData(env), "Programs"));
        var tools = new Tools(
            Text(toolsTable, "md_inbox", "tools.md_inbox") is { } mi ? PathSetting(mi) : PyPath.Pure(System.IO.Path.Combine(programs, "md-inbox", "md-inbox.exe")),
            Text(toolsTable, "md_inbox_config", "tools.md_inbox_config") is { } mic ? PathSetting(mic) : null,
            Text(toolsTable, "claude_headless", "tools.claude_headless") is { } ch ? PathSetting(ch) : PyPath.Pure(System.IO.Path.Combine(programs, "claude-headless", "claude-headless.exe")),
            Text(toolsTable, "claude_headless_config", "tools.claude_headless_config") is { } chc ? PathSetting(chc) : null);

        var kindsTable = Section("kinds");
        Known(kindsTable, "kinds", KindKeys);
        var kd = Kinds.Defaults;
        static bool Word(string s) => s.Length > 0 && s.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-');
        var names = Texts(kindsTable, "names", "kinds.names", kd.Names).Select(n => n.ToLowerInvariant()).Distinct().ToList();
        if (names.Count == 0 || names.Any(n => !Word(n)))
            throw Bad("kinds.names should be a list of kinds, each lower-case letters, digits and hyphens.");
        var unspecified = (Text(kindsTable, "unspecified", "kinds.unspecified") ?? kd.Unspecified).ToLowerInvariant();
        var cont = (Text(kindsTable, "continue", "kinds.continue") ?? kd.Continue).ToLowerInvariant();
        if (!Word(unspecified) || !Word(cont))
            throw Bad("kinds.unspecified and kinds.continue should each be a job's name after the prefix (letters, digits, hyphens).");
        var web = Texts(kindsTable, "web", "kinds.web", kd.Web).Select(n => n.ToLowerInvariant()).ToList();
        if (web.FirstOrDefault(w => !names.Contains(w)) is { } stray)
            throw Bad($"kinds.web names '{stray}', which isn't in kinds.names.");
        var kinds = new Kinds(names, unspecified, web, Text(kindsTable, "prefix", "kinds.prefix", allowEmpty: true) ?? kd.Prefix,
            Text(kindsTable, "no_web_suffix", "kinds.no_web_suffix", allowEmpty: true) ?? kd.NoWebSuffix, cont);

        var limitsTable = Section("limits");
        Known(limitsTable, "limits", LimitKeys);
        var ld = Limits.Defaults(env);
        string? OptionalPath(TomlTable table, string key, string where, string? fallback) =>
            Text(table, key, where, allowEmpty: true) is { } v ? v.Trim().Length == 0 ? null : PathSetting(v) : fallback;
        var limits = new Limits(
            Whole(limitsTable, "starts_per_day", "limits.starts_per_day", ld.StartsPerDay, 0, 100),
            Whole(limitsTable, "week_percent", "limits.week_percent", ld.WeekPercent, 0, 100),
            OptionalPath(limitsTable, "usage_file", "limits.usage_file", ld.UsageFile),
            OptionalPath(limitsTable, "statusline_file", "limits.statusline_file", ld.StatuslineFile),
            Whole(limitsTable, "question_rounds", "limits.question_rounds", ld.QuestionRounds, 0, 10));

        ScheduleSettings schedule;
        try
        {
            schedule = ScheduleSettings.Parse(raw.TryGetValue("schedule", out var st) ? st as TomlTable ?? throw Bad("schedule should be a [schedule] section.") : null,
                ScheduleDefaults, TaskKind.Job, $"{full}: [schedule]");
        }
        catch (FormatException error)
        {
            throw new UsageException(error.Message);
        }

        ReviewSettings? review = null;
        GitSettings? git = null;
        try
        {
            if (raw.TryGetValue("review", out var reviewSection))
            {
                // source defaults to "tasks", so [review] can be empty when the base gives the file.
                if (reviewSection is TomlTable rt && !rt.ContainsKey("source"))
                    rt["source"] = "tasks";
                review = ReviewSettings.Read(reviewSection, full, PathSetting);
            }
            if (raw.TryGetValue("git", out var gitSection))
                git = GitSettings.Read(gitSection, full, PathSetting);
        }
        catch (FormatException error)
        {
            throw new UsageException(error.Message);
        }

        var local = Local(env);
        var work = Text(raw, "work_folder", "work_folder") is { } wf ? PathSetting(wf) : local;
        var folder = PathSetting(Text(raw, "folder", "folder") ?? "..");
        var list = Text(raw, "list", "list") ?? "assistant";
        if (list.IndexOfAny(['/', '\\', ' ']) >= 0)
            throw Bad("list should be the list's name as md-inbox takes it, as \"assistant\".");
        return new Config
        {
            Path = full,
            On = Flag(raw, "on", "on", false),
            Folder = folder,
            List = list,
            TasksFolder = Relative(Text(raw, "tasks_folder", "tasks_folder"), "tasks_folder", "assistant/tasks"),
            TeamFolder = Relative(Text(raw, "team_folder", "team_folder"), "team_folder", "team"),
            DirectReports = Texts(raw, "direct_reports", "direct_reports", []),
            MatchFirstNames = Flag(raw, "match_first_names", "match_first_names", true),
            SensitiveFolders = Texts(raw, "sensitive_folders", "sensitive_folders", ["team/", "me/"])
                .Select(f => f.Replace('\\', '/').Trim('/') + "/").ToList(),
            WorkFolder = work,
            LogFile = Text(raw, "log_file", "log_file") is { } log ? PathSetting(log) : PyPath.Pure(System.IO.Path.Combine(local, "assistant-tasks.log")),
            StateFile = Text(raw, "state_file", "state_file") is { } state ? PathSetting(state) : PyPath.Pure(System.IO.Path.Combine(work, "state.json")),
            Notify = Flag(raw, "notify", "notify", true),
            TimeZone = zone,
            Sections = sections,
            Tools = tools,
            Kinds = kinds,
            Limits = limits,
            Schedule = schedule,
            Review = review,
            Git = git,
            PauseFile = Text(raw, Pause.SettingName, Pause.SettingName) is { } pause ? PathSetting(pause) : null,
        };
    }

    public static string CreateDefault(string? path, Func<string, string?>? env = null)
    {
        var full = PyPath.Resolve(!string.IsNullOrEmpty(path) ? path : DefaultPath(env));
        if (!File.Exists(full))
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(full)!);
            File.WriteAllText(full, Template.Replace("\n", "\r\n"), new System.Text.UTF8Encoding(false));
        }
        return full;
    }
}
