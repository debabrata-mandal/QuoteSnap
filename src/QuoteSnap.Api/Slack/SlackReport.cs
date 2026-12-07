using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using QuoteSnap.Api.Data;

namespace QuoteSnap.Api.Slack;

/// <summary>
/// The Slack message: the funds' overall estimated change today, then each listed fund's, from the biggest loser to the
/// biggest gainer, with funds without an estimate last. Prices aren't fetched for it.
/// </summary>
public static class SlackReport
{
    public const string Title = "📊 QuoteSnap NAV estimates";

    // Slack rejects section text over 3,000 characters, so long lists are split over several sections.
    private const int MaxSectionLength = 2900;

    /// <returns>Null when no estimates have been saved today.</returns>
    public static async Task<SlackMessage?> BuildAsync(MyFundRepository funds, NavEstimateRepository estimates, TimeProvider time, CancellationToken cancellationToken)
    {
        List<NavEstimateRecord> today = await estimates.GetTodayAsync(cancellationToken);
        return today.Count == 0 ? null : Build(await funds.GetAllAsync(cancellationToken), today, marketClosed: false, time);
    }

    /// <param name="estimates">One day's saved estimates.</param>
    /// <param name="marketClosed">Marks the post as NSE being closed, with the prices' day.</param>
    public static SlackMessage Build(List<MyFundRecord> funds, List<NavEstimateRecord> estimates, bool marketClosed, TimeProvider time)
    {
        Dictionary<int, NavEstimateRecord> bySchemeCode = estimates.ToDictionary(e => e.SchemeCode);
        List<(string Name, decimal? Change)> rows = funds
            .Select(f => (Name: f.SchemeName, Change: bySchemeCode.GetValueOrDefault(f.SchemeCode)?.ChangePercent))
            .OrderBy(r => r.Change is null)
            .ThenBy(r => r.Change)
            .ToList();

        DateTimeOffset? pricesAt = estimates[0].PricesAt is { } p ? TimeZoneInfo.ConvertTime(p, time.LocalTimeZone) : null;
        string closed = marketClosed ? "NSE closed · " : "";
        string at = closed + (pricesAt is { } local ? $"Prices at *{local.ToString("HH:mm", CultureInfo.InvariantCulture)}* · {local.ToString("ddd, d MMM", CultureInfo.InvariantCulture)}" : "Prices at an unknown time");

        Overall? overall = OverallChange(funds, bySchemeCode);
        StringBuilder text = new($"{Title}{(pricesAt is { } t ? $" ({closed}prices at {t.ToString(marketClosed ? "ddd HH:mm" : "HH:mm", CultureInfo.InvariantCulture)})" : marketClosed ? " (NSE closed)" : "")}");
        if (overall is not null)
            text.Append($"\nYour funds today: {Format(overall.ChangePercent)} ({overall.Basis})");
        foreach ((string name, decimal? change) in rows)
            text.Append('\n').Append(SlackClient.Escape(name)).Append(": ").Append(Format(change));

        JsonArray blocks =
        [
            new JsonObject { ["type"] = "header", ["text"] = new JsonObject { ["type"] = "plain_text", ["text"] = Title, ["emoji"] = true } },
            Context(at),
        ];
        if (overall is not null)
            blocks.Add(Section($"{Marker(overall.ChangePercent)}  *Your funds today:  {Format(overall.ChangePercent)}*\n{char.ToUpperInvariant(overall.Basis[0])}{overall.Basis[1..]}"));
        blocks.Add(new JsonObject { ["type"] = "divider" });
        StringBuilder section = new();
        foreach ((string name, decimal? change) in rows)
        {
            string line = $"{Marker(change)}  `{Format(change).PadLeft(7)}`  {SlackClient.Escape(name)}";
            if (section.Length > 0 && section.Length + 1 + line.Length > MaxSectionLength)
            {
                blocks.Add(Section(section.ToString()));
                section.Clear();
            }

            section.Append(section.Length > 0 ? "\n" : "").Append(line);
        }

        if (section.Length > 0)
            blocks.Add(Section(section.ToString()));
        blocks.Add(new JsonObject { ["type"] = "divider" });
        blocks.Add(Context("Estimated from each fund's latest holdings · posted by QuoteSnap"));
        return new SlackMessage(text.ToString(), blocks);
    }

    /// <summary>
    /// All listed funds' move together, as on the desktop dashboard: weighted by value (units × NAV) once every fund has
    /// units, otherwise the plain average of the funds' estimated changes. Null when no fund has an estimate.
    /// </summary>
    private static Overall? OverallChange(List<MyFundRecord> funds, Dictionary<int, NavEstimateRecord> bySchemeCode)
    {
        List<decimal> changes = [];
        List<(decimal Value, decimal Change)> valued = [];
        foreach (MyFundRecord fund in funds)
        {
            if (bySchemeCode.GetValueOrDefault(fund.SchemeCode) is not { ChangePercent: decimal change } estimate)
                continue;

            changes.Add(change);
            if (fund.Units is decimal units && estimate.Nav is decimal nav)
                valued.Add((units * nav, change));
        }

        if (changes.Count == 0)
            return null;

        string of = $"{changes.Count} of {funds.Count} fund{(funds.Count == 1 ? "" : "s")}";
        decimal value = valued.Sum(v => v.Value);
        if (funds.All(f => f.Units > 0) && valued.Count == changes.Count && value > 0)
            return new Overall(Math.Round(valued.Sum(v => v.Value * v.Change / 100) / value * 100, 2), $"weighted by value of {of}");

        return new Overall(Math.Round(changes.Average(), 2), $"average of {of}");
    }

    private sealed record Overall(decimal ChangePercent, string Basis);

    public static string Format(decimal? changePercent) => changePercent is { } c ? c.ToString("+0.00'%';-0.00'%';0.00'%'", CultureInfo.InvariantCulture) : "no estimate";

    private static string Marker(decimal? changePercent) => changePercent switch
    {
        null => "⚪",
        > 0 => "🟢",
        < 0 => "🔴",
        _ => "⚪",
    };

    private static JsonObject Section(string markdown) => new() { ["type"] = "section", ["text"] = new JsonObject { ["type"] = "mrkdwn", ["text"] = markdown } };

    private static JsonObject Context(string markdown) => new() { ["type"] = "context", ["elements"] = new JsonArray(new JsonObject { ["type"] = "mrkdwn", ["text"] = markdown }) };
}
