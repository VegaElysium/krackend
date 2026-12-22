using System.Net;
using System.Text.RegularExpressions;
using Krackend.Sagas.Orchestrations.ControlPlane.Application.Design;
using Krackend.Sagas.Orchestrations.ControlPlane.Application.Security;
using Krackend.Sagas.Orchestrations.ControlPlane.WebUI.Design;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Krackend.Sagas.Orchestrations.Tests.WebUI;

/// <summary>Verifies typed catalog keys survive real Razor binding and required-ID validation.</summary>
public sealed class OrchestrationCatalogLookupHttpTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FormResolvesTypedKeysOrExplainsTheUnresolvedSelection(bool domainExists)
    {
        var domains = Substitute.For<IDomainApplicationService>();
        var teams = Substitute.For<ITeamApplicationService>();
        var orchestrations = Substitute.For<IOrchestrationApplicationService>();
        var domainId = Ulid.NewUlid().ToString();
        var teamId = Ulid.NewUlid().ToString();
        if (domainExists)
            domains.FindActiveByKey("sales", Arg.Any<CancellationToken>())
                .Returns(new DomainModel { Id = domainId, Key = "sales", DisplayName = "Sales", IsActive = true });
        teams.FindActiveByKey("ops", Arg.Any<CancellationToken>())
            .Returns(new TeamModel { Id = teamId, Key = "ops", DisplayName = "Operations", IsActive = true });
        orchestrations.Create(Arg.Any<CreateOrchestrationDefinitionCommand>(), Arg.Any<CancellationToken>()).Returns("created");
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(domains);
        builder.Services.AddSingleton(teams);
        builder.Services.AddSingleton(orchestrations);
        builder.Services.AddOrchestratorDesignWebUI();
        await using var app = builder.Build();
        app.MapRazorPages();
        await app.StartAsync();
        using var client = app.GetTestClient();
        using var page = await client.GetAsync("/admin/design/orchestrations");
        var html = await page.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.Contains("role=\"combobox\"", html);
        Assert.Contains("Type to search domains", html);
        Assert.Contains("orchestration-catalog-lookup.js", html);
        var match = Regex.Match(html, "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"");
        Assert.True(match.Success, html);
        client.DefaultRequestHeaders.Add("Cookie", string.Join("; ", page.Headers.GetValues("Set-Cookie").Select(value => value.Split(';')[0])));
        using var result = await client.PostAsync("/admin/design/orchestrations?handler=Upsert", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = WebUtility.HtmlDecode(match.Groups[1].Value),
            ["NewOrchestration.Key"] = "qa.lookup", ["NewOrchestration.Name"] = "QA lookup",
            ["NewOrchestration.DomainText"] = "sales", ["NewOrchestration.DomainId"] = "",
            ["NewOrchestration.OwnerTeamText"] = "ops", ["NewOrchestration.OwnerTeamId"] = ""
        }));
        if (domainExists)
        {
            Assert.Equal(HttpStatusCode.Redirect, result.StatusCode);
            await orchestrations.Received(1).Create(Arg.Is<CreateOrchestrationDefinitionCommand>(x =>
                x.DomainId == domainId && x.OwnerTeamId == teamId), Arg.Any<CancellationToken>());
        }
        else
        {
            Assert.Equal(HttpStatusCode.OK, result.StatusCode);
            Assert.Contains("Enter an exact active domain key", await result.Content.ReadAsStringAsync());
            await orchestrations.DidNotReceive().Create(Arg.Any<CreateOrchestrationDefinitionCommand>(), Arg.Any<CancellationToken>());
        }
    }
}
