using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace TenantManager.Api.Observer;

/// <summary>
/// The sync windows of the AppProject, evaluated as Argo CD v3.6.7 does
/// (<c>pkg/apis/application/v1alpha1/types.go</c>: Matches, CanSync, active).
/// <para>
/// They are read from the project because the Application does not say it: when a window stops an
/// automatic sync the controller only writes a line in its log ("Sync prevented by sync window",
/// <c>controller/appcontroller.go</c>), and the Application stays OutOfSync without a condition. The
/// one trace on the Application is the message of a sync that was already running
/// (<see cref="ApplicationState.BlockedByWindow"/>).
/// </para>
/// A window that cannot be read is an error, never an open window.
/// </summary>
public sealed partial class SyncWindows
{
    private readonly IReadOnlyList<Window> _windows;

    private SyncWindows(IReadOnlyList<Window> windows) => _windows = windows;

    public static SyncWindows None { get; } = new([]);

    private sealed record Window(string Kind, string Schedule, string Duration, bool ManualSync, string? TimeZone, bool And,
        string[] Applications, string[] Clusters, string[] Namespaces);

    /// <summary>From an AppProject, as the Kubernetes API returns it.</summary>
    public static SyncWindows Parse(JsonElement project)
    {
        static bool Flag(JsonElement e, string name) => ApplicationState.Child(e, name).ValueKind == JsonValueKind.True;
        static string[] Names(JsonElement e, string name) => ApplicationState.Items(e, name).Select(n => n.GetString() ?? "").ToArray();
        return new SyncWindows(ApplicationState.Items(ApplicationState.Child(project, "spec"), "syncWindows")
            .Select(w => new Window(ApplicationState.Str(w, "kind") ?? "", ApplicationState.Str(w, "schedule") ?? "",
                ApplicationState.Str(w, "duration") ?? "", Flag(w, "manualSync"), ApplicationState.Str(w, "timeZone"), Flag(w, "andOperator"),
                Names(w, "applications"), Names(w, "clusters"), Names(w, "namespaces")))
            .ToList());
    }

    /// <summary>
    /// Whether the two Applications of one tenant have the same windows, each in its own project. The windows that match
    /// them count, not the names in them: a window that names <c>tenant-x</c> in both projects matches nothing in that of
    /// the products, whose Application is <c>tenant-x--product</c>.
    /// </summary>
    public bool SameFor(ApplicationState app, SyncWindows other, ApplicationState otherApp) => Of(app).SetEquals(other.Of(otherApp));

    /// <summary>The windows that match an Application, without what they match it by.</summary>
    private HashSet<(string, string, string, bool, string)> Of(ApplicationState app) =>
        _windows.Where(w => Matches(w, app)).Select(w => (w.Kind, w.Schedule, w.Duration, w.ManualSync, string.IsNullOrEmpty(w.TimeZone) ? "UTC" : w.TimeZone)).ToHashSet();

    /// <summary>Whether a new sync of the Application may start now, automatic or manual.</summary>
    public bool CanSync(ApplicationState app, bool manual, DateTimeOffset now)
    {
        var mine = _windows.Where(w => Matches(w, app)).Select(w => (Window: w, Active: IsActive(w, now))).ToList();
        var denies = mine.Where(w => w.Active && w.Window.Kind == "deny").ToList();
        if (denies.Count > 0)
        {
            return manual && denies.All(w => w.Window.ManualSync);
        }
        var allows = mine.Where(w => w.Window.Kind == "allow").ToList();
        return allows.Count == 0 || allows.Any(w => w.Active) || (manual && allows.All(w => w.Window.ManualSync));
    }

    private static bool Matches(Window w, ApplicationState app)
    {
        static bool Any(string[] patterns, params string?[] texts) => patterns.Any(p => texts.Any(t => !string.IsNullOrEmpty(t) && Glob(p).IsMatch(t)));
        var checks = new List<bool>();
        if (w.Applications.Length > 0)
        {
            checks.Add(Any(w.Applications, app.Name));
        }
        if (w.Clusters.Length > 0)
        {
            checks.Add(Any(w.Clusters, app.DestinationName, app.DestinationServer));
        }
        if (w.Namespaces.Length > 0)
        {
            checks.Add(Any(w.Namespaces, app.DestinationNamespace));
        }
        return checks.Count > 0 && (w.And ? checks.All(c => c) : checks.Any(c => c));
    }

    private static Regex Glob(string pattern)
    {
        if (pattern.IndexOfAny(['[', ']', '{', '}', '\\']) >= 0)
        {
            throw new FormatException($"sync window: pattern {pattern} uses a syntax that is not read here (only * and ?)");
        }
        return new Regex("^" + Regex.Escape(pattern).Replace("\\*", ".*", StringComparison.Ordinal).Replace("\\?", ".", StringComparison.Ordinal) + "\\z",
            RegexOptions.CultureInvariant | RegexOptions.Singleline);
    }

    /// <summary>Active when it started less than its duration ago. The schedule is read in the window's time zone, with today's offset.</summary>
    private static bool IsActive(Window w, DateTimeOffset now)
    {
        var schedule = Cron.Parse(w.Schedule);
        var duration = ParseDuration(w.Duration);
        var local = now.UtcDateTime + OffsetOf(w.TimeZone, now);
        var from = local - duration;
        for (var start = new DateTime(from.Year, from.Month, from.Day, from.Hour, from.Minute, 0); start < local; start = start.AddMinutes(1))
        {
            if (start > from && schedule.Matches(start))
            {
                return true;
            }
        }
        // A schedule that never comes: robfig/cron answers the zero time, which is before now, so for
        // Argo CD the window is always active.
        return !Enumerable.Range(0, 5 * 366).Any(d => schedule.MatchesDay(local.Date.AddDays(d)));
    }

    private static TimeSpan OffsetOf(string? zone, DateTimeOffset now) =>
        !string.IsNullOrEmpty(zone) && TimeZoneInfo.TryFindSystemTimeZoneById(zone, out var found) ? found.GetUtcOffset(now) : TimeSpan.Zero;

    /// <summary>A duration of Go: <c>1h30m</c>, <c>45m</c>, <c>90s</c>.</summary>
    private static TimeSpan ParseDuration(string text)
    {
        var parts = DurationPattern().Match(text);
        if (!parts.Success || text.Length == 0)
        {
            throw new FormatException($"sync window: duration '{text}' is not valid");
        }
        double Part(string name) => parts.Groups[name] is { Success: true } g ? double.Parse(g.Value, CultureInfo.InvariantCulture) : 0;
        return TimeSpan.FromHours(Part("h")) + TimeSpan.FromMinutes(Part("m")) + TimeSpan.FromSeconds(Part("s"));
    }

    [GeneratedRegex(@"^(?:(?<h>\d+(?:\.\d+)?)h)?(?:(?<m>\d+(?:\.\d+)?)m)?(?:(?<s>\d+(?:\.\d+)?)s)?\z", RegexOptions.CultureInvariant)]
    private static partial Regex DurationPattern();

    /// <summary>The five fields of robfig/cron: lists, ranges, steps, <c>?</c>, names of months and days (0 to 6).</summary>
    private sealed record Cron(ulong Minute, ulong Hour, ulong Dom, ulong Month, ulong Dow)
    {
        private const ulong Star = 1UL << 63;
        private static readonly string[] Months = ["", "jan", "feb", "mar", "apr", "may", "jun", "jul", "aug", "sep", "oct", "nov", "dec"];
        private static readonly string[] Days = ["sun", "mon", "tue", "wed", "thu", "fri", "sat"];

        public static Cron Parse(string text)
        {
            var f = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            return f.Length == 5
                ? new Cron(Field(f[0], 0, 59), Field(f[1], 0, 23), Field(f[2], 1, 31), Field(f[3], 1, 12, Months), Field(f[4], 0, 6, Days))
                : throw new FormatException($"sync window: schedule '{text}' does not have five fields");
        }

        private static bool Has(ulong bits, int n) => (bits & (1UL << n)) != 0;

        public bool Matches(DateTime t) => Has(Minute, t.Minute) && Has(Hour, t.Hour) && MatchesDay(t);

        public bool MatchesDay(DateTime t)
        {
            if (!Has(Month, t.Month))
            {
                return false;
            }
            var (dom, dow) = (Has(Dom, t.Day), Has(Dow, (int)t.DayOfWeek));
            // With both days restricted either one is enough.
            return (Dom & Star) != 0 || (Dow & Star) != 0 ? dom && dow : dom || dow;
        }

        private static ulong Field(string text, int min, int max, string[]? names = null)
        {
            ulong bits = 0;
            foreach (var expression in text.Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                var stepped = expression.Split('/');
                var range = stepped[0].Split('-');
                var star = range[0] is "*" or "?";
                var low = star ? min : Number(range[0]);
                var high = star ? max : range.Length == 2 ? Number(range[1]) : low;
                var step = stepped.Length == 2 ? Number(stepped[1]) : 1;
                if (stepped.Length == 2 && range.Length == 1)
                {
                    high = max; // "N/step" means "N-max/step"
                }
                if (stepped.Length > 2 || range.Length > 2 || low < min || high > max || low > high || step < 1)
                {
                    throw Bad();
                }
                for (var n = low; n <= high; n += step)
                {
                    bits |= 1UL << n;
                }
                bits |= star && step == 1 ? Star : 0;
            }
            return bits == 0 ? throw Bad() : bits;

            int Number(string s) => names is not null && s.Length > 0 && Array.IndexOf(names, s.ToLowerInvariant()) is >= 0 and var named
                ? named
                : int.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : throw Bad();
            FormatException Bad() => new($"sync window: field '{text}' of a schedule is not valid");
        }
    }
}
