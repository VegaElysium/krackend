using Pelican.Mediator;

namespace Krackend.Sagas.Orchestrations.ControlPlane.Application.Security;

/// <summary>Resolves an exact key to an active owner team suitable for orchestration selection.</summary>
public sealed record FindActiveTeamByKeyQuery(string Key) : IRequest<TeamModel>;
