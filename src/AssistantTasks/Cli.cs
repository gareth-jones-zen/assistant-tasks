using System.Globalization;
using System.Reflection;
using System.Text.Json.Nodes;
using BackgroundTools.WriteDoor;
using ClaudeHeadless;
using WinBackground;

namespace AssistantTasks;

/// <summary>Everything the command line touches outside itself, so tests can give it fakes.</summary>
public sealed class CliHost
{
    public TextWriter Out { get; init; } = Console.Out;
    public TextWriter Err { get; init; } = Console.Error;
    public Func<string, string?> Env { get; init; } = Config.Environment;
    public Func<DateTime> Now { get; init; } = () => DateTime.Now;
    /// <summary>The windowless exe (the scheduled task): a run is unattended (Actor.Auto) unless --by says otherwise.</summary>
    public bool Background { get; init; }
    public Func<Config, IInbox> Inbox { get; init; } = config => new MdInbox(config, MdInbox.Run);
    public Func<Config, IHeadless> Headless { get; init; } = config => new ClaudeHeadlessProgram(config, MdInbox.Run, JobQueue.Default);
    public Action<string, IEnumerable<string>> Notify { get; init; } = Toast.Notify;
    public Func<ITask> Task { get; init; } = () => new ScheduledTask(Cli.TaskName,
        "Delegated tasks: starts queued ones and checks finished ones (assistant-tasks run).");
    public string ProgramDir { get; init; } = AppContext.BaseDirectory;
    public bool Lock { get; init; } = true;
    /// <summary>How a run retries just after a wake or logon (background-tools-lib's Settle).</summary>
    public SettleOptions Settle { get; init; } = Cli.RunSettle(Cli.TaskTimeLimit);
    public Func<TimeSpan>? Elapsed { get; init; }
}

/// <summary>assistant-tasks: delegated tasks' reconciler. Exit codes: 0 done; 1 failed; 2 settings, arguments, or refused
/// (a hard pause, a task that can't be answered or started); 3 md-inbox saved a move but didn't commit it (don't run it
/// again: commit the list's file by hand).</summary>
public static class Cli
{
    public const string Prog = "assistant-tasks";
    public const string TaskName = "assistant-tasks run";
    public const string BackgroundExe = "assistant-tasks-background.exe";

    private const string Usage = "usage: assistant-tasks [-h] [--version] [--config CONFIG] {run,landed,status,answer,start,autostart,config,capabilities} ...";

    // Explicit "\n" throughout (a raw literal would take the .cs file's line endings).
    public const string Help =
        Usage + "\n\n" +
        "assistant-tasks: work handed to the assistant, run in the background. A task is an item in the tasks' list\n" +
        "(inbox/assistant.md, sections Queued, Running, Needs you, Check it); each pass starts the Queued ones as\n" +
        "claude-headless jobs and moves finished ones on, after mechanical checks, for the owner to check.\n\n" +
        "    assistant-tasks run                   one pass (--dry-run: say what it would do; --by auto|hand)\n" +
        "    assistant-tasks landed --output FILE  a job's output is written: check it and move its task on (the job's\n" +
        "                                          after-step; prints the checks, one a line)\n" +
        "    assistant-tasks status                the tasks by section, and what each waits on (--json)\n" +
        "    assistant-tasks answer NAME TEXT      answer a task's questions: back to Queued, its continue job queued\n" +
        "    assistant-tasks start NAME            start a Queued (or Needs you) task now, past the daily and weekly limits\n" +
        "    assistant-tasks autostart on          run every 15 minutes and at logon, from [schedule] (off, restart, status)\n" +
        "    assistant-tasks config                create the settings file (if missing) and say where it is\n" +
        "    assistant-tasks capabilities          what it honours, one per line (pause)\n\n" +
        "While right-hand pause is in force (pause_file), a pass starts and moves nothing; answer, start and a run by\n" +
        "hand go through a soft pause and are refused (exit 2) by a hard one.\n\n" +
        "options:\n" +
        "  -h, --help       show this help message and exit\n" +
        "  --version        show program's version number and exit\n" +
        "  --config CONFIG  settings file (default %APPDATA%\\assistant-tasks\\config.toml)\n";

    private static readonly string[] Commands = ["run", "landed", "status", "answer", "start", "autostart", "config", "capabilities"];

    /// <summary>What this version honours, for right-hand's manifest and <c>pause status</c>: the pause gate before every
    /// write a pass makes (it sends nothing, so no outbound guard).</summary>
    public static readonly IReadOnlyList<string> Capabilities = [Pause.Capability];
    private static readonly CultureInfo En = CultureInfo.InvariantCulture;

    /// <summary>How long the scheduled task lets a run take before Task Scheduler stops it.</summary>
    public static readonly TimeSpan TaskTimeLimit = TimeSpan.FromMinutes(5);

    public static string Version =>
        typeof(Cli).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0";

    internal sealed class Options
    {
        public string? Config;
        public string Command = "";
        public List<string> Args = [];
        public bool DryRun;
        public bool Json;
        public Actor? By;
        public string? Output;
    }

    private sealed class ArgumentsException(string message) : Exception(message);

    /// <summary>Settle's options for a run: no try is held once the run has gone on for two minutes less than the task's
    /// time limit (less the next wait), measured in time awake.</summary>
    public static SettleOptions RunSettle(TimeSpan taskLimit, Func<TimeSpan>? elapsed = null, Settling? settling = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null) =>
        SettleOptions.ForRun(taskLimit, "run", elapsed, settling, delay);

    public static int Run(IReadOnlyList<string> argv, CliHost? host = null)
    {
        host ??= new CliHost();
        using var awake = AwakeClock.StartNew();
        Options options;
        try
        {
            var parsed = Parse(argv, host);
            if (parsed is null)
                return 0;
            options = parsed;
        }
        catch (ArgumentsException error)
        {
            host.Err.WriteLine(Usage);
            host.Err.WriteLine($"{Prog}: error: {error.Message}");
            return 2;
        }

        Config? config = null;
        var unattended = false;
        try
        {
            if (options.Command == "capabilities")
            {
                foreach (var capability in Capabilities)
                    host.Out.WriteLine(capability);
                return 0;
            }
            if (options.Command == "config")
            {
                host.Out.WriteLine(AssistantTasks.Config.CreateDefault(options.Config ?? host.Env(AssistantTasks.Config.EnvConfig), host.Env));
                return 0;
            }
            config = AssistantTasks.Config.Load(options.Config, host.Env);
            // landed is claude-headless's after-step, so unattended whichever exe runs it.
            var actor = options.By ?? (host.Background || options.Command == "landed" ? Actor.Auto : Actor.Hand);
            switch (options.Command)
            {
                case "autostart":
                    return Autostart(config, options.Args[0], host);
                case "status":
                    return ShowStatus(config, host, options.Json);
            }
            if (!config.On)
            {
                host.Out.WriteLine($"Switched off (on = false in {config.Path}): nothing done.");
                return options.Command is "run" or "landed" ? 0 : 2;
            }
            if (options.Command == "run" && !options.DryRun && actor == Actor.Auto && !config.Schedule.IsActive(host.Now(), out var why))
            {
                host.Out.WriteLine($"Outside the [schedule] ({why}): nothing done.");
                return 0;
            }
            unattended = options.Command == "run" && !options.DryRun;
            var loaded = config;
            int Work()
            {
                // The lock is taken inside, so it's free while Settle waits between tries.
                using var held = host.Lock ? Locks.Exclusive("assistant-tasks-" + Locks.Key(loaded.Path), 240) : null;
                return options.Command switch
                {
                    "run" => Pass(loaded, host, actor, options.DryRun, awake),
                    "answer" => ByHand(loaded, host, actor, r => r.Answer(options.Args[0], options.Args[1])),
                    "landed" => ByHand(loaded, host, actor, r => r.LandedOutput(options.Output!, host.Out), quiet: true),
                    _ => ByHand(loaded, host, actor, r => r.StartByHand(options.Args[0])),
                };
            }
            var code = unattended && actor == Actor.Auto
                ? Settle.Run(Work, Logger.Create(config.LogFile, null, clock: host.Now), host.Settle)
                : Work();
            if (unattended && code is 0 or 2)
                ForgetFailure(config);
            return code;
        }
        catch (HeldException held)
        {
            return held.ExitCode;
        }
        catch (UsageException error)
        {
            host.Err.WriteLine(error.Message);
            if (unattended && config is not null)
                Failed(config, host, error);
            return 2;
        }
        catch (Exception error)
        {
            host.Err.WriteLine(error is InboxException ? error.Message : $"{error.GetType().Name}: {error.Message}");
            if (unattended && config is not null)
                Failed(config, host, error);
            return 1;
        }
    }

    private static (Reconciler Reconciler, State State, Action<string> Log) Open(Config config, CliHost host, Actor actor, bool dryRun,
        bool quiet = false)
    {
        var log = dryRun ? (_ => { }) : Logger.Create(config.LogFile, null, clock: host.Now);
        var sensitivity = Sensitivity.Load(config, log);
        var state = State.Load(config.StateFile);
        var review = dryRun ? null : config.Review?.Open();
        // The pause gate before every write (background-tools-lib's WriteDoor): pause only, no outbound guard (nothing is
        // sent), and no pause/held item (nothing is lost: the next pass after the pause picks everything up).
        var door = dryRun ? null : WriteDoor.Open(new DoorOptions
        {
            Tool = Prog, PauseFile = config.PauseFile, Log = log, Clock = () => new DateTimeOffset(host.Now()), Zone = config.TimeZone,
        });
        var reconciler = new Reconciler(config, host.Inbox(config), host.Headless(config), sensitivity, state, review, door,
            line => log(sensitivity.Redact(line)), host.Now, quiet ? host.Err : host.Out, host.Err, actor, dryRun);
        return (reconciler, state, log);
    }

    private static int Pass(Config config, CliHost host, Actor actor, bool dryRun, AwakeClock awake)
    {
        var (reconciler, state, log) = Open(config, host, actor, dryRun);
        var counts = reconciler.Pass();
        if (!dryRun)
            state.Save(config.StateFile, host.Now());
        var parts = new List<string> { $"{counts.Started} started", $"{counts.ToCheck} to check", $"{counts.NeedsYou} need you" };
        if (counts.Waiting > 0)
            parts.Add($"{counts.Waiting} waiting (limits)");
        if (counts.Orphans > 0)
            parts.Add($"{counts.Orphans} orphan(s)");
        if (counts.Held)
            parts.Add("paused: held, nothing more started or moved");
        if (counts.Uncommitted)
            parts.Add("md-inbox saved a move but didn't commit it (raised)");
        var done = "pass: " + string.Join(", ", parts) + (dryRun ? " (dry run: nothing changed)" : "");
        host.Out.WriteLine(done);
        if (!dryRun)
            log($"{done} (took {(host.Elapsed?.Invoke() ?? awake.Elapsed).TotalSeconds.ToString("0.0", En)} s{AwakeClock.AsleepNote(awake.Asleep)})");
        return 0;
    }

    /// <summary>One command on the reconciler (answer, start, landed). quiet: what it says goes to the error output, so
    /// the output holds only what the command prints itself (landed's checks).</summary>
    private static int ByHand(Config config, CliHost host, Actor actor, Func<Reconciler, int> act, bool quiet = false)
    {
        var (reconciler, state, _) = Open(config, host, actor, dryRun: false, quiet);
        var code = act(reconciler);
        state.Save(config.StateFile, host.Now());
        return code;
    }

    private static int ShowStatus(Config config, CliHost host, bool json)
    {
        var sensitivity = Sensitivity.Load(config, _ => { });
        var status = Status.Build(config, host.Inbox(config), sensitivity, host.Now(), Version);
        if (json)
            host.Out.WriteLine(status.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
        else
            Status.Print(status, host.Out);
        return 0;
    }

    private static void Failed(Config config, CliHost host, Exception error)
    {
        try
        {
            Logger.Create(config.LogFile, null, clock: host.Now)($"run failed: {FailureText.Line(error)}{Settle.Note(error)}");
            // Notified on the third failure in a row, as the other tools do; settings at once. Once only, until a run works.
            var state = State.Load(config.StateFile);
            state.Failures++;
            if (state.Notified is null && (state.Failures >= 3 || error is UsageException))
            {
                if (config.Notify)
                    host.Notify("assistant-tasks couldn't run", [error.Message + Settle.Note(error), $"Log: {config.LogFile}"]);
                state.Notified = host.Now().ToString("yyyy-MM-ddTHH:mm:ss", En);
            }
            state.Save(config.StateFile, host.Now());
        }
        catch (Exception)
        {
            // nothing more can be done: the exit code says it failed
        }
    }

    private static void ForgetFailure(Config config)
    {
        var state = State.Load(config.StateFile);
        if (state.Failures == 0 && state.Notified is null)
            return;
        state.Failures = 0;
        state.Notified = null;
        state.Save(config.StateFile, DateTime.Now);
    }

    private static int Autostart(Config config, string action, CliHost host)
    {
        try
        {
            return AutostartAction(config, action, host);
        }
        catch (TaskChangeException error)
        {
            return TaskChangeException.Report(error, host.Err, $"autostart {action}");
        }
    }

    private static int AutostartAction(Config config, string action, CliHost host)
    {
        var task = host.Task();
        switch (action)
        {
            case "on":
                var background = Path.Combine(host.ProgramDir, BackgroundExe);
                var exe = File.Exists(background) ? background : Path.Combine(host.ProgramDir, "assistant-tasks.exe");
                var schedule = config.Schedule.ToTaskSchedule(TaskKind.Job, TaskTimeLimit);
                var line = task.Enable(exe, ["--config", config.Path, "run"], Path.GetDirectoryName(config.Path), schedule);
                host.Out.WriteLine($"Autostart is on: '{TaskName}' runs {Describe(config.Schedule)}, and has run now."
                                   + (config.On ? "" : " It does nothing until on = true.") + $"\n  {line}");
                return 0;
            case "off":
                host.Out.WriteLine(task.Disable() ? "Autostart is off." : "Autostart was already off.");
                return 0;
            case "restart":
                try
                {
                    host.Out.WriteLine(task.Restart() ? $"Started '{TaskName}' now." : "Autostart is off, so there's nothing to restart.");
                }
                catch (InvalidOperationException error) when (error is not TaskChangeException)
                {
                    host.Err.WriteLine(error.Message);
                    return 1;
                }
                return 0;
            default:
                var info = task.Status();
                if (info is null)
                    host.Out.WriteLine("Autostart is off. `assistant-tasks autostart on` turns it on.");
                else
                {
                    host.Out.WriteLine($"Autostart is on ('{TaskName}').");
                    foreach (var name in new[] { "state", "last_run", "last_result", "next_run", "command" })
                        host.Out.WriteLine($"  {name.Replace('_', ' '),-12} {info.GetValueOrDefault(name, "")}");
                    if (ScheduleDrift.Advice(ScheduleDrift.Check(info, config.Schedule.Fingerprint(TaskKind.Job)), Prog) is { } advice)
                        host.Out.WriteLine($"  {advice}");
                }
                return 0;
        }
    }

    /// <summary>The task's triggers in words: "every 15 minutes, at logon".</summary>
    internal static string Describe(ScheduleSettings s)
    {
        var parts = new List<string>();
        if (s.EveryMinutes is > 0 and var m)
            parts.Add($"every {m} minutes");
        else if (s.DailyAt is { } at)
            parts.Add($"daily at {at}");
        if (s.AtLogon)
            parts.Add("at logon");
        if (s.AfterUnlockMinutes > 0)
            parts.Add($"{s.AfterUnlockMinutes} minute(s) after each unlock");
        return string.Join(", ", parts);
    }

    private static Options? Parse(IReadOnlyList<string> argv, CliHost host)
    {
        var options = new Options();
        var i = 0;
        for (; i < argv.Count && argv[i].StartsWith('-'); i++)
        {
            var arg = argv[i];
            if (arg is "-h" or "--help")
            {
                host.Out.Write(Help);
                return null;
            }
            if (arg == "--version")
            {
                host.Out.WriteLine(Version);
                return null;
            }
            if (arg == "--config")
            {
                if (++i >= argv.Count)
                    throw new ArgumentsException("argument --config: expected one argument");
                options.Config = argv[i];
            }
            else if (arg.StartsWith("--config=", StringComparison.Ordinal))
                options.Config = arg["--config=".Length..];
            else
                throw new ArgumentsException($"unrecognized arguments: {arg}");
        }
        if (i >= argv.Count)
            throw new ArgumentsException("the following arguments are required: command");
        options.Command = argv[i++];
        if (!Commands.Contains(options.Command))
            throw new ArgumentsException($"argument command: invalid choice: '{options.Command}' (choose from {string.Join(", ", Commands.Select(c => $"'{c}'"))})");
        for (; i < argv.Count; i++)
        {
            var arg = argv[i];
            switch (options.Command, arg)
            {
                case (_, "-h" or "--help"):
                    host.Out.Write(Help);
                    return null;
                case ("run", "--dry-run"):
                    options.DryRun = true;
                    break;
                case ("status", "--json"):
                    options.Json = true;
                    break;
                case ("landed", "--output"):
                    if (++i >= argv.Count)
                        throw new ArgumentsException("argument --output: expected one argument");
                    options.Output = argv[i];
                    break;
                case ("run" or "answer" or "start" or "landed", "--by"):
                    if (++i >= argv.Count || argv[i] is not ("auto" or "hand"))
                        throw new ArgumentsException("argument --by: expected auto or hand");
                    options.By = ActorText.Parse(argv[i]);
                    break;
                default:
                    if (arg.StartsWith("--", StringComparison.Ordinal))
                        throw new ArgumentsException($"unrecognized arguments: {arg}");
                    options.Args.Add(arg);
                    break;
            }
        }
        var (min, max, names) = options.Command switch
        {
            "autostart" => (1, 1, "action"),
            "answer" => (2, 2, "name and text"),
            "start" => (1, 1, "name"),
            _ => (0, 0, ""),
        };
        if (options.Args.Count < min)
            throw new ArgumentsException($"the following arguments are required: {names}");
        if (options.Args.Count > max)
            throw new ArgumentsException($"unrecognized arguments: {string.Join(" ", options.Args.Skip(max))}");
        if (options.Command == "autostart" && options.Args[0] is not ("on" or "off" or "restart" or "status"))
            throw new ArgumentsException($"argument action: invalid choice: '{options.Args[0]}' (choose from 'on', 'off', 'restart', 'status')");
        if (options.Command == "landed" && options.Output is null)
            throw new ArgumentsException("the following arguments are required: --output");
        if (options.Command == "answer" && options.Args[1].Trim().Length == 0)
            throw new ArgumentsException("the answer is empty");
        return options;
    }
}
