using System.Text;
using System.Text.Json;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using BlobLogProcessor.Worker.Services;
using Microsoft.Extensions.Options;

namespace BlobLogProcessor.Worker;

public sealed class BlobStorageOptions
{
    public const string SectionName = "Storage";

    public string ConnectionString { get; init; } = "UseDevelopmentStorage=true";
    public string InputContainer { get; init; } = "incoming-logs";
    public string OutputContainer { get; init; } = "processed-logs";
    public int PollIntervalSeconds { get; init; } = 10;
    public bool DeleteAfterProcessing { get; init; } = false;
}

/// <summary>
/// Polling worker that reads raw log blobs, parses them into deterministic JSON summaries,
/// and uploads the results to the output container.
///
/// v1 Limitations (documented in README.md):
/// - Uses polling rather than Event Grid triggers.
/// - Upload-then-delete (when DeleteAfterProcessing is enabled) is non-atomic.
/// - No poison-blob quarantine container or dead-letter retry budget.
/// - Defaults to Azurite connection string rather than Azure RBAC / Managed Identity.
/// </summary>
public sealed class Worker : BackgroundService
{
    private static readonly JsonSerializerOptions OutputJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

    private static readonly HashSet<string> SupportedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".json",
        ".ndjson",
        ".jsonl",
        ".csv",
        ".log"
    };

    private readonly BlobServiceClient _blobServiceClient;
    private readonly LogParser _logParser;
    private readonly BlobStorageOptions _options;
    private readonly ILogger<Worker> _logger;

    public Worker(
        BlobServiceClient blobServiceClient,
        LogParser logParser,
        IOptions<BlobStorageOptions> options,
        ILogger<Worker> logger)
    {
        _blobServiceClient = blobServiceClient;
        _logParser = logParser;
        _options = options.Value;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var inputContainer = _blobServiceClient.GetBlobContainerClient(_options.InputContainer);
        var outputContainer = _blobServiceClient.GetBlobContainerClient(_options.OutputContainer);

        await inputContainer.CreateIfNotExistsAsync(cancellationToken: stoppingToken);
        await outputContainer.CreateIfNotExistsAsync(cancellationToken: stoppingToken);

        var interval = TimeSpan.FromSeconds(Math.Max(1, _options.PollIntervalSeconds));
        _logger.LogInformation(
            "BlobLogProcessor started. Input='{Input}', Output='{Output}', PollInterval={Interval}s, DeleteAfterProcessing={Delete}",
            _options.InputContainer,
            _options.OutputContainer,
            interval.TotalSeconds,
            _options.DeleteAfterProcessing);

        using var timer = new PeriodicTimer(interval);
        try
        {
            do
            {
                await ProcessAvailableBlobsAsync(inputContainer, outputContainer, stoppingToken);
            } while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            _logger.LogInformation("BlobLogProcessor stopping gracefully.");
        }
    }

    private async Task ProcessAvailableBlobsAsync(
        BlobContainerClient inputContainer,
        BlobContainerClient outputContainer,
        CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var blobItem in inputContainer.GetBlobsAsync(cancellationToken: cancellationToken))
            {
                var extension = Path.GetExtension(blobItem.Name);
                if (!SupportedExtensions.Contains(extension))
                {
                    _logger.LogDebug("Skipping unsupported blob extension: {BlobName}", blobItem.Name);
                    continue;
                }

                await ProcessSingleBlobAsync(inputContainer, outputContainer, blobItem, cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Graceful shutdown.
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error while listing blobs in container '{Container}'", inputContainer.Name);
        }
    }

    private async Task ProcessSingleBlobAsync(
        BlobContainerClient inputContainer,
        BlobContainerClient outputContainer,
        BlobItem blobItem,
        CancellationToken cancellationToken)
    {
        var inputBlob = inputContainer.GetBlobClient(blobItem.Name);
        var summaryBlobName = $"{blobItem.Name}.summary.json";
        var outputBlob = outputContainer.GetBlobClient(summaryBlobName);

        try
        {
            if (!_options.DeleteAfterProcessing &&
                await outputBlob.ExistsAsync(cancellationToken))
            {
                _logger.LogDebug("Summary already exists for '{BlobName}', skipping.", blobItem.Name);
                return;
            }

            var download = await inputBlob.DownloadContentAsync(cancellationToken);
            var content = download.Value.Content.ToString();

            var summary = _logParser.ParseAndSummarize(content, blobItem.Name);
            var summaryJson = JsonSerializer.Serialize(summary, OutputJsonOptions);
            using var payload = new MemoryStream(Encoding.UTF8.GetBytes(summaryJson));

            await outputBlob.UploadAsync(payload, overwrite: true, cancellationToken: cancellationToken);
            _logger.LogInformation(
                "Processed '{BlobName}' -> '{SummaryBlob}' ({TotalEntries} entries, {SkippedLines} skipped, format={Format})",
                blobItem.Name,
                summaryBlobName,
                summary.TotalEntries,
                summary.SkippedLines,
                summary.Format);

            if (_options.DeleteAfterProcessing)
            {
                // NOTE (v1 limitation): upload-then-delete is non-atomic. A crash between UploadAsync
                // and DeleteIfExistsAsync leaves the source blob in the input container to be reprocessed.
                await inputBlob.DeleteIfExistsAsync(cancellationToken: cancellationToken);
                _logger.LogInformation("Deleted source blob '{BlobName}' after upload.", blobItem.Name);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // NOTE (v1 limitation): no poison-blob quarantine yet; malformed blobs remain in input
            // and will be retried on subsequent polls.
            _logger.LogError(ex, "Failed to process blob '{BlobName}'", blobItem.Name);
        }
    }
}
