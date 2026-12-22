namespace Krackend.Sagas.Orchestrations.Runtime.Storage.EntityFramework;

/// <summary>Converts a bounded legacy transport batch while runtime writers are deliberately quiesced.</summary>
public interface IRuntimeTransportMigrationProcessor
{
    /// <summary>Migrates existing embedded projections without replacing canonical rows or inventing missing history.</summary>
    Task<RuntimeTransportMigrationResult> MigrateQuiescedBatchAsync(
        int skip = 0, int take = 250, CancellationToken cancellationToken = default);
}
