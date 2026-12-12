using System.Globalization;
using System.Text.Json.Nodes;

namespace AssistantTasks;

/// <summary>How much of the plan's limit week is used, as last read: the percentage, when it was read, when the week
/// resets, and where it came from (claude-usage's report, or a statusline's record).</summary>
public sealed record WeekReading(double Used, DateTime Read, DateTime Resets, string From);

/// <summary>The weekly headroom guard's reading. claude-usage writes the plan's limit week into its report
/// (<c>limit_week.used</c>, <c>used_read</c>, <c>next</c>); a statusline may keep a fresher record (<c>rate_limits.seven_day</c>).
/// Neither there, or neither for this week: no reading, and the guard is skipped.</summary>
public static class Usage
{
    private static readonly CultureInfo En = CultureInfo.InvariantCulture;

    public static WeekReading? Read(Limits limits, DateTime now, Action<string>? log = null)
    {
        var readings = new List<WeekReading>();
        if (limits.UsageFile is { } report && FromReport(report, log) is { } r)
            readings.Add(r);
        if (limits.StatuslineFile is { } statusline && FromStatusline(statusline, log) is { } s)
            readings.Add(s);
        return readings.Where(x => x.Resets > now).OrderByDescending(x => x.Read).FirstOrDefault();
    }

    /// <summary>claude-usage's report: <c>limit_week</c> with <c>used</c> and <c>used_read</c> (local times, no offset).</summary>
    internal static WeekReading? FromReport(string path, Action<string>? log)
    {
        try
        {
            if (!File.Exists(path))
                return null;
            var week = (JsonNode.Parse(File.ReadAllText(path)) as JsonObject)?["limit_week"] as JsonObject;
            if (week?["used"] is not JsonValue used || !used.TryGetValue<double>(out var percent))
                return null;
            if (!DateTime.TryParse((string?)week["used_read"], En, DateTimeStyles.None, out var read)
                || !DateTime.TryParse((string?)week["next"], En, DateTimeStyles.None, out var next))
                return null;
            return new WeekReading(percent, read, next, "claude-usage");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidOperationException or FormatException)
        {
            log?.Invoke($"weekly headroom: claude-usage's report doesn't read ({error.Message}); not used");
            return null;
        }
    }

    /// <summary>A statusline's record: <c>{"read_at": s, "rate_limits": {"seven_day": {"resets_at": s, "used_percentage": n}}}</c>
    /// (epoch seconds; without read_at, the file's time).</summary>
    internal static WeekReading? FromStatusline(string path, Action<string>? log)
    {
        try
        {
            if (!File.Exists(path))
                return null;
            var root = JsonNode.Parse(File.ReadAllText(path)) as JsonObject;
            var week = root?["rate_limits"]?["seven_day"] as JsonObject;
            if (week?["used_percentage"] is not JsonValue used || !used.TryGetValue<double>(out var percent)
                || week["resets_at"] is not JsonValue resets || !resets.TryGetValue<long>(out var resetsAt))
                return null;
            var read = root!["read_at"] is JsonValue ra && ra.TryGetValue<long>(out var readAt)
                ? DateTimeOffset.FromUnixTimeSeconds(readAt).LocalDateTime
                : File.GetLastWriteTime(path);
            return new WeekReading(percent, read, DateTimeOffset.FromUnixTimeSeconds(resetsAt).LocalDateTime, "statusline");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidOperationException or FormatException)
        {
            log?.Invoke($"weekly headroom: the statusline's record doesn't read ({error.Message}); not used");
            return null;
        }
    }

    /// <summary>Whether wanted-by is within a working day: on or before the next working day (Monday to Friday) after
    /// today, so Friday's "wanted Monday" counts, and anything overdue does.</summary>
    public static bool WithinAWorkingDay(DateOnly? wantedBy, DateOnly today)
    {
        if (wantedBy is not { } wanted)
            return false;
        var next = today.AddDays(1);
        while (next.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
            next = next.AddDays(1);
        return wanted <= next;
    }
}
