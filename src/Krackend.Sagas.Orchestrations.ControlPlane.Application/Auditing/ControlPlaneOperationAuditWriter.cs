using System.Security.Claims;
using Krackend.Sagas.Orchestrations.ControlPlane.Auditing;
using Microsoft.AspNetCore.Http;

namespace Krackend.Sagas.Orchestrations.ControlPlane.Application.Auditing;

/// <summary>Records direct distribution operations without duplicating HTTP boundary events.</summary>
public sealed class ControlPlaneOperationAuditWriter
{
    private readonly IOperationAuditStore _store;
    private readonly IHttpContextAccessor _httpContextAccessor;

    /// <summary>Initializes the optional operation audit writer.</summary>
    public ControlPlaneOperationAuditWriter(IOperationAuditStore store = null, IHttpContextAccessor httpContextAccessor = null)
    {
        _store = store;
        _httpContextAccessor = httpContextAccessor;
    }

    /// <summary>Records an operation when a real actor and audit store are available.</summary>
    public async Task RecordAsync(string submittedActor, string action, string resourceType, string resourceId,
        string versionId, string artifactId, string result, CancellationToken cancellationToken = default)
    {
        var http = _httpContextAccessor?.HttpContext;
        if (_store is null || http?.Items.ContainsKey("Krackend.ControlPlane.OperationAuditBoundary") == true)
            return;

        var identity = http?.User.Identities.FirstOrDefault(candidate => candidate.IsAuthenticated);
        var actor = identity is not null
            ? identity.FindFirst("oid")?.Value ?? identity.FindFirst(ClaimTypes.NameIdentifier)?.Value
                ?? identity.FindFirst("sub")?.Value ?? identity.Name
            : http is null ? submittedActor : null;
        if (string.IsNullOrWhiteSpace(actor) || actor.Length > 128 || actor.Any(char.IsControl) ||
            actor is "web-ui" or "api" or "distribution")
            return;

        await _store.AppendAsync(new OperationAuditEvent(actor, action, resourceType, resourceId,
            action == "release" ? null : resourceId, result == "succeeded" ? resourceId : null,
            versionId, artifactId, result, Guid.NewGuid(), DateTime.UtcNow), cancellationToken);
    }
}
