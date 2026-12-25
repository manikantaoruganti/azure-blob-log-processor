using BlobLogProcessor.Worker.Services;
using Xunit;

namespace BlobLogProcessor.Tests;

public sealed class LogParserTests
{
    private static readonly DateTimeOffset FixedProcessedAt =
        new(2026, 1, 15, 12, 0, 0, TimeSpan.Zero);

    private readonly LogParser _parser = new();

    [Fact]
    public void ParseAndSummarize_JsonArray_ProducesExpectedCountsAndBounds()
    {
        const string payload = """
            [
              { "timestamp": "2026-01-15T10:00:00Z", "level": "info", "service": "auth", "message": "User signed in" },
              { "timestamp": "2026-01-15T10:05:00Z", "level": "ERROR", "service": "billing", "message": "Payment timeout" },
              { "timestamp": "2026-01-15T10:02:00Z", "level": "Info", "service": "auth", "message": "Token refreshed" }
            ]
            """;

        var report = _parser.ParseAndSummarize(payload, "app-logs.json", FixedProcessedAt);

        Assert.Equal("app-logs.json", report.SourceBlob);
        Assert.Equal("json-array", report.Format);
        Assert.Equal(FixedProcessedAt, report.ProcessedAtUtc);
        Assert.Equal(3, report.TotalEntries);
        Assert.Equal(0, report.SkippedLines);
        Assert.Equal(2, report.LevelCounts["INFO"]);
        Assert.Equal(1, report.LevelCounts["ERROR"]);
        Assert.Equal(2, report.ServiceCounts["auth"]);
        Assert.Equal(1, report.ServiceCounts["billing"]);
        Assert.Equal(new DateTimeOffset(2026, 1, 15, 10, 0, 0, TimeSpan.Zero), report.EarliestTimestamp);
        Assert.Equal(new DateTimeOffset(2026, 1, 15, 10, 5, 0, TimeSpan.Zero), report.LatestTimestamp);
    }

    [Fact]
    public void ParseAndSummarize_Ndjson_SkipsMalformedLinesAndCountsThem()
    {
        const string payload = """
            {"timestamp":"2026-01-15T08:00:00Z","level":"warn","service":"gateway","message":"Slow upstream"}

            {not valid json}
            {"timestamp":"2026-01-15T08:01:00Z","level":"","service":"","message":"Missing metadata"}
            """;

        var report = _parser.ParseAndSummarize(payload, "events.ndjson", FixedProcessedAt);

        Assert.Equal("ndjson", report.Format);
        Assert.Equal(2, report.TotalEntries);
        Assert.Equal(1, report.SkippedLines);
        Assert.Equal(1, report.LevelCounts["WARN"]);
        Assert.Equal(1, report.LevelCounts["UNKNOWN"]);
        Assert.Equal(1, report.ServiceCounts["gateway"]);
        Assert.Equal(1, report.ServiceCounts["unknown"]);
    }

    [Fact]
    public void ParseAndSummarize_CsvWithQuotedFields_ParsesEntriesCorrectly()
    {
        const string payload =
            "timestamp,level,service,message\n" +
            "2026-01-15T09:00:00Z,info,ingest,\"Accepted batch, size=42\"\n" +
            "2026-01-15T09:02:00Z,error,ingest,\"Failed row \"\"id=7\"\", retrying\"\n" +
            "incomplete,row\n";

        var entries = _parser.Parse(payload, "batch.csv", out var format, out var skippedLines);
        var report = _parser.Summarize("batch.csv", format, entries, skippedLines, FixedProcessedAt);

        Assert.Equal("csv", format);
        Assert.Equal(2, entries.Count);
        Assert.Equal(1, skippedLines);
        Assert.Equal("Accepted batch, size=42", entries[0].Message);
        Assert.Equal("Failed row \"id=7\", retrying", entries[1].Message);
        Assert.Equal(1, report.LevelCounts["INFO"]);
        Assert.Equal(1, report.LevelCounts["ERROR"]);
        Assert.Equal(2, report.ServiceCounts["ingest"]);
    }

    [Fact]
    public void ParseAndSummarize_EmptyContent_ReturnsEmptyReport()
    {
        var report = _parser.ParseAndSummarize("   \n\t  ", "empty.log", FixedProcessedAt);

        Assert.Equal("empty", report.Format);
        Assert.Equal(0, report.TotalEntries);
        Assert.Equal(0, report.SkippedLines);
        Assert.Empty(report.LevelCounts);
        Assert.Empty(report.ServiceCounts);
        Assert.Null(report.EarliestTimestamp);
        Assert.Null(report.LatestTimestamp);
    }

    [Fact]
    public void ParseAndSummarize_MalformedJsonArray_ThrowsFormatException()
    {
        const string invalidJson = "[ { \"level\": \"info\" ";

        Assert.Throws<FormatException>(() =>
            _parser.ParseAndSummarize(invalidJson, "broken.json", FixedProcessedAt));
    }

    [Fact]
    public void ParseAndSummarize_UnrecognizedFormat_ThrowsFormatException()
    {
        const string plainText = "just some unstructured text without commas or json";

        Assert.Throws<FormatException>(() =>
            _parser.ParseAndSummarize(plainText, "notes.log", FixedProcessedAt));
    }

    [Fact]
    public void Summarize_LevelAndServiceKeys_AreDeterministicallySorted()
    {
        var entries = _parser.Parse(
            """
            [
              {"level":"warn","service":"zeta","message":"1"},
              {"level":"error","service":"alpha","message":"2"},
              {"level":"info","service":"middle","message":"3"}
            ]
            """,
            "order.json",
            out var format,
            out var skipped);

        var report = _parser.Summarize("order.json", format, entries, skipped, FixedProcessedAt);

        Assert.Equal(new[] { "ERROR", "INFO", "WARN" }, report.LevelCounts.Keys);
        Assert.Equal(new[] { "alpha", "middle", "zeta" }, report.ServiceCounts.Keys);
    }

    [Fact]
    public void ParseAndSummarize_HeaderOnlyCsv_ReturnsZeroEntriesAndZeroSkipped()
    {
        const string payload = "timestamp,level,service,message\n";

        var report = _parser.ParseAndSummarize(payload, "header-only.csv", FixedProcessedAt);

        Assert.Equal("csv", report.Format);
        Assert.Equal(0, report.TotalEntries);
        Assert.Equal(0, report.SkippedLines);
        Assert.Empty(report.LevelCounts);
        Assert.Empty(report.ServiceCounts);
        Assert.Null(report.EarliestTimestamp);
        Assert.Null(report.LatestTimestamp);
    }

    [Fact]
    public void ParseAndSummarize_EmptyCsv_ReturnsEmptyReport()
    {
        var report = _parser.ParseAndSummarize("", "empty.csv", FixedProcessedAt);

        Assert.Equal("empty", report.Format);
        Assert.Equal(0, report.TotalEntries);
        Assert.Equal(0, report.SkippedLines);
    }

    [Fact]
    public void ParseAndSummarize_CsvWithMalformedRowsAndBadTimestamp_SkipsShortRowsSafely()
    {
        const string payload =
            "timestamp,level,service,message\r\n" +
            "not-a-timestamp,warn,worker,\"Recovered gracefully\"\r\n" +
            "only-one-column\r\n" +
            "2026-01-15T11:00:00Z,info\r\n" +
            "2026-01-15T11:05:00Z,error,worker,Disk near full\r\n";

        var entries = _parser.Parse(payload, "mixed.csv", out var format, out var skippedLines);
        var report = _parser.Summarize("mixed.csv", format, entries, skippedLines, FixedProcessedAt);

        Assert.Equal("csv", format);
        Assert.Equal(2, entries.Count);
        Assert.Equal(2, skippedLines);
        Assert.Null(entries[0].Timestamp);
        Assert.Equal("WARN", entries[0].Level);
        Assert.Equal(new DateTimeOffset(2026, 1, 15, 11, 5, 0, TimeSpan.Zero), report.EarliestTimestamp);
        Assert.Equal(new DateTimeOffset(2026, 1, 15, 11, 5, 0, TimeSpan.Zero), report.LatestTimestamp);
    }

    [Fact]
    public void ParseAndSummarize_CsvMissingLevelAndMessageHeaders_ThrowsFormatException()
    {
        const string payload = "timestamp,service\n2026-01-15T10:00:00Z,api\n";

        Assert.Throws<FormatException>(() =>
            _parser.ParseAndSummarize(payload, "invalid-header.csv", FixedProcessedAt));
    }

    [Fact]
    public void ParseAndSummarize_NdjsonAllMalformed_CountsAllSkippedAndReturnsZeroEntries()
    {
        const string payload = "{bad}\n[1,2,3]\nnot json at all\n";

        var report = _parser.ParseAndSummarize(payload, "corrupt.ndjson", FixedProcessedAt);

        Assert.Equal("ndjson", report.Format);
        Assert.Equal(0, report.TotalEntries);
        Assert.Equal(3, report.SkippedLines);
        Assert.Empty(report.LevelCounts);
    }

    [Fact]
    public void ParseAndSummarize_JsonArrayWithNullEntriesAndUtf8Bom_SkipsNulls()
    {
        const string payload =
            "\uFEFF[\n" +
            "  null,\n" +
            "  {\"timestamp\":\"2026-01-15T10:00:00Z\",\"level\":\"debug\",\"service\":\"api\",\"message\":\"ok\"}\n" +
            "]";

        var report = _parser.ParseAndSummarize(payload, "bom.json", FixedProcessedAt);

        Assert.Equal("json-array", report.Format);
        Assert.Equal(1, report.TotalEntries);
        Assert.Equal(1, report.SkippedLines);
        Assert.Equal(1, report.LevelCounts["DEBUG"]);
    }
}
