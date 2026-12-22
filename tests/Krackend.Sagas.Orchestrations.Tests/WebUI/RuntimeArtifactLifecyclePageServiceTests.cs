using System.Text.Json;
using System.Text.Json.Nodes;
using Krackend.Sagas.Orchestrations.Abstractions.Distribution;
using Krackend.Sagas.Orchestrations.Abstractions.Primitives;
using Krackend.Sagas.Orchestrations.Abstractions.Runtime;
using Krackend.Sagas.Orchestrations.Abstractions.Runtime.Storage;
using Krackend.Sagas.Orchestrations.Runtime.Distribution;
using Krackend.Sagas.Orchestrations.Runtime.WebUI.Areas.OrchestratorRuntime.Pages.Artifacts;
using NSubstitute;

namespace Krackend.Sagas.Orchestrations.Tests.WebUI;

/// <summary>Verifies lifecycle UI selections cannot apply a different installed version or an unconfirmed change.</summary>
public sealed class RuntimeArtifactLifecyclePageServiceTests
{
    [Fact]
    public async Task InitialPageExposesOnlyEnabledSourceNamesAndDoesNotFetchReleases()
    {
        var fixture = new Fixture();

        var page = await fixture.Service.GetPageAsync(fixture.Artifact.Id.ToString(), "");

        Assert.Single(page.Sources);
        Assert.Equal("source", page.Sources.Single().Key);
        var json = JsonSerializer.Serialize(page.Sources);
        Assert.DoesNotContain("ProtectedSecret", json);
        Assert.DoesNotContain("test-only-connection-secret", json);
        await fixture.Pull.DidNotReceive().GetPendingPageAsync(Arg.Any<string>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(RuntimeOrchestrationLifecycleStatus.Active, "orchestration-version.deprecated", true)]
    [InlineData(RuntimeOrchestrationLifecycleStatus.Active, "orchestration-version.archived", false)]
    [InlineData(RuntimeOrchestrationLifecycleStatus.Deprecated, "orchestration-version.archived", true)]
    [InlineData(RuntimeOrchestrationLifecycleStatus.Deprecated, "orchestration-version.deprecated", false)]
    [InlineData(RuntimeOrchestrationLifecycleStatus.Archived, "orchestration-version.archived", false)]
    [InlineData(RuntimeOrchestrationLifecycleStatus.Active, "orchestration-version.snapshot", false)]
    public async Task AvailableChangesFollowInstalledLifecycle(RuntimeOrchestrationLifecycleStatus state, string type, bool available)
    {
        var fixture = new Fixture();
        fixture.Artifact.LifecycleStatus = state;
        fixture.Change.ArtifactType = type;

        var page = await fixture.Service.GetPageAsync(fixture.Artifact.Id.ToString(), "source");

        Assert.Equal(available ? 1 : 0, page.Changes.Count);
        await fixture.Pull.Received(1).GetPendingPageAsync("source", 1, 25, Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("other", "1.0.0", "Direct")]
    [InlineData("orders", "2.0.0", "Direct")]
    [InlineData("orders", "1.0.0", "Rollout")]
    public async Task DifferentDefinitionVersionOrRolloutCannotBeSelected(string key, string version, string strategy)
    {
        var fixture = new Fixture();
        fixture.Change.OrchestrationDefinitionKey = key;
        fixture.Change.Version = version;
        fixture.Change.ReleaseStrategy = strategy;

        var page = await fixture.Service.GetPageAsync(fixture.Artifact.Id.ToString(), "source");

        Assert.Empty(page.Changes);
    }

    [Fact]
    public async Task ConfirmedMatchingChangeUsesExistingInstaller()
    {
        var fixture = new Fixture();
        var result = new RuntimeArtifactDeploymentResult { Accepted = true, Status = "Retired" };
        fixture.Pull.ApplyAsync("source", "target", Arg.Any<CancellationToken>()).Returns(result);

        string? appliedActor = null;
        long? appliedGeneration = null;
        Id? reviewedArtifact = null;
        fixture.Pull.When(x => x.ApplyAsync("source", "target", Arg.Any<CancellationToken>()))
            .Do(_ => { appliedActor = fixture.Context.ActorId; appliedGeneration = fixture.Context.ExpectedGeneration; reviewedArtifact = fixture.Context.ReviewedArtifactId; });
        Assert.Same(result, await fixture.Service.ApplyAsync(fixture.Artifact.Id.ToString(), "source", "target", 7, true, actorId: "operator-1"));
        Assert.Equal("operator-1", appliedActor);
        Assert.Equal(7, appliedGeneration);
        Assert.Equal(fixture.Artifact.Id, reviewedArtifact);
        Assert.Null(fixture.Context.ActorId);

        await fixture.Pull.Received(1).ApplyAsync("source", "target", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task MissingConfirmationDoesNotReadOrApplyARelease()
    {
        var fixture = new Fixture();

        await Assert.ThrowsAsync<ArgumentException>(() => fixture.Service.ApplyAsync(fixture.Artifact.Id.ToString(), "source", "target", 7, false));

        await fixture.Pull.DidNotReceive().ApplyAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
        await fixture.Pull.DidNotReceive().GetPendingPageAsync(Arg.Any<string>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("target", 6)]
    [InlineData("other-target", 7)]
    public async Task ChangedGenerationOrTargetCannotBeApplied(string target, long generation)
    {
        var fixture = new Fixture();

        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Service.ApplyAsync(fixture.Artifact.Id.ToString(), "source", target, generation, true));

        await fixture.Pull.DidNotReceive().ApplyAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("disabled", 1)]
    [InlineData("unknown", 1)]
    [InlineData("source", 0)]
    [InlineData("source", 10001)]
    public async Task InvalidSourceOrPageCannotCauseRemoteReads(string source, int page)
    {
        var fixture = new Fixture();

        await Assert.ThrowsAnyAsync<ArgumentException>(() => fixture.Service.GetPageAsync(fixture.Artifact.Id.ToString(), source, page));

        await fixture.Pull.DidNotReceive().GetPendingPageAsync(Arg.Any<string>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AcknowledgementFailureRemainsDistinctFromApplicationFailure()
    {
        var fixture = new Fixture();
        var deployment = new RuntimeArtifactDeploymentResult { Accepted = true, Status = "Retired" };
        var error = new ArtifactPullAcknowledgementException(deployment, new IOException("Connection failed."));
        fixture.Pull.ApplyAsync("source", "target", Arg.Any<CancellationToken>()).Returns(Task.FromException<RuntimeArtifactDeploymentResult>(error));

        Assert.Same(error, await Assert.ThrowsAsync<ArtifactPullAcknowledgementException>(() =>
            fixture.Service.ApplyAsync(fixture.Artifact.Id.ToString(), "source", "target", 7, true, actorId: "operator-1")));

        Assert.Null(fixture.Context.ActorId);

        await fixture.Pull.Received(1).ApplyAsync("source", "target", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ConfirmationRecoveryCannotRepeatApplication()
    {
        var fixture = new Fixture();
        var result = new RuntimeArtifactDeploymentResult { Accepted = true, Status = "Retired" };
        fixture.Pull.RetryAcknowledgementAsync("source", "target", fixture.Artifact.Id.ToString(), Arg.Any<CancellationToken>()).Returns(result);

        Assert.Same(result, await fixture.Service.RetryConfirmationAsync(fixture.Artifact.Id.ToString(), "source", "target"));

        await fixture.Pull.Received(1).RetryAcknowledgementAsync("source", "target", fixture.Artifact.Id.ToString(), Arg.Any<CancellationToken>());
        await fixture.Pull.DidNotReceive().ApplyAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
        await fixture.Pull.DidNotReceive().GetPendingPageAsync(Arg.Any<string>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    private sealed class Fixture
    {
        public RuntimeArtifactApplicationContext Context { get; } = new();
        public IControlPlaneArtifactPullService Pull { get; } = Substitute.For<IControlPlaneArtifactPullService>();
        public RuntimeOrchestrationArtifact Artifact { get; } = new()
        {
            Id = Id.New(), OrchestrationDefinitionKey = "orders", Version = new SemanticVersion(1, 0, 0),
            ArtifactType = "orchestration-version.snapshot", ArtifactChecksum = new Checksum("checksum"),
            ArtifactPayload = new JsonObject(), IngressGeneration = 7
        };
        public PendingArtifactSummary Change { get; } = new()
        {
            ReleaseTargetId = "target", OrchestrationDefinitionKey = "orders", Version = "1.0.0",
            ArtifactType = "orchestration-version.deprecated", ReleaseStrategy = "Direct"
        };
        public ArtifactLifecyclePageService Service { get; }

        public Fixture()
        {
            var repository = Substitute.For<IRuntimeArtifactRepository>();
            repository.GetById(Artifact.Id, Arg.Any<CancellationToken>()).Returns(Artifact);
            Pull.GetSources().Returns(new[]
            {
                new ControlPlaneDistributionSource { Key = "source", Name = "Design", IsEnabled = true, ProtectedSecret = "test-only-connection-secret" },
                new ControlPlaneDistributionSource { Key = "disabled", Name = "Disabled", IsEnabled = false }
            });
            Pull.GetPendingPageAsync("source", Arg.Any<int>(), 25, Arg.Any<CancellationToken>())
                .Returns(new PendingArtifactPage { PageNumber = 1, TotalPages = 1, Items = new[] { Change } });
            Service = new ArtifactLifecyclePageService(repository, Pull, Context);
        }
    }
}
