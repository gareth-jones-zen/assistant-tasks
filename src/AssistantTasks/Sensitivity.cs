using System.Text.RegularExpressions;
using BackgroundTools.Outbound;
using WinBackground;

namespace AssistantTasks;

/// <summary>What makes a task sensitive: the owner's direct reports (the team folder's names and the settings'), and the
/// need-to-know terms (the outbound guard's tiers beside the settings file, read through background-tools-lib's
/// Outbound). A term is only ever named by its alias.</summary>
public sealed class Sensitivity
{
    private readonly Regex? people;
    private readonly OutboundGuard? secrets;

    /// <summary>The guard over the owner's tiers; null when there are none, or when they don't read (<see cref="Problem"/>).</summary>
    public OutboundGuard? Guard { get; }

    /// <summary>Why the guard's tiers don't read (the library's message: the file and line, never what's in it); null
    /// when they read or there are none. While set, every task goes without the web.</summary>
    public string? Problem { get; }

    /// <summary>No guard tiers beside the settings at all: no terms to look for.</summary>
    public bool NoTiers { get; }

    public IReadOnlyList<string> Reports { get; }

    public Sensitivity(IReadOnlyList<string> reports, bool firstNames, OutboundGuard? guard, string? problem, bool noTiers, OutboundGuard? secrets)
    {
        Reports = reports;
        Guard = guard;
        Problem = problem;
        NoTiers = noTiers;
        this.secrets = guard ?? secrets;
        var words = reports.SelectMany(r => firstNames && r.Contains(' ') ? new[] { r, r.Split(' ')[0] } : [r])
            .Where(w => w.Length >= 2).Distinct(StringComparer.OrdinalIgnoreCase).OrderByDescending(w => w.Length).ToList();
        people = words.Count == 0 ? null : new Regex(@"(?<![\p{L}\p{N}_])(?:" + string.Join("|", words.Select(w => Regex.Escape(w).Replace(@"\ ", @"\s+"))) + @")(?![\p{L}\p{N}_])",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));
    }

    /// <summary>Reads the team folder's names (alex-morgan is Alex Morgan) and the settings' direct_reports, and the
    /// guard's tiers in the settings' folder. Never throws for the tiers: a problem is kept, and logged.</summary>
    public static Sensitivity Load(Config config, Action<string> log)
    {
        var reports = new List<string>(config.DirectReports);
        var team = Path.Combine(config.Folder, config.TeamFolder.Replace('/', '\\'));
        if (Directory.Exists(team))
            foreach (var dir in Directory.EnumerateDirectories(team).Select(Path.GetFileName).OfType<string>().Order(StringComparer.Ordinal))
                if (!dir.StartsWith('.') && !dir.StartsWith('_'))
                    reports.Add(string.Join(' ', dir.Split('-', StringSplitOptions.RemoveEmptyEntries).Select(p => char.ToUpperInvariant(p[0]) + p[1..])));

        OutboundGuard? guard = null;
        string? problem = null;
        var noTiers = !Directory.Exists(config.Dir) || !Directory.EnumerateFiles(config.Dir, GuardTiers.Stem + "*.toml").Any();
        if (!noTiers)
        {
            try
            {
                guard = OutboundGuard.LoadFolder(config.Dir);
            }
            catch (OutboundGuardException error)
            {
                problem = error.Message;
                log($"outbound guard: its settings don't read ({error.Message}): every task goes without the web, and need-to-know terms aren't checked");
            }
        }
        OutboundGuard? secrets = null;
        if (guard is null)
            secrets = SecretsOnly(config, log);
        return new Sensitivity(reports.Distinct(StringComparer.OrdinalIgnoreCase).ToList(), config.MatchFirstNames, guard, problem, noTiers, secrets);
    }

    /// <summary>With no owner's guard, a guard over the library's own kit tier, for its credential patterns alone: the
    /// tier is written once into the work folder (it holds lists and switches, never a term).</summary>
    private static OutboundGuard? SecretsOnly(Config config, Action<string> log)
    {
        try
        {
            var folder = Path.Combine(config.WorkFolder, "guard");
            var file = Path.Combine(folder, GuardTiers.Stem + "-kit.toml");
            if (!File.Exists(file) || File.ReadAllText(file) != OutboundGuard.KitTierText)
            {
                Directory.CreateDirectory(folder);
                AtomicFile.Write(file, System.Text.Encoding.UTF8.GetBytes(OutboundGuard.KitTierText), "the credential check's settings");
            }
            return OutboundGuard.Load([new GuardTier(GuardTiers.Kit, file)]);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or OutboundGuardException)
        {
            log($"credential check: couldn't set up the library's patterns ({error.Message}): outputs aren't checked for credentials");
            return null;
        }
    }

    /// <summary>The direct reports a text names (each once, as the settings or folder spell them).</summary>
    public IReadOnlyList<string> ReportsIn(string text)
    {
        if (people is null || text.Length == 0)
            return [];
        var found = new List<string>();
        try
        {
            foreach (Match m in people.Matches(text))
            {
                var who = Reports.FirstOrDefault(r => string.Equals(Regex.Replace(m.Value, @"\s+", " "), r, StringComparison.OrdinalIgnoreCase))
                          ?? Reports.FirstOrDefault(r => r.Split(' ')[0].Equals(m.Value, StringComparison.OrdinalIgnoreCase)) ?? m.Value;
                if (!found.Contains(who, StringComparer.OrdinalIgnoreCase))
                    found.Add(who);
            }
        }
        catch (RegexMatchTimeoutException)
        {
            found.Add("(a name: the check ran out of time)");
        }
        return found;
    }

    /// <summary>The aliases of the need-to-know terms a text names, each once.</summary>
    public IReadOnlyList<string> TermsIn(string text) =>
        Guard is null ? [] : Guard.FindTerms(text).Select(h => h.Alias).Distinct(StringComparer.Ordinal).ToList();

    /// <summary>Each term, heard form or pattern as [alias]: for anything logged, printed or put in a review item.</summary>
    public string Redact(string? text) => Guard is null ? text ?? "" : Guard.Redact(text);

    /// <summary>The credentials in a text, as the guard's safe labels ("secret-1: a GitHub token (body line 3)"); null
    /// when there's no pattern set to check with.</summary>
    public IReadOnlyList<string>? CredentialsIn(string text)
    {
        if (secrets is null)
            return null;
        var verdict = secrets.Check(new OutboundMessage { Tool = Cli.Prog, Channel = "folder", Body = text, By = Actor.Auto });
        return verdict.Findings.Where(f => f.Kind == FindingKind.Secret || f.Kind == FindingKind.Guard).Select(f => f.Label).ToList();
    }
}
