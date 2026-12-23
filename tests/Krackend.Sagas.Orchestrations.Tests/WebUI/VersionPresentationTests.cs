using Krackend.Sagas.Orchestrations.Abstractions.Primitives;
using Krackend.Sagas.Orchestrations.ControlPlane.Application.Design;
using Krackend.Sagas.Orchestrations.ControlPlane.WebUI.Design.Infrastructure;

namespace Krackend.Sagas.Orchestrations.Tests.WebUI;

/// <summary>Checks user-visible version labels without changing lifecycle semantics.</summary>
public sealed class VersionPresentationTests
{
    /// <summary>A missing number must not turn a deployed or retired version into a draft.</summary>
    [Theory]
    [InlineData(OrchestrationVersionStatus.Draft, "Draft")]
    [InlineData(OrchestrationVersionStatus.PendingDeployment, "Not assigned")]
    [InlineData(OrchestrationVersionStatus.Deployed, "Not assigned")]
    [InlineData(OrchestrationVersionStatus.Deprecated, "Not assigned")]
    [InlineData(OrchestrationVersionStatus.Archived, "Not assigned")]
    [InlineData(OrchestrationVersionStatus.Abandoned, "Not assigned")]
    public void MissingVersionReflectsActualLifecycle(OrchestrationVersionStatus status, string expected)
        => Assert.Equal(expected, new OrchestrationVersionModel { Status = status }.ToDisplayVersion());

    /// <summary>An assigned version number remains visible regardless of lifecycle.</summary>
    [Fact]
    public void AssignedVersionIsPreserved()
        => Assert.Equal("1.2.3", new OrchestrationVersionModel
        {
            Status = OrchestrationVersionStatus.Deployed, Version = "1.2.3"
        }.ToDisplayVersion());

    /// <summary>Pending states use the same readable vocabulary as the catalog.</summary>
    [Theory]
    [InlineData(OrchestrationVersionStatus.PendingDeployment, "Pending deployment review")]
    [InlineData(OrchestrationVersionStatus.PendingDeprecation, "Pending deprecation review")]
    [InlineData(OrchestrationVersionStatus.PendingArchive, "Pending archive review")]
    [InlineData(OrchestrationVersionStatus.Deployed, "Deployed")]
    public void StateLabelsDescribeActualLifecycle(OrchestrationVersionStatus status, string expected)
        => Assert.Equal(expected, status.ToDisplayLabel());
}
