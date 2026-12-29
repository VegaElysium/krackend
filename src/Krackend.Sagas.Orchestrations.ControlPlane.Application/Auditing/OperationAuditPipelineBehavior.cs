using System.Security.Claims;
using Krackend.Sagas.Orchestrations.ControlPlane.Auditing;
using Krackend.Sagas.Orchestrations.ControlPlane.Storage;
using Microsoft.AspNetCore.Http;
using Pelican.Mediator;

namespace Krackend.Sagas.Orchestrations.ControlPlane.Application.Auditing;

/// <summary>Audits attributed design and security commands invoked outside the standard HTTP boundaries.</summary>
public sealed class OperationAuditPipelineBehavior<TRequest, TResponse> : IPipelineBehavior<TRequest, TResponse>
    where TRequest : IRequest<TResponse>
{
    private readonly IOperationAuditStore _store;
    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly IControlPlaneUnitOfWork _unitOfWork;
    private readonly IOperationAuditResourceReferenceProvider _references;

    /// <summary>Initializes the command audit behavior.</summary>
    public OperationAuditPipelineBehavior(IOperationAuditStore store = null, IHttpContextAccessor httpContextAccessor = null,
        IControlPlaneUnitOfWork unitOfWork = null, IOperationAuditResourceReferenceProvider references = null)
    {
        _store = store;
        _httpContextAccessor = httpContextAccessor;
        _unitOfWork = unitOfWork;
        _references = references;
    }

    /// <inheritdoc />
    public async Task<TResponse> Handle(TRequest request, Handler<TResponse> next, CancellationToken cancellationToken)
    {
        var http = _httpContextAccessor?.HttpContext;
        if (_store is null || http?.Items.ContainsKey("Krackend.ControlPlane.OperationAuditBoundary") == true ||
            !request.GetType().Name.EndsWith("Command", StringComparison.Ordinal))
            return await next(cancellationToken);

        var actor = ResolveActor(request, http);
        if (string.IsNullOrWhiteSpace(actor))
            throw new InvalidOperationException("An authenticated actor is required for an audited command.");

        var typeName = request.GetType().Name;
        var action = typeName.StartsWith("Create", StringComparison.Ordinal) ? "create"
            : typeName.StartsWith("Update", StringComparison.Ordinal) ? "edit"
            : typeName.StartsWith("Approve", StringComparison.Ordinal) ? "approve"
            : typeName.StartsWith("Reject", StringComparison.Ordinal) ? "reject"
            : typeName.StartsWith("Abort", StringComparison.Ordinal) ? "abort"
            : typeName.StartsWith("Deploy", StringComparison.Ordinal) ? "deploy"
            : typeName.StartsWith("Deprecate", StringComparison.Ordinal) ? "disable"
            : typeName.StartsWith("Archive", StringComparison.Ordinal) ? "retire"
            : typeName.StartsWith("Request", StringComparison.Ordinal) ? "submit"
            : typeName.StartsWith("Apply", StringComparison.Ordinal) ? "apply"
            : typeName.StartsWith("Abandon", StringComparison.Ordinal) ? "abort"
            : typeName.StartsWith("Activate", StringComparison.Ordinal) ? "activate"
            : typeName.StartsWith("Deactivate", StringComparison.Ordinal) ? "disable"
            : "change";
        var resource = typeName.Replace("Command", string.Empty, StringComparison.Ordinal);
        var resourceId = Property(request, "Id", "ReviewId", "OrchestrationVersionId", "OrchestrationDefinitionId", "TeamId");
        var version = Property(request, "Version", "VersionId", "OrchestrationVersionId");
        var artifact = Property(request, "ArtifactId");
        var correlationId = new OperationAuditCorrelation().Resolve(http);

        TResponse response = default;
        var nextReturned = false;
        OperationAuditResourceReference before = null;
        try
        {
            if (_unitOfWork is null)
                await ExecuteAndAudit(cancellationToken);
            else
                await _unitOfWork.ExecuteInTransactionAsync(ExecuteAndAudit, cancellationToken);
        }
        catch when (!nextReturned)
        {
            await _store.AppendAsync(new OperationAuditEvent(actor, action, resource, resourceId ?? "unknown",
                before?.Fingerprint ?? resourceId, null, version ?? before?.VersionId,
                artifact ?? before?.ArtifactId, "failed", correlationId, DateTime.UtcNow), CancellationToken.None);
            throw;
        }
        return response;

        async Task ExecuteAndAudit(CancellationToken token)
        {
            if (action is not ("create" or "submit") && _references is not null && resourceId is not null)
                before = await _references.ReadAsync(resource, resourceId, token);
            response = await next(token);
            nextReturned = true;
            var createdId = response is string id ? id : null;
            var auditedResourceId = (action is "create" or "submit") && createdId is not null ? createdId
                : resourceId ?? createdId ?? "unknown";
            var after = _references is not null && auditedResourceId != "unknown"
                ? await _references.ReadAsync(resource, auditedResourceId, token) : null;
            var resolvedVersion = version ?? after?.VersionId ?? before?.VersionId ??
                (typeName is "CreateOrchestrationVersionCommand" or "UpdateOrchestrationVersionCommand"
                ? createdId ?? resourceId : null);
            await _store.AppendAsync(new OperationAuditEvent(actor, action, resource, auditedResourceId,
                before?.Fingerprint ?? (action is "create" or "submit" ? null : resourceId),
                after?.Fingerprint ?? auditedResourceId, resolvedVersion, artifact ?? after?.ArtifactId ?? before?.ArtifactId,
                response is false ? "failed" : "succeeded", correlationId, DateTime.UtcNow), token);
        }
    }

    private static string ResolveActor(TRequest request, HttpContext http)
    {
        var identity = http?.User.Identities.FirstOrDefault(value => value.IsAuthenticated);
        var actor = identity is not null
            ? identity.FindFirst("krackend:actor_id")?.Value ?? identity.FindFirst("oid")?.Value ?? identity.FindFirst(ClaimTypes.NameIdentifier)?.Value
                ?? identity.FindFirst("sub")?.Value ?? identity.Name
            : http is null ? Property(request, "Actor", "CreatedBy", "UpdatedBy", "RequestedBy", "ApprovedBy",
                "RejectedBy", "AbortedBy", "AppliedBy") : null;
        return string.IsNullOrWhiteSpace(actor) || actor.Length > 128 || actor.Any(char.IsControl) ||
            actor is "web-ui" or "api" ? null : actor;
    }

    private static string Property(TRequest request, params string[] names)
    {
        foreach (var name in names)
        {
            var value = request.GetType().GetProperty(name)?.GetValue(request)?.ToString();
            if (!string.IsNullOrWhiteSpace(value)) return value;
        }
        return null;
    }
}
