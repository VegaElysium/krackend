using Microsoft.AspNetCore.Http;

namespace Krackend.Sagas.Orchestrations.ControlPlane.Application.Auditing;

/// <summary>Reuses a host correlation ID across operation audit boundaries in one request.</summary>
public sealed class OperationAuditCorrelation
{
    private const string ItemKey = "Krackend.ControlPlane.OperationAuditCorrelationId";

    /// <summary>Returns the request correlation ID or creates one for a non-HTTP operation.</summary>
    public Guid Resolve(HttpContext http)
    {
        if (http is null)
            return Guid.NewGuid();
        if (http.Items.TryGetValue(ItemKey, out var value) && value is Guid existing)
            return existing;

        var supplied = http.Request.Headers["X-Correlation-Id"].ToString();
        var correlationId = Guid.TryParse(supplied, out var parsed) && parsed != Guid.Empty
            ? parsed : Guid.NewGuid();
        http.Items[ItemKey] = correlationId;
        http.Response.Headers["X-Correlation-Id"] = correlationId.ToString("D");
        return correlationId;
    }
}
