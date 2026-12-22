namespace Krackend.Sagas.Orchestrations.ControlPlane.Application.Security;

/// <summary>
/// Defines interaction operations for teams and members.
/// </summary>
public interface ITeamApplicationService
{
    /// <summary>Resolves an exact active team key without scanning suggestion pages.</summary>
    Task<TeamModel> FindActiveByKey(string key, CancellationToken cancellationToken = default)
        => throw new NotSupportedException("Exact owner team key lookup is unavailable.");

    /// <summary>
    /// Creates or updates a team.
    /// </summary>
    /// <param name="command">Command to execute.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Team identifier.</returns>
    Task<string> Upsert(UpsertTeamCommand command, CancellationToken cancellationToken = default);

    /// <summary>
    /// Sets team active state.
    /// </summary>
    /// <param name="command">Command to execute.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>True when operation succeeds.</returns>
    Task<bool> SetIsActive(SetTeamIsActiveCommand command, CancellationToken cancellationToken = default);

    /// <summary>
    /// Adds one member to a team.
    /// </summary>
    /// <param name="command">Command to execute.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>True when operation succeeds.</returns>
    Task<bool> AddMember(AddTeamMemberCommand command, CancellationToken cancellationToken = default);

    /// <summary>
    /// Removes one member from a team.
    /// </summary>
    /// <param name="command">Command to execute.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>True when operation succeeds.</returns>
    Task<bool> RemoveMember(RemoveTeamMemberCommand command, CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets paged teams.
    /// </summary>
    /// <param name="query">Query to execute.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Paged teams.</returns>
    Task<ApplicationPagedResult<TeamModel>> GetAll(GetTeamsQuery query, CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets team members.
    /// </summary>
    /// <param name="query">Query to execute.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Team members.</returns>
    Task<IReadOnlyCollection<TeamMemberModel>> GetMembers(GetTeamMembersQuery query, CancellationToken cancellationToken = default);

    /// <summary>Gets a filtered page of members for a team.</summary>
    Task<ApplicationPagedResult<TeamMemberModel>> SearchMembers(SearchTeamMembersQuery query, CancellationToken cancellationToken = default)
        => throw new NotSupportedException("The configured team service does not support member search.");
}
