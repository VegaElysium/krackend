using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Krackend.Sagas.Orchestrations.Abstractions.Primitives;
using Krackend.Sagas.Orchestrations.ControlPlane.Api;
using Krackend.Sagas.Orchestrations.ControlPlane.Auditing;
using CPDistribution = Krackend.Sagas.Orchestrations.ControlPlane.Application.Distribution;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Krackend.Sagas.Orchestrations.Tests.Security;

/// <summary>Checks that distribution PUT routes bind and audit one valid resource identifier.</summary>
public sealed class ControlPlaneDistributionRouteIdAuditTests
{
    [Theory]
    [InlineData("environment", "conflict")]
    [InlineData("environment", "omitted")]
    [InlineData("environment", "invalid")]
    [InlineData("runtime-node", "conflict")]
    [InlineData("runtime-node", "omitted")]
    [InlineData("runtime-node", "invalid")]
    public async Task DistributionPutUsesValidRouteIdOrRejectsBeforeWrite(string resource, string caseName)
    {
        var routeId = caseName == "invalid" ? "invalid" : Id.New().ToString();
        var bodyId = Id.New().ToString();
        var store = Substitute.For<IOperationAuditStore>();
        var references = Substitute.For<IOperationAuditResourceReferenceProvider>();
        references.ReadAsync(Arg.Any<string>(), routeId, Arg.Any<CancellationToken>())
            .Returns(new OperationAuditResourceReference("sha256:before", null, null),
                new OperationAuditResourceReference("sha256:after", null, null));
        var environments = Substitute.For<CPDistribution.IDistributionEnvironmentApplicationService>();
        var nodes = Substitute.For<CPDistribution.IRuntimeNodeApplicationService>();
        environments.Upsert(Arg.Any<CPDistribution.UpsertDistributionEnvironmentInput>(), Arg.Any<CancellationToken>())
            .Returns(routeId);
        nodes.Upsert(Arg.Any<CPDistribution.UpsertRuntimeNodeInput>(), Arg.Any<CancellationToken>())
            .Returns(routeId);

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddAuthorization(options => options.AddPolicy("node", policy => policy.RequireAuthenticatedUser()));
        builder.Services.AddSingleton(store);
        builder.Services.AddSingleton(references);
        builder.Services.AddSingleton(environments);
        builder.Services.AddSingleton(nodes);
        await using var app = builder.Build();
        app.Use(async (http, next) =>
        {
            http.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("oid", "operator")], "test"));
            await next();
        });
        app.UseAuthorization();
        app.MapKrackendOrchestrationsControlPlaneApi(options =>
        {
            options.RoutePrefix = "/api/control";
            options.Authorization.ConnectionManagementPolicy = "node";
        });
        await app.StartAsync();

        object body = resource == "environment"
            ? caseName == "omitted"
                ? new { name = "QA", code = "qa", description = "", isEnabled = true }
                : new { environmentId = bodyId, name = "QA", code = "qa", description = "", isEnabled = true }
            : caseName == "omitted"
                ? new { name = "Node", code = "node", environmentId = Id.New().ToString(),
                    distributionMode = 0, endpointBaseUri = "https://node.example", description = "" }
                : new { runtimeNodeId = bodyId, name = "Node", code = "node", environmentId = Id.New().ToString(),
                    distributionMode = 0, endpointBaseUri = "https://node.example", description = "" };
        var path = resource == "environment" ? "environments" : "runtime-nodes";
        using var request = new HttpRequestMessage(HttpMethod.Put, $"/api/control/distribution/{path}/{routeId}")
        {
            Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json")
        };
        using var response = await app.GetTestClient().SendAsync(request);

        if (caseName == "invalid")
        {
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Empty(environments.ReceivedCalls());
            Assert.Empty(nodes.ReceivedCalls());
            return;
        }

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var call = Assert.Single((resource == "environment" ? environments.ReceivedCalls() : nodes.ReceivedCalls()));
        var input = call.GetArguments()[0]!;
        Assert.Equal(routeId, input.GetType().GetProperty(resource == "environment" ? "EnvironmentId" : "RuntimeNodeId")!
            .GetValue(input));
        var eventCall = Assert.Single(store.ReceivedCalls().Where(item => item.GetMethodInfo().Name == nameof(IOperationAuditStore.AppendAsync)));
        var auditEvent = Assert.IsType<OperationAuditEvent>(eventCall.GetArguments()[0]);
        Assert.Equal(routeId, auditEvent.ResourceId);
        Assert.Equal("sha256:before", auditEvent.BeforeReference);
        Assert.Equal("sha256:after", auditEvent.AfterReference);
        await references.Received(2).ReadAsync(Arg.Any<string>(), routeId, Arg.Any<CancellationToken>());
    }
}
