using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace AssistantTasks;

/// <summary>A task as its item says it: its name (date and headline slug, also its output's file name), its kind
/// (<c>kind: compare</c>; "" when it names none), wanted-by (the tag's date), where it came from (<c>from: phone</c>),
/// and the answers given to its questions so far.</summary>
public sealed record TaskItem(InboxItem Item, string Name, string Headline, string Kind, DateOnly? WantedBy, string Source,
    IReadOnlyList<string> Answers)
{
    private static readonly Regex KindRx = new(@"(?<![\w-])kind:\s*\**\s*([A-Za-z][A-Za-z0-9-]*)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex FromRx = new(@"(?<![\w-])from:\s*\**\s*([^\s·,;*]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex AnswerRx = new(@"(?<![\w-])Answer:\s*(.+)$", RegexOptions.Singleline | RegexOptions.CultureInvariant);
    private static readonly Regex TagRx = new(@"^\s*\[[^\]]*\]\s*", RegexOptions.CultureInvariant);

    /// <summary>Reads an item: null when it has no date or no headline to name it by.</summary>
    public static TaskItem? From(InboxItem item)
    {
        if (item.Date is not { Length: > 0 } date)
            return null;
        var headline = HeadlineOf(item);
        var slug = Slug(headline);
        if (slug.Length == 0)
            return null;
        var answers = item.Subitems.Select(s => AnswerRx.Match(s)).Where(m => m.Success).Select(m => m.Groups[1].Value.Trim()).ToList();
        return new TaskItem(item, $"{date}-{slug}", headline, KindOf(item.Text), WantedByOf(item.Tag), FromRx.Match(item.Text) is { Success: true } f ? f.Groups[1].Value : "",
            answers);
    }

    /// <summary>The headline: the item's title, else its first bold text, without the tag and the closing full stop.</summary>
    public static string HeadlineOf(InboxItem item)
    {
        var title = item.Title;
        if (string.IsNullOrWhiteSpace(title))
        {
            var bold = Regex.Matches(item.Text, @"\*\*(.+?)\*\*").Select(m => m.Groups[1].Value)
                .FirstOrDefault(b => !Regex.IsMatch(b, @"^\s*\d{4}-\d{2}-\d{2}:?\s*$"));
            title = bold ?? "";
        }
        title = TagRx.Replace(title, "");
        return title.Trim().TrimEnd('.', '!', '?', ' ').Trim();
    }

    /// <summary>The item's own <c>kind:</c>, lower case, or "".</summary>
    public static string KindOf(string text) => KindRx.Match(text) is { Success: true } m ? m.Groups[1].Value.ToLowerInvariant() : "";

    /// <summary>A file name part, as claude-headless's <c>{x:slug}</c> makes one: lower case, apostrophes dropped, anything that
    /// isn't a letter or digit a hyphen, at most 50 characters.</summary>
    public static string Slug(string text)
    {
        var lower = text.Normalize(NormalizationForm.FormC).ToLowerInvariant().Replace("'", "").Replace("’", "").Replace("‘", "");
        var sb = new StringBuilder();
        foreach (var c in lower)
            sb.Append(char.IsLetterOrDigit(c) ? c : '-');
        var slug = Regex.Replace(sb.ToString(), "-{2,}", "-").Trim('-');
        if (slug.Length > 50)
            slug = slug[..50].TrimEnd('-');
        return slug;
    }

    private static readonly string[] DateFormats =
    [
        "yyyy-MM-dd", "d MMM yyyy", "d MMMM yyyy", "ddd d MMM yyyy", "ddd d MMMM yyyy", "dddd d MMM yyyy", "dddd d MMMM yyyy",
        "ddd, d MMM yyyy",
    ];

    /// <summary>The date in a tag such as <c>Task, Mon 14 Dec 2026</c> (after its comma), or null.</summary>
    public static DateOnly? WantedByOf(string? tag)
    {
        if (tag is null)
            return null;
        var comma = tag.IndexOf(',');
        if (comma < 0)
            return null;
        var text = Regex.Replace(tag[(comma + 1)..].Trim().TrimEnd('.'), @"\s+", " ");
        if (DateOnly.TryParseExact(text, DateFormats, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out var d))
            return d;
        // A day name that doesn't match the date ("Tue 14 Dec 2026") is a slip: the date wins.
        var dateOnly = Regex.Replace(text, @"^[A-Za-z]+,?\s+(?=\d)", "");
        return dateOnly != text && DateOnly.TryParseExact(dateOnly, DateFormats, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out d) ? d : null;
    }
}
