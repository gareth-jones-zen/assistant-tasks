using ClaudeHeadless;
using WinBackground;

namespace AssistantTasks;

/// <summary>claude-headless, as the reconciler uses it: put a job on the queue, and see which inputs are still queued.</summary>
public interface IHeadless
{
    /// <summary><c>claude-headless --config FILE queue JOB --input FILE [--now] [--force]</c> (--force: claude-headless
    /// 0.14.0, a job that replaces its output, for task-continue).</summary>
    Completed Queue(string job, string input, bool now, bool force);

    /// <summary>The input files of the jobs on the queue, in full (a job being run has left it).</summary>
    IReadOnlySet<string> PendingInputs();
}

/// <summary>The real one: the program for queueing, and the seat's queue file (background-tools-lib's JobQueue) for
/// what's pending.</summary>
public sealed class ClaudeHeadlessProgram(Config config, Func<string, IReadOnlyList<string>, string, Completed> run, JobQueue queue) : IHeadless
{
    public Completed Queue(string job, string input, bool now, bool force)
    {
        IReadOnlyList<string> args = [
            .. config.Tools.ClaudeHeadlessConfig is { } c ? new[] { "--config", c } : [],
            "queue", job, "--input", input, .. now ? new[] { "--now" } : [], .. force ? new[] { "--force" } : []];
        try
        {
            return run(config.Tools.ClaudeHeadless, args, config.Dir);
        }
        catch (System.ComponentModel.Win32Exception error)
        {
            return new Completed(-1, "", $"couldn't run claude-headless ({Shell.WinErrorText(error)}): {config.Tools.ClaudeHeadless}");
        }
    }

    public IReadOnlySet<string> PendingInputs() => Inputs(queue.Pending().Select(j => j.Argv));

    /// <summary>Each <c>--input FILE</c> in the queued jobs' arguments, in full.</summary>
    public static IReadOnlySet<string> Inputs(IEnumerable<IReadOnlyList<string>> argvs)
    {
        var inputs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var argv in argvs)
            for (var i = 0; i < argv.Count - 1; i++)
                if (argv[i] == "--input")
                {
                    try
                    {
                        inputs.Add(Path.GetFullPath(argv[i + 1]));
                    }
                    catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
                    {
                        // not a path this can compare
                    }
                }
        return inputs;
    }
}
