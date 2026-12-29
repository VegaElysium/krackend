using System.Security.Claims;
using Krackend.Sagas.Orchestrations.ControlPlane.Auditing;
using Krackend.Sagas.Orchestrations.ControlPlane.Storage;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Krackend.Sagas.Orchestrations.ControlPlane.Api;

internal sealed class ControlPlaneOperationAuditFilter
{
    public async ValueTask<object> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        if (HttpMethods.IsGet(http.Request.Method) || HttpMethods.IsHead(http.Request.Method))
            return await next(context);

        var store = http.RequestServices.GetService<IOperationAuditStore>();
        if (store is null)
            return await next(context);
        var unitOfWork = http.RequestServices.GetService<IControlPlaneUnitOfWork>();

        if (http.User.Identities.All(identity => !identity.IsAuthenticated))
            return Results.StatusCode(StatusCodes.Status403Forbidden);

        var actor = EndpointRouteBuilderExtensions.NormalizeActor((string)null, http.User);
        http.Items["Krackend.ControlPlane.OperationAuditBoundary"] = true;
        var route = (http.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText ?? http.Request.Path.Value ?? string.Empty;
        var action = Action(route, http.Request.Method);
        var transactional = route.Contains("/design/", StringComparison.OrdinalIgnoreCase) ||
            route.Contains("/security/teams", StringComparison.OrdinalIgnoreCase) ||
            route.EndsWith("/distribution/releases", StringComparison.OrdinalIgnoreCase);
        var resourceId = http.Request.RouteValues
            .FirstOrDefault(item => item.Key.EndsWith("Id", StringComparison.OrdinalIgnoreCase)).Value?.ToString();
        var versionId = http.Request.RouteValues.TryGetValue("versionId", out var version) ? version?.ToString() : null;
        versionId ??= context.Arguments.Select(argument => argument?.GetType().GetProperty("Version")?.GetValue(argument)?.ToString())
            .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
        var artifactId = context.Arguments.Select(argument => argument?.GetType().GetProperty("ArtifactId")?.GetValue(argument)?.ToString())
            .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
        var correlationId = Guid.NewGuid();
        http.Response.Headers["X-Correlation-Id"] = correlationId.ToString("D");
        if (action == "push")
            await store.AppendAsync(new OperationAuditEvent(actor, action, ResourceType(route),
                resourceId ?? "unknown", resourceId, null, versionId, artifactId, "attempted", correlationId, DateTime.UtcNow),
                http.RequestAborted);

        object result = null;
        var nextReturned = false;
        try
        {
            if (unitOfWork is null || !transactional)
                await ExecuteAndAudit(http.RequestAborted);
            else
                await unitOfWork.ExecuteInTransactionAsync(ExecuteAndAudit, http.RequestAborted);
        }
        catch when (!nextReturned)
        {
            await store.AppendAsync(new OperationAuditEvent(actor, action, ResourceType(route),
                resourceId ?? "unknown", resourceId, null, versionId, artifactId, "failed", correlationId, DateTime.UtcNow),
                CancellationToken.None);
            throw;
        }
        return result;

        async Task ExecuteAndAudit(CancellationToken cancellationToken)
        {
            result = await next(context);
            nextReturned = true;
            var status = (result as IStatusCodeHttpResult)?.StatusCode ?? StatusCodes.Status200OK;
            var value = (result as IValueHttpResult)?.Value;
            var createdId = value?.GetType().GetProperty("id")?.GetValue(value)?.ToString();
            var succeeded = (value?.GetType().GetProperty("succeeded") ?? value?.GetType().GetProperty("Succeeded"))
                ?.GetValue(value) as bool?;
            var resultArtifactId = value?.GetType().GetProperty("ArtifactId")?.GetValue(value)?.ToString();
            await store.AppendAsync(new OperationAuditEvent(actor, action, ResourceType(route),
                resourceId ?? createdId ?? "unknown", resourceId, createdId ?? resourceId,
                versionId ?? (route.EndsWith("/versions", StringComparison.OrdinalIgnoreCase) ? createdId : null),
                artifactId ?? resultArtifactId, status < 400 && succeeded != false ? "succeeded" : "failed",
                correlationId, DateTime.UtcNow), cancellationToken);
        }
    }

    private static string Action(string route, string method)
    {
        var path = route.TrimEnd('/');
        if (path.EndsWith("/reviews", StringComparison.OrdinalIgnoreCase)) return "submit";
        if (path.EndsWith("/releases", StringComparison.OrdinalIgnoreCase)) return "release";
        foreach (var action in new[] { "approve", "reject", "abort", "apply", "abandon", "push", "activate", "deactivate", "enable", "disable" })
            if (path.EndsWith('/' + action, StringComparison.OrdinalIgnoreCase)) return action;
        return method switch { "POST" => "create", "PUT" or "PATCH" => "edit", "DELETE" => "retire", _ => "change" };
    }

    private static string ResourceType(string route)
    {
        var parts = route.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var resource = parts.LastOrDefault(part => !part.StartsWith('{') &&
            part is not ("approve" or "reject" or "abort" or "apply" or "abandon" or "push" or
                "activate" or "deactivate" or "enable" or "disable" or "status"));
        return resource ?? "control-plane";
    }
}
