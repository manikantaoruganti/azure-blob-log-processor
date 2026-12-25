# azure-blob-log-processor

A minimal, deterministic .NET 8 Worker Service (`BackgroundService`) that polls an Azure Blob Storage container (`incoming-logs`) via Azurite locally, parses structured log files (JSON array, NDJSON, or CSV), and writes normalized summary JSON reports to `processed-logs`.

> **Status:** Code-complete v1 scaffold. Core parsing, summarization, polling worker loop, Azurite compose config, and xUnit tests for `LogParser` are implemented. End-to-end Azurite integration tests, poison-blob quarantine, Event Grid ingestion, and Azure RBAC/Managed Identity support are documented as future work.

## Project Structure

```text
azure-blob-log-processor/
├── BlobLogProcessor.sln
├── BlobLogProcessor.Worker/
│   ├── BlobLogProcessor.Worker.csproj
│   ├── Program.cs
│   ├── Worker.cs
│   ├── appsettings.json
│   ├── appsettings.Development.json
│   ├── Models/
│   │   └── LogEntry.cs          # LogEntry and LogSummaryReport records
│   └── Services/
│       └── LogParser.cs         # JSON array, NDJSON, CSV parsing + Summarize
├── BlobLogProcessor.Tests/
│   ├── BlobLogProcessor.Tests.csproj
│   └── LogParserTests.cs        # Deterministic xUnit tests for LogParser
├── .env.example
├── .gitignore
├── docker-compose.yml           # Local Azurite blob emulator
└── README.md
```

## Architecture Notes

```text
incoming-logs (Blob Container)
        │  PeriodicTimer poll (default 10s, 5s in Development)
        ▼
Worker (BackgroundService)
  ├── Idempotently creates incoming-logs and processed-logs on startup
  ├── Propagates CancellationToken to all Azure SDK calls and PeriodicTimer
  ├── Isolates per-blob exceptions so one bad blob does not stop the loop
  ├── Skips already-summarized blobs when DeleteAfterProcessing is false
  ▼
LogParser
  ├── Strips optional UTF-8 BOM
  ├── Detects JSON array, NDJSON/JSONL, or CSV
  ├── Tracks malformed/null lines in skippedLines
  ├── Normalizes level (UPPERCASE / UNKNOWN) and service (trimmed / unknown)
  └── Produces LogSummaryReport with ordinally sorted count dictionaries
        │
        ▼
processed-logs (Blob Container) -> <blob-name>.summary.json
```

### Configuration (`Storage` section)

| Key | Default (`appsettings.json`) | Development (`appsettings.Development.json`) | Env Var Override |
| --- | --- | --- | --- |
| `ConnectionString` | `UseDevelopmentStorage=true` | `UseDevelopmentStorage=true` | `Storage__ConnectionString` |
| `InputContainer` | `incoming-logs` | `incoming-logs` | `Storage__InputContainer` |
| `OutputContainer` | `processed-logs` | `processed-logs` | `Storage__OutputContainer` |
| `PollIntervalSeconds` | `10` | `5` | `Storage__PollIntervalSeconds` |
| `DeleteAfterProcessing` | `false` | `false` | `Storage__DeleteAfterProcessing` |

## Prerequisites

- [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)
- Docker (for Azurite) or a standalone Azurite installation (`npm install -g azurite`)

## Exact Local Run Commands (Azurite + .NET)

1. **Start Azurite (blob endpoint on `127.0.0.1:10000`):**

   Using Docker Compose:
   ```bash
   docker compose up -d
   ```

   Or using standalone Azurite CLI:
   ```bash
   azurite-blob --blobHost 127.0.0.1 --blobPort 10000 --location ./azurite-data
   ```

2. **Restore, build, and run unit tests:**

   ```bash
   dotnet restore
   dotnet build --configuration Debug
   dotnet test --no-build
   ```

3. **Run the worker service against Azurite:**

   ```bash
   dotnet run --project BlobLogProcessor.Worker --environment Development
   ```

   To override defaults via environment variables:
   ```bash
   cp .env.example .env
   ```

4. **Upload a sample log blob to `incoming-logs` (optional, Azure CLI example):**

   ```bash
   az storage blob upload \
     --connection-string "UseDevelopmentStorage=true" \
     --container-name incoming-logs \
     --name sample.ndjson \
     --file ./sample.ndjson
   ```

   On the next poll, the worker writes `sample.ndjson.summary.json` into `processed-logs`.

## Supported Input Formats

- **JSON array** (`[...]`) — array of objects with optional `timestamp`, `level`, `service`, and `message` properties (case-insensitive). `null` array elements are skipped and counted in `skippedLines`.
- **NDJSON / JSON Lines** (`.ndjson`, `.jsonl`, or lines starting with `{`) — one JSON object per line. Malformed lines are skipped and counted in `skippedLines`.
- **CSV** (`.csv` or header containing `level`, `message`, or `timestamp`) — supports RFC-4180 quoted fields (commas and escaped double quotes). Header-only CSV returns zero entries with `skippedLines: 0`; rows with fewer columns than headers are skipped and counted in `skippedLines`.

### Deterministic Summary Output

Each processed blob produces `<blob-name>.summary.json` with camelCase properties:

- `sourceBlob`, `format`, `processedAtUtc`
- `totalEntries`, `skippedLines`
- `levelCounts`, `serviceCounts` (sorted ordinally by key)
- `earliestTimestamp`, `latestTimestamp`

## Caveats & Limitations

The following limitations are intentional in v1 and should be addressed before any production deployment:

1. **Polling vs. Event Grid:** The worker lists blobs on a fixed `PeriodicTimer` interval (`PollIntervalSeconds`). This is straightforward to run locally against Azurite, but does not scale cleanly to large containers and adds polling latency compared to an event-driven trigger (e.g., Azure Event Grid → Storage Queue / Service Bus).
2. **Non-atomic upload-then-delete:** When `DeleteAfterProcessing` is `true`, the worker uploads the summary blob and then calls `DeleteIfExistsAsync` on the source blob. A crash or transient network failure between those two calls leaves the source blob in `incoming-logs`, causing duplicate reprocessing on the next poll (output writes use `overwrite: true`, so summaries remain consistent, but the operation itself is non-atomic).
3. **Missing poison-blob quarantine:** If a blob fails to download, parse (e.g., malformed JSON array or invalid CSV header), or upload, the error is logged and isolated so the worker continues processing other blobs. However, there is no retry budget, dead-letter queue, or quarantine container—a permanently bad blob stays in `incoming-logs` and is retried on subsequent polls.
4. **Local Azurite vs. Azure RBAC differences:** Local development uses the shared emulator connection string (`UseDevelopmentStorage=true`). Azurite does not enforce production Azure Entra ID / RBAC roles (such as `Storage Blob Data Contributor`), Managed Identity (`DefaultAzureCredential`), private endpoints, or real Azure networking/throttling behavior.

No throughput numbers or cloud cost savings are claimed for this project, as it has not been benchmarked or deployed to Azure.
