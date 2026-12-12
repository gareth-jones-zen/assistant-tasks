using System.Globalization;
using System.Text.Json.Nodes;
using WinBackground;

namespace AssistantTasks;

/// <summary><c>status</c> and <c>status --json</c>: the tasks by section, what each waits on, today's starts and the
/// limit week, for the session's briefing and right-hand-web. Reads only. Every name and headline is printed with
/// need-to-know terms as [alias].</summary>
public static class Status
{
    private static readonly CultureInfo En = CultureInfo.InvariantCulture;

    public static JsonObject Build(Config config, IInbox inbox, Sensitivity sensitivity, DateTime now, string version)
    {
        var state = State.Load(config.StateFile);
        var problems = new JsonArray();
        InboxList? list = null;
        try
        {
            list = inbox.List();
        }
        catch (InboxException error)
        {
            problems.Add((JsonNode)error.Message);
        }
        if (sensitivity.Problem is not null)
            problems.Add((JsonNode)$"the outbound guard's settings don't read ({sensitivity.Problem}): every task goes without the web");

        var gate = Pause.Read(config.PauseFile).For(Cli.Prog, new DateTimeOffset(now));
        var paused = gate.Holds(Actor.Auto) ? gate.Describe(new DateTimeOffset(now), config.TimeZone) : null;
        var today = DateOnly.FromDateTime(now);
        var started = state.AutoStartsOn(today);
        var week = Usage.Read(config.Limits, now);
        var weekHolds = week is { } w && w.Used >= config.Limits.WeekPercent;

        var tasks = new JsonArray();
        var counts = new Dictionary<string, int>(StringComparer.Ordinal) { ["queued"] = 0, ["running"] = 0, ["needs_you"] = 0, ["check_it"] = 0 };
        var sections = new (string Name, string Key)[]
        {
            (config.Sections.Queued, "queued"), (config.Sections.Running, "running"), (config.Sections.NeedsYou, "needs_you"), (config.Sections.CheckIt, "check_it"),
        };
        foreach (var item in list?.Items ?? [])
        {
            var key = sections.FirstOrDefault(s => s.Name.Equals(item.Section, StringComparison.OrdinalIgnoreCase)).Key;
            if (key is null || TaskItem.From(item) is not { } task)
                continue;
            counts[key]++;
            state.Tasks.TryGetValue(task.Name, out var st);
            string? waits = null;
            if (key == "queued")
            {
                waits = !config.On ? "switched off (on = false)"
                    : paused is not null ? "paused"
                    : st is { Phase: "running", MovePending: true } ? "queued; its move to Running didn't land and is tried again"
                    : task.Kind.Length > 0 && !config.Kinds.Names.Contains(task.Kind) ? $"kind {task.Kind} isn't known"
                    : started >= config.Limits.StartsPerDay ? $"the daily limit ({config.Limits.StartsPerDay} unattended starts)"
                    : weekHolds && !Usage.WithinAWorkingDay(task.WantedBy, today) ? $"the limit week is past {config.Limits.WeekPercent}%"
                    : "the next pass";
            }
            var output = config.OutputPath(task.Name);
            tasks.Add((JsonNode)new JsonObject
            {
                ["name"] = sensitivity.Redact(task.Name),
                ["section"] = item.Section,
                ["n"] = item.N,
                ["headline"] = sensitivity.Redact(task.Headline),
                ["kind"] = task.Kind.Length > 0 ? task.Kind : st?.Kind ?? "",
                ["wanted_by"] = task.WantedBy?.ToString("yyyy-MM-dd", En),
                ["source"] = task.Source,
                ["answers"] = task.Answers.Count,
                ["job"] = st?.Job,
                ["queued"] = st?.Queued is { Length: > 0 } q ? q : null,
                ["by"] = st?.By,
                ["web"] = st?.Job is null ? null : st.Web,
                ["why"] = st?.Why is { Length: > 0 } y ? y : null,
                ["output"] = config.OutputRelative(sensitivity.Redact(task.Name)),
                ["output_exists"] = File.Exists(output),
                ["waits"] = waits,
            });
        }
        var summary = Summary(counts);
        return new JsonObject
        {
            ["tool"] = version,
            ["on"] = config.On,
            ["list"] = config.List,
            ["file"] = list?.File,
            ["summary"] = summary,
            ["counts"] = new JsonObject(counts.Select(c => KeyValuePair.Create(c.Key, (JsonNode?)c.Value))),
            ["paused"] = paused,
            ["today"] = new JsonObject { ["started"] = started, ["limit"] = config.Limits.StartsPerDay },
            ["week"] = week is null ? null : new JsonObject
            {
                ["used"] = week.Used, ["limit"] = config.Limits.WeekPercent, ["read"] = week.Read.ToString("yyyy-MM-ddTHH:mm:ss", En),
                ["resets"] = week.Resets.ToString("yyyy-MM-ddTHH:mm:ss", En), ["from"] = week.From, ["holding"] = weekHolds,
            },
            ["tasks"] = tasks,
            ["problems"] = problems,
        };
    }

    /// <summary>"2 to check, 1 needs you, 1 running, 1 queued" (only what's there), or "none".</summary>
    public static string Summary(IReadOnlyDictionary<string, int> counts)
    {
        var parts = new List<string>();
        if (counts["check_it"] > 0)
            parts.Add($"{counts["check_it"]} to check");
        if (counts["needs_you"] > 0)
            parts.Add($"{counts["needs_you"]} need{(counts["needs_you"] == 1 ? "s" : "")} you");
        if (counts["running"] > 0)
            parts.Add($"{counts["running"]} running");
        if (counts["queued"] > 0)
            parts.Add($"{counts["queued"]} queued");
        return parts.Count == 0 ? "none" : string.Join(", ", parts);
    }

    public static void Print(JsonObject status, TextWriter output)
    {
        output.WriteLine($"Tasks: {status["summary"]}{((bool)status["on"]! ? "" : " (switched off: on = false)")}");
        var today = status["today"]!;
        var line = $"Today: {today["started"]} of {today["limit"]} unattended starts";
        if (status["week"] is JsonObject week)
            line += $"; limit week {((double)week["used"]!).ToString("0", En)}% used ({week["from"]}, read {DateTime.Parse((string)week["read"]!, En):ddd HH:mm})"
                    + ((bool)week["holding"]! ? $", past {week["limit"]}%: only tasks wanted within a working day start" : "");
        else
            line += "; limit week: no reading (skipped)";
        output.WriteLine(line);
        if ((string?)status["paused"] is { } paused)
            output.WriteLine(char.ToUpperInvariant(paused[0]) + paused[1..] + ": a pass starts and moves nothing.");
        foreach (var problem in status["problems"]!.AsArray())
            output.WriteLine($"Problem: {problem}");
        foreach (var group in status["tasks"]!.AsArray().OfType<JsonObject>().GroupBy(t => (string)t["section"]!))
        {
            output.WriteLine(group.Key);
            foreach (var t in group)
            {
                var bits = new List<string>();
                if ((string?)t["kind"] is { Length: > 0 } kind)
                    bits.Add(kind);
                if ((string?)t["wanted_by"] is { } wanted)
                    bits.Add($"wanted by {wanted}");
                if ((string?)t["job"] is { } job && (string?)t["queued"] is { Length: >= 16 } queued)
                    bits.Add($"{job} queued {queued[..10]} {queued[11..16]}");
                if (t["web"] is JsonValue web && !web.GetValue<bool>() && (string?)t["job"] is not null)
                    bits.Add("no web");
                if ((string?)t["why"] is { } why)
                    bits.Add(why);
                if ((int)t["answers"]! > 0)
                    bits.Add($"{t["answers"]} answer(s)");
                if ((bool)t["output_exists"]!)
                    bits.Add((string)t["output"]!);
                if ((string?)t["waits"] is { } waits)
                    bits.Add($"waits: {waits}");
                output.WriteLine($"  {t["n"],3}. {t["name"]}  ({string.Join("; ", bits)})");
            }
        }
    }
}
