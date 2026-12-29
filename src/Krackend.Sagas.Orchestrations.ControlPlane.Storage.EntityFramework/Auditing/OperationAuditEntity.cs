namespace Krackend.Sagas.Orchestrations.ControlPlane.Storage.EntityFramework.Auditing;

internal sealed class OperationAuditEntity
{
    public long Sequence { get; set; }
    public string Payload { get; set; }
    public string PreviousHash { get; set; }
    public string Hash { get; set; }
}
