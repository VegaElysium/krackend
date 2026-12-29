using System.Security.Claims;
using Krackend.Sagas.Orchestrations.ControlPlane.Auditing;
using Krackend.Sagas.Orchestrations.ControlPlane.Application.Auditing;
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
        var references = http.RequestServices.GetService<IOperationAuditResourceReferenceProvider>();

        if (http.User.Identities.All(identity => !identity.IsAuthenticated))
            return Results.StatusCode(StatusCodes.Status403Forbidden);

        var actor = EndpointRouteBuilderExtensions.NormalizeActor((string)null, http.User);
        http.Items["Krackend.ControlPlane.OperationAuditBoundary"] = true;
        var route = (http.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText ?? http.Request.Path.Value ?? string.Empty;
        var activeStatus = context.Arguments.Select(argument => argument?.GetType().GetProperty("IsActive")?.GetValue(argument))
            .OfType<bool>().Select(value => (bool?)value).FirstOrDefault();
        var action = route.EndsWith("/status", StringComparison.OrdinalIgnoreCase) && activeStatus.HasValue
            ? activeStatus.Value ? "enable" : "disable" : Action(route, http.Request.Method);
        var createsResource = action is "create" or "submit" or "release";
        var resourceType = ResourceType(route);
        var transactional = route.Contains("/design/", StringComparison.OrdinalIgnoreCase) ||
            route.Contains("/security/teams", StringComparison.OrdinalIgnoreCase) ||
            route.EndsWith("/distribution/releases", StringComparison.OrdinalIgnoreCase);
        var resourceId = http.Request.RouteValues
            .LastOrDefault(item => item.Key.EndsWith("Id", StringComparison.OrdinalIgnoreCase)).Value?.ToString();
        if (resourceType == "members" && http.Request.RouteValues.TryGetValue("teamId", out var teamValue))
        {
            var externalUserId = http.Request.RouteValues.TryGetValue("externalUserId", out var userValue)
                ? userValue?.ToString()
                : context.Arguments.Select(argument => argument?.GetType().GetProperty("ExternalUserId")?.GetValue(argument)?.ToString())
                    .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
            if (!string.IsNullOrWhiteSpace(externalUserId))
                resourceId = $"{teamValue}/{externalUserId}";
        }
        var versionId = http.Request.RouteValues.TryGetValue("versionId", out var version) ? version?.ToString() : null;
        versionId ??= context.Arguments.Select(argument => argument?.GetType().GetProperty("Version")?.GetValue(argument)?.ToString())
            .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
        var artifactId = context.Arguments.Select(argument => argument?.GetType().GetProperty("ArtifactId")?.GetValue(argument)?.ToString())
            .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
        var correlationId = new OperationAuditCorrelation().Resolve(http);
        if (action == "push")
            await store.AppendAsync(new OperationAuditEvent(actor, action, ResourceType(route),
                resourceId ?? "unknown", resourceId, null, versionId, artifactId, "attempted", correlationId, DateTime.UtcNow),
                http.RequestAborted);

        object result = null;
        var nextReturned = false;
        OperationAuditResourceReference before = null;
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
                resourceId ?? "unknown", before?.Fingerprint ?? resourceId, null,
                versionId ?? before?.VersionId, artifactId ?? before?.ArtifactId,
                "failed", correlationId, DateTime.UtcNow),
                CancellationToken.None);
            throw;
        }
        return result;

        async Task ExecuteAndAudit(CancellationToken cancellationToken)
        {
            if (!createsResource && references is not null && resourceId is not null)
                before = await references.ReadAsync(resourceType, resourceId, cancellationToken);
            result = await next(context);
            nextReturned = true;
            var status = (result as IStatusCodeHttpResult)?.StatusCode ?? StatusCodes.Status200OK;
            var value = (result as IValueHttpResult)?.Value;
            var createdId = value?.GetType().GetProperty("id")?.GetValue(value)?.ToString();
            var succeeded = (value?.GetType().GetProperty("succeeded") ?? value?.GetType().GetProperty("Succeeded"))
                ?.GetValue(value) as bool?;
            var resultArtifactId = value?.GetType().GetProperty("ArtifactId")?.GetValue(value)?.ToString();
            var auditedResourceId = createsResource && !string.IsNullOrWhiteSpace(createdId)
                ? createdId : resourceId ?? createdId ?? "unknown";
            var after = references is not null && auditedResourceId != "unknown"
                ? await references.ReadAsync(resourceType, auditedResourceId, cancellationToken) : null;
            await store.AppendAsync(new OperationAuditEvent(actor, action, resourceType,
                auditedResourceId, before?.Fingerprint ?? (createsResource ? null : resourceId),
                after?.Fingerprint ?? (action == "retire" ? null : auditedResourceId),
                versionId ?? after?.VersionId ?? before?.VersionId ??
                    (route.EndsWith("/versions", StringComparison.OrdinalIgnoreCase) ? createdId : null),
                artifactId ?? resultArtifactId ?? after?.ArtifactId ?? before?.ArtifactId,
                status < 400 && succeeded != false ? "succeeded" : "failed",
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
