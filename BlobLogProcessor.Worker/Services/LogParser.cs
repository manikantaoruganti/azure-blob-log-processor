using System.Text;
using System.Text.Json;
using BlobLogProcessor.Worker.Models;

namespace BlobLogProcessor.Worker.Services;

/// <summary>
/// Parses structured log payloads (JSON array, NDJSON, or CSV) and produces deterministic summary reports.
/// </summary>
public sealed class LogParser
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    /// <summary>
    /// Parses the provided payload and returns a deterministic <see cref="LogSummaryReport"/>.
    /// </summary>
    public LogSummaryReport ParseAndSummarize(
        string content,
        string sourceBlobName,
        DateTimeOffset? processedAtUtc = null)
    {
        var entries = Parse(content, sourceBlobName, out var format, out var skippedLines);
        return Summarize(sourceBlobName, format, entries, skippedLines, processedAtUtc);
    }

    /// <summary>
    /// Parses log content in JSON array, NDJSON, or CSV format.
    /// Individual malformed lines in NDJSON or CSV are skipped and counted in <paramref name="skippedLines"/>.
    /// </summary>
    public IReadOnlyList<LogEntry> Parse(
        string content,
        string? sourceHint,
        out string detectedFormat,
        out int skippedLines)
    {
        skippedLines = 0;

        if (string.IsNullOrWhiteSpace(content))
        {
            detectedFormat = "empty";
            return Array.Empty<LogEntry>();
        }

        var normalizedContent = content.TrimStart('\uFEFF');
        var trimmed = normalizedContent.TrimStart();
        var extension = Path.GetExtension(sourceHint ?? string.Empty).ToLowerInvariant();

        if (trimmed.StartsWith('['))
        {
            detectedFormat = "json-array";
            return ParseJsonArray(trimmed, out skippedLines);
        }

        if (trimmed.StartsWith('{') || extension is ".ndjson" or ".jsonl")
        {
            detectedFormat = "ndjson";
            return ParseNdjson(normalizedContent, out skippedLines);
        }

        if (extension == ".csv" || LooksLikeCsvHeader(trimmed))
        {
            detectedFormat = "csv";
            return ParseCsv(normalizedContent, out skippedLines);
        }

        throw new FormatException(
            $"Unable to determine log format for '{sourceHint ?? "unknown"}'. Expected JSON array, NDJSON, or CSV.");
    }

    /// <summary>
    /// Builds a deterministic summary report with ordinally sorted count dictionaries.
    /// </summary>
    public LogSummaryReport Summarize(
        string sourceBlobName,
        string format,
        IReadOnlyList<LogEntry> entries,
        int skippedLines = 0,
        DateTimeOffset? processedAtUtc = null)
    {
        var levelCounts = new SortedDictionary<string, int>(StringComparer.Ordinal);
        var serviceCounts = new SortedDictionary<string, int>(StringComparer.Ordinal);
        DateTimeOffset? earliest = null;
        DateTimeOffset? latest = null;

        foreach (var entry in entries)
        {
            var level = NormalizeLevel(entry.Level);
            levelCounts[level] = levelCounts.TryGetValue(level, out var lc) ? lc + 1 : 1;

            var service = NormalizeService(entry.Service);
            serviceCounts[service] = serviceCounts.TryGetValue(service, out var sc) ? sc + 1 : 1;

            if (entry.Timestamp is { } ts)
            {
                if (earliest is null || ts < earliest.Value)
                {
                    earliest = ts;
                }

                if (latest is null || ts > latest.Value)
                {
                    latest = ts;
                }
            }
        }

        return new LogSummaryReport(
            SourceBlob: sourceBlobName,
            Format: format,
            ProcessedAtUtc: processedAtUtc ?? DateTimeOffset.UtcNow,
            TotalEntries: entries.Count,
            SkippedLines: skippedLines,
            LevelCounts: levelCounts,
            ServiceCounts: serviceCounts,
            EarliestTimestamp: earliest,
            LatestTimestamp: latest);
    }

    private static IReadOnlyList<LogEntry> ParseJsonArray(string content, out int skippedLines)
    {
        skippedLines = 0;
        List<RawLogEntry?>? rawEntries;
        try
        {
            rawEntries = JsonSerializer.Deserialize<List<RawLogEntry?>>(content, JsonOptions);
        }
        catch (JsonException ex)
        {
            throw new FormatException("Malformed JSON array log payload.", ex);
        }

        if (rawEntries is null)
        {
            return Array.Empty<LogEntry>();
        }

        var result = new List<LogEntry>(rawEntries.Count);
        foreach (var raw in rawEntries)
        {
            if (raw is null)
            {
                skippedLines++;
                continue;
            }

            result.Add(ToLogEntry(raw));
        }

        return result;
    }

    private static IReadOnlyList<LogEntry> ParseNdjson(string content, out int skippedLines)
    {
        skippedLines = 0;
        var result = new List<LogEntry>();

        foreach (var rawLine in content.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0)
            {
                continue;
            }

            try
            {
                var raw = JsonSerializer.Deserialize<RawLogEntry>(line, JsonOptions);
                if (raw is null)
                {
                    skippedLines++;
                    continue;
                }

                result.Add(ToLogEntry(raw));
            }
            catch (JsonException)
            {
                skippedLines++;
            }
        }

        return result;
    }

    private static IReadOnlyList<LogEntry> ParseCsv(string content, out int skippedLines)
    {
        skippedLines = 0;
        var lines = content
            .Split('\n')
            .Select(line => line.TrimEnd('\r'))
            .Where(line => !string.IsNullOrWhiteSpace(line))
            .ToList();

        if (lines.Count == 0)
        {
            return Array.Empty<LogEntry>();
        }

        var headers = ParseCsvLine(lines[0])
            .Select(h => h.Trim().ToLowerInvariant())
            .ToList();

        var timestampIdx = headers.IndexOf("timestamp");
        var levelIdx = headers.IndexOf("level");
        var serviceIdx = headers.IndexOf("service");
        var messageIdx = headers.IndexOf("message");

        if (levelIdx < 0 && messageIdx < 0)
        {
            throw new FormatException("CSV header must contain at least 'level' or 'message' column.");
        }

        var result = new List<LogEntry>();
        for (var i = 1; i < lines.Count; i++)
        {
            var fields = ParseCsvLine(lines[i]);
            if (fields.Count < headers.Count)
            {
                skippedLines++;
                continue;
            }

            DateTimeOffset? timestamp = null;
            if (timestampIdx >= 0 && timestampIdx < fields.Count &&
                DateTimeOffset.TryParse(fields[timestampIdx], out var parsedTs))
            {
                timestamp = parsedTs;
            }

            var level = levelIdx >= 0 && levelIdx < fields.Count ? fields[levelIdx] : string.Empty;
            var service = serviceIdx >= 0 && serviceIdx < fields.Count ? fields[serviceIdx] : string.Empty;
            var message = messageIdx >= 0 && messageIdx < fields.Count ? fields[messageIdx] : string.Empty;

            result.Add(new LogEntry(
                Timestamp: timestamp,
                Level: NormalizeLevel(level),
                Service: NormalizeService(service),
                Message: message.Trim()));
        }

        return result;
    }

    private static List<string> ParseCsvLine(string line)
    {
        var fields = new List<string>();
        var current = new StringBuilder();
        var inQuotes = false;

        for (var i = 0; i < line.Length; i++)
        {
            var ch = line[i];

            if (ch == '"')
            {
                if (inQuotes && i + 1 < line.Length && line[i + 1] == '"')
                {
                    current.Append('"');
                    i++;
                }
                else
                {
                    inQuotes = !inQuotes;
                }
            }
            else if (ch == ',' && !inQuotes)
            {
                fields.Add(current.ToString());
                current.Clear();
            }
            else
            {
                current.Append(ch);
            }
        }

        fields.Add(current.ToString());
        return fields;
    }

    private static bool LooksLikeCsvHeader(string trimmed)
    {
        var firstLineEnd = trimmed.IndexOf('\n');
        var firstLine = (firstLineEnd >= 0 ? trimmed[..firstLineEnd] : trimmed).ToLowerInvariant();
        return firstLine.Contains(',') &&
               (firstLine.Contains("level") || firstLine.Contains("message") || firstLine.Contains("timestamp"));
    }

    private static LogEntry ToLogEntry(RawLogEntry raw) =>
        new(
            Timestamp: raw.Timestamp,
            Level: NormalizeLevel(raw.Level),
            Service: NormalizeService(raw.Service),
            Message: (raw.Message ?? string.Empty).Trim());

    private static string NormalizeLevel(string? level) =>
        string.IsNullOrWhiteSpace(level) ? "UNKNOWN" : level.Trim().ToUpperInvariant();

    private static string NormalizeService(string? service) =>
        string.IsNullOrWhiteSpace(service) ? "unknown" : service.Trim();

    private sealed record RawLogEntry(
        DateTimeOffset? Timestamp,
        string? Level,
        string? Service,
        string? Message);
}
