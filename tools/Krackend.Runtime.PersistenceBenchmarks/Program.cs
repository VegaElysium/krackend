using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Krackend.Sagas.Orchestrations.Abstractions.Primitives;
using Krackend.Sagas.Orchestrations.Abstractions.Runtime;
using Krackend.Sagas.Orchestrations.Abstractions.Runtime.Metadata;
using Krackend.Sagas.Orchestrations.Runtime.Storage.EntityFramework;
using Krackend.Sagas.Orchestrations.Runtime.Storage.EntityFramework.Infrastructure;
using Krackend.Sagas.Orchestrations.Tests.Runtime.Support;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

if (args.Length != 3 || !int.TryParse(args[1], out var iterations) || iterations is < 10 or > 10000
    || args[2].Length != 40 || args[2].Any(character => !Uri.IsHexDigit(character)))
    throw new ArgumentException("Provide a fresh JSON evidence path, 10-10000 iterations and exact source SHA.");
if (File.Exists(args[0])) throw new InvalidOperationException("Do not overwrite retained benchmark evidence.");
await using var connection = new SqliteConnection("Data Source=:memory:");
await connection.OpenAsync();
await using (var schema = new RuntimeDbContext(new DbContextOptionsBuilder<RuntimeDbContext>().UseSqlite(connection).Options))
    await schema.Database.EnsureCreatedAsync();
using var harness = await RuntimeBenchmarkHarness.CreateAsync(new BenchmarkArtifactFactory().Create(),
    services => services.AddOrchestratorRuntimeStorageEntityFramework(options => options.UseSqlite(connection)));
var samples = new List<object>();
var successfulLatencies = new List<double>();
var failed = 0;
var pending = 0;
var accepted = 0;
var cold = Stopwatch.StartNew();
await Execute(-1, record: false);
cold.Stop();
for (var warmup = 0; warmup < 9; warmup++) await Execute(-2 - warmup, record: false);
var stopwatch = Stopwatch.StartNew();
for (var iteration = 0; iteration < iterations; iteration++) await Execute(iteration, record: true);
stopwatch.Stop();
var ordered = successfulLatencies.Order().ToArray();
double? Percentile(double quantile) => ordered.Length == 0 ? null : ordered[(int)Math.Ceiling(ordered.Length * quantile) - 1];
await using var output = new FileStream(args[0], FileMode.CreateNew, FileAccess.Write, FileShare.None);
await JsonSerializer.SerializeAsync(output, new
{
    schemaVersion = 1, sourceSha = args[2], checkedAt = DateTimeOffset.UtcNow,
    scenario = "single-stage-messaging-callback-durable-sqlite-v1",
    measurementScope = "In-process runtime start, recorded messaging dispatch, callback, and durable completion read. No external broker, network callback, shared QA/UAT host, or production acceptance is asserted.",
    provider = "Microsoft.EntityFrameworkCore.Sqlite 10.0.0, in-memory SQLite database",
    environment = "local source benchmark", concurrency = 1, warmupSagas = 10,
    runtime = RuntimeInformation.FrameworkDescription, os = RuntimeInformation.OSDescription,
    processorCount = Environment.ProcessorCount, processArchitecture = RuntimeInformation.ProcessArchitecture.ToString(),
    coldFirstSagaMs = cold.Elapsed.TotalMilliseconds, elapsedSeconds = stopwatch.Elapsed.TotalSeconds,
    requested = iterations, accepted, completed = ordered.Length, failed, pending,
    usefulSagasPerSecond = ordered.Length / stopwatch.Elapsed.TotalSeconds,
    latencyMs = new { p50 = Percentile(0.5), p95 = Percentile(0.95), p99 = Percentile(0.99), max = ordered.Length == 0 ? (double?)null : ordered[^1] },
    acceptanceThresholds = (object?)null, humanAcceptancePending = true, samples
}, new JsonSerializerOptions { WriteIndented = true });
Console.WriteLine(JsonSerializer.Serialize(new { completed = ordered.Length, failed, pending, evidencePath = args[0] }));
return failed == 0 && pending == 0 && ordered.Length == iterations ? 0 : 1;

async Task Execute(int iteration, bool record)
{
    var clock = Stopwatch.StartNew();
    var outcome = "failed";
    string? errorType = null;
    var commandCount = harness.Dispatcher.Commands.Count;
    try
    {
        await harness.StartAsync(new JsonObject { ["value"] = "synthetic" }, "benchmark-" + Guid.NewGuid().ToString("N"));
        if (record) accepted++;
        if (harness.Dispatcher.Commands.Count != commandCount + 1)
            throw new InvalidOperationException("The accepted saga did not emit exactly one dispatch.");
        var command = harness.Dispatcher.Commands[^1];
        await harness.ForwardAsync(command, new JsonObject { ["value"] = "completed" }, new OrchestrationExecutionResultMetadata { Succeeded = true });
        await using var read = new RuntimeDbContext(new DbContextOptionsBuilder<RuntimeDbContext>().UseSqlite(connection).Options);
        var id = new Id(Ulid.Parse(command.OrchestrationInstanceId));
        var state = await read.OrchestrationInstances.AsNoTracking().SingleAsync(instance => instance.Id == id);
        outcome = state.Status == OrchestrationInstanceStatus.Completed ? "completed" : "pending";
    }
    catch (Exception exception)
    {
        if (!record) throw new InvalidOperationException("The synthetic benchmark warmup failed.", exception);
        errorType = exception.GetType().Name;
    }
    clock.Stop();
    if (!record)
    {
        if (outcome != "completed") throw new InvalidOperationException("Benchmark warmup failed: " + errorType);
        return;
    }
    if (outcome == "completed") successfulLatencies.Add(clock.Elapsed.TotalMilliseconds);
    else if (outcome == "pending") pending++;
    else failed++;
    samples.Add(new { iteration, outcome, elapsedMs = clock.Elapsed.TotalMilliseconds, errorType });
}

/// <summary>Measures a synthetic runtime scenario and retains raw latency samples without assuming performance acceptance.</summary>
public partial class Program;
