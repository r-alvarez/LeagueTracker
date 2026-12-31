namespace LeagueTracker.RenderAgent.Tests;

public class HighlightsOrderTests
{
    [Fact]
    public void Only_games_still_waiting_for_highlights_count_and_the_newest_wins()
    {
        const string queue = """
            [{"kind":"clips","status":"pending","gameEndUtc":"2026-12-31T20:00:00Z"},
             {"kind":"highlights","status":"rendering","gameEndUtc":"2026-12-31T19:00:00Z"},
             {"kind":"highlights","status":"pending","gameEndUtc":"2026-12-29T10:00:00Z"},
             {"kind":"highlights","status":"pending","gameEndUtc":"2026-12-30T22:01:00Z"}]
            """;

        Assert.Equal(new DateTime(2026, 12, 30, 22, 1, 0, DateTimeKind.Utc), TrackerClient.NewestPendingHighlights(queue)!.Value.ToUniversalTime());
        Assert.Null(TrackerClient.NewestPendingHighlights("[]"));
    }
}
