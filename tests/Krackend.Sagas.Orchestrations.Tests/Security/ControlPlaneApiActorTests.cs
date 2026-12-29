using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Krackend.Sagas.Orchestrations.ControlPlane.Api;
using Krackend.Sagas.Orchestrations.ControlPlane.Api.Auditing;
using Krackend.Sagas.Orchestrations.ControlPlane.Auditing;
using Krackend.Sagas.Orchestrations.Abstractions.Distribution;
using CPDesign = Krackend.Sagas.Orchestrations.ControlPlane.Application.Design;
using CPDistribution = Krackend.Sagas.Orchestrations.ControlPlane.Application.Distribution;
using CPSecurity = Krackend.Sagas.Orchestrations.ControlPlane.Application.Security;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Krackend.Sagas.Orchestrations.Tests.Security;

/// <summary>Verifies audit identities at the actual Control Plane HTTP boundary before service effects.</summary>
public sealed class ControlPlaneApiActorTests
{
    [Fact]
    public async Task CorrelatedExportWorksWithAndWithoutOptionalIdentitySource()
    {
        var correlation = Guid.NewGuid();
        var store = Substitute.For<IOperationAuditStore>();
        store.ReadRecentAsync(100, Arg.Any<CancellationToken>()).Returns(new[]
        {
            new OperationAuditRecord(1, new OperationAuditEvent("subject-1", "edit", "Team", "team-1",
                null, null, null, null, "succeeded", correlation, DateTime.UtcNow), "", "")
        });
        var identity = Substitute.For<IIdentityAuditSource>();
        identity.ReadRecentAsync(100, Arg.Any<CancellationToken>()).Returns(new IdentityAuditEntry[]
        {
            new("subject-1", correlation, "SignInSucceeded", "succeeded", DateTimeOffset.UtcNow)
        });
        var principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim("krackend:actor_id", "subject-1")], "test"));
        var path = $"/api/control/audit/correlated?actorId=subject-1&correlationId={correlation:D}";

        await using (var host = await BuildHostAsync(principal, auditStore: store, identitySource: identity,
            allowAuditRead: true))
        {
            using var client = host.App.GetTestClient();
            using var response = await client.GetAsync(path);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.Equal(2, body.RootElement.GetArrayLength());
            Assert.Contains(body.RootElement.EnumerateArray(), entry => entry.GetProperty("stream").GetString() == "identity");
            Assert.DoesNotContain("metadata", await response.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);
        }

        await using (var host = await BuildHostAsync(principal, auditStore: store, allowAuditRead: true))
        {
            using var client = host.App.GetTestClient();
            using var response = await client.GetAsync(path);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.Equal("operation", Assert.Single(body.RootElement.EnumerateArray()).GetProperty("stream").GetString());
        }
    }

    [Fact]
    public async Task AuthenticatedReleaseCreatesAnOperationAuditEvent()
    {
        var store = Substitute.For<IOperationAuditStore>();
        await using var host = await BuildHostAsync(
            new ClaimsPrincipal(new ClaimsIdentity([new Claim("oid", "signed-in-user")], "test")), auditStore: store);

        using var response = await SendAsync(host.App, "release");

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var call = Assert.Single(store.ReceivedCalls().Where(x => x.GetMethodInfo().Name == nameof(IOperationAuditStore.AppendAsync)));
        var record = Assert.IsType<OperationAuditEvent>(call.GetArguments()[0]);
        Assert.Equal("signed-in-user", record.Actor);
        Assert.Equal("release", record.Action);
        Assert.Equal("artifact", record.ArtifactId);
        Assert.Equal("succeeded", record.Result);
        Assert.NotEqual(Guid.Empty, record.CorrelationId);
        Assert.Equal(record.CorrelationId.ToString("D"), response.Headers.GetValues("X-Correlation-Id").Single());
    }

    [Fact]
    public async Task HostActorAndCorrelationIdTakePrecedenceAtHttpBoundary()
    {
        var correlation = Guid.NewGuid();
        var store = Substitute.For<IOperationAuditStore>();
        await using var host = await BuildHostAsync(new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim("krackend:actor_id", "subject-1"), new Claim("oid", "external-1")], "test")), auditStore: store);
        using var client = host.App.GetTestClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/control/distribution/releases")
        {
            Content = new StringContent(JsonSerializer.Serialize(new CPDistribution.CreateReleaseInput(
                "artifact", "forged", "Direct", ["node"], "notes")), Encoding.UTF8, "application/json")
        };
        request.Headers.Add("X-Correlation-Id", correlation.ToString("N"));

        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var call = Assert.Single(store.ReceivedCalls().Where(x => x.GetMethodInfo().Name == nameof(IOperationAuditStore.AppendAsync)));
        var auditEvent = Assert.IsType<OperationAuditEvent>(call.GetArguments()[0]);
        Assert.Equal("subject-1", auditEvent.Actor);
        Assert.Equal(correlation, auditEvent.CorrelationId);
        Assert.Equal(correlation.ToString("D"), response.Headers.GetValues("X-Correlation-Id").Single());
    }

    [Fact]
    public async Task AuditedOperationsRejectAnonymousActorsBeforeMutation()
    {
        var store = Substitute.For<IOperationAuditStore>();
        await using var host = await BuildHostAsync(new ClaimsPrincipal(), requireAuthentication: false, auditStore: store);

        using var response = await SendAsync(host.App, "release");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        host.AssertNoEffects();
        Assert.Empty(store.ReceivedCalls());
    }

    [Fact]
    public async Task FailedPushResultIsRecordedAsFailedWithItsArtifactId()
    {
        var store = Substitute.For<IOperationAuditStore>();
        await using var host = await BuildHostAsync(
            new ClaimsPrincipal(new ClaimsIdentity([new Claim("oid", "signed-in-user")], "test")), auditStore: store);
        host.Delivery.Push(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new RuntimeArtifactDeliveryResult { Succeeded = false, ArtifactId = "artifact-3" });

        using var response = await SendAsync(host.App, "push");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var calls = store.ReceivedCalls().Where(x => x.GetMethodInfo().Name == nameof(IOperationAuditStore.AppendAsync)).ToArray();
        Assert.Equal(2, calls.Length);
        var attempt = Assert.IsType<OperationAuditEvent>(calls[0].GetArguments()[0]);
        Assert.Equal("attempted", attempt.Result);
        var auditEvent = Assert.IsType<OperationAuditEvent>(calls[1].GetArguments()[0]);
        Assert.Equal(attempt.CorrelationId, auditEvent.CorrelationId);
        Assert.Equal("failed", auditEvent.Result);
        Assert.Equal("artifact-3", auditEvent.ArtifactId);
        Assert.Equal("target", auditEvent.ResourceId);
    }

    [Theory]
    [InlineData("team", "POST", "/security/teams", "Actor")]
    [InlineData("team", "PUT", "/security/teams/team", "Actor")]
    [InlineData("definition", "POST", "/design/orchestrations", "CreatedBy")]
    [InlineData("definition", "PUT", "/design/orchestrations/definition", "UpdatedBy")]
    [InlineData("version", "POST", "/design/orchestrations/definition/versions", "CreatedBy")]
    [InlineData("version", "PUT", "/design/versions/version", "UpdatedBy")]
    public async Task WriteCommandsReceiveTheAuthenticatedActor(string target, string method, string path, string actorProperty)
    {
        await using var host = await BuildHostAsync(
            new ClaimsPrincipal(new ClaimsIdentity([new Claim("oid", "signed-in-user")], "test")));
        using var client = host.App.GetTestClient();
        var body = new
        {
            teamId = "team", key = "key", name = "name", displayName = "team", domainId = "domain",
            ownerTeamId = "owner", orchestrationDefinitionId = "definition", id = "version",
            version = "1.0", status = 0, versionLabel = "v1", checksum = "checksum",
            description = "description", notes = "notes", tags = Array.Empty<string>(),
            actor = "forged", createdBy = "forged", updatedBy = "forged"
        };
        using var request = new HttpRequestMessage(new HttpMethod(method), "/api/control" + path)
        { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };

        using var response = await client.SendAsync(request);

        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        object service = target switch { "team" => host.Teams, "definition" => host.Definitions, _ => host.Versions };
        var command = Assert.Single(service.ReceivedCalls()).GetArguments()[0]!;
        Assert.Equal("signed-in-user", command.GetType().GetProperty(actorProperty)!.GetValue(command));
    }

    [Fact]
    public async Task CreatedDefinitionAuditCarriesTheResultingResourceReference()
    {
        var store = Substitute.For<IOperationAuditStore>();
        await using var host = await BuildHostAsync(
            new ClaimsPrincipal(new ClaimsIdentity([new Claim("oid", "operator-17")], "test")), auditStore: store);
        host.Definitions.Create(Arg.Any<CPDesign.CreateOrchestrationDefinitionCommand>(), Arg.Any<CancellationToken>())
            .Returns("definition-17");
        using var client = host.App.GetTestClient();
        using var content = new StringContent(JsonSerializer.Serialize(new
        {
            key = "key", name = "name", domainId = "domain", ownerTeamId = "team", createdBy = "forged",
            tags = Array.Empty<string>()
        }), Encoding.UTF8, "application/json");

        using var response = await client.PostAsync("/api/control/design/orchestrations", content);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var call = Assert.Single(store.ReceivedCalls().Where(x => x.GetMethodInfo().Name == nameof(IOperationAuditStore.AppendAsync)));
        var auditEvent = Assert.IsType<OperationAuditEvent>(call.GetArguments()[0]);
        Assert.Equal("definition-17", auditEvent.ResourceId);
        Assert.Null(auditEvent.BeforeReference);
        Assert.Equal("definition-17", auditEvent.AfterReference);
    }

    [Fact]
    public async Task CreatedVersionAuditCarriesTheResultingVersionId()
    {
        var store = Substitute.For<IOperationAuditStore>();
        await using var host = await BuildHostAsync(
            new ClaimsPrincipal(new ClaimsIdentity([new Claim("oid", "operator-17")], "test")), auditStore: store);
        host.Versions.Create(Arg.Any<CPDesign.CreateOrchestrationVersionCommand>(), Arg.Any<CancellationToken>())
            .Returns("version-17");
        using var client = host.App.GetTestClient();
        using var content = new StringContent(JsonSerializer.Serialize(new
        {
            orchestrationDefinitionId = "definition-17", versionLabel = "v1", createdBy = "forged"
        }), Encoding.UTF8, "application/json");

        using var response = await client.PostAsync("/api/control/design/orchestrations/definition-17/versions", content);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var call = Assert.Single(store.ReceivedCalls().Where(x => x.GetMethodInfo().Name == nameof(IOperationAuditStore.AppendAsync)));
        var auditEvent = Assert.IsType<OperationAuditEvent>(call.GetArguments()[0]);
        Assert.Equal("version-17", auditEvent.ResourceId);
        Assert.Null(auditEvent.BeforeReference);
        Assert.Equal("version-17", auditEvent.VersionId);
    }

    [Fact]
    public async Task SubmittedReviewAuditCarriesTheCreatedReviewIdAndParentVersion()
    {
        var store = Substitute.For<IOperationAuditStore>();
        await using var host = await BuildHostAsync(
            new ClaimsPrincipal(new ClaimsIdentity([new Claim("oid", "operator-17")], "test")), auditStore: store);
        host.Reviews.Request(Arg.Any<CPDesign.RequestOrchestrationVersionReviewCommand>(), Arg.Any<CancellationToken>())
            .Returns("review-17");

        using var response = await SendAsync(host.App, "request");

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var call = Assert.Single(store.ReceivedCalls().Where(x => x.GetMethodInfo().Name == nameof(IOperationAuditStore.AppendAsync)));
        var auditEvent = Assert.IsType<OperationAuditEvent>(call.GetArguments()[0]);
        Assert.Equal("review-17", auditEvent.ResourceId);
        Assert.Equal("version", auditEvent.VersionId);
    }

    [Fact]
    public async Task ActivationAuditUsesPersistedBeforeAndAfterReferences()
    {
        var store = Substitute.For<IOperationAuditStore>();
        var references = Substitute.For<IOperationAuditResourceReferenceProvider>();
        references.ReadAsync("orchestrations", "definition", Arg.Any<CancellationToken>())
            .Returns(new OperationAuditResourceReference("sha256:before", null, null),
                new OperationAuditResourceReference("sha256:after", null, null));
        await using var host = await BuildHostAsync(
            new ClaimsPrincipal(new ClaimsIdentity([new Claim("oid", "operator-17")], "test")),
            auditStore: store, references: references);
        host.Definitions.Activate(Arg.Any<CPDesign.ActivateOrchestrationDefinitionCommand>(), Arg.Any<CancellationToken>())
            .Returns(true);

        using var response = await SendAsync(host.App, "activate");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var call = Assert.Single(store.ReceivedCalls().Where(x => x.GetMethodInfo().Name == nameof(IOperationAuditStore.AppendAsync)));
        var auditEvent = Assert.IsType<OperationAuditEvent>(call.GetArguments()[0]);
        Assert.Equal("sha256:before", auditEvent.BeforeReference);
        Assert.Equal("sha256:after", auditEvent.AfterReference);
    }

    [Fact]
    public async Task TeamMemberRemovalAuditIdentifiesTeamAndMember()
    {
        var store = Substitute.For<IOperationAuditStore>();
        await using var host = await BuildHostAsync(
            new ClaimsPrincipal(new ClaimsIdentity([new Claim("oid", "operator-17")], "test")), auditStore: store);
        using var client = host.App.GetTestClient();

        using var response = await client.DeleteAsync("/api/control/security/teams/team-1/members/user-1");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        var call = Assert.Single(store.ReceivedCalls().Where(x => x.GetMethodInfo().Name == nameof(IOperationAuditStore.AppendAsync)));
        var auditEvent = Assert.IsType<OperationAuditEvent>(call.GetArguments()[0]);
        Assert.Equal("team-1/user-1", auditEvent.ResourceId);
        Assert.Equal("retire", auditEvent.Action);
        Assert.Null(auditEvent.AfterReference);
    }

    [Theory]
    [InlineData("release")]
    [InlineData("push")]
    [InlineData("request")]
    [InlineData("abandon")]
    [InlineData("approve")]
    [InlineData("reject")]
    [InlineData("abort")]
    [InlineData("apply")]
    [InlineData("team-status")]
    [InlineData("activate")]
    [InlineData("deactivate")]
    public async Task AuditWritersUseOnlyAuthenticatedIdentityClaims(string operation)
    {
        var principal = new ClaimsPrincipal([
            new ClaimsIdentity([new Claim("oid", "untrusted-identity")]),
            new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "signed-in-user")], "test")]);
        await using var host = await BuildHostAsync(principal);

        using var response = await SendAsync(host.App, operation);

        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        Assert.Equal("signed-in-user", host.RecordedActor(operation));
    }

    [Theory]
    [InlineData("release")]
    [InlineData("push")]
    [InlineData("request")]
    [InlineData("abandon")]
    [InlineData("approve")]
    [InlineData("reject")]
    [InlineData("abort")]
    [InlineData("apply")]
    [InlineData("team-status")]
    [InlineData("activate")]
    [InlineData("deactivate")]
    public async Task AuthenticatedIdentityWithoutActorCannotFallBackToSubmittedActor(string operation)
    {
        var principal = new ClaimsPrincipal([
            new ClaimsIdentity([new Claim("oid", "untrusted-identity")]),
            new ClaimsIdentity([], "test")]);
        await using var host = await BuildHostAsync(principal);

        using var response = await SendAsync(host.App, operation);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        host.AssertNoEffects();
        Assert.DoesNotContain("untrusted-identity", await response.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData("blank")]
    [InlineData("control")]
    [InlineData("long")]
    public async Task InvalidAuthenticatedReleaseActorIsDeniedBeforeCreate(string invalid)
    {
        var value = invalid switch { "blank" => " ", "control" => "user\nadmin", _ => new string('a', 129) };
        var principal = new ClaimsPrincipal(new ClaimsIdentity([
            new Claim("oid", value), new Claim(ClaimTypes.NameIdentifier, "secondary-id")], "test"));
        await using var host = await BuildHostAsync(principal);

        using var response = await SendAsync(host.App, "release");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        host.AssertNoEffects();
    }

    [Theory]
    [InlineData("oid", "object-id")]
    [InlineData(ClaimTypes.NameIdentifier, "name-id")]
    [InlineData("sub", "subject-id")]
    [InlineData(ClaimTypes.Name, "identity-name")]
    public async Task ReleaseUsesAvailableAuthenticatedClaim(string claim, string actor)
    {
        await using var host = await BuildHostAsync(new ClaimsPrincipal(new ClaimsIdentity([new Claim(claim, actor)], "test")));
        using var response = await SendAsync(host.App, "release");
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal(actor, host.RecordedActor("release"));
        var input = Assert.IsType<CPDistribution.CreateReleaseInput>(Assert.Single(host.Releases.ReceivedCalls()).GetArguments()[0]);
        Assert.Equal("artifact", input.ArtifactId);
        Assert.Equal("Direct", input.Strategy);
        Assert.Equal(["node"], input.RuntimeNodeIds);
        Assert.Equal("notes", input.Notes);
    }

    [Fact]
    public async Task AuthenticatedClaimPriorityAndBoundaryArePreserved()
    {
        var actor = new string('a', 128);
        await using var host = await BuildHostAsync(new ClaimsPrincipal(new ClaimsIdentity([
            new Claim("oid", actor), new Claim(ClaimTypes.NameIdentifier, "secondary-id"),
            new Claim("sub", "subject-id"), new Claim(ClaimTypes.Name, "name")], "test")));
        using var response = await SendAsync(host.App, "release");
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal(actor, host.RecordedActor("release"));
    }

    [Theory]
    [InlineData("release", "forged-actor", "forged-actor")]
    [InlineData("release", " ", "web-ui")]
    [InlineData("push", "forged-actor", "forged-actor")]
    [InlineData("push", " ", "api")]
    public async Task ExplicitAnonymousHostRetainsLegacyActorCompatibility(string operation, string submitted, string expected)
    {
        await using var host = await BuildHostAsync(new ClaimsPrincipal(), requireAuthentication: false);
        using var response = await SendAsync(host.App, operation, submitted);
        Assert.True(response.IsSuccessStatusCode);
        Assert.Equal(expected, host.RecordedActor(operation));
    }

    [Fact]
    public async Task MissingAuthenticationStillRequiresHostAuthorization()
    {
        await using var host = await BuildHostAsync(new ClaimsPrincipal());
        using var response = await SendAsync(host.App, "release");
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        host.AssertNoEffects();
    }

    [Theory]
    [InlineData("activate")]
    [InlineData("deactivate")]
    [InlineData("team-status")]
    public async Task UnsupportedStatusProvidersReturnSafeUnavailableResponses(string operation)
    {
        await using var host = await BuildHostAsync(new ClaimsPrincipal(new ClaimsIdentity([new Claim("oid", "operator")], "test")));
        host.Definitions.Activate(Arg.Any<CPDesign.ActivateOrchestrationDefinitionCommand>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<bool>(new NotSupportedException("private-provider-detail")));
        host.Definitions.Deactivate(Arg.Any<CPDesign.DeactivateOrchestrationDefinitionCommand>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<bool>(new NotSupportedException("private-provider-detail")));
        host.Teams.SetIsActive(Arg.Any<CPSecurity.SetTeamIsActiveCommand>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<bool>(new NotSupportedException("private-provider-detail")));
        using var response = await SendAsync(host.App, operation);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.DoesNotContain("private-provider", await response.Content.ReadAsStringAsync());
    }

    private static async Task<Host> BuildHostAsync(ClaimsPrincipal principal, bool requireAuthentication = true,
        IOperationAuditStore auditStore = null, IOperationAuditResourceReferenceProvider references = null,
        IIdentityAuditSource identitySource = null, bool allowAuditRead = false)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(principal);
        if (auditStore is not null) builder.Services.AddSingleton(auditStore);
        if (identitySource is not null) builder.Services.AddSingleton(identitySource);
        if (references is not null) builder.Services.AddSingleton(references);
        builder.Services.AddAuthentication("actor-test").AddScheme<AuthenticationSchemeOptions, PrincipalAuthenticationHandler>("actor-test", _ => { });
        builder.Services.AddAuthorization(options => options.AddPolicy("writers", policy => policy.RequireAuthenticatedUser()));
        var reviews = Substitute.For<CPDesign.IOrchestrationVersionReviewApplicationService>();
        var versions = Substitute.For<CPDesign.IOrchestrationVersionApplicationService>();
        var releases = Substitute.For<CPDistribution.IReleaseApplicationService>();
        var delivery = Substitute.For<CPDistribution.IArtifactDeliveryApplicationService>();
        var teams = Substitute.For<CPSecurity.ITeamApplicationService>();
        var definitions = Substitute.For<CPDesign.IOrchestrationApplicationService>();
        builder.Services.AddSingleton(reviews);
        builder.Services.AddSingleton(versions);
        builder.Services.AddSingleton(releases);
        builder.Services.AddSingleton(delivery);
        builder.Services.AddSingleton(teams);
        builder.Services.AddSingleton(definitions);
        var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapKrackendOrchestrationsControlPlaneApi(options =>
        {
            options.RoutePrefix = "/api/control";
            if (requireAuthentication) options.AuthorizationPolicy = "writers";
            if (allowAuditRead) options.Authorization.SecurityManagePolicy = "writers";
        });
        await app.StartAsync();
        return new Host(app, reviews, versions, releases, delivery, teams, definitions);
    }

    private static async Task<HttpResponseMessage> SendAsync(WebApplication app, string operation, string actor = "forged-actor")
    {
        var path = operation switch
        {
            "release" => "/distribution/releases",
            "push" => "/distribution/release-targets/target/push",
            "request" => "/design/versions/version/reviews",
            "abandon" => "/design/versions/version/abandon",
            "team-status" => "/security/teams/team/status",
            "activate" or "deactivate" => $"/design/orchestrations/definition/{operation}",
            _ => $"/design/reviews/review/{operation}"
        };
        object body = operation == "release"
            ? new CPDistribution.CreateReleaseInput("artifact", actor, "Direct", ["node"], "notes")
            : new { actor, isActive = false, operation = 0, comment = "comment", version = "1.0.0", versionLabel = "v1", description = "description", notes = "notes" };
        using var client = app.GetTestClient();
        if (operation is "activate" or "deactivate") return await client.PostAsync("/api/control" + path, null);
        return await client.PostAsync("/api/control" + path, new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"));
    }

    private sealed record Host(WebApplication App, CPDesign.IOrchestrationVersionReviewApplicationService Reviews,
        CPDesign.IOrchestrationVersionApplicationService Versions, CPDistribution.IReleaseApplicationService Releases,
        CPDistribution.IArtifactDeliveryApplicationService Delivery, CPSecurity.ITeamApplicationService Teams,
        CPDesign.IOrchestrationApplicationService Definitions) : IAsyncDisposable
    {
        public string? RecordedActor(string operation)
        {
            object service = operation switch { "release" => Releases, "push" => Delivery, "abandon" => Versions, "team-status" => Teams, "activate" or "deactivate" => Definitions, _ => Reviews };
            var arguments = Assert.Single(service.ReceivedCalls()).GetArguments();
            if (operation == "push") return Assert.IsType<string>(arguments[1]);
            var command = arguments[0]!;
            var name = operation switch
            {
                "release" or "request" => "RequestedBy", "abandon" => "AbandonedBy", "approve" => "ApprovedBy",
                "reject" => "RejectedBy", "abort" => "AbortedBy", "apply" => "AppliedBy", _ => "Actor"
            };
            return command.GetType().GetProperty(name)!.GetValue(command) as string;
        }

        public void AssertNoEffects()
        {
            Assert.Empty(Reviews.ReceivedCalls());
            Assert.Empty(Versions.ReceivedCalls());
            Assert.Empty(Releases.ReceivedCalls());
            Assert.Empty(Delivery.ReceivedCalls());
            Assert.Empty(Teams.ReceivedCalls());
            Assert.Empty(Definitions.ReceivedCalls());
        }

        public ValueTask DisposeAsync() => App.DisposeAsync();
    }

    private sealed class PrincipalAuthenticationHandler(IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger, UrlEncoder encoder, ClaimsPrincipal principal) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync() => Task.FromResult(
            principal.Identities.Any(identity => identity.IsAuthenticated)
                ? AuthenticateResult.Success(new AuthenticationTicket(principal, Scheme.Name)) : AuthenticateResult.NoResult());
    }
}
