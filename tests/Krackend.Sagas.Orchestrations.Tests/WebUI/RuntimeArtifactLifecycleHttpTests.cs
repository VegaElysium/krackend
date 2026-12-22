using System.Net;
using System.Security.Claims;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Krackend.Sagas.Orchestrations.Abstractions.Distribution;
using Krackend.Sagas.Orchestrations.Abstractions.Primitives;
using Krackend.Sagas.Orchestrations.Abstractions.Runtime;
using Krackend.Sagas.Orchestrations.Abstractions.Runtime.Storage;
using Krackend.Sagas.Orchestrations.Runtime.Distribution;
using Krackend.Sagas.Orchestrations.Runtime.WebUI;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Krackend.Sagas.Orchestrations.Tests.WebUI;

/// <summary>Exercises the compiled lifecycle Razor route, forms and authenticated application over HTTP.</summary>
public sealed class RuntimeArtifactLifecycleHttpTests
{
    [Fact]
    public async Task LifecycleFormRequiresAntiforgeryAuthenticationAndExplicitConfirmation()
    {
        var artifact = new RuntimeOrchestrationArtifact
        {
            Id = Id.New(), OrchestrationDefinitionKey = "orders", Version = new SemanticVersion(1, 0, 0),
            ArtifactType = "orchestration-version.snapshot", ArtifactChecksum = new Checksum("checksum"),
            ArtifactPayload = new JsonObject(), IngressGeneration = 7
        };
        var repository = Substitute.For<IRuntimeArtifactRepository>();
        repository.GetById(artifact.Id, Arg.Any<CancellationToken>()).Returns(artifact);
        var pull = Substitute.For<IControlPlaneArtifactPullService>();
        pull.GetSources().Returns(new[] { new ControlPlaneDistributionSource { Key = "source", Name = "Design", IsEnabled = true } });
        pull.GetPendingPageAsync("source", Arg.Any<int>(), 25, Arg.Any<CancellationToken>()).Returns(new PendingArtifactPage
        {
            PageNumber = 1, TotalPages = 2, Items = new[] { new PendingArtifactSummary
            {
                ReleaseTargetId = "target", OrchestrationDefinitionKey = "orders", Version = "1.0.0",
                ArtifactType = "orchestration-version.deprecated", ReleaseStrategy = "Direct"
            } }
        });
        string? appliedActor = null;
        var applicationContext = new RuntimeArtifactApplicationContext();
        pull.ApplyAsync("source", "target", Arg.Any<CancellationToken>()).Returns(_ =>
        {
            appliedActor = applicationContext.ActorId;
            return new RuntimeArtifactDeploymentResult { Accepted = true, Status = "Pending" };
        });
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(repository);
        builder.Services.AddSingleton(pull);
        builder.Services.AddSingleton(applicationContext);
        builder.Services.AddAuthorization(options => options.AddPolicy("runtime.manage", policy => policy.RequireAuthenticatedUser().RequireClaim("operator", "true")));
        builder.Services.AddOrchestratorRuntimeWebUI(options => options.ManagePolicy = "runtime.manage");
        await using var app = builder.Build();
        app.Use(async (http, next) =>
        {
            if (http.Request.Headers["Test-Authenticated"] == "true")
                http.User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, "http-operator"),
                    new Claim("operator", http.Request.Headers["Test-Operator"] == "false" ? "false" : "true") }, "test"));
            await next();
        });
        app.MapRazorPages();
        await app.StartAsync();
        using var client = app.GetTestClient();
        client.DefaultRequestHeaders.Add("Test-Authenticated", "true");
        var url = $"/runtime/artifacts/{artifact.Id}/lifecycle?sourceKey=source";
        using var page = await client.GetAsync(url);
        var html = await page.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.Contains("Stop new instances", html);
        Assert.Contains("pendingPage=2", html);
        var match = Regex.Match(html, "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"");
        Assert.True(match.Success, html);
        var cookie = page.Headers.GetValues("Set-Cookie").Select(value => value.Split(';')[0]);
        client.DefaultRequestHeaders.Add("Cookie", string.Join("; ", cookie));
        var form = new Dictionary<string, string>
        {
            ["artifactId"] = artifact.Id.ToString(), ["sourceKey"] = "source", ["releaseTargetId"] = "target",
            ["expectedGeneration"] = "7", ["pendingPage"] = "1", ["confirmed"] = "true"
        };
        var postUrl = $"/runtime/artifacts/{artifact.Id}/lifecycle?handler=Apply";
        using var missingToken = await client.PostAsync(postUrl, new FormUrlEncodedContent(form));
        Assert.Equal(HttpStatusCode.BadRequest, missingToken.StatusCode);
        form["__RequestVerificationToken"] = WebUtility.HtmlDecode(match.Groups[1].Value);
        form["confirmed"] = "false";
        using var unconfirmed = await client.PostAsync(postUrl, new FormUrlEncodedContent(form));
        Assert.Equal(HttpStatusCode.BadRequest, unconfirmed.StatusCode);
        await pull.DidNotReceive().ApplyAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
        form["confirmed"] = "true";
        client.DefaultRequestHeaders.Add("Test-Operator", "false");
        using var denied = await client.PostAsync(postUrl, new FormUrlEncodedContent(form));
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        using var areaDenied = await client.PostAsync("/OrchestratorRuntime/Artifacts/Lifecycle?handler=Apply", new FormUrlEncodedContent(form));
        Assert.Equal(HttpStatusCode.Forbidden, areaDenied.StatusCode);
        await pull.DidNotReceive().ApplyAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
        client.DefaultRequestHeaders.Remove("Test-Operator");
        using var accepted = await client.PostAsync(postUrl, new FormUrlEncodedContent(form));
        Assert.Equal(HttpStatusCode.Redirect, accepted.StatusCode);
        Assert.Equal("http-operator", appliedActor);
        await pull.Received(1).ApplyAsync("source", "target", Arg.Any<CancellationToken>());
    }
}
