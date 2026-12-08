using Mirage.Domain.Services;
using Xunit;

namespace Mirage.Domain.Tests;

public sealed class WrapCalculatorTests
{
    private static WrapCalculator.PersonaSignals Signals(int messages = 0, int matches = 0, int posts = 0,
        int comments = 0, int reactions = 0, int journal = 0, int explored = 0, int gatherings = 0,
        bool married = false) =>
        new(messages, matches, posts, comments, reactions, journal, explored, gatherings, married);

    [Fact]
    public void Quiet_year_gets_fresh_start_persona() =>
        Assert.Equal("newcomer", WrapCalculator.PickPersona(Signals(messages: 10)).Key);

    [Fact]
    public void Heavy_chatter_is_a_connector() =>
        Assert.Equal("connector", WrapCalculator.PickPersona(Signals(messages: 400, posts: 2)).Key);

    [Fact]
    public void Frequent_poster_is_a_storyteller() =>
        Assert.Equal("storyteller", WrapCalculator.PickPersona(Signals(messages: 60, posts: 12)).Key);

    [Fact]
    public void Married_members_never_get_dating_personas()
    {
        var persona = WrapCalculator.PickPersona(Signals(messages: 400, explored: 900, married: true));
        Assert.NotEqual("connector", persona.Key);
        Assert.NotEqual("explorer", persona.Key);
        Assert.Equal("steady-heart", persona.Key);
    }

    [Fact]
    public void Longest_streak_counts_consecutive_days_only()
    {
        var d = new DateOnly(2026, 3, 1);
        var days = new[] { d, d.AddDays(1), d.AddDays(2), d.AddDays(5), d.AddDays(6), d.AddDays(1) };
        Assert.Equal(3, WrapCalculator.LongestStreak(days));
        Assert.Equal(0, WrapCalculator.LongestStreak([]));
    }

    [Fact]
    public void Peak_index_is_null_when_empty_and_earliest_on_tie()
    {
        Assert.Null(WrapCalculator.PeakIndex(new int[12]));
        Assert.Equal(1, WrapCalculator.PeakIndex([0, 5, 5, 2]));
    }

    [Fact]
    public void Unknown_time_zone_falls_back_to_utc()
    {
        Assert.Null(WrapCalculator.ResolveZone("Not/AZone"));
        var t = new DateTimeOffset(2026, 6, 1, 23, 30, 0, TimeSpan.Zero);
        Assert.Equal(23, WrapCalculator.ToLocal(t, null).Hour);
    }
}
