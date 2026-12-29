using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Krackend.Sagas.Orchestrations.ControlPlane.Application.Security;
using Krackend.Sagas.Orchestrations.WebUI.Shell.Authentication;

namespace Krackend.Sagas.Orchestrations.ControlPlane.WebUI.Security.Areas.OrchestratorSecurity.Pages.Teams;

/// <summary>
/// Represents teams management page.
/// </summary>
public sealed class IndexModel : PageModel
{
    private readonly ITeamApplicationService _service;

    /// <summary>
    /// Initializes a new instance of the <see cref="IndexModel"/> class.
    /// </summary>
    /// <param name="service">Team interaction service.</param>
    public IndexModel(ITeamApplicationService service)
    {
        _service = service ?? throw new ArgumentNullException(nameof(service));
    }

    /// <summary>
    /// Gets current team members loaded for modal.
    /// </summary>
    public IReadOnlyCollection<TeamMemberModel> TeamMembers { get; private set; } = Array.Empty<TeamMemberModel>();

    /// <summary>
    /// Gets selected team id for members view.
    /// </summary>
    [BindProperty(SupportsGet = true)]
    public string TeamId { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets team upsert input.
    /// </summary>
    [BindProperty]
    public TeamInput Input { get; set; } = new();

    /// <summary>
    /// Gets or sets add member input.
    /// </summary>
    [BindProperty]
    public AddMemberInput MemberInput { get; set; } = new();

    /// <summary>
    /// Handles get request.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task OnGetAsync(CancellationToken cancellationToken = default)
    {
        await LoadAsync(cancellationToken);
    }

    /// <summary>Returns one filtered page for the team catalog.</summary>
    public async Task<IActionResult> OnGetListAsync([FromQuery(Name = "page")] int page = 1, int pageSize = 25,
        string search = null, string sort = null, bool descending = false, CancellationToken cancellationToken = default)
    {
        try
        {
            var result = await _service.GetAll(new GetTeamsQuery(
                new ApplicationPagedSettings { PageNumber = Math.Max(1, page), PageSize = Math.Clamp(pageSize, 1, 100) },
                search?.Trim() ?? string.Empty, true, sort ?? string.Empty, descending), cancellationToken);
            return new JsonResult(new
            {
                items = result.Rows.Select(x => new { id = x.Id, key = x.Key, displayName = x.DisplayName,
                    description = x.Description, isActive = x.IsActive, status = x.IsActive ? "Active" : "Inactive", members = x.MemberCount,
                    statusChangedBy = string.IsNullOrWhiteSpace(x.StatusChangedBy) ? "Not recorded" : x.StatusChangedBy,
                    statusChangedOnUtc = x.StatusChangedOnUtc?.ToString("u") ?? "Not recorded" }),
                totalCount = result.TotalRows, hasMore = (long)result.PageNumber * result.PageSize < result.TotalRows,
                search = search?.Trim() ?? string.Empty, sort = sort ?? string.Empty, descending
            });
        }
        catch (NotSupportedException)
        {
            return StatusCode(503, "The configured team storage does not support catalog search.");
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return StatusCode(500, "Teams could not be loaded. Try again in a moment.");
        }
    }

    /// <summary>
    /// Handles team upsert.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Redirect result.</returns>
    public async Task<IActionResult> OnPostUpsertAsync(CancellationToken cancellationToken = default)
    {
        KeepOnlyModelStateEntries(nameof(Input));
        RemoveModelStateEntries($"{nameof(Input)}.{nameof(TeamInput.TeamId)}");

        if (!ModelState.IsValid)
        {
            await LoadAsync(cancellationToken);
            return Page();
        }

        var isCreate = string.IsNullOrWhiteSpace(Input.TeamId);
        var teamId = await _service.Upsert(new UpsertTeamCommand(
            Input.TeamId,
            Input.Key.Trim(),
            Input.DisplayName.Trim(),
            Input.Description?.Trim() ?? string.Empty,
            User.GetOrchestratorActor()), cancellationToken);
        if (string.IsNullOrWhiteSpace(teamId)) throw new InvalidOperationException("Team upsert did not return a resource ID.");
        if (PageContext?.HttpContext is { } httpContext)
        {
            httpContext.Items["Krackend.ControlPlane.OperationAuditResourceId"] = teamId;
            httpContext.Items["Krackend.ControlPlane.OperationAuditAction"] = isCreate ? "create" : "edit";
        }

        return RedirectToPage();
    }

    /// <summary>
    /// Handles team active state update.
    /// </summary>
    /// <param name="teamId">Team id.</param>
    /// <param name="isActive">New active flag.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Redirect result.</returns>
    public async Task<IActionResult> OnPostSetIsActiveAsync(string teamId, bool isActive, CancellationToken cancellationToken = default)
    {
        string actor;
        try { actor = User.GetOrchestratorActor(); }
        catch (InvalidOperationException) { return StatusCode(403); }
        try { await _service.SetIsActive(new SetTeamIsActiveCommand(teamId, isActive, actor), cancellationToken); }
        catch (NotSupportedException) { return StatusCode(503, "The configured storage does not support audited status changes."); }
        return RedirectToPage();
    }

    /// <summary>
    /// Handles add member request.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Redirect result.</returns>
    public async Task<IActionResult> OnPostAddMemberAsync(CancellationToken cancellationToken = default)
    {
        KeepOnlyModelStateEntries(nameof(MemberInput));

        if (!ModelState.IsValid)
        {
            TeamId = MemberInput.TeamId;
            await LoadAsync(cancellationToken);
            return Page();
        }

        await _service.AddMember(new AddTeamMemberCommand(
            MemberInput.TeamId.Trim(),
            MemberInput.ExternalUserId.Trim(),
            MemberInput.DisplayName?.Trim() ?? string.Empty), cancellationToken);

        return RedirectToPage(new { teamId = MemberInput.TeamId });
    }

    /// <summary>
    /// Handles remove member request.
    /// </summary>
    /// <param name="teamId">Team id.</param>
    /// <param name="externalUserId">External user id.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Redirect result.</returns>
    public async Task<IActionResult> OnPostRemoveMemberAsync(string teamId, string externalUserId, CancellationToken cancellationToken = default)
    {
        await _service.RemoveMember(new RemoveTeamMemberCommand(teamId, externalUserId), cancellationToken);
        return RedirectToPage(new { teamId });
    }

    /// <summary>
    /// Returns team members as JSON.
    /// </summary>
    /// <param name="teamId">Team id.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Json payload.</returns>
    public async Task<IActionResult> OnGetMembersAsync(string teamId, CancellationToken cancellationToken = default)
    {
        var rows = await _service.GetMembers(new GetTeamMembersQuery(teamId), cancellationToken);
        return new JsonResult(rows);
    }

    /// <summary>Returns one filtered page of team members.</summary>
    public async Task<IActionResult> OnGetMemberListAsync(string teamId, [FromQuery(Name = "page")] int page = 1,
        int pageSize = 25, string search = null, CancellationToken cancellationToken = default)
    {
        try
        {
            var result = await _service.SearchMembers(new SearchTeamMembersQuery(teamId, Math.Max(1, page),
                Math.Clamp(pageSize, 1, 100), search?.Trim() ?? string.Empty), cancellationToken);
            return new JsonResult(new { items = result.Rows, totalCount = result.TotalRows,
                hasMore = (long)result.PageNumber * result.PageSize < result.TotalRows });
        }
        catch (NotSupportedException)
        {
            return StatusCode(503, "The configured team storage does not support member search.");
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return StatusCode(500, "Team members could not be loaded. Try again in a moment.");
        }
    }

    private void KeepOnlyModelStateEntries(params string[] keysOrPrefixes)
    {
        foreach (var key in ModelState.Keys.ToArray())
        {
            if (!keysOrPrefixes.Any(prefix =>
                string.Equals(key, prefix, StringComparison.Ordinal) ||
                key.StartsWith(prefix + ".", StringComparison.Ordinal)))
            {
                ModelState.Remove(key);
            }
        }
    }

    private void RemoveModelStateEntries(params string[] keysOrPrefixes)
    {
        foreach (var key in ModelState.Keys.ToArray())
        {
            if (keysOrPrefixes.Any(prefix =>
                string.Equals(key, prefix, StringComparison.Ordinal) ||
                key.StartsWith(prefix + ".", StringComparison.Ordinal)))
            {
                ModelState.Remove(key);
            }
        }
    }

    private async Task LoadAsync(CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(TeamId))
        {
            TeamMembers = (await _service.SearchMembers(new SearchTeamMembersQuery(TeamId, 1, 25, string.Empty), cancellationToken)).Rows.ToArray();
        }
    }

    /// <summary>
    /// Represents team modal input.
    /// </summary>
    public sealed class TeamInput
    {
        /// <summary>
        /// Gets or sets team id for edit mode.
        /// </summary>
        public string TeamId { get; set; } = string.Empty;

        /// <summary>
        /// Gets or sets key.
        /// </summary>
        [Required]
        [MaxLength(128)]
        [RegularExpression(@"^[A-Za-z][A-Za-z0-9]*(?:[.-][A-Za-z0-9]+)*$", ErrorMessage = "Use letters or numbers separated by dot or dash, starting with a letter.")]
        [Display(Name = "Key")]
        public string Key { get; set; } = string.Empty;

        /// <summary>
        /// Gets or sets display name.
        /// </summary>
        [Required]
        [MaxLength(256)]
        [Display(Name = "Display name")]
        public string DisplayName { get; set; } = string.Empty;

        /// <summary>
        /// Gets or sets description.
        /// </summary>
        [MaxLength(2048)]
        [Display(Name = "Description")]
        public string Description { get; set; } = string.Empty;
    }

    /// <summary>
    /// Represents add member input.
    /// </summary>
    public sealed class AddMemberInput
    {
        /// <summary>
        /// Gets or sets team id.
        /// </summary>
        [Required]
        public string TeamId { get; set; } = string.Empty;

        /// <summary>
        /// Gets or sets external user id.
        /// </summary>
        [Required]
        [MaxLength(256)]
        [Display(Name = "External user id")]
        public string ExternalUserId { get; set; } = string.Empty;

        /// <summary>
        /// Gets or sets display name.
        /// </summary>
        [MaxLength(256)]
        [Display(Name = "Display name")]
        public string DisplayName { get; set; } = string.Empty;
    }
}
