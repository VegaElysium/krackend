using System.Security.Claims;
using System.Text.Json.Nodes;
using Krackend.Sagas.Orchestrations.Abstractions.Distribution;
using Krackend.Sagas.Orchestrations.Abstractions.Primitives;
using Krackend.Sagas.Orchestrations.Abstractions.Runtime;
using Krackend.Sagas.Orchestrations.Abstractions.Runtime.Storage;
using Krackend.Sagas.Orchestrations.Runtime.Distribution;
using Krackend.Sagas.Orchestrations.Runtime.WebUI.Areas.OrchestratorRuntime.Pages.Artifacts;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using NSubstitute;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Options;
using Krackend.Sagas.Orchestrations.Runtime.WebUI;

namespace Krackend.Sagas.Orchestrations.Tests.WebUI;

/// <summary>Verifies authenticated lifecycle application and recovery without repeating committed changes.</summary>
public sealed class RuntimeArtifactLifecyclePageModelTests
{
    [Fact]
    public async Task AuthenticatedNonOperatorCannotApplyOrConfirm()
    {
        var fixture = new Fixture();
        fixture.Authorization.AuthorizeAsync(Arg.Any<ClaimsPrincipal>(), Arg.Any<object>(), "runtime.manage")
            .Returns(AuthorizationResult.Failed());
        Assert.Equal(403, Assert.IsType<ObjectResult>(await fixture.Apply()).StatusCode);
        Assert.Equal(403, Assert.IsType<ObjectResult>(await fixture.Confirm()).StatusCode);
        await fixture.Pull.DidNotReceive().ApplyAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
        await fixture.Pull.DidNotReceive().RetryAcknowledgementAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task UnconfiguredOperatorPolicyFailsClosed()
    {
        var fixture = new Fixture();
        fixture.Options.ManagePolicy = "";
        Assert.Equal(403, Assert.IsType<ObjectResult>(await fixture.Apply()).StatusCode);
        await fixture.Pull.DidNotReceive().GetPendingPageAsync(Arg.Any<string>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AnonymousOperatorCannotApplyOrConfirm()
    {
        var fixture = new Fixture(authenticated: false);
        Assert.Equal(401, Assert.IsType<ObjectResult>(await fixture.Apply()).StatusCode);
        Assert.Equal(401, Assert.IsType<ObjectResult>(await fixture.Confirm()).StatusCode);
        await fixture.Pull.DidNotReceive().ApplyAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
        await fixture.Pull.DidNotReceive().RetryAcknowledgementAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ApplicationUsesAuthenticatedActorAndReturnsToIngressState()
    {
        var fixture = new Fixture();
        string? actor = null;
        fixture.Pull.ApplyAsync("source", "target", Arg.Any<CancellationToken>()).Returns(_ =>
        {
            actor = fixture.Context.ActorId;
            return new RuntimeArtifactDeploymentResult { Accepted = true, Status = "Retired" };
        });
        var redirect = Assert.IsType<RedirectToPageResult>(await fixture.Apply());
        Assert.Equal("./Detail", redirect.PageName);
        Assert.Equal("runtime-user-id", actor);
        Assert.Null(fixture.Context.ActorId);
    }

    [Fact]
    public async Task LostAcknowledgementOffersConfirmationWithoutRepeatingApplication()
    {
        var fixture = new Fixture();
        fixture.Pull.ApplyAsync("source", "target", Arg.Any<CancellationToken>())
            .Returns(Task.FromException<RuntimeArtifactDeploymentResult>(new ArtifactPullAcknowledgementException(
                new RuntimeArtifactDeploymentResult { Accepted = true, Status = "Retired" }, new IOException("private-connection-detail"))));
        Assert.IsType<RedirectToPageResult>(await fixture.Apply());
        Assert.Equal("target", fixture.Page.ConfirmationTargetId);
        Assert.Equal("source", fixture.Page.ConfirmationSourceKey);
        Assert.DoesNotContain("private-connection-detail", fixture.Page.Outcome);

        fixture.Pull.RetryAcknowledgementAsync("source", "target", fixture.Artifact.Id.ToString(), Arg.Any<CancellationToken>())
            .Returns(new RuntimeArtifactDeploymentResult { Accepted = true, Status = "Retired" });
        Assert.IsType<RedirectToPageResult>(await fixture.Confirm());
        await fixture.Pull.Received(1).ApplyAsync("source", "target", Arg.Any<CancellationToken>());
        await fixture.Pull.Received(1).RetryAcknowledgementAsync("source", "target", fixture.Artifact.Id.ToString(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task UncertainFailureDoesNotExposeConnectionDetailsOrClaimSuccess()
    {
        var fixture = new Fixture();
        fixture.Pull.ApplyAsync("source", "target", Arg.Any<CancellationToken>())
            .Returns(Task.FromException<RuntimeArtifactDeploymentResult>(new IOException("private-connection-detail")));
        var result = Assert.IsType<ObjectResult>(await fixture.Apply());
        Assert.Equal(503, result.StatusCode);
        Assert.DoesNotContain("private-connection-detail", result.Value!.ToString());
        Assert.Contains("uncertain", result.Value!.ToString());
    }

    private sealed class Fixture
    {
        public IControlPlaneArtifactPullService Pull { get; } = Substitute.For<IControlPlaneArtifactPullService>();
        public RuntimeArtifactApplicationContext Context { get; } = new();
        public IAuthorizationService Authorization { get; } = Substitute.For<IAuthorizationService>();
        public OrchestratorRuntimeWebUIOptions Options { get; } = new() { ManagePolicy = "runtime.manage" };
        public RuntimeOrchestrationArtifact Artifact { get; } = new()
        {
            Id = Id.New(), OrchestrationDefinitionKey = "orders", Version = new SemanticVersion(1, 0, 0),
            ArtifactType = "orchestration-version.snapshot", ArtifactChecksum = new Checksum("checksum"),
            ArtifactPayload = new JsonObject(), IngressGeneration = 7
        };
        public LifecycleModel Page { get; }

        public Fixture(bool authenticated = true)
        {
            var repository = Substitute.For<IRuntimeArtifactRepository>();
            repository.GetById(Artifact.Id, Arg.Any<CancellationToken>()).Returns(Artifact);
            Pull.GetSources().Returns(new[] { new ControlPlaneDistributionSource { Key = "source", Name = "Design", IsEnabled = true } });
            Pull.GetPendingPageAsync("source", 1, 25, Arg.Any<CancellationToken>()).Returns(new PendingArtifactPage
            {
                PageNumber = 1, TotalPages = 1,
                Items = new[] { new PendingArtifactSummary { ReleaseTargetId = "target", OrchestrationDefinitionKey = "orders",
                    Version = "1.0.0", ArtifactType = "orchestration-version.deprecated", ReleaseStrategy = "Direct" } }
            });
            var http = new DefaultHttpContext();
            if (authenticated)
                http.User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, "runtime-user-id") }, "test"));
            Authorization.AuthorizeAsync(Arg.Any<ClaimsPrincipal>(), Arg.Any<object>(), "runtime.manage").Returns(AuthorizationResult.Success());
            Page = new LifecycleModel(new ArtifactLifecyclePageService(repository, Pull, Context), Authorization,
                Microsoft.Extensions.Options.Options.Create(Options))
            {
                PageContext = new PageContext { HttpContext = http },
                TempData = new TempDataDictionary(http, Substitute.For<ITempDataProvider>())
            };
        }

        public Task<IActionResult> Apply() => Page.OnPostApplyAsync(Artifact.Id.ToString(), "source", "target", 7, true);
        public Task<IActionResult> Confirm() => Page.OnPostConfirmAsync(Artifact.Id.ToString(), "source", "target");
    }
}
