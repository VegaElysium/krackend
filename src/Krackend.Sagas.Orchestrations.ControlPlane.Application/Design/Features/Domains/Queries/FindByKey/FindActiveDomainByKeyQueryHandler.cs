using Krackend.Sagas.Orchestrations.ControlPlane.Design.Storage;
using Pelican.Mediator;

namespace Krackend.Sagas.Orchestrations.ControlPlane.Application.Design;

/// <summary>Resolves one active domain using the repository's indexed exact-key lookup.</summary>
public sealed class FindActiveDomainByKeyQueryHandler : IRequestHandler<FindActiveDomainByKeyQuery, DomainModel>
{
    private readonly IDomainRepository _repository;
    private readonly IDomainApplicationMapper _mapper;

    /// <summary>Creates a lookup handler with explicit storage and mapping dependencies.</summary>
    public FindActiveDomainByKeyQueryHandler(IDomainRepository repository, IDomainApplicationMapper mapper)
    {
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        _mapper = mapper ?? throw new ArgumentNullException(nameof(mapper));
    }

    /// <inheritdoc />
    public async Task<DomainModel> Handle(FindActiveDomainByKeyQuery request, CancellationToken cancellationToken)
    {
        var key = request.Key?.Trim();
        if (string.IsNullOrEmpty(key) || key.Length > 128 || key.Any(char.IsControl)) return null;
        var domain = await _repository.GetByKey(key, cancellationToken);
        return domain is { IsActive: true } && string.Equals(domain.Key, key, StringComparison.Ordinal)
            ? _mapper.ToModel(domain) : null;
    }
}
