using System.Security.Claims;
using Krackend.Sagas.Orchestrations.ControlPlane.Auditing;
using Krackend.Sagas.Orchestrations.ControlPlane.Storage;
using Microsoft.AspNetCore.Http;

namespace Krackend.Sagas.Orchestrations.ControlPlane.Application.Auditing;

/// <summary>Records direct distribution operations without duplicating HTTP boundary events.</summary>
public sealed class ControlPlaneOperationAuditWriter
{
    private readonly IOperationAuditStore _store;
    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly IControlPlaneUnitOfWork _unitOfWork;

    /// <summary>Initializes the optional operation audit writer.</summary>
    public ControlPlaneOperationAuditWriter(IOperationAuditStore store = null, IHttpContextAccessor httpContextAccessor = null,
        IControlPlaneUnitOfWork unitOfWork = null)
    {
        _store = store;
        _httpContextAccessor = httpContextAccessor;
        _unitOfWork = unitOfWork;
    }

    /// <summary>Commits a direct business operation and its audit event together when transactional storage is available.</summary>
    public Task ExecuteInTransactionAsync(Func<CancellationToken, Task> operation, CancellationToken cancellationToken = default)
        => _store is not null && _unitOfWork is not null &&
           _httpContextAccessor?.HttpContext?.Items.ContainsKey("Krackend.ControlPlane.OperationAuditBoundary") != true
            ? _unitOfWork.ExecuteInTransactionAsync(operation, cancellationToken)
            : operation(cancellationToken);

    /// <summary>Records an operation when a real actor and audit store are available.</summary>
    public async Task RecordAsync(string submittedActor, string action, string resourceType, string resourceId,
        string versionId, string artifactId, string result, CancellationToken cancellationToken = default,
        Guid? correlationId = null)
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
            versionId, artifactId, result, correlationId ?? Guid.NewGuid(), DateTime.UtcNow), cancellationToken);
    }
}
