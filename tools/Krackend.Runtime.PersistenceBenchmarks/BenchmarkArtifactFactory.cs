using Krackend.Sagas.Orchestrations.Abstractions.Artifacts;
using Krackend.Sagas.Orchestrations.Abstractions.Primitives;

/// <summary>Creates a fixed one-stage, one-callback synthetic orchestration for repeatable runtime measurements.</summary>
internal sealed class BenchmarkArtifactFactory
{
    public OrchestrationArtifact Create()
    {
        var version = new SemanticVersion(1, 0, 0);
        var condition = new ExecutionConditionArtifact(EngineType.DSL,
            new DslConditionConfigurationArtifact(new Expression("true")));
        var task = new TaskArtifact(Id.New(), "benchmark.callback", "Benchmark callback", 1, string.Empty,
            TaskKind.Messaging, TaskExecutionMode.Sequential, null, condition,
            new TransformationArtifact(EngineType.DSL, new DslTransformationConfigurationArtifact()),
            new MessagingTaskConfigurationArtifact("benchmark.callback", version, null!), null, null,
            OnErrorPolicy.Stop, null, TaskDispatchType.FireAndWaitCallback, true);
        var stage = new StageArtifact(Id.New(), "benchmark.stage", "Benchmark stage", 1, true, condition, [task], [], []);
        return new(Id.New(), Id.New(), "benchmark.runtime.persistence", "Runtime persistence benchmark",
            "test", version, new Checksum("ec110-runtime-benchmark-v1"), [], [], [stage]);
    }
}
