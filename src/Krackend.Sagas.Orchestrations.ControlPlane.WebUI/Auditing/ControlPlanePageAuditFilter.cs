using System.Security.Claims;
using Krackend.Sagas.Orchestrations.ControlPlane.Auditing;
using Krackend.Sagas.Orchestrations.ControlPlane.Application.Auditing;
using Krackend.Sagas.Orchestrations.ControlPlane.Storage;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.DependencyInjection;

namespace Krackend.Sagas.Orchestrations.ControlPlane.WebUI.Auditing;

/// <summary>Records authenticated Control Plane Razor Page mutations without copying form data.</summary>
public sealed class ControlPlanePageAuditFilter : IAsyncPageFilter
{
    /// <inheritdoc />
    public Task OnPageHandlerSelectionAsync(PageHandlerSelectedContext context) => Task.CompletedTask;

    /// <inheritdoc />
    public async Task OnPageHandlerExecutionAsync(PageHandlerExecutingContext context, PageHandlerExecutionDelegate next)
    {
        context.ActionDescriptor.RouteValues.TryGetValue("area", out var area);
        if (area is not ("OrchestratorDesign" or "OrchestratorDistribution" or "OrchestratorSecurity") ||
            context.HttpContext.Request.Method != "POST")
        {
            await next();
            return;
        }

        var store = context.HttpContext.RequestServices.GetService<IOperationAuditStore>();
        var unitOfWork = context.HttpContext.RequestServices.GetService<IControlPlaneUnitOfWork>();
        var references = context.HttpContext.RequestServices.GetService<IOperationAuditResourceReferenceProvider>();
        var identity = context.HttpContext.User.Identities.FirstOrDefault(value => value.IsAuthenticated);
        if (store is null)
        {
            await next();
            return;
        }

        if (identity is null)
        {
            context.Result = new Microsoft.AspNetCore.Mvc.StatusCodeResult(403);
            return;
        }

        var actor = identity.FindFirst("krackend:actor_id")?.Value
            ?? identity.FindFirst("oid")?.Value
            ?? identity.FindFirst(ClaimTypes.NameIdentifier)?.Value
            ?? identity.FindFirst("sub")?.Value
            ?? identity.Name;
        if (string.IsNullOrWhiteSpace(actor) || actor.Length > 128 || actor.Any(char.IsControl))
        {
            context.Result = new Microsoft.AspNetCore.Mvc.StatusCodeResult(403);
            return;
        }
        context.HttpContext.Items["Krackend.ControlPlane.OperationAuditBoundary"] = true;

        context.ActionDescriptor.RouteValues.TryGetValue("page", out var page);
        page ??= "unknown";
        var handler = context.HandlerMethod?.Name ?? "change";
        var action = handler.Replace("OnPost", string.Empty, StringComparison.OrdinalIgnoreCase)
            .Replace("Async", string.Empty, StringComparison.OrdinalIgnoreCase)
            .ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(action)) action = "change";
        if (action == "delete") action = "retire";
        var resourceId = context.HttpContext.Request.RouteValues
            .FirstOrDefault(item => item.Key.EndsWith("Id", StringComparison.OrdinalIgnoreCase)).Value?.ToString()
            ?? context.HandlerArguments.FirstOrDefault(item => item.Key.EndsWith("Id", StringComparison.OrdinalIgnoreCase)).Value?.ToString()
            ?? "unknown";
        if (resourceId == "unknown" && context.HttpContext.Request.HasFormContentType)
        {
            var form = await context.HttpContext.Request.ReadFormAsync();
            resourceId = form.FirstOrDefault(item => item.Key.EndsWith("Id", StringComparison.OrdinalIgnoreCase)).Value.ToString();
            if (string.IsNullOrWhiteSpace(resourceId) || resourceId.Length > 256) resourceId = "unknown";
        }
        var versionId = context.HttpContext.Request.RouteValues.TryGetValue("versionId", out var version)
            ? version?.ToString() : null;
        var correlationId = new OperationAuditCorrelation().Resolve(context.HttpContext);
        var resourceType = area + page;
        var promotionPage = area == "OrchestratorDistribution" &&
            page.Contains("/Promotions/", StringComparison.OrdinalIgnoreCase);
        if (promotionPage && action == "create")
        {
            action = "release";
            resourceType = "Release";
            resourceId = "unknown";
        }
        else if (promotionPage && action == "saveallowednodes")
        {
            action = "ownership";
            resourceType = "OrchestrationNodePolicy";
            resourceId = context.HttpContext.Request.HasFormContentType
                ? (await context.HttpContext.Request.ReadFormAsync())["AllowedNodes.OrchestrationDefinitionId"].ToString()
                : "unknown";
            if (string.IsNullOrWhiteSpace(resourceId)) resourceId = "unknown";
        }
        else if (promotionPage && action == "push")
            resourceType = "ReleaseTarget";
        var transactional = area != "OrchestratorDistribution" ||
            (promotionPage &&
             !action.Contains("push", StringComparison.OrdinalIgnoreCase));
        OperationAuditResourceReference before = null;
        OperationAuditResourceReference after = null;
        if (area == "OrchestratorDistribution" && action.Contains("push", StringComparison.OrdinalIgnoreCase))
            await Append("attempted", context.HttpContext.RequestAborted);
        var nextReturned = false;
        try
        {
            if (unitOfWork is null || !transactional)
                await ExecuteAndAudit(context.HttpContext.RequestAborted);
            else
                await unitOfWork.ExecuteInTransactionAsync(ExecuteAndAudit, context.HttpContext.RequestAborted);
        }
        catch when (!nextReturned)
        {
            await Append("failed");
            throw;
        }

        async Task ExecuteAndAudit(CancellationToken cancellationToken)
        {
            if (action is not ("create" or "release") && references is not null && resourceId != "unknown")
                before = await references.ReadAsync(resourceType, resourceId, cancellationToken);
            var executed = await next();
            nextReturned = true;
            if (context.HttpContext.Items.TryGetValue("Krackend.ControlPlane.OperationAuditAction", out var producedAction) &&
                producedAction is "create" or "edit")
                action = (string)producedAction;
            if (context.HttpContext.Items.TryGetValue("Krackend.ControlPlane.OperationAuditResourceId", out var producedId))
                resourceId = producedId?.ToString() ?? resourceId;
            if (resourceId == "unknown" && executed.Result is RedirectToPageResult redirect)
                resourceId = redirect.RouteValues?.FirstOrDefault(item => item.Key.EndsWith("Id", StringComparison.OrdinalIgnoreCase))
                    .Value?.ToString() ?? resourceId;
            if (references is not null && resourceId != "unknown")
                after = await references.ReadAsync(resourceType, resourceId, cancellationToken);
            var status = (executed.Result as IStatusCodeActionResult)?.StatusCode;
            var jsonValue = (executed.Result as JsonResult)?.Value;
            var jsonSucceeded = (jsonValue?.GetType().GetProperty("success") ?? jsonValue?.GetType().GetProperty("succeeded"))
                ?.GetValue(jsonValue) as bool?;
            var failed = executed.Exception is not null || executed.Result is PageResult ||
                status >= 400 || jsonSucceeded == false;
            await Append(failed ? "failed" : "succeeded", cancellationToken);
        }

        Task Append(string result, CancellationToken cancellationToken = default) => store.AppendAsync(new OperationAuditEvent(
            actor, action, resourceType, resourceId,
            before?.Fingerprint ?? ((action is "create" or "release" or "submit") || resourceId == "unknown" ? null : resourceId),
            result == "attempted" ? null : after?.Fingerprint ?? (result == "succeeded" ? resourceId : null),
            versionId ?? after?.VersionId ?? before?.VersionId, after?.ArtifactId ?? before?.ArtifactId, result,
            correlationId, DateTime.UtcNow), cancellationToken);
    }
}
