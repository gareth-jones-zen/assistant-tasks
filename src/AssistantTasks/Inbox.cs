using System.Text.Json.Nodes;
using WinBackground;

namespace AssistantTasks;

/// <summary>One open item of the tasks' list, as md-inbox's <c>list --json</c> gives it.</summary>
public sealed record InboxItem(int N, string Section, string? Date, string? Tag, string? Title, string Text,
    IReadOnlyList<string> Subitems, string Markdown);

/// <summary>The tasks' list as read: its file (relative, with '/'), its sections, its open items.</summary>
public sealed record InboxList(string Name, string File, IReadOnlyList<string> Sections, IReadOnlyList<InboxItem> Items);

/// <summary>What a move did: md-inbox's exit code (0 done; 3 saved but not committed: never run again) and what it said.</summary>
public sealed record MoveResult(int ExitCode, string Output)
{
    public bool Saved => ExitCode is 0 or 3;
}

/// <summary>The tasks' list: md-inbox in the real tool, a fake in tests.</summary>
public interface IInbox
{
    /// <summary>The list's open items. Throws InboxException when md-inbox can't give them.</summary>
    InboxList List();

    /// <summary>md-inbox move LIST N --section S --note T.</summary>
    MoveResult Move(int n, string section, string note);
}

public sealed class InboxException(string message) : Exception(message);

/// <summary>md-inbox, run as a program: <c>list LIST --json</c> and <c>move LIST N --section S --note T</c> (md-inbox 0.9.5).</summary>
public sealed class MdInbox(Config config, Func<string, IReadOnlyList<string>, string, Completed> run) : IInbox
{
    public static readonly TimeSpan Timeout = TimeSpan.FromMinutes(2);

    /// <summary>Runs a program with no window, UTF-8 both ways, in a folder.</summary>
    public static Completed Run(string program, IReadOnlyList<string> args, string folder) =>
        Shell.Run(program, args, Timeout, workingDirectory: folder, utf8: true);

    private IReadOnlyList<string> Args(params string[] rest) =>
        config.Tools.MdInboxConfig is { } c ? ["--config", c, .. rest] : rest;

    public InboxList List()
    {
        Completed done;
        try
        {
            done = run(config.Tools.MdInbox, Args("list", config.List, "--json"), config.Dir);
        }
        catch (System.ComponentModel.Win32Exception error)
        {
            throw new InboxException($"couldn't run md-inbox ({Shell.WinErrorText(error)}): {config.Tools.MdInbox}");
        }
        if (done.ExitCode != 0)
            throw new InboxException($"md-inbox list {config.List} exited {done.ExitCode}: {FirstLine(done.StandardError, done.StandardOutput)}");
        return Parse(done.StandardOutput, config.List);
    }

    public MoveResult Move(int n, string section, string note)
    {
        Completed done;
        try
        {
            done = run(config.Tools.MdInbox, Args("move", config.List, n.ToString(System.Globalization.CultureInfo.InvariantCulture),
                "--section", section, "--note", note), config.Dir);
        }
        catch (System.ComponentModel.Win32Exception error)
        {
            return new MoveResult(-1, $"couldn't run md-inbox ({Shell.WinErrorText(error)}): {config.Tools.MdInbox}");
        }
        return new MoveResult(done.ExitCode, FirstLine(done.StandardError, done.StandardOutput));
    }

    internal static string FirstLine(params string[] texts) =>
        texts.SelectMany(t => t.Split('\n')).Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0) ?? "(nothing said)";

    /// <summary>md-inbox's <c>list --json</c> for one list (the first in <c>lists</c> named as asked, else the only one).</summary>
    public static InboxList Parse(string json, string name)
    {
        JsonObject root;
        try
        {
            root = JsonNode.Parse(json) as JsonObject ?? throw new InboxException("md-inbox's list --json isn't an object");
        }
        catch (System.Text.Json.JsonException error)
        {
            throw new InboxException($"md-inbox's list --json doesn't read: {error.Message}");
        }
        var lists = root["lists"] as JsonArray ?? throw new InboxException("md-inbox's list --json has no lists");
        var list = lists.OfType<JsonObject>().FirstOrDefault(l => (string?)l["name"] == name)
                   ?? (lists.Count == 1 ? lists[0] as JsonObject : null)
                   ?? throw new InboxException($"md-inbox has no list called {name}");
        var items = new List<InboxItem>();
        foreach (var node in list["items"] as JsonArray ?? [])
        {
            if (node is not JsonObject item || item["closed"] is JsonValue c && c.GetValue<bool>())
                continue;
            items.Add(new InboxItem(
                (int?)item["n"] ?? 0,
                (string?)item["section"] ?? "",
                (string?)item["date"],
                (string?)item["tag"],
                (string?)item["title"],
                (string?)item["text"] ?? "",
                (item["subitems"] as JsonArray ?? []).Select(s => (string?)s ?? "").ToList(),
                (string?)item["markdown"] ?? ""));
        }
        return new InboxList((string?)list["name"] ?? name, (string?)list["file"] ?? $"inbox/{name}.md",
            (list["sections"] as JsonArray ?? []).Select(s => (string?)s ?? "").ToList(), items);
    }
}
