using Krackend.Sagas.Orchestrations.Abstractions.Distribution;
using Krackend.Sagas.Orchestrations.Abstractions.Primitives;
using Krackend.Sagas.Orchestrations.Abstractions.Runtime;
using Krackend.Sagas.Orchestrations.Abstractions.Runtime.Storage;
using Krackend.Sagas.Orchestrations.Runtime.Distribution;

namespace Krackend.Sagas.Orchestrations.Runtime.WebUI.Areas.OrchestratorRuntime.Pages.Artifacts;

/// <summary>Scopes approved control-plane lifecycle applications to one installed runtime version.</summary>
public sealed class ArtifactLifecyclePageService
{
    private readonly IRuntimeArtifactRepository _artifacts;
    private readonly IControlPlaneArtifactPullService _pull;
    private readonly RuntimeArtifactApplicationContext _applicationContext;

    /// <summary>Creates a lifecycle page service with explicit storage and distribution dependencies.</summary>
    public ArtifactLifecyclePageService(IRuntimeArtifactRepository artifacts, IControlPlaneArtifactPullService pull,
        RuntimeArtifactApplicationContext applicationContext)
    {
        _artifacts = artifacts ?? throw new ArgumentNullException(nameof(artifacts));
        _pull = pull ?? throw new ArgumentNullException(nameof(pull));
        _applicationContext = applicationContext ?? throw new ArgumentNullException(nameof(applicationContext));
    }

    /// <summary>Loads a bounded pending page and retains only applicable reviewed lifecycle changes.</summary>
    public async Task<ArtifactLifecyclePage> GetPageAsync(
        string artifactId, string sourceKey, int page = 1, CancellationToken cancellationToken = default)
    {
        if (!Ulid.TryParse(artifactId, out var id))
            throw new ArgumentException("Select an installed artifact version.", nameof(artifactId));
        if (page < 1 || page > 10000)
            throw new ArgumentOutOfRangeException(nameof(page));
        var artifact = await _artifacts.GetById(new Id(id), cancellationToken)
            ?? throw new KeyNotFoundException("The installed artifact version was not found.");
        var sources = _pull.GetSources().Where(source => source.IsEnabled)
            .Select(source => new LifecycleSourceChoice(source.Key, source.Name)).ToArray();
        if (string.IsNullOrWhiteSpace(sourceKey))
            return new ArtifactLifecyclePage { Artifact = artifact, Sources = sources };
        if (!sources.Any(source => string.Equals(source.Key, sourceKey, StringComparison.Ordinal)))
            throw new ArgumentException("Select an enabled Control Plane connection.", nameof(sourceKey));

        var pending = await _pull.GetPendingPageAsync(sourceKey, page, 25, cancellationToken);
        return new ArtifactLifecyclePage
        {
            Artifact = artifact, Sources = sources, SourceKey = sourceKey,
            PageNumber = page, TotalPages = pending.TotalPages,
            Changes = pending.Items.Where(change => IsApplicable(artifact, change)).ToArray()
        };
    }

    /// <summary>Revalidates the selected immutable release before invoking the existing fenced lifecycle installer.</summary>
    public async Task<RuntimeArtifactDeploymentResult> ApplyAsync(
        string artifactId, string sourceKey, string releaseTargetId, long expectedGeneration,
        bool confirmed, int page = 1, CancellationToken cancellationToken = default, string actorId = null)
    {
        if (!confirmed)
            throw new ArgumentException("Confirm the effect on this version before applying the change.", nameof(confirmed));
        var selection = await GetPageAsync(artifactId, sourceKey, page, cancellationToken);
        if (selection.Artifact.IngressGeneration != expectedGeneration)
            throw new InvalidOperationException("The installed version changed. Refresh and review the change again.");
        if (!selection.Changes.Any(change => string.Equals(change.ReleaseTargetId, releaseTargetId, StringComparison.Ordinal)))
            throw new InvalidOperationException("The selected lifecycle release is no longer available for this version.");
        // ApplyAsync retrieves the immutable package again and performs the existing
        // checksum, lifecycle, active-instance, transaction and acknowledgement checks.
        using (_applicationContext.Begin(actorId, selection.Artifact.Id, expectedGeneration))
            return await _pull.ApplyAsync(sourceKey, releaseTargetId, cancellationToken);
    }

    /// <summary>Retries only Control Plane acknowledgement, leaving the installed lifecycle untouched.</summary>
    public async Task<RuntimeArtifactDeploymentResult> RetryConfirmationAsync(
        string artifactId, string sourceKey, string releaseTargetId, CancellationToken cancellationToken = default)
    {
        if (!Ulid.TryParse(artifactId, out var parsed) || string.IsNullOrWhiteSpace(releaseTargetId))
            throw new ArgumentException("Select the installed version and its pending confirmation.");
        if (!_pull.GetSources().Any(source => source.IsEnabled && string.Equals(source.Key, sourceKey, StringComparison.Ordinal)))
            throw new ArgumentException("Select an enabled Control Plane connection.");
        if (await _artifacts.GetById(new Id(parsed), cancellationToken) is null)
            throw new KeyNotFoundException("The installed artifact version was not found.");
        // The pull client's recovery path verifies the package, release, definition,
        // version and last installed control-plane artifact before sending its acknowledgement.
        return await _pull.RetryAcknowledgementAsync(sourceKey, releaseTargetId, artifactId, cancellationToken);
    }

    private static bool IsApplicable(RuntimeOrchestrationArtifact artifact, PendingArtifactSummary change)
    {
        if (string.IsNullOrWhiteSpace(change.ReleaseTargetId)
            || !string.Equals(change.OrchestrationDefinitionKey, artifact.OrchestrationDefinitionKey, StringComparison.Ordinal)
            || !string.Equals(change.Version, artifact.Version.ToString(), StringComparison.Ordinal)
            || (!string.IsNullOrWhiteSpace(change.ReleaseStrategy)
                && !string.Equals(change.ReleaseStrategy, "Direct", StringComparison.OrdinalIgnoreCase)))
            return false;
        return artifact.LifecycleStatus switch
        {
            RuntimeOrchestrationLifecycleStatus.Active =>
                string.Equals(change.ArtifactType, "orchestration-version.deprecated", StringComparison.Ordinal),
            RuntimeOrchestrationLifecycleStatus.Deprecated =>
                string.Equals(change.ArtifactType, "orchestration-version.archived", StringComparison.Ordinal),
            _ => false
        };
    }
}
