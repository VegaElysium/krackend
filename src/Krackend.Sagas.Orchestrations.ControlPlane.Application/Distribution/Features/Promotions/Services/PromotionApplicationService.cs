using Krackend.Sagas.Orchestrations.Abstractions.Primitives;
using Krackend.Sagas.Orchestrations.ControlPlane.Design.Storage;
using Krackend.Sagas.Orchestrations.ControlPlane.Distribution.Core;
using Krackend.Sagas.Orchestrations.ControlPlane.Distribution.Enums;
using Krackend.Sagas.Orchestrations.ControlPlane.Distribution.Storage;
using Krackend.Sagas.Orchestrations.ControlPlane.Application.Auditing;

namespace Krackend.Sagas.Orchestrations.ControlPlane.Application.Distribution;

public sealed class ReleaseApplicationService : IReleaseApplicationService
{
    private readonly IReleaseRepository _repository;
    private readonly IReleaseTargetRepository _assignmentRepository;
    private readonly IArtifactRepository _artifactRepository;
    private readonly IRuntimeNodeRepository _runtimeNodeRepository;
    private readonly IOrchestrationNodePolicyRepository _policyRepository;
    private readonly ControlPlaneOperationAuditWriter _auditWriter;

    public ReleaseApplicationService(
        IReleaseRepository repository,
        IReleaseTargetRepository assignmentRepository,
        IArtifactRepository artifactRepository,
        IRuntimeNodeRepository runtimeNodeRepository,
        IOrchestrationNodePolicyRepository policyRepository,
        ControlPlaneOperationAuditWriter auditWriter = null)
    {
        _repository = repository;
        _assignmentRepository = assignmentRepository;
        _artifactRepository = artifactRepository;
        _runtimeNodeRepository = runtimeNodeRepository;
        _policyRepository = policyRepository;
        _auditWriter = auditWriter;
    }

    public async Task<string> Create(CreateReleaseInput input, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        _auditWriter?.EnsureActor(input.RequestedBy);
        string releaseId = null;
        var coreReturned = false;
        try
        {
            if (_auditWriter is null)
                await ExecuteAndAudit(cancellationToken);
            else
                await _auditWriter.ExecuteInTransactionAsync(ExecuteAndAudit, cancellationToken);
        }
        catch when (!coreReturned)
        {
            if (_auditWriter is not null && input is not null)
                await _auditWriter.RecordAsync(input.RequestedBy, "release", "Release", "unknown", null,
                    input.ArtifactId, "failed", CancellationToken.None);
            throw;
        }
        return releaseId;

        async Task ExecuteAndAudit(CancellationToken token)
        {
            releaseId = await CreateCore(input, token);
            coreReturned = true;
            if (_auditWriter is not null)
                await _auditWriter.RecordAsync(input.RequestedBy, "release", "Release", releaseId, null,
                    input.ArtifactId, "succeeded", token);
        }
    }

    private async Task<string> CreateCore(CreateReleaseInput input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);

        var artifactId = new Id(Ulid.Parse(input.ArtifactId));
        var artifact = await _artifactRepository.GetById(artifactId, cancellationToken);
        var strategy = ResolveStrategy(input.Strategy);
        EnsureStrategyIsSupportedForArtifact(strategy, artifact.ArtifactType);
        var orchestrationDefinitionId = artifact.OrchestrationDefinitionId;

        var selectedNodeIds = input.RuntimeNodeIds.Select(x => new Id(Ulid.Parse(x))).Distinct().ToArray();
        if (selectedNodeIds.Length == 0)
        {
            throw new InvalidOperationException("At least one runtime node must be selected for a release.");
        }
        var allowedNodeIds = await _policyRepository.GetAllowedRuntimeNodeIds(orchestrationDefinitionId, cancellationToken);

        if (allowedNodeIds.Count == 0)
        {
            throw new InvalidOperationException($"No runtime node policy configured for orchestration '{orchestrationDefinitionId}'.");
        }

        var allowedSet = new HashSet<Id>(allowedNodeIds);
        var unauthorizedNode = selectedNodeIds.FirstOrDefault(x => !allowedSet.Contains(x));
        if (unauthorizedNode != default)
        {
            throw new InvalidOperationException($"Runtime node '{unauthorizedNode}' is not allowed for orchestration '{orchestrationDefinitionId}'.");
        }

        var selectedNodes = new Dictionary<Id, RuntimeNode>();
        var nodesNeedingTargets = new List<Id>();
        foreach (var nodeId in selectedNodeIds)
        {
            var node = await _runtimeNodeRepository.GetById(nodeId, cancellationToken);
            if (node.IsDeleted || node.Status != RuntimeNodeStatus.Enabled)
            {
                throw new InvalidOperationException($"Runtime node '{node.Name}' is not enabled.");
            }

            selectedNodes[nodeId] = node;
            nodesNeedingTargets.Add(nodeId);
        }

        var release = new Release
        {
            Id = Id.New(),
            ArtifactId = artifactId,
            OrchestrationDefinitionId = orchestrationDefinitionId,
            RequestedBy = string.IsNullOrWhiteSpace(input.RequestedBy) ? "web-ui" : input.RequestedBy.Trim(),
            Strategy = strategy.ToString(),
            Status = ReleaseStatus.InProgress, CreatedAtUtc = DateTime.UtcNow
        };
        var targets = nodesNeedingTargets.Select(id => new ReleasePlanTarget
        {
            Id = Id.New(), ReleaseId = release.Id, RuntimeNodeId = id,
            Status = ReleaseStatus.InProgress, CreatedAtUtc = DateTime.UtcNow, Notes = input.Notes ?? string.Empty
        }).ToArray();

        await _repository.Create(release, targets, cancellationToken);

        foreach (var target in targets)
        {
            var node = selectedNodes[target.RuntimeNodeId];
            var releaseTarget = new ReleaseTarget
            {
                Id = Id.New(), RuntimeNodeId = target.RuntimeNodeId, ArtifactId = release.ArtifactId,
                ReleaseId = release.Id, RolloutGroup = release.Strategy, Status = GetInitialTargetStatus(node.DistributionMode),
                ActivationStatus = ActivationStatus.NotActivated, AssignedAtUtc = DateTime.UtcNow,
                AvailableAtUtc = IsRuntimePullMode(node.DistributionMode) ? DateTime.UtcNow : null,
                CorrelationId = release.Id.ToString()
            };

            await _assignmentRepository.Create(releaseTarget, cancellationToken);

        }

        return release.Id.ToString();
    }

    public async Task<ApplicationPagedResult<ReleaseModel>> GetAll(ApplicationPagedSettings settings, CancellationToken cancellationToken = default)
    {
        var result = await _repository.GetAll(new PagedSettings(settings.PageNumber, settings.PageSize, Array.Empty<QueryFilter>(), Array.Empty<QuerySort>()), cancellationToken);
        var rows = new List<ReleaseModel>();
        foreach (var item in result.Rows)
        {
            var targets = await _repository.GetTargets(item.Id, cancellationToken);
            rows.Add(new ReleaseModel
            {
                Id = item.Id.ToString(), ArtifactId = item.ArtifactId.ToString(), RequestedBy = item.RequestedBy,
                OrchestrationDefinitionId = item.OrchestrationDefinitionId,
                Strategy = item.Strategy, Status = item.Status.ToString(), CreatedAtUtc = item.CreatedAtUtc, CompletedAtUtc = item.CompletedAtUtc,
                Targets = targets.Select(t => new ReleasePlanTargetModel
                {
                    Id = t.Id.ToString(), RuntimeNodeId = t.RuntimeNodeId.ToString(), Status = t.Status.ToString(),
                    CreatedAtUtc = t.CreatedAtUtc, CompletedAtUtc = t.CompletedAtUtc, Notes = t.Notes
                }).ToArray()
            });
        }

        return new ApplicationPagedResult<ReleaseModel>
        {
            PageNumber = result.PageNumber,
            PageSize = result.PageSize,
            TotalRows = (int)result.TotalRows,
            TotalPages = result.TotalPages,
            Rows = rows
        };
    }

    private static ReleaseTargetStatus GetInitialTargetStatus(DistributionMode mode)
        => IsRuntimePullMode(mode)
            ? ReleaseTargetStatus.AvailableForPull
            : ReleaseTargetStatus.PushScheduled;

    private static bool IsRuntimePullMode(DistributionMode mode)
        => mode is DistributionMode.RuntimeFetchesFromDesign or DistributionMode.HybridSync;

    private static ReleaseStrategy ResolveStrategy(string value)
    {
        if (string.IsNullOrWhiteSpace(value) ||
            string.Equals(value, "Immediate", StringComparison.OrdinalIgnoreCase))
        {
            return ReleaseStrategy.Direct;
        }

        if (Enum.TryParse<ReleaseStrategy>(value.Trim(), true, out var strategy))
        {
            return strategy;
        }

        throw new InvalidOperationException("Release strategy must be Direct or Rollout.");
    }

    public async Task<ApplicationPagedResult<ReleaseModel>> Search(ApplicationPagedSettings settings, string orchestrationId, string search, string sort, bool descending, CancellationToken cancellationToken = default)
    {
        var result = await _repository.Search(new PagedSettings(settings.PageNumber, settings.PageSize, Array.Empty<QueryFilter>(), Array.Empty<QuerySort>()), orchestrationId, search, sort, descending, cancellationToken);
        var targets = (await _repository.GetTargetsByReleases(result.Rows.Select(x => x.Id).ToArray(), cancellationToken))
            .GroupBy(x => x.ReleaseId).ToDictionary(x => x.Key, x => x.Select(MapTarget).ToArray());
        var rows = result.Rows.Select(item =>
        {
            var model = MapSummary(item);
            if (targets.TryGetValue(item.Id, out var items)) model.Targets = items;
            return model;
        }).ToArray();
        return new ApplicationPagedResult<ReleaseModel>
        {
            PageNumber = result.PageNumber, PageSize = result.PageSize, TotalRows = (int)result.TotalRows,
            TotalPages = result.TotalPages, Rows = rows
        };
    }

    public async Task<ApplicationPagedResult<ReleaseModel>> SearchCatalog(ApplicationPagedSettings settings, string orchestrationId, string search, string sort, bool descending, CancellationToken cancellationToken = default)
    {
        var result = await _repository.Search(new PagedSettings(settings.PageNumber, settings.PageSize, Array.Empty<QueryFilter>(), Array.Empty<QuerySort>()), orchestrationId, search, sort, descending, cancellationToken);
        var statuses = (await _repository.GetEffectiveStatuses(result.Rows.Select(x => x.Id).ToArray(), cancellationToken))
            .ToDictionary(x => x.ReleaseId);
        var rows = result.Rows.Select(item =>
        {
            var model = MapSummary(item);
            if (statuses.TryGetValue(item.Id, out var status))
                model.Status = status.AllActivated ? "Completed" : status.AnyFailed ? "Failed" : model.Status;
            return model;
        }).ToArray();
        return new ApplicationPagedResult<ReleaseModel>
        {
            PageNumber = result.PageNumber, PageSize = result.PageSize, TotalRows = (int)result.TotalRows,
            TotalPages = result.TotalPages, Rows = rows
        };
    }

    public async Task<ReleaseModel> GetById(string id, CancellationToken cancellationToken = default)
    {
        var releaseId = new Id(Ulid.Parse(id));
        var release = await _repository.GetById(releaseId, cancellationToken);
        if (release is null) return null;
        var result = MapSummary(release);
        var targets = await _repository.GetTargets(releaseId, cancellationToken);
        result.Targets = targets.Select(MapTarget).ToArray();
        return result;
    }

    public async Task<ReleaseModel> GetSummaryById(string id, CancellationToken cancellationToken = default)
    {
        var release = await _repository.GetById(new Id(Ulid.Parse(id)), cancellationToken);
        return release is null ? null : MapSummary(release);
    }

    public async Task<ApplicationPagedResult<ReleaseTargetDetailModel>> SearchTargetDetails(string id, ApplicationPagedSettings settings, CancellationToken cancellationToken = default)
    {
        var result = await _repository.SearchTargetDetails(new Id(Ulid.Parse(id)),
            new PagedSettings(settings.PageNumber, settings.PageSize, Array.Empty<QueryFilter>(), Array.Empty<QuerySort>()), cancellationToken);
        return new ApplicationPagedResult<ReleaseTargetDetailModel>
        {
            PageNumber = result.PageNumber, PageSize = result.PageSize, TotalRows = (int)result.TotalRows,
            TotalPages = result.TotalPages,
            Rows = result.Rows.Select(x => new ReleaseTargetDetailModel(x.RuntimeNodeId, x.Name, x.Code, x.Environment,
                x.Mode, x.Status, x.TargetId, x.ActivationStatus, x.FailureReason, x.FailedAtUtc)).ToArray()
        };
    }

    private static ReleaseModel MapSummary(Release item) => new()
    {
        Id = item.Id.ToString(), ArtifactId = item.ArtifactId.ToString(),
        OrchestrationDefinitionId = item.OrchestrationDefinitionId, RequestedBy = item.RequestedBy,
        Strategy = item.Strategy, Status = item.Status.ToString(), CreatedAtUtc = item.CreatedAtUtc,
        CompletedAtUtc = item.CompletedAtUtc
    };

    private static ReleasePlanTargetModel MapTarget(ReleasePlanTarget t) => new()
    {
        Id = t.Id.ToString(), RuntimeNodeId = t.RuntimeNodeId.ToString(), Status = t.Status.ToString(),
        CreatedAtUtc = t.CreatedAtUtc, CompletedAtUtc = t.CompletedAtUtc, Notes = t.Notes
    };

    public async Task<IReadOnlyCollection<ReleaseCatalogSummaryModel>> GetSummaries(IReadOnlyCollection<string> orchestrationIds, CancellationToken cancellationToken = default)
        => (await _repository.GetSummaries(orchestrationIds, cancellationToken))
            .Select(x => new ReleaseCatalogSummaryModel(x.OrchestrationId, x.Count, x.LatestCreatedAtUtc)).ToArray();

    private static void EnsureStrategyIsSupportedForArtifact(ReleaseStrategy strategy, string artifactType)
    {
        var isNewVersion = string.Equals(
            artifactType,
            ArtifactTypes.NewOrchestrationVersion,
            StringComparison.OrdinalIgnoreCase) ||
            string.Equals(artifactType, ArtifactTypes.OrchestrationVersionSnapshot, StringComparison.OrdinalIgnoreCase);

        if (strategy == ReleaseStrategy.Rollout && !isNewVersion)
        {
            throw new InvalidOperationException(
                "Rollout is only supported when deploying a new orchestration version. Deprecation and archive artifacts must use Direct.");
        }
    }
}


