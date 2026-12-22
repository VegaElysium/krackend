using Krackend.Sagas.Orchestrations.Abstractions.Distribution;
using Krackend.Sagas.Orchestrations.Abstractions.Runtime;

namespace Krackend.Sagas.Orchestrations.Runtime.WebUI.Areas.OrchestratorRuntime.Pages.Artifacts;

/// <summary>Describes the approved lifecycle changes available for one installed version.</summary>
public sealed class ArtifactLifecyclePage
{
    /// <summary>Gets the installed artifact whose lifecycle may change.</summary>
    public required RuntimeOrchestrationArtifact Artifact { get; init; }
    /// <summary>Gets safe configured source choices.</summary>
    public IReadOnlyCollection<LifecycleSourceChoice> Sources { get; init; } = [];
    /// <summary>Gets the selected source key.</summary>
    public string SourceKey { get; init; } = string.Empty;
    /// <summary>Gets the current bounded pending-release page.</summary>
    public int PageNumber { get; init; } = 1;
    /// <summary>Gets the source's total pending-release page count.</summary>
    public int TotalPages { get; init; }
    /// <summary>Gets approved changes applicable to this exact installed version.</summary>
    public IReadOnlyCollection<PendingArtifactSummary> Changes { get; init; } = [];
}
