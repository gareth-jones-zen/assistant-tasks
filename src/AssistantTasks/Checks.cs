using System.Text;
using System.Text.RegularExpressions;
using BackgroundTools.Frontmatter;

namespace AssistantTasks;

/// <summary>A job's output as the reconciler reads it: its questions, its sources and its data-sensitivity line.</summary>
public sealed record TaskOutput(string Text, IReadOnlyList<string> Questions, IReadOnlyList<string> Sources, string DataSensitivity, string Kind)
{
    private static readonly HashSet<string> Nothing = new(StringComparer.OrdinalIgnoreCase) { "", "none", "nothing", "n/a", "na", "-", "no", "[]" };

    public static TaskOutput Read(string text)
    {
        var header = Frontmatter.Read(text);
        var questions = Items(header, "questions");
        if (questions.Count == 0)
            questions = Section(header.Body, "questions");
        var sources = Items(header, "sources");
        if (sources.Count == 0)
            sources = Section(header.Body, "sources");
        return new TaskOutput(text, questions, sources, header.Get("data-sensitivity").Trim(), header.Get("kind").Trim().ToLowerInvariant());
    }

    /// <summary>A header list, however the job wrote it: a YAML list, a JSON list, or items joined with "; ".</summary>
    private static List<string> Items(FrontmatterHeader header, string key)
    {
        var items = new List<string>();
        foreach (var raw in header.List(key))
        {
            var item = raw.Trim();
            if (item.StartsWith('[') && item.EndsWith(']'))
            {
                try
                {
                    if (System.Text.Json.Nodes.JsonNode.Parse(item) is System.Text.Json.Nodes.JsonArray array)
                    {
                        items.AddRange(array.Select(n => n?.ToString() ?? ""));
                        continue;
                    }
                }
                catch (System.Text.Json.JsonException)
                {
                    // not JSON: taken as written
                }
            }
            items.AddRange(item.Split("; "));
        }
        return items.Select(i => Unquote(i.Trim())).Where(i => !Nothing.Contains(i)).ToList();
    }

    private static string Unquote(string text) =>
        text.Length >= 2 && (text[0] == '"' && text[^1] == '"' || text[0] == '\'' && text[^1] == '\'') ? text[1..^1].Trim() : text;

    /// <summary>A "## Questions" (or "QUESTIONS:") section's bullets, when the header has none.</summary>
    private static List<string> Section(string body, string name)
    {
        var lines = body.Replace("\r\n", "\n").Split('\n');
        var found = new List<string>();
        var inside = false;
        foreach (var line in lines)
        {
            var heading = Regex.Match(line, @"^\s{0,3}(?:#{1,6}\s+(.+?)\s*:?\s*$|([A-Z][A-Z ]+):\s*$)");
            if (heading.Success)
            {
                var title = (heading.Groups[1].Success ? heading.Groups[1].Value : heading.Groups[2].Value).Trim().TrimEnd(':');
                inside = title.Equals(name, StringComparison.OrdinalIgnoreCase);
                continue;
            }
            if (inside && Regex.Match(line, @"^\s*(?:[-*+]|\d+[.)])\s+(.+)$") is { Success: true } bullet)
                found.Add(bullet.Groups[1].Value.Trim());
        }
        return found.Where(i => !Nothing.Contains(i)).ToList();
    }
}

/// <summary>The mechanical checks' results on one output.</summary>
public sealed record CheckResult
{
    public int SourcesCount { get; init; }
    public int FilesFound { get; init; }
    public IReadOnlyList<string> FilesMissing { get; init; } = [];
    public IReadOnlyList<string> FilesOutside { get; init; } = [];
    public int Urls { get; init; }
    /// <summary>Research only: sources with neither a folder file nor a URL.</summary>
    public int Unsourced { get; init; }
    public bool ResearchWithoutSources { get; init; }
    public int QuotesChecked { get; init; }
    /// <summary>"research/a.md: \"the first words of the quote...\"" (redacted).</summary>
    public IReadOnlyList<string> QuotesNotFound { get; init; } = [];
    /// <summary>The guard's labels; null when there was nothing to check with.</summary>
    public IReadOnlyList<string>? Credentials { get; init; }
    public IReadOnlyList<string> Reports { get; init; } = [];
    public IReadOnlyList<string> TermAliases { get; init; } = [];
    public bool TermsUnchecked { get; init; }
    /// <summary>The data-sensitivity value the check wrote, or null when it wrote none.</summary>
    public string? SensitivitySet { get; init; }
    public string ExistingSensitivity { get; init; } = "";

    public bool HasCredentials => Credentials is { Count: > 0 };

    public int Problems => FilesMissing.Count + FilesOutside.Count + Unsourced + (ResearchWithoutSources ? 1 : 0) + QuotesNotFound.Count
                           + (Credentials?.Count ?? 0);

    /// <summary>One line each, safe to print (no term, no credential): for the item's note, the review item and the log.</summary>
    public IReadOnlyList<string> Lines()
    {
        var lines = new List<string>();
        lines.Add(SourcesCount == 0
            ? ResearchWithoutSources ? "no SOURCES: a research task needs one for each claim" : "no SOURCES listed"
            : $"{SourcesCount} source(s): {FilesFound} folder file(s) found, {Urls} URL(s)");
        if (FilesMissing.Count > 0)
            lines.Add($"not in the folder: {string.Join(", ", FilesMissing)}");
        if (FilesOutside.Count > 0)
            lines.Add($"outside the folder: {string.Join(", ", FilesOutside)}");
        if (Unsourced > 0)
            lines.Add($"{Unsourced} source(s) with neither a folder file nor a URL (research: a URL for each external claim)");
        if (QuotesChecked > 0 || QuotesNotFound.Count > 0)
            lines.Add(QuotesNotFound.Count == 0 ? $"{QuotesChecked} quote(s) found word for word" : $"{QuotesNotFound.Count} of {QuotesChecked} quote(s) not found word for word: {string.Join("; ", QuotesNotFound)}");
        lines.Add(Credentials is null ? "credentials: not checked (no patterns)" : Credentials.Count == 0 ? "no credentials" : $"credential pattern(s): {string.Join("; ", Credentials)}");
        if (SensitivitySet is { } set)
            lines.Add($"data-sensitivity set: {set}");
        else if (Reports.Count + TermAliases.Count > 0)
            lines.Add($"data-sensitivity: {ExistingSensitivity} (already marked)");
        if (TermsUnchecked)
            lines.Add("need-to-know terms not checked: the outbound guard's settings don't read");
        return lines;
    }
}

/// <summary>The mechanical checks (the delegated-tasks design, "Checking before it lands"): every folder path in SOURCES
/// exists; every quoted passage attributed to a folder file is found there word for word; no credential pattern; a
/// direct report or a need-to-know term sets data-sensitivity; research: a URL for every source that isn't a folder file.</summary>
public static class Checks
{
    private static readonly Regex Url = new(@"https?://[^\s)\]>""'`]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex PathRx = new(@"(?<![\w./\\:-])((?:\.?/)?(?:[\w.-]+[/\\])+[\w.-]*)|(?<![\w./\\:-])([\w-][\w.-]*\.(?:md|toml|txt|csv|json|ya?ml|pdf|docx|pptx|xlsx))(?![\w/])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex Quote = new(@"[""“]([^""”\n]{15,}?)[""”]", RegexOptions.CultureInvariant);
    private static readonly Regex Ellipsis = new(@"…|\.\.\.|\[[^\]]*\]", RegexOptions.CultureInvariant);
    private static readonly Regex NotWord = new(@"[^\p{L}\p{N} ]+", RegexOptions.CultureInvariant);
    private static readonly Regex Spaces = new(@"\s+", RegexOptions.CultureInvariant);
    private static readonly string[] TextKinds = [".md", ".txt", ".toml", ".csv", ".json", ".yml", ".yaml"];

    /// <summary>Runs every check on an output. <paramref name="folder"/> is the owner's folder.</summary>
    public static CheckResult Run(TaskOutput output, string kind, bool research, string folder, Sensitivity sensitivity)
    {
        var missing = new List<string>();
        var outside = new List<string>();
        int found = 0, urls = 0, unsourced = 0;
        foreach (var source in output.Sources)
        {
            var hasUrl = Url.IsMatch(source);
            if (hasUrl)
                urls++;
            var paths = PathsIn(Url.Replace(source, " "), folder);
            foreach (var (path, exists, inside) in paths)
            {
                if (!inside)
                    outside.Add(path);
                else if (exists)
                {
                    found++;
                }
                else
                    missing.Add(path);
            }
            if (research && !hasUrl && paths.Count == 0)
                unsourced++;
        }

        var (checkedQuotes, notFound) = QuoteCheck(output, folder, sensitivity);
        var reports = sensitivity.ReportsIn(output.Text);
        var terms = sensitivity.TermsIn(output.Text);
        return new CheckResult
        {
            SourcesCount = output.Sources.Count,
            FilesFound = found,
            FilesMissing = missing.Distinct().Select(sensitivity.Redact).ToList(),
            FilesOutside = outside.Distinct().Select(sensitivity.Redact).ToList(),
            Urls = urls,
            Unsourced = unsourced,
            ResearchWithoutSources = research && output.Sources.Count == 0,
            QuotesChecked = checkedQuotes,
            QuotesNotFound = notFound,
            Credentials = sensitivity.CredentialsIn(output.Text),
            Reports = reports,
            TermAliases = terms,
            TermsUnchecked = sensitivity.Problem is not null,
            ExistingSensitivity = output.DataSensitivity,
        };
    }

    /// <summary>The value to write in data-sensitivity, or null when nothing calls for one or the output already has one.</summary>
    public static string? SensitivityWanted(CheckResult result)
    {
        if (!string.IsNullOrWhiteSpace(result.ExistingSensitivity) && !result.ExistingSensitivity.Equals("none", StringComparison.OrdinalIgnoreCase)
            && !result.ExistingSensitivity.Equals("public", StringComparison.OrdinalIgnoreCase))
            return null;
        var words = new List<string>();
        if (result.TermAliases.Count > 0)
            words.Add("need-to-know");
        if (result.Reports.Count > 0)
            words.Add("personnel");
        return words.Count == 0 ? null : string.Join(", ", words);
    }

    /// <summary>The text with <c>data-sensitivity: value</c> in its header: an empty, none or public line replaced, else a
    /// line added before the header's end; a header made when there's none. Line endings kept.</summary>
    public static string WithSensitivity(string text, string value)
    {
        var nl = text.Contains("\r\n") ? "\r\n" : "\n";
        var line = Frontmatter.Line("data-sensitivity", value);
        var lines = text.Split('\n').ToList();
        string Bare(int i) => lines[i].TrimEnd('\r');
        if (lines.Count > 1 && Bare(0).TrimStart('﻿') == "---")
        {
            var end = -1;
            for (var i = 1; i < lines.Count; i++)
                if (Bare(i) == "---")
                {
                    end = i;
                    break;
                }
            if (end > 0)
            {
                for (var i = 1; i < end; i++)
                    if (Regex.IsMatch(Bare(i), @"^data-sensitivity\s*:", RegexOptions.IgnoreCase))
                    {
                        lines[i] = line + (lines[i].EndsWith('\r') ? "\r" : "");
                        return string.Join('\n', lines);
                    }
                lines.Insert(end, line + (nl == "\r\n" ? "\r" : ""));
                return string.Join('\n', lines);
            }
        }
        return "---" + nl + line + nl + "---" + nl + text;
    }

    /// <summary>Folder paths named in a text: (as written, exists, inside the folder). A word with a slash counts only when
    /// it's there, ends in a file's extension or ends with a slash ("and/or" isn't one).</summary>
    public static List<(string Path, bool Exists, bool Inside)> PathsIn(string text, string folder)
    {
        var result = new List<(string, bool, bool)>();
        var root = Path.GetFullPath(folder).TrimEnd('\\', '/');
        foreach (Match m in PathRx.Matches(text))
        {
            var path = (m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value).TrimEnd('.', ',', ';', ':');
            if (path.StartsWith("./", StringComparison.Ordinal))
                path = path[2..];
            if (path.Length == 0 || result.Any(r => r.Item1 == path))
                continue;
            var full = Path.GetFullPath(Path.Combine(root, path.Replace('/', '\\')));
            var inside = full.Equals(root, StringComparison.OrdinalIgnoreCase) || full.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase);
            var exists = inside && (File.Exists(full) || Directory.Exists(full));
            var looksLikeOne = exists || path.EndsWith('/') || path.EndsWith('\\') || Regex.IsMatch(Path.GetFileName(path.TrimEnd('/', '\\')), @"\.[A-Za-z0-9]{1,6}$");
            if (!looksLikeOne)
                continue;
            result.Add((path, exists, inside));
        }
        return result;
    }

    /// <summary>Every quoted passage on a line (or in a block quote) that names a folder file, looked for in that file:
    /// case, punctuation and apostrophes aside, word for word. Passages of fewer than four words are left alone.</summary>
    internal static (int Checked, List<string> NotFound) QuoteCheck(TaskOutput output, string folder, Sensitivity sensitivity)
    {
        var body = Frontmatter.Read(output.Text).Body.Replace("\r\n", "\n");
        var units = new List<(List<string> Quotes, string Context)>();
        var lines = body.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            if (lines[i].TrimStart().StartsWith('>'))
            {
                var block = new List<string>();
                var j = i;
                for (; j < lines.Length && lines[j].TrimStart().StartsWith('>'); j++)
                    block.Add(lines[j].TrimStart().TrimStart('>').Trim());
                var next = j < lines.Length ? lines[j] : "";
                var attribution = string.Join("\n", block.Where(b => PathsIn(Url.Replace(b, " "), folder).Count > 0)) + "\n" + next;
                var said = string.Join(" ", block.Where(b => PathsIn(Url.Replace(b, " "), folder).Count == 0));
                units.Add(([said.Trim().Trim('"', '“', '”')], attribution));
                units.Add((Quote.Matches(said).Select(q => q.Groups[1].Value).ToList(), attribution));
                i = j - 1;
                continue;
            }
            units.Add((Quote.Matches(lines[i]).Select(q => q.Groups[1].Value).ToList(), lines[i]));
        }
        foreach (var source in output.Sources)
            units.Add((Quote.Matches(source).Select(q => q.Groups[1].Value).ToList(), source));

        var texts = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        string? Flat(string path)
        {
            if (texts.TryGetValue(path, out var t))
                return t;
            var full = Path.Combine(folder, path.Replace('/', '\\'));
            t = File.Exists(full) && TextKinds.Contains(Path.GetExtension(full), StringComparer.OrdinalIgnoreCase)
                ? " " + Norm(File.ReadAllText(full, Encoding.UTF8)) + " "
                : null;
            texts[path] = t;
            return t;
        }
        var count = 0;
        var notFound = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (quotes, context) in units)
        {
            var files = PathsIn(Url.Replace(context, " "), folder).Where(p => p.Exists && p.Inside).Select(p => p.Path).Where(p => Flat(p) is not null).ToList();
            if (files.Count == 0)
                continue;
            foreach (var quote in quotes)
            {
                var fragments = Ellipsis.Split(quote).Select(Norm).Where(f => f.Split(' ').Length >= 4).ToList();
                if (fragments.Count == 0 || !seen.Add(string.Join("|", fragments) + "@" + string.Join("|", files)))
                    continue;
                count++;
                if (!files.Any(f => fragments.All(fr => Flat(f)!.Contains(" " + fr + " ", StringComparison.Ordinal))))
                {
                    var shown = quote.Trim();
                    if (shown.Length > 60)
                        shown = shown[..57].TrimEnd() + "...";
                    notFound.Add($"{sensitivity.Redact(string.Join(" or ", files))}: \"{sensitivity.Redact(shown)}\"");
                }
            }
        }
        return (count, notFound);
    }

    /// <summary>Lower case, apostrophes dropped, punctuation to spaces, spaces collapsed (as meeting-summaries' quote
    /// check reads a transcript).</summary>
    public static string Norm(string text)
    {
        text = text.ToLowerInvariant().Replace("’", "").Replace("‘", "").Replace("'", "");
        text = NotWord.Replace(text, " ");
        return Spaces.Replace(text, " ").Trim();
    }
}
