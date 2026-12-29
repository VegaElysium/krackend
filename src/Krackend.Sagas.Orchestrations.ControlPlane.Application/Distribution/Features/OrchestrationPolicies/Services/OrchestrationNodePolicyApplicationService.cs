using Krackend.Sagas.Orchestrations.Abstractions.Primitives;
using Krackend.Sagas.Orchestrations.ControlPlane.Design.Storage;
using Krackend.Sagas.Orchestrations.ControlPlane.Distribution.Core;
using Krackend.Sagas.Orchestrations.ControlPlane.Distribution.Storage;
using Krackend.Sagas.Orchestrations.ControlPlane.Application.Auditing;
using Krackend.Sagas.Orchestrations.ControlPlane.Auditing;

namespace Krackend.Sagas.Orchestrations.ControlPlane.Application.Distribution;

public sealed class OrchestrationNodePolicyApplicationService : IOrchestrationNodePolicyApplicationService
{
    private readonly IOrchestrationNodePolicyRepository _repository;
    private readonly IOrchestrationDefinitionRepository _orchestrationRepository;
    private readonly ControlPlaneOperationAuditWriter _auditWriter;
    private readonly IOperationAuditResourceReferenceProvider _references;

    public OrchestrationNodePolicyApplicationService(
        IOrchestrationNodePolicyRepository repository,
        IOrchestrationDefinitionRepository orchestrationRepository,
        ControlPlaneOperationAuditWriter auditWriter = null,
        IOperationAuditResourceReferenceProvider references = null)
    {
        _repository = repository;
        _orchestrationRepository = orchestrationRepository;
        _auditWriter = auditWriter;
        _references = references;
    }

    public async Task<IReadOnlyCollection<OrchestrationPolicyDefinitionModel>> GetOrchestrations(CancellationToken cancellationToken = default)
    {
        var rows = await _orchestrationRepository.GetAll(
            new PagedSettings(
                1,
                int.MaxValue,
                Array.Empty<QueryFilter>(),
                Array.Empty<QuerySort>()),
            cancellationToken);

        return rows.Rows.Select(x => new OrchestrationPolicyDefinitionModel
        {
            Id = x.Id.ToString(),
            Key = x.Key,
            Name = x.Name,
            IsActive = x.IsActive
        }).ToArray();
    }

    public async Task<ApplicationPagedResult<OrchestrationPolicyDefinitionModel>> SearchOrchestrations(ApplicationPagedSettings settings, string search, string sort, bool descending, CancellationToken cancellationToken = default)
    {
        var field = sort == "key" ? "key" : sort == "status" ? "isActive" : "name";
        var sorts = field == "key" ? new[] { new QuerySort(field, descending) } : new[] { new QuerySort(field, descending), new QuerySort("key", false) };
        var rows = await _orchestrationRepository.Search(new PagedSettings(Math.Max(1, settings.PageNumber), Math.Clamp(settings.PageSize, 1, 100), Array.Empty<QueryFilter>(), sorts), search ?? string.Empty, cancellationToken);
        return new ApplicationPagedResult<OrchestrationPolicyDefinitionModel>
        {
            PageNumber = rows.PageNumber, PageSize = rows.PageSize, TotalRows = (int)rows.TotalRows,
            TotalPages = rows.TotalPages, Rows = rows.Rows.Select(MapDefinition).ToArray()
        };
    }

    public async Task<OrchestrationPolicyDefinitionModel> GetOrchestration(string id, CancellationToken cancellationToken = default)
        => MapDefinition(await _orchestrationRepository.GetById(new Id(Ulid.Parse(id)), cancellationToken));

    private static OrchestrationPolicyDefinitionModel MapDefinition(Krackend.Sagas.Orchestrations.ControlPlane.Design.Core.OrchestrationDefinition item) => new()
    {
        Id = item.Id.ToString(), Key = item.Key, Name = item.Name, IsActive = item.IsActive
    };

    public async Task<OrchestrationNodePolicyModel> Get(string orchestrationDefinitionId, CancellationToken cancellationToken = default)
    {
        var nodeIds = await _repository.GetAllowedRuntimeNodeIds(orchestrationDefinitionId, cancellationToken);
        return new OrchestrationNodePolicyModel
        {
            OrchestrationDefinitionId = orchestrationDefinitionId,
            RuntimeNodeIds = nodeIds.Select(x => x.ToString()).ToArray()
        };
    }

    public async Task Replace(ReplaceOrchestrationNodePolicyInput input, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        _auditWriter?.EnsureActor(input.UpdatedBy);
        var replaced = false;
        try
        {
            if (_auditWriter is null)
                await ReplaceAndAudit(cancellationToken);
            else
                await _auditWriter.ExecuteInTransactionAsync(ReplaceAndAudit, cancellationToken);
        }
        catch when (!replaced)
        {
            if (_auditWriter is not null)
                await _auditWriter.RecordAsync(input.UpdatedBy, "ownership", "OrchestrationNodePolicy",
                    input.OrchestrationDefinitionId ?? "unknown", null, null, "failed", CancellationToken.None);
            throw;
        }

        async Task ReplaceAndAudit(CancellationToken token)
        {
            var before = _references is null ? null : await _references.ReadAsync(
                "OrchestrationNodePolicy", input.OrchestrationDefinitionId, token);
            await ReplaceCore(input, token);
            replaced = true;
            var after = _references is null ? null : await _references.ReadAsync(
                "OrchestrationNodePolicy", input.OrchestrationDefinitionId, token);
            if (_auditWriter is not null)
                await _auditWriter.RecordAsync(input.UpdatedBy, "ownership", "OrchestrationNodePolicy",
                    input.OrchestrationDefinitionId, null, null, "succeeded", token,
                    beforeReference: before?.Fingerprint, afterReference: after?.Fingerprint);
        }
    }

    private async Task ReplaceCore(ReplaceOrchestrationNodePolicyInput input, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(input.OrchestrationDefinitionId))
        {
            throw new InvalidOperationException("OrchestrationDefinitionId is required.");
        }
        try
        {
            await _orchestrationRepository.GetById(new Id(Ulid.Parse(input.OrchestrationDefinitionId)), cancellationToken);
        }
        catch (KeyNotFoundException)
        {
            throw new InvalidOperationException("Orchestration definition was not found.");
        }

        var nodes = (input.RuntimeNodeIds ?? Array.Empty<string>())
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Distinct(StringComparer.Ordinal)
            .Select(x => new OrchestrationAllowedRuntimeNode
            {
                Id = Id.New(),
                OrchestrationDefinitionId = input.OrchestrationDefinitionId,
                RuntimeNodeId = new Id(Ulid.Parse(x)),
                CreatedAtUtc = DateTime.UtcNow,
                CreatedBy = string.IsNullOrWhiteSpace(input.UpdatedBy) ? "web-ui" : input.UpdatedBy.Trim()
            })
            .ToArray();

        await _repository.Replace(input.OrchestrationDefinitionId, nodes, cancellationToken);
    }

    public async Task<IReadOnlyDictionary<string, IReadOnlyCollection<string>>> GetByOrchestrationIds(
        IReadOnlyCollection<string> orchestrationDefinitionIds,
        CancellationToken cancellationToken = default)
    {
        var rows = await _repository.GetAllowedRuntimeNodeIdsByOrchestrationIds(orchestrationDefinitionIds, cancellationToken);
        return rows.ToDictionary(
            x => x.Key,
            x => (IReadOnlyCollection<string>)x.Value.Select(id => id.ToString()).ToArray(),
            StringComparer.Ordinal);
    }
}

