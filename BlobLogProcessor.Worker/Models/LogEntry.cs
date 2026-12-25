namespace BlobLogProcessor.Worker.Models;

/// <summary>
/// Represents a single normalized log record parsed from JSON, NDJSON, or CSV input.
/// </summary>
public sealed record LogEntry(
    DateTimeOffset? Timestamp,
    string Level,
    string Service,
    string Message
);

/// <summary>
/// Deterministic summary generated from a batch of parsed <see cref="LogEntry"/> records.
/// </summary>
public sealed record LogSummaryReport(
    string SourceBlob,
    string Format,
    DateTimeOffset ProcessedAtUtc,
    int TotalEntries,
    int SkippedLines,
    IReadOnlyDictionary<string, int> LevelCounts,
    IReadOnlyDictionary<string, int> ServiceCounts,
    DateTimeOffset? EarliestTimestamp,
    DateTimeOffset? LatestTimestamp
);
