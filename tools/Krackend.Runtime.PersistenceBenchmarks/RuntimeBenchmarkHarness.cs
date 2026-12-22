using System.Text.Json;
using System.Text.Json.Nodes;
using Krackend.Sagas.Orchestrations.Abstractions.Artifacts;
using Krackend.Sagas.Orchestrations.Abstractions.Primitives;
using Krackend.Sagas.Orchestrations.Abstractions.Runtime;
using Krackend.Sagas.Orchestrations.Abstractions.Runtime.Metadata;
using Krackend.Sagas.Orchestrations.Abstractions.Runtime.Storage;
using Krackend.Sagas.Orchestrations.Runtime.DependencyInjection;
using Krackend.Sagas.Orchestrations.Runtime.Engine;
using Krackend.Sagas.Orchestrations.Runtime.Engine.Dispatching;
using Krackend.Sagas.Orchestrations.Runtime.Ingress;
using Krackend.Sagas.Orchestrations.Tests.Runtime.Support;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

/// <summary>Runs the actual runtime with a recorded transport and an explicitly selected persistence provider.</summary>
internal sealed class RuntimeBenchmarkHarness(ServiceProvider provider, IServiceScope scope, Id artifactId) : IDisposable
{
    public BenchmarkCommandDispatcher Dispatcher => (BenchmarkCommandDispatcher)scope.ServiceProvider.GetRequiredService<IRemoteCommandDispatcher>();

    public static async Task<RuntimeBenchmarkHarness> CreateAsync(OrchestrationArtifact artifact, Action<IServiceCollection> configure)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddKrackendOrchestrationsRuntime();
        services.Replace(ServiceDescriptor.Singleton<IRemoteCommandDispatcher, BenchmarkCommandDispatcher>());
        services.Replace(ServiceDescriptor.Scoped<IGetIngressConfigurationByArtifactAccessor, TestIngressConfigurationAccessor>());
        configure(services);
        var provider = services.BuildServiceProvider();
        var scope = provider.CreateScope();
        var artifactId = Id.New();
        await scope.ServiceProvider.GetRequiredService<IRuntimeArtifactRepository>().Upsert(new RuntimeOrchestrationArtifact
        {
            Id = artifactId, OrchestrationDefinitionKey = artifact.Key, ArtifactType = "orchestration-version-snapshot",
            SourceOrchestrationVersionId = artifact.OrchestrationVersionId, Version = artifact.Version,
            ArtifactChecksum = artifact.Checksum,
            ArtifactPayload = JsonSerializer.SerializeToNode(artifact, new JsonSerializerOptions(JsonSerializerDefaults.Web)),
            Status = RuntimeOrchestrationArtifactStatus.Ready, IngressGeneration = 1, IsActive = true,
            DeployedOnUtc = DateTime.UtcNow, ActivatedOnUtc = DateTime.UtcNow
        });
        await scope.ServiceProvider.GetRequiredService<IRuntimeIngressConfigurationRepository>().UpsertForArtifactAsync(artifactId,
        [new RuntimeIngressConfiguration
        {
            Id = Id.New(), RuntimeOrchestrationArtifactId = artifactId, ConfigurationKey = "backchannel:messaging",
            IngressKind = IngressKind.Backchannel, IngressTransport = IngressTransport.Messaging,
            SettingsPayload = $$"""{"topic":"orchestrations.{{artifact.Key}}","version":"{{artifact.Version}}"}""",
            IsActive = true, CreatedOnUtc = DateTime.UtcNow, UpdatedOnUtc = DateTime.UtcNow
        }]);
        return new(provider, scope, artifactId);
    }

    public async Task StartAsync(JsonNode payload, string correlationId)
    {
        using var activation = provider.CreateScope();
        await activation.ServiceProvider.GetRequiredService<ISagaEngine>().StartOrchestrationAsync(new StartIntent
        {
            ArtifactId = artifactId.ToString(), IngressTransport = IngressTransport.Messaging,
            MessageMetadata = new OrchestrationMessageMetadata { CorrelationId = correlationId }, Payload = payload
        });
    }

    public async Task ForwardAsync(RemoteCommand command, JsonNode payload, OrchestrationExecutionResultMetadata result)
    {
        using var activation = provider.CreateScope();
        await activation.ServiceProvider.GetRequiredService<ISagaEngine>().OrchestrateAsync(new ForwardIntent
        {
            ArtifactId = artifactId.ToString(), IngressTransport = IngressTransport.Messaging,
            MessageMetadata = command.MessageMetadata, PropagationMetadata = command.PropagationMetadata,
            ExecutionResultMetadata = result, Payload = payload
        });
    }

    public void Dispose() { scope.Dispose(); provider.Dispose(); }
}
