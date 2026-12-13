using System.ComponentModel;
using System.Globalization;
using System.Text;
using Google.Apis.YouTubeAnalytics.v2.Data;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace YouTube.Mcp;

[McpServerToolType]
public sealed class AnalyticsTools(YouTubeClient client)
{
    private const string DefaultMetrics = "views,estimatedMinutesWatched,averageViewDuration,averageViewPercentage,likes,comments,shares,subscribersGained,subscribersLost";

    [McpServerTool(Name = "yt_analytics", ReadOnly = true)]
    [Description("Run a YouTube Analytics report for the channel and return it as a table. Defaults to daily views/watch time/subscribers for the last 28 days. Examples: dimensions=insightTrafficSourceType (traffic sources), country, deviceType, ageGroup,gender (metrics=viewerPercentage), video (top videos; needs sort and max_results), day/month; filters=video==ID or country==NL. Revenue metrics (estimatedRevenue…) need a monetized channel. Analytics data lags ~2-3 days. No Data API quota cost.")]
    public Task<string> Report(
        [Description("Start date yyyy-MM-dd (default 28 days ago).")] string? start_date = null,
        [Description("End date yyyy-MM-dd (default today).")] string? end_date = null,
        [Description("Comma-separated metrics.")] string metrics = DefaultMetrics,
        [Description("Comma-separated dimensions (default day; empty string for totals).")] string? dimensions = "day",
        [Description("Filters, e.g. video==abc123 or country==NL;video==abc123.")] string? filters = null,
        [Description("Sort, e.g. -views or day.")] string? sort = null,
        [Description("Maximum rows.")] int? max_results = null,
        [Description("Currency for revenue metrics (default EUR).")] string currency = "EUR",
        CancellationToken ct = default)
        => QueryAsync(start_date, end_date, metrics, dimensions, filters, sort ?? (dimensions == "day" ? "day" : null), max_results, currency, ct);

    [McpServerTool(Name = "yt_top_videos", ReadOnly = true)]
    [Description("Top videos of the channel in a period, by views (or another metric), with titles: views, watch minutes, average % viewed, likes, subscribers gained. ~1 Data API quota unit.")]
    public async Task<string> TopVideos(
        [Description("Start date yyyy-MM-dd (default 28 days ago).")] string? start_date = null,
        [Description("End date yyyy-MM-dd (default today).")] string? end_date = null,
        [Description("Metric to rank by (default views).")] string by = "views",
        [Description("Number of videos (1-200, default 10).")] int count = 10,
        CancellationToken ct = default)
    {
        var metrics = "views,estimatedMinutesWatched,averageViewPercentage,likes,subscribersGained";
        if (!metrics.Split(',').Contains(by)) metrics = by + "," + metrics;
        var res = await RunAsync(start_date, end_date, metrics, "video", null, "-" + by, Math.Clamp(count, 1, 200), null, ct);
        if (res.Rows is not { Count: > 0 }) return "No data for this period.";

        var ids = res.Rows.Select(r => r[0]?.ToString() ?? "").ToList();
        var titles = await client.Run(async yt =>
        {
            var req = yt.Videos.List("snippet");
            req.Id = Fmt.Ids(ids);
            return (await req.ExecuteAsync(ct)).Items.ToDictionary(v => v.Id, v => v.Snippet.Title);
        }, ct);
        return Table(res, (col, value) => col == 0 && titles.TryGetValue(value, out var t) ? $"{value} {Fmt.Trunc(t, 60)}" : value);
    }

    [McpServerTool(Name = "yt_retention", ReadOnly = true)]
    [Description("Audience retention curve of one video: for each point of the video (0-100% elapsed) the share of viewers still watching (audienceWatchRatio) and how it compares to similar videos (relativeRetentionPerformance, 0.5 = average).")]
    public Task<string> Retention(
        [Description("Video id.")] string video_id,
        [Description("Start date yyyy-MM-dd (default 2006-01-01 = lifetime).")] string start_date = "2006-01-01",
        [Description("End date yyyy-MM-dd (default today).")] string? end_date = null,
        CancellationToken ct = default)
        => QueryAsync(start_date, end_date, "audienceWatchRatio,relativeRetentionPerformance", "elapsedVideoTimeRatio",
            $"video=={video_id}", null, null, null, ct);

    private async Task<string> QueryAsync(string? start, string? end, string metrics, string? dimensions, string? filters,
        string? sort, int? max, string? currency, CancellationToken ct)
    {
        var res = await RunAsync(start, end, metrics, dimensions, filters, sort, max, currency, ct);
        return res.Rows is { Count: > 0 } ? Table(res, null) : "No data for this query/period.";
    }

    private Task<QueryResponse> RunAsync(string? start, string? end, string metrics, string? dimensions, string? filters,
        string? sort, int? max, string? currency, CancellationToken ct) => client.RunAnalytics(async a =>
    {
        var today = DateTime.UtcNow.Date;
        var req = a.Reports.Query();
        req.Ids = "channel==MINE";
        req.StartDate = CheckDate(start, "start_date") ?? today.AddDays(-28).ToString("yyyy-MM-dd");
        req.EndDate = CheckDate(end, "end_date") ?? today.ToString("yyyy-MM-dd");
        req.Metrics = metrics.Replace(" ", "");
        if (!string.IsNullOrWhiteSpace(dimensions)) req.Dimensions = dimensions.Replace(" ", "");
        if (!string.IsNullOrWhiteSpace(filters)) req.Filters = filters;
        if (!string.IsNullOrWhiteSpace(sort)) req.Sort = sort;
        if (max is not null) req.MaxResults = max;
        if (currency is not null) req.Currency = currency;
        return await req.ExecuteAsync(ct);
    }, ct);

    private static string? CheckDate(string? d, string name)
    {
        if (d is null) return null;
        return DateTime.TryParseExact(d, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _)
            ? d
            : throw new McpException($"{name} must be yyyy-MM-dd.");
    }

    private static string Table(QueryResponse res, Func<int, string, string>? map)
    {
        var sb = new StringBuilder();
        sb.AppendLine(string.Join('\t', res.ColumnHeaders.Select(h => h.Name)));
        foreach (var row in res.Rows)
            sb.AppendLine(string.Join('\t', row.Select((v, i) =>
            {
                var s = v switch
                {
                    double d => d.ToString(d % 1 == 0 ? "0" : "0.###", CultureInfo.InvariantCulture),
                    null => "",
                    _ => Convert.ToString(v, CultureInfo.InvariantCulture) ?? "",
                };
                return map is null ? s : map(i, s);
            })));
        return sb.ToString().TrimEnd();
    }
}
