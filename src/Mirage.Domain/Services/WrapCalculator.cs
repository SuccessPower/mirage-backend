namespace Mirage.Domain.Services;

// Pure helpers behind "Mirage Wrap" — the end-of-year recap. Kept free of EF/HTTP so the
// scoring rules (which persona a member gets, how streaks are counted) are unit-testable and
// stable: a member who reopens their Wrap must always see the same story.
public static class WrapCalculator
{
    public sealed record Persona(string Key, string Title, string Description);

    // Inputs to persona scoring. Every field is a raw yearly count for the member.
    public sealed record PersonaSignals(
        int MessagesSent,
        int NewMatches,
        int CommunityPosts,
        int CommunityComments,
        int ReactionsGiven,
        int JournalEntries,
        int ProfilesExplored,
        int GatheringsJoined,
        bool IsMarried);

    public static readonly Persona Newcomer = new("newcomer", "The Fresh Start",
        "You found your way to Mirage this year. The best chapters are still ahead.");

    private static readonly Persona Connector = new("connector", "The Connector",
        "Conversations are your love language. You showed up, said hello and kept talking.");
    private static readonly Persona Storyteller = new("storyteller", "The Storyteller",
        "You shared your life with the community and gave people something to talk about.");
    private static readonly Persona Encourager = new("encourager", "The Encourager",
        "Your comments and reactions lifted people up all year long.");
    private static readonly Persona Reflector = new("reflector", "The Reflector",
        "You made space to pause, journal and grow on the inside.");
    private static readonly Persona Explorer = new("explorer", "The Explorer",
        "Curious and open-hearted, you discovered more people than most.");
    private static readonly Persona Gatherer = new("gatherer", "The Gatherer",
        "You turned online connection into real-life moments.");
    private static readonly Persona SteadyHeart = new("steady-heart", "The Steady Heart",
        "You poured into your marriage and the couples around you.");

    // Weights normalise very different activities onto one scale: ~50 messages, ~2 posts,
    // ~5 comments, ~4 journal entries, etc. each count as "one unit" of that persona.
    public static Persona PickPersona(PersonaSignals s)
    {
        var scores = new List<(Persona Persona, double Score)>
        {
            (Connector, s.MessagesSent / 50.0 + s.NewMatches * 0.5),
            (Storyteller, s.CommunityPosts / 2.0),
            (Encourager, s.CommunityComments / 5.0 + s.ReactionsGiven / 20.0),
            (Reflector, s.JournalEntries / 4.0),
            (Explorer, s.ProfilesExplored / 30.0),
            (Gatherer, s.GatheringsJoined * 1.0),
        };
        if (s.IsMarried)
        {
            // Married members never see the dating-flavoured personas.
            scores.RemoveAll(x => x.Persona == Connector || x.Persona == Explorer);
            scores.Add((SteadyHeart, 1.0 + s.MessagesSent / 50.0));
        }

        // Ties resolve in list order so the result is deterministic.
        var best = scores.OrderByDescending(x => x.Score).First();
        return best.Score < 1.0 ? Newcomer : best.Persona;
    }

    // Longest run of consecutive calendar days present in the set.
    public static int LongestStreak(IEnumerable<DateOnly> days)
    {
        var ordered = days.Distinct().OrderBy(d => d).ToList();
        if (ordered.Count == 0) return 0;
        int best = 1, current = 1;
        for (var i = 1; i < ordered.Count; i++)
        {
            current = ordered[i].DayNumber - ordered[i - 1].DayNumber == 1 ? current + 1 : 1;
            if (current > best) best = current;
        }
        return best;
    }

    // Index of the largest bucket, or null when every bucket is empty. Earliest index wins ties.
    public static int? PeakIndex(IReadOnlyList<int> buckets)
    {
        int? best = null;
        for (var i = 0; i < buckets.Count; i++)
            if (buckets[i] > 0 && (best is null || buckets[i] > buckets[best.Value])) best = i;
        return best;
    }

    // Converts a UTC instant to the member's wall-clock time; unknown/invalid zones fall back to UTC.
    public static DateTime ToLocal(DateTimeOffset instant, TimeZoneInfo? zone) =>
        zone is null ? instant.UtcDateTime : TimeZoneInfo.ConvertTime(instant, zone).DateTime;

    public static TimeZoneInfo? ResolveZone(string? timeZoneId)
    {
        if (string.IsNullOrWhiteSpace(timeZoneId)) return null;
        try { return TimeZoneInfo.FindSystemTimeZoneById(timeZoneId); }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException) { return null; }
    }
}
