using Krackend.Sagas.Orchestrations.ControlPlane.Security.Storage;
using Pelican.Mediator;

namespace Krackend.Sagas.Orchestrations.ControlPlane.Application.Security;

/// <summary>Resolves one active owner team using the repository's indexed exact-key lookup.</summary>
public sealed class FindActiveTeamByKeyQueryHandler : IRequestHandler<FindActiveTeamByKeyQuery, TeamModel>
{
    private readonly ITeamRepository _repository;

    /// <summary>Creates a lookup handler with an explicit team repository.</summary>
    public FindActiveTeamByKeyQueryHandler(ITeamRepository repository)
        => _repository = repository ?? throw new ArgumentNullException(nameof(repository));

    /// <inheritdoc />
    public async Task<TeamModel> Handle(FindActiveTeamByKeyQuery request, CancellationToken cancellationToken)
    {
        var key = request.Key?.Trim();
        if (string.IsNullOrEmpty(key) || key.Length > 128 || key.Any(char.IsControl)) return null;
        var team = await _repository.GetByKey(key, cancellationToken);
        return team is { IsActive: true } && string.Equals(team.Key, key, StringComparison.Ordinal)
            ? new TeamModel { Id = team.Id.ToString(), Key = team.Key, DisplayName = team.DisplayName,
                Description = team.Description ?? string.Empty, IsActive = true }
            : null;
    }
}
