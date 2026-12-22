#nullable enable

using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace Krackend.Sagas.Orchestrations.Runtime.Storage.EntityFramework;

/// <summary>
/// Provides host-level customization options for the runtime Entity Framework storage adapter.
/// </summary>
public sealed class RuntimeEntityFrameworkStorageOptions
{
    /// <summary>
    /// Gets or sets whether the opaque orchestration snapshot is compressed in the
    /// database. Existing plain JSON snapshots remain readable. Enable this for
    /// payload-heavy runtimes to avoid rewriting large LOB values on every callback.
    /// </summary>
    public bool CompressSnapshotPayload { get; set; }

    /// <summary>
    /// Gets or sets whether status observations used by the statistics projection are
    /// inserted in the functional saga transaction.
    /// </summary>
    public bool PersistStatisticsObservations { get; set; } = true;

    /// <summary>
    /// Gets or sets how long the durable hot-state projector coalesces journal entries.
    /// Live reads continue to use the Redis overlay during this bounded interval.
    /// </summary>
    public TimeSpan HotStateProjectionInterval { get; set; } = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// Gets or sets the longest time an uninterrupted foreground burst may defer a
    /// durable projection. Once reached, the projector drains a batch even while new
    /// mutations continue to arrive.
    /// </summary>
    public TimeSpan HotStateProjectionMaxDelay { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Gets or sets whether an aged durable projection may preempt an active or
    /// recently active foreground burst. Disabled by default because the Redis
    /// journal is already the durable acknowledgement boundary.
    /// </summary>
    public bool AllowHotStateProjectionDuringForeground { get; set; }

    /// <summary>Gets or sets the maximum journal batches collapsed into one durable projection.</summary>
    public int HotStateProjectionBatchSize { get; set; } = 10_000;

    /// <summary>
    /// Gets or sets optional operations supplied by the selected database-provider
    /// package. The common adapter never selects or identifies a provider itself.
    /// </summary>
    public RuntimeEntityFrameworkProviderOptimizations? ProviderOptimizations { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether Data Protection keys used for distribution secrets are stored in the runtime database.
    /// </summary>
    public bool PersistDataProtectionKeysToStorage { get; set; } = true;

    /// <summary>
    /// Gets or sets the stable Data Protection application name shared by all runtime replicas.
    /// </summary>
    public string DataProtectionApplicationName { get; set; } = "Krackend.Sagas.Orchestrations.Runtime";

    /// <summary>
    /// Gets or sets an optional callback that can replace or harden the Data Protection key storage configured by this adapter.
    /// </summary>
    public Action<IDataProtectionBuilder>? ConfigureDataProtection { get; set; }

    /// <summary>
    /// Gets or sets an optional callback that customizes the Entity Framework model after the portable default mappings are applied.
    /// </summary>
    public Action<ModelBuilder>? ConfigureModel { get; set; }
}
