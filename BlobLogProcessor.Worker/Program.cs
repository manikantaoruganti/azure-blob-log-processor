using Azure.Storage.Blobs;
using BlobLogProcessor.Worker;
using BlobLogProcessor.Worker.Services;

var builder = Host.CreateApplicationBuilder(args);

builder.Services.Configure<BlobStorageOptions>(
    builder.Configuration.GetSection(BlobStorageOptions.SectionName));

var connectionString =
    builder.Configuration.GetValue<string>($"{BlobStorageOptions.SectionName}:ConnectionString")
    ?? "UseDevelopmentStorage=true";

builder.Services.AddSingleton(_ => new BlobServiceClient(connectionString));
builder.Services.AddSingleton<LogParser>();
builder.Services.AddHostedService<Worker>();

var host = builder.Build();
host.Run();
