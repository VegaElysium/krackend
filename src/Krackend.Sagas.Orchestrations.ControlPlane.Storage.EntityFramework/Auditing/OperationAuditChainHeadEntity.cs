namespace Krackend.Sagas.Orchestrations.ControlPlane.Storage.EntityFramework.Auditing;

internal sealed class OperationAuditChainHeadEntity
{
    public int Id { get; set; }
    public long Sequence { get; set; }
    public string Hash { get; set; }
}
