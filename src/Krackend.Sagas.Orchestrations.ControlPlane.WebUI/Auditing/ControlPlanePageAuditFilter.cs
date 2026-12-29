using System.Security.Claims;
using Krackend.Sagas.Orchestrations.ControlPlane.Auditing;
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

        var actor = identity.FindFirst("oid")?.Value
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
        var correlationId = Guid.NewGuid();
        context.HttpContext.Response.Headers["X-Correlation-Id"] = correlationId.ToString("D");
        if (area == "OrchestratorDistribution" && action.Contains("push", StringComparison.OrdinalIgnoreCase))
            await Append("attempted", context.HttpContext.RequestAborted);
        var nextReturned = false;
        try
        {
            if (unitOfWork is null || area == "OrchestratorDistribution")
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
            var executed = await next();
            nextReturned = true;
            var status = (executed.Result as IStatusCodeActionResult)?.StatusCode;
            var jsonValue = (executed.Result as JsonResult)?.Value;
            var jsonSucceeded = (jsonValue?.GetType().GetProperty("success") ?? jsonValue?.GetType().GetProperty("succeeded"))
                ?.GetValue(jsonValue) as bool?;
            var failed = executed.Exception is not null || executed.Result is PageResult ||
                status >= 400 || jsonSucceeded == false;
            await Append(failed ? "failed" : "succeeded", cancellationToken);
        }

        Task Append(string result, CancellationToken cancellationToken = default) => store.AppendAsync(new OperationAuditEvent(
            actor, action, area + page, resourceId, resourceId == "unknown" ? null : resourceId,
            result == "succeeded" ? resourceId : null, versionId, null, result,
            correlationId, DateTime.UtcNow), cancellationToken);
    }
}
