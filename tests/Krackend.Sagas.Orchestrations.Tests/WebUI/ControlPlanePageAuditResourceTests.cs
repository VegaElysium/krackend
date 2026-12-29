using System.Security.Claims;
using System.Text;
using Krackend.Sagas.Orchestrations.ControlPlane.Application.Design;
using Krackend.Sagas.Orchestrations.ControlPlane.Application.Security;
using Krackend.Sagas.Orchestrations.ControlPlane.Auditing;
using Krackend.Sagas.Orchestrations.ControlPlane.WebUI.Auditing;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.Mvc.RazorPages.Infrastructure;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using TeamsPage = Krackend.Sagas.Orchestrations.ControlPlane.WebUI.Security.Areas.OrchestratorSecurity.Pages.Teams.IndexModel;
using DomainsPage = Krackend.Sagas.Orchestrations.ControlPlane.WebUI.Design.Areas.OrchestratorDesign.Pages.Domains.IndexModel;

namespace Krackend.Sagas.Orchestrations.Tests.WebUI;

/// <summary>Verifies that Razor upsert handlers supply authoritative resource IDs to operation audit.</summary>
public sealed class ControlPlanePageAuditResourceTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TeamUpsertRecordsTheReturnedResourceId(bool isEdit)
    {
        var service = Substitute.For<ITeamApplicationService>();
        service.Upsert(Arg.Any<UpsertTeamCommand>(), Arg.Any<CancellationToken>()).Returns("team-42");
        var page = new TeamsPage(service);
        page.Input.TeamId = isEdit ? "team-42" : string.Empty;
        page.Input.Key = "operators";
        page.Input.DisplayName = "Operators";

        var recorded = await ExecuteAsync(page, "OrchestratorSecurity", "/Teams/Index",
            $"Input.TeamId={page.Input.TeamId}", () => page.OnPostUpsertAsync());

        var audit = Assert.Single(recorded);
        Assert.Equal("operator-42", audit.Actor);
        Assert.Equal(isEdit ? "edit" : "create", audit.Action);
        Assert.Equal("team-42", audit.ResourceId);
        Assert.Equal("team-42", audit.AfterReference);
        Assert.Equal("succeeded", audit.Result);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DomainUpsertRecordsTheReturnedResourceId(bool isEdit)
    {
        var service = Substitute.For<IDomainApplicationService>();
        service.Upsert(Arg.Any<UpsertDomainCommand>(), Arg.Any<CancellationToken>()).Returns("domain-42");
        var page = new DomainsPage(service);
        page.Input.DomainId = isEdit ? "domain-42" : string.Empty;
        page.Input.Key = "operations";
        page.Input.DisplayName = "Operations";

        var recorded = await ExecuteAsync(page, "OrchestratorDesign", "/Domains/Index",
            $"Input.DomainId={page.Input.DomainId}", () => page.OnPostUpsertAsync());

        var audit = Assert.Single(recorded);
        Assert.Equal("operator-42", audit.Actor);
        Assert.Equal(isEdit ? "edit" : "create", audit.Action);
        Assert.Equal("domain-42", audit.ResourceId);
        Assert.Equal("domain-42", audit.AfterReference);
        Assert.Equal("succeeded", audit.Result);
    }

    private static async Task<IReadOnlyList<OperationAuditEvent>> ExecuteAsync(
        PageModel page, string area, string pagePath, string form, Func<Task<IActionResult>> handler)
    {
        var events = new List<OperationAuditEvent>();
        var store = Substitute.For<IOperationAuditStore>();
        store.AppendAsync(Arg.Any<OperationAuditEvent>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            var value = call.Arg<OperationAuditEvent>();
            events.Add(value);
            return Task.FromResult(new OperationAuditRecord(events.Count, value, string.Empty, string.Empty));
        });
        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("oid", "operator-42")], "host")),
            RequestServices = new ServiceCollection().AddSingleton(store).BuildServiceProvider()
        };
        http.Request.Method = "POST";
        http.Request.ContentType = "application/x-www-form-urlencoded";
        http.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(form));
        var descriptor = new CompiledPageActionDescriptor();
        descriptor.RouteValues["area"] = area;
        descriptor.RouteValues["page"] = pagePath;
        var pageContext = new PageContext(new ActionContext(http, new RouteData(), descriptor));
        page.PageContext = pageContext;
        var handlerMethod = new HandlerMethodDescriptor { Name = "OnPostUpsertAsync" };
        var filters = new List<IFilterMetadata>();
        var context = new PageHandlerExecutingContext(pageContext, filters, handlerMethod,
            new Dictionary<string, object?>(), page);
        var filter = new ControlPlanePageAuditFilter();
        await filter.OnPageHandlerExecutionAsync(context, async () =>
            new PageHandlerExecutedContext(pageContext, filters, handlerMethod, page)
            {
                Result = await handler()
            });
        Assert.Equal(true, http.Items["Krackend.ControlPlane.OperationAuditBoundary"]);
        return events;
    }
}
