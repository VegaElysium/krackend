using Pelican.Mediator;

namespace Krackend.Sagas.Orchestrations.ControlPlane.Application.Design;

/// <summary>Resolves an exact key to an active domain suitable for orchestration selection.</summary>
public sealed record FindActiveDomainByKeyQuery(string Key) : IRequest<DomainModel>;
