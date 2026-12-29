using System.Security.Claims;
using Krackend.Sagas.Orchestrations.ControlPlane.Auditing;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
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
        var identity = context.HttpContext.User.Identities.FirstOrDefault(value => value.IsAuthenticated);
        if (store is null || identity is null)
        {
            await next();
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
        PageHandlerExecutedContext executed;
        try
        {
            executed = await next();
        }
        catch
        {
            await Append("failed");
            throw;
        }

        var redirect = executed.Result is RedirectResult or RedirectToPageResult or RedirectToActionResult or LocalRedirectResult;
        await Append(executed.Exception is null && (redirect || context.ModelState.IsValid) ? "succeeded" : "failed");

        Task Append(string result) => store.AppendAsync(new OperationAuditEvent(
            actor, action, area + page, resourceId, versionId, versionId, null, result,
            correlationId, DateTime.UtcNow), CancellationToken.None);
    }
}
