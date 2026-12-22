namespace Krackend.Sagas.Orchestrations.Runtime.Storage.EntityFramework;

/// <summary>Reports scanned tasks and newly materialized transport rows without exposing payload data.</summary>
public sealed record RuntimeTransportMigrationResult(int ScannedTasks, int MigratedAttempts, int MigratedDispatches, int ArchivedProjections, int UnresolvedProjections);
