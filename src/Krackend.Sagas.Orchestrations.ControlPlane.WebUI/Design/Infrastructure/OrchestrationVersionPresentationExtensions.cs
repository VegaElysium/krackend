using Krackend.Sagas.Orchestrations.Abstractions.Primitives;
using Krackend.Sagas.Orchestrations.ControlPlane.Application.Design;

namespace Krackend.Sagas.Orchestrations.ControlPlane.WebUI.Design.Infrastructure;

/// <summary>Provides consistent display labels without changing version lifecycle state.</summary>
public static class OrchestrationVersionPresentationExtensions
{
    /// <summary>Describes the version's lifecycle state consistently across design views.</summary>
    public static string ToDisplayLabel(this OrchestrationVersionStatus status)
        => status switch
        {
            OrchestrationVersionStatus.PendingDeployment => "Pending deployment review",
            OrchestrationVersionStatus.PendingDeprecation => "Pending deprecation review",
            OrchestrationVersionStatus.PendingArchive => "Pending archive review",
            _ => status.ToString()
        };

    /// <summary>Shows Draft only for an actual draft when no version number has been assigned.</summary>
    public static string ToDisplayVersion(this OrchestrationVersionModel version)
        => !string.IsNullOrWhiteSpace(version?.Version)
            ? version.Version
            : version?.Status == OrchestrationVersionStatus.Draft ? "Draft" : "Not assigned";
}
