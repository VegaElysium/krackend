using System.Net;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using CPDesign = Krackend.Sagas.Orchestrations.ControlPlane.Application.Design;
using CPSecurity = Krackend.Sagas.Orchestrations.ControlPlane.Application.Security;
using Krackend.Sagas.Orchestrations.ControlPlane.WebUI;
using Krackend.Sagas.Orchestrations.ControlPlane.Auditing;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Krackend.Sagas.Orchestrations.Tests.WebUI;

/// <summary>Exercises status audit identity and visible projections through compiled Razor and HTTP.</summary>
public sealed class ControlPlaneStatusHttpTests
{
    [Fact]
    public async Task AuthenticatedStatusPostWritesAnOperationEvent()
    {
        var store = Substitute.For<IOperationAuditStore>();
        await using var host = await BuildHost("deactivate", auditStore: store);

        using var response = await Post(host.App, "deactivate", "mixed");

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var call = Assert.Single(store.ReceivedCalls().Where(x => x.GetMethodInfo().Name == nameof(IOperationAuditStore.AppendAsync)));
        var auditEvent = Assert.IsType<OperationAuditEvent>(call.GetArguments()[0]);
        Assert.Equal("trusted-operator", auditEvent.Actor);
        Assert.Equal("definition", auditEvent.ResourceId);
        Assert.Equal("succeeded", auditEvent.Result);
        Assert.NotEqual(Guid.Empty, auditEvent.CorrelationId);
    }

    [Fact]
    public async Task UnavailableStatusPostRecordsFailure()
    {
        var store = Substitute.For<IOperationAuditStore>();
        await using var host = await BuildHost("deactivate", unsupported: true, auditStore: store);

        using var response = await Post(host.App, "deactivate", "mixed");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        var call = Assert.Single(store.ReceivedCalls().Where(x => x.GetMethodInfo().Name == nameof(IOperationAuditStore.AppendAsync)));
        var auditEvent = Assert.IsType<OperationAuditEvent>(call.GetArguments()[0]);
        Assert.Equal("failed", auditEvent.Result);
    }

    [Theory]
    [InlineData("team")]
    [InlineData("activate")]
    [InlineData("deactivate")]
    [InlineData("toggle-off")]
    [InlineData("toggle-on")]
    public async Task StatusPostsUseTheAuthenticatedIdentityWithValidAntiforgery(string operation)
    {
        await using var host = await BuildHost(operation);
        using var response = await Post(host.App, operation, "mixed");
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("trusted-operator", Assert.Single(host.Writes()).GetType().GetProperty("Actor")!.GetValue(Assert.Single(host.Writes())));
    }

    [Theory]
    [InlineData("team")]
    [InlineData("activate")]
    [InlineData("deactivate")]
    [InlineData("toggle-off")]
    public async Task InvalidAuthenticatedActorIsForbiddenBeforeAnyStatusWrite(string operation)
    {
        await using var host = await BuildHost(operation);
        using var response = await Post(host.App, operation, "invalid");
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Empty(host.Writes());
    }

    [Theory]
    [InlineData("team")]
    [InlineData("activate")]
    [InlineData("deactivate")]
    [InlineData("toggle-off")]
    public async Task UnsupportedAuditedProviderReturnsSafeUnavailable(string operation)
    {
        await using var host = await BuildHost(operation, unsupported: true);
        using var response = await Post(host.App, operation, "mixed");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.DoesNotContain("private-provider", await response.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData("team")]
    [InlineData("activate")]
    public async Task HostAuthenticationIsStillRequired(string operation)
    {
        await using var host = await BuildHost(operation);
        using var response = await Post(host.App, operation, "anonymous");
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Empty(host.Writes());
    }

    [Fact]
    public async Task StatusPostWithoutAntiforgeryCannotWrite()
    {
        await using var host = await BuildHost("team");
        using var response = await Post(host.App, "team", "mixed", token: false);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(host.Writes());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DefinitionDetailsActuallyRenderStatusAuditOrExplicitUnknown(bool recorded)
    {
        await using var host = await BuildHost("deactivate", recorded: recorded);
        using var client = host.App.GetTestClient();
        client.DefaultRequestHeaders.Add("X-Identity", "mixed");
        using var response = await client.GetAsync("/test/definition?orchestrationId=definition");
        var html = await response.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("Definition status audit", html);
        Assert.Contains("Status changed by", html);
        Assert.Contains(recorded ? "actor-canary&lt;unsafe&gt;" : "Not recorded", html);
        if (recorded) Assert.Contains("2026-12-22 11:00:00Z", html);
        Assert.DoesNotContain("actor-canary<unsafe>", html);
    }

    [Theory]
    [InlineData("teams", true)]
    [InlineData("teams", false)]
    [InlineData("orchestrations", true)]
    [InlineData("orchestrations", false)]
    public async Task CatalogJsonProjectsRecordedStatusOrExplicitUnknown(string catalog, bool recorded)
    {
        await using var host = await BuildHost("team", recorded: recorded);
        using var client = host.App.GetTestClient();
        client.DefaultRequestHeaders.Add("X-Identity", "mixed");
        using var response = await client.GetAsync($"/test/{catalog}?handler=List");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var item = Assert.Single(json.RootElement.GetProperty("items").EnumerateArray());
        Assert.Equal(recorded ? "actor-canary<unsafe>" : "Not recorded", item.GetProperty("statusChangedBy").GetString());
        Assert.Equal(recorded ? "2026-12-22 11:00:00Z" : "Not recorded", item.GetProperty("statusChangedOnUtc").GetString());
    }

    private static async Task<Host> BuildHost(string operation, bool unsupported = false, bool recorded = true, IOperationAuditStore auditStore = null)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseTestServer();
        builder.Services.AddAuthentication("test").AddScheme<AuthenticationSchemeOptions, IdentityHandler>("test", _ => { });
        builder.Services.AddAuthorization(options => options.AddPolicy("writers", policy => policy.RequireAuthenticatedUser().RequireRole("Writer")));
        builder.Services.AddOrchestratorControlPlaneWebUI();
        if (auditStore is not null) builder.Services.AddSingleton(auditStore);
        builder.Services.Configure<RazorPagesOptions>(options =>
        {
            options.Conventions.AddAreaPageRoute("OrchestratorSecurity", "/Teams/Index", "test/teams");
            options.Conventions.AddAreaPageRoute("OrchestratorDesign", "/Orchestrations/Index", "test/orchestrations");
            options.Conventions.AddAreaPageRoute("OrchestratorDesign", "/Orchestrations/Details", "test/definition");
        });
        var teams = Substitute.For<CPSecurity.ITeamApplicationService>();
        var definitions = Substitute.For<CPDesign.IOrchestrationApplicationService>();
        var actor = recorded ? "actor-canary<unsafe>" : "";
        DateTime? time = recorded ? new DateTime(2026, 12, 22, 11, 0, 0, DateTimeKind.Utc) : null;
        var definition = new CPDesign.OrchestrationDefinitionModel
        { Id = "definition", Name = "Definition", Key = "definition", IsActive = operation != "toggle-on", StatusChangedBy = actor, StatusChangedOnUtc = time };
        definitions.GetById(Arg.Any<CPDesign.GetOrchestrationDefinitionByIdQuery>(), Arg.Any<CancellationToken>()).Returns(definition);
        definitions.GetAll(Arg.Any<CPDesign.GetOrchestrationDefinitionsQuery>(), Arg.Any<CancellationToken>())
            .Returns(new CPDesign.ApplicationPagedResult<CPDesign.OrchestrationDefinitionModel>(1, 1, 1, 25, [definition]));
        teams.GetAll(Arg.Any<CPSecurity.GetTeamsQuery>(), Arg.Any<CancellationToken>()).Returns(
            new CPSecurity.ApplicationPagedResult<CPSecurity.TeamModel>(1, 1, 1, 25,
                [new CPSecurity.TeamModel { Id = "team", Key = "team", DisplayName = "Team", IsActive = true, StatusChangedBy = actor, StatusChangedOnUtc = time }]));
        teams.SetIsActive(Arg.Any<CPSecurity.SetTeamIsActiveCommand>(), Arg.Any<CancellationToken>()).Returns(true);
        definitions.Activate(Arg.Any<CPDesign.ActivateOrchestrationDefinitionCommand>(), Arg.Any<CancellationToken>()).Returns(true);
        definitions.Deactivate(Arg.Any<CPDesign.DeactivateOrchestrationDefinitionCommand>(), Arg.Any<CancellationToken>()).Returns(true);
        if (unsupported)
        {
            teams.SetIsActive(Arg.Any<CPSecurity.SetTeamIsActiveCommand>(), Arg.Any<CancellationToken>()).Returns(Task.FromException<bool>(new NotSupportedException("private-provider")));
            definitions.Activate(Arg.Any<CPDesign.ActivateOrchestrationDefinitionCommand>(), Arg.Any<CancellationToken>()).Returns(Task.FromException<bool>(new NotSupportedException("private-provider")));
            definitions.Deactivate(Arg.Any<CPDesign.DeactivateOrchestrationDefinitionCommand>(), Arg.Any<CancellationToken>()).Returns(Task.FromException<bool>(new NotSupportedException("private-provider")));
        }
        builder.Services.AddSingleton(teams);
        builder.Services.AddSingleton(definitions);
        builder.Services.AddSingleton(Substitute.For<CPDesign.IDomainApplicationService>());
        builder.Services.AddSingleton(Substitute.For<CPDesign.IOrchestrationVersionApplicationService>());
        builder.Services.AddSingleton(Substitute.For<CPDesign.IOrchestrationVersionReviewApplicationService>());
        builder.Services.AddSingleton(Substitute.For<CPDesign.IOrchestrationVersionPackageService>());
        builder.Services.AddSingleton(Substitute.For<CPDesign.IStageApplicationService>());
        builder.Services.AddSingleton(Substitute.For<CPDesign.ITaskApplicationService>());
        builder.Services.AddSingleton(Substitute.For<CPDesign.ITriggerBindingApplicationService>());
        var app = builder.Build();
        app.UseRouting();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapGet("/test/token", (Microsoft.AspNetCore.Http.HttpContext context, IAntiforgery antiforgery) =>
        {
            var tokens = antiforgery.GetAndStoreTokens(context);
            return Microsoft.AspNetCore.Http.Results.Json(new { tokens.HeaderName, tokens.RequestToken });
        });
        app.MapRazorPages().RequireAuthorization("writers");
        await app.StartAsync();
        teams.ClearReceivedCalls();
        definitions.ClearReceivedCalls();
        return new(app, teams, definitions);
    }

    private static async Task<HttpResponseMessage> Post(WebApplication app, string operation, string identity, bool token = true)
    {
        using var client = app.GetTestClient();
        client.DefaultRequestHeaders.Add("X-Identity", identity);
        var route = operation switch
        {
            "team" => "/test/teams?handler=SetIsActive",
            "activate" => "/test/orchestrations?handler=SetActive",
            "deactivate" => "/test/orchestrations?handler=SetInactive",
            _ => "/test/definition?handler=ToggleActive"
        };
        var form = new Dictionary<string, string> { ["teamId"] = "team", ["orchestrationId"] = "definition", ["isActive"] = "false", ["actor"] = "forged" };
        if (token)
        {
            using var response = await client.GetAsync("/test/token");
            response.EnsureSuccessStatusCode();
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            client.DefaultRequestHeaders.Add(json.RootElement.GetProperty("headerName").GetString()!, json.RootElement.GetProperty("requestToken").GetString());
            client.DefaultRequestHeaders.Add("Cookie", string.Join("; ", response.Headers.GetValues("Set-Cookie").Select(value => value.Split(';')[0])));
        }
        return await client.PostAsync(route, new FormUrlEncodedContent(form));
    }

    private sealed record Host(WebApplication App, CPSecurity.ITeamApplicationService Teams, CPDesign.IOrchestrationApplicationService Definitions) : IAsyncDisposable
    {
        public object[] Writes() => Teams.ReceivedCalls().Concat(Definitions.ReceivedCalls())
            .Where(call => call.GetMethodInfo().Name is "Activate" or "Deactivate" or "SetIsActive")
            .Select(call => call.GetArguments()[0]!).ToArray();
        public ValueTask DisposeAsync() => App.DisposeAsync();
    }

    private sealed class IdentityHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var mode = Request.Headers["X-Identity"].ToString();
            if (mode == "anonymous") return Task.FromResult(AuthenticateResult.NoResult());
            var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, "trusted-operator"), new(ClaimTypes.Role, "Writer") };
            if (mode == "invalid") claims.Add(new Claim("oid", " "));
            var principal = new ClaimsPrincipal([new ClaimsIdentity([new Claim("oid", "untrusted-identity")]), new ClaimsIdentity(claims, Scheme.Name)]);
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal, Scheme.Name)));
        }
    }
}
