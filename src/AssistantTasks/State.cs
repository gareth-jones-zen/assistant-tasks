using System.Globalization;
using System.Text.Json.Nodes;
using WinBackground;

namespace AssistantTasks;

/// <summary>What the reconciler remembers of a task it started (state.json's <c>tasks</c>, by name).</summary>
public sealed class TaskState
{
    /// <summary>running, needs-you, check-it.</summary>
    public string Phase { get; set; } = "running";
    /// <summary>Why it's in Needs you: questions, session, failed, skipped, vanished, credentials, kind; "" otherwise.</summary>
    public string Why { get; set; } = "";
    public string Kind { get; set; } = "";
    public string Job { get; set; } = "";
    public bool Web { get; set; }
    public string Queued { get; set; } = "";
    public string By { get; set; } = "auto";
    public int Round { get; set; } = 1;
    /// <summary>The output's SHA-256 when a continue job was queued: an output with the same hash isn't a new one.</summary>
    public string? PreviousHash { get; set; }
    /// <summary>The move to Running didn't land: the next pass tries the move again, and never queues it twice.</summary>
    public bool MovePending { get; set; }
    /// <summary>Review items already acted on (a job's failed or skipped item), by id.</summary>
    public List<string> Handled { get; } = [];

    public JsonObject ToJson()
    {
        var o = new JsonObject
        {
            ["phase"] = Phase, ["why"] = Why, ["kind"] = Kind, ["job"] = Job, ["web"] = Web, ["queued"] = Queued, ["by"] = By, ["round"] = Round,
        };
        if (PreviousHash is not null)
            o["previous_hash"] = PreviousHash;
        if (MovePending)
            o["move_pending"] = true;
        if (Handled.Count > 0)
            o["handled"] = new JsonArray(Handled.Select(h => (JsonNode)h).ToArray());
        return o;
    }

    public static TaskState From(JsonObject o)
    {
        var t = new TaskState
        {
            Phase = (string?)o["phase"] ?? "running",
            Why = (string?)o["why"] ?? "",
            Kind = (string?)o["kind"] ?? "",
            Job = (string?)o["job"] ?? "",
            Web = o["web"] is JsonValue w && w.TryGetValue<bool>(out var wb) && wb,
            Queued = (string?)o["queued"] ?? "",
            By = (string?)o["by"] ?? "auto",
            Round = o["round"] is JsonValue r && r.TryGetValue<int>(out var ri) ? ri : 1,
            PreviousHash = (string?)o["previous_hash"],
            MovePending = o["move_pending"] is JsonValue m && m.TryGetValue<bool>(out var mb) && mb,
        };
        foreach (var h in o["handled"] as JsonArray ?? [])
            if ((string?)h is { } id)
                t.Handled.Add(id);
        return t;
    }
}

/// <summary>The reconciler's state file: the tasks it started, its starts (for the daily limit), and whether runs fail.</summary>
public sealed class State
{
    private static readonly CultureInfo En = CultureInfo.InvariantCulture;

    public Dictionary<string, TaskState> Tasks { get; } = new(StringComparer.Ordinal);
    /// <summary>Each start: when, the task, and who (auto or hand); a week's kept.</summary>
    public List<(DateTime At, string Name, string By)> Starts { get; } = [];
    public int Failures { get; set; }
    public string? Notified { get; set; }
    /// <summary>The day the daily limit was last logged as reached (once a day).</summary>
    public string? CapLogged { get; set; }

    public int AutoStartsOn(DateOnly day) => Starts.Count(s => s.By == "auto" && DateOnly.FromDateTime(s.At) == day);

    public static State Load(string path)
    {
        var state = new State();
        JsonObject root;
        try
        {
            root = File.Exists(path) ? JsonNode.Parse(File.ReadAllText(path)) as JsonObject ?? [] : [];
        }
        catch (Exception error) when (error is IOException or System.Text.Json.JsonException)
        {
            root = [];
        }
        foreach (var (name, node) in root["tasks"] as JsonObject ?? [])
            if (node is JsonObject o)
                state.Tasks[name] = TaskState.From(o);
        foreach (var node in root["starts"] as JsonArray ?? [])
            if (node is JsonObject s && DateTime.TryParseExact((string?)s["at"], "yyyy-MM-ddTHH:mm:ss", En, DateTimeStyles.None, out var at))
                state.Starts.Add((at, (string?)s["name"] ?? "", (string?)s["by"] ?? "auto"));
        state.Failures = root["failures"] is JsonValue f && f.TryGetValue<int>(out var fi) ? fi : 0;
        state.Notified = (string?)root["notified"];
        state.CapLogged = (string?)root["cap_logged"];
        return state;
    }

    public void Save(string path, DateTime now)
    {
        Starts.RemoveAll(s => s.At < now.AddDays(-8));
        var root = new JsonObject
        {
            ["tasks"] = new JsonObject(Tasks.OrderBy(t => t.Key, StringComparer.Ordinal).Select(t => KeyValuePair.Create(t.Key, (JsonNode?)t.Value.ToJson()))),
            ["starts"] = new JsonArray(Starts.Select(s => (JsonNode)new JsonObject
            {
                ["at"] = s.At.ToString("yyyy-MM-ddTHH:mm:ss", En), ["name"] = s.Name, ["by"] = s.By,
            }).ToArray()),
        };
        if (Failures > 0)
            root["failures"] = Failures;
        if (Notified is not null)
            root["notified"] = Notified;
        if (CapLogged is not null)
            root["cap_logged"] = CapLogged;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        AtomicFile.Write(path, System.Text.Encoding.UTF8.GetBytes(root.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true })),
            "assistant-tasks' state");
    }
}
