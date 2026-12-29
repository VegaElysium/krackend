using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Krackend.Sagas.Orchestrations.ControlPlane.Application.Design;
using Krackend.Sagas.Orchestrations.ControlPlane.Application.Security;
using DesignPagedSettings = Krackend.Sagas.Orchestrations.ControlPlane.Application.Design.ApplicationPagedSettings;
using SecurityPagedSettings = Krackend.Sagas.Orchestrations.ControlPlane.Application.Security.ApplicationPagedSettings;
using Krackend.Sagas.Orchestrations.WebUI.Shell.Authentication;

namespace Krackend.Sagas.Orchestrations.ControlPlane.WebUI.Design.Areas.OrchestratorDesign.Pages.Orchestrations;

/// <summary>
/// Represents the orchestration listing page.
/// </summary>
public sealed class IndexModel : PageModel
{
    private const int OrchestrationPageSize = 25;

    private readonly IOrchestrationApplicationService _orchestrationService;
    private readonly IDomainApplicationService _domainService;
    private readonly ITeamApplicationService _teamService;

    /// <summary>
    /// Initializes a new instance of the <see cref="IndexModel"/> class.
    /// </summary>
    /// <param name="orchestrationService">Orchestration interaction service.</param>
    public IndexModel(
        IOrchestrationApplicationService orchestrationService,
        IDomainApplicationService domainService,
        ITeamApplicationService teamService)
    {
        _orchestrationService = orchestrationService ?? throw new ArgumentNullException(nameof(orchestrationService));
        _domainService = domainService ?? throw new ArgumentNullException(nameof(domainService));
        _teamService = teamService ?? throw new ArgumentNullException(nameof(teamService));
    }

    /// <summary>
    /// Gets the rows returned for the current page.
    /// </summary>
    public IReadOnlyCollection<OrchestrationDefinitionModel> Rows { get; private set; } = Array.Empty<OrchestrationDefinitionModel>();

    /// <summary>
    /// Gets the current page number.
    /// </summary>
    public int PageNumber { get; private set; } = 1;

    /// <summary>
    /// Gets the total number of pages.
    /// </summary>
    public int TotalPages { get; private set; } = 1;

    /// <summary>
    /// Gets the number of cards initially visible before infinite scroll reveals more.
    /// </summary>
    public int InitialVisibleCount { get; private set; } = 20;

    /// <summary>
    /// Gets the number of cards revealed by each infinite-scroll step.
    /// </summary>
    public int InfiniteScrollBatchSize { get; private set; } = 20;

    /// <summary>
    /// Gets or sets new orchestration input values.
    /// </summary>
    [BindProperty]
    public CreateOrchestrationInput NewOrchestration { get; set; } = new();

    /// <summary>
    /// Gets a user-facing error message when listing fails.
    /// </summary>
    public string ErrorMessage { get; private set; } = string.Empty;

    /// <summary>
    /// Handles the GET request.
    /// </summary>
    /// <param name="pageNumber">Requested page number.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public Task OnGetAsync(int pageNumber = 1, CancellationToken cancellationToken = default) => Task.CompletedTask;

    /// <summary>Loads an ordered page for the orchestration catalog.</summary>
    public async Task<IActionResult> OnGetListAsync([FromQuery(Name = "page")] int page = 1, int pageSize = OrchestrationPageSize,
        string search = null, string sort = null, bool descending = false, CancellationToken cancellationToken = default)
    {
        var field = sort switch
        {
            "key" => "key",
            "status" => "isActive",
            "domain" => "domain",
            _ => "name"
        };
        var sorts = new List<ApplicationSort> { new(field, descending) };
        if (field != "key") sorts.Add(new ApplicationSort("key", false));
        var result = await _orchestrationService.GetAll(new GetOrchestrationDefinitionsQuery(new DesignPagedSettings
        {
            PageNumber = Math.Max(1, page), PageSize = Math.Clamp(pageSize, 1, 100), Sorts = sorts
        }, search?.Trim() ?? string.Empty), cancellationToken);
        return new JsonResult(new
        {
            items = result.Rows.Select(item => new
            {
                id = item.Id, key = item.Key, displayName = item.Name, description = item.Description,
                isActive = item.IsActive, status = item.IsActive ? "Active" : "Inactive",
                statusChangedBy = string.IsNullOrWhiteSpace(item.StatusChangedBy) ? "Not recorded" : item.StatusChangedBy,
                statusChangedOnUtc = item.StatusChangedOnUtc?.ToString("u") ?? "Not recorded",
                domainId = item.DomainId, domain = string.IsNullOrWhiteSpace(item.DomainDisplayName) ? item.Domain : item.DomainDisplayName,
                ownerTeamId = item.OwnerTeamId, ownerTeam = string.IsNullOrWhiteSpace(item.OwnerTeamDisplayName) ? item.OwnerTeam : item.OwnerTeamDisplayName,
                tags = item.Tags,
                openUrl = Url.Page("/Orchestrations/Details", new { area = "OrchestratorDesign", orchestrationId = item.Id })
            }),
            totalCount = result.TotalRows, hasMore = result.PageNumber < result.TotalPages,
            search = search?.Trim() ?? string.Empty, sort = sort ?? string.Empty, descending
        });
    }

    /// <summary>
    /// Handles orchestration create or edit from the modal form.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Redirect result.</returns>
    public async Task<IActionResult> OnPostUpsertAsync(CancellationToken cancellationToken = default)
    {
        await ResolveTypedKeys(cancellationToken);
        if (!ModelState.IsValid)
        {
            return Page();
        }

        if (IsValidUlid(NewOrchestration.OrchestrationId))
        {
            await _orchestrationService.Update(
                new UpdateOrchestrationDefinitionCommand(
                    NewOrchestration.OrchestrationId,
                    NewOrchestration.Name.Trim(),
                    NewOrchestration.DomainId.Trim(),
                    NewOrchestration.Description?.Trim() ?? string.Empty,
                    NewOrchestration.OwnerTeamId.Trim(),
                    ParseTags(NewOrchestration.Tags),
                    User.GetOrchestratorActor()),
                cancellationToken);

            return RedirectToPage("/Orchestrations/Index", new { area = "OrchestratorDesign" });
        }

        await _orchestrationService.Create(
            new CreateOrchestrationDefinitionCommand(
                NewOrchestration.Key.Trim(),
                NewOrchestration.Name.Trim(),
                NewOrchestration.DomainId.Trim(),
                NewOrchestration.Description?.Trim() ?? string.Empty,
                NewOrchestration.OwnerTeamId.Trim(),
                ParseTags(NewOrchestration.Tags),
                User.GetOrchestratorActor()),
            cancellationToken);

        return RedirectToPage("/Orchestrations/Index", new { area = "OrchestratorDesign" });
    }

    private async Task ResolveTypedKeys(CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(NewOrchestration.DomainId) && !string.IsNullOrWhiteSpace(NewOrchestration.DomainText))
        {
            const string field = "NewOrchestration.DomainId";
            try
            {
                var domain = await _domainService.FindActiveByKey(NewOrchestration.DomainText.Trim(), cancellationToken);
                ModelState.Remove(field);
                if (domain is { IsActive: true }) NewOrchestration.DomainId = domain.Id;
                else ModelState.AddModelError(field, "Enter an exact active domain key or select a suggestion.");
            }
            catch (NotSupportedException)
            {
                ModelState.Remove(field);
                ModelState.AddModelError(field, "Exact key lookup is unavailable. Select a domain suggestion.");
            }
        }
        if (string.IsNullOrWhiteSpace(NewOrchestration.OwnerTeamId) && !string.IsNullOrWhiteSpace(NewOrchestration.OwnerTeamText))
        {
            const string field = "NewOrchestration.OwnerTeamId";
            try
            {
                var team = await _teamService.FindActiveByKey(NewOrchestration.OwnerTeamText.Trim(), cancellationToken);
                ModelState.Remove(field);
                if (team is { IsActive: true }) NewOrchestration.OwnerTeamId = team.Id;
                else ModelState.AddModelError(field, "Enter an exact active owner team key or select a suggestion.");
            }
            catch (NotSupportedException)
            {
                ModelState.Remove(field);
                ModelState.AddModelError(field, "Exact key lookup is unavailable. Select an owner team suggestion.");
            }
        }
    }

    /// <summary>
    /// Handles orchestration activation from the listing menu.
    /// </summary>
    /// <param name="orchestrationId">Orchestration identifier.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Redirect result.</returns>
    public async Task<IActionResult> OnPostSetActiveAsync(string orchestrationId, CancellationToken cancellationToken = default)
    {
        string actor;
        try { actor = User.GetOrchestratorActor(); }
        catch (InvalidOperationException) { return StatusCode(403); }
        try { await _orchestrationService.Activate(new ActivateOrchestrationDefinitionCommand(orchestrationId, actor), cancellationToken); }
        catch (NotSupportedException) { return StatusCode(503, "The configured storage does not support audited status changes."); }
        return RedirectToPage("/Orchestrations/Index", new { area = "OrchestratorDesign", pageNumber = PageNumber });
    }

    /// <summary>
    /// Handles orchestration deactivation from the listing menu.
    /// </summary>
    /// <param name="orchestrationId">Orchestration identifier.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Redirect result.</returns>
    public async Task<IActionResult> OnPostSetInactiveAsync(string orchestrationId, CancellationToken cancellationToken = default)
    {
        string actor;
        try { actor = User.GetOrchestratorActor(); }
        catch (InvalidOperationException) { return StatusCode(403); }
        try { await _orchestrationService.Deactivate(new DeactivateOrchestrationDefinitionCommand(orchestrationId, actor), cancellationToken); }
        catch (NotSupportedException) { return StatusCode(503, "The configured storage does not support audited status changes."); }
        return RedirectToPage("/Orchestrations/Index", new { area = "OrchestratorDesign", pageNumber = PageNumber });
    }

    /// <summary>
    /// Returns domain suggestions for orchestration modal autocomplete.
    /// </summary>
    /// <param name="term">Optional search term.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Json suggestions list.</returns>
    public async Task<IActionResult> OnGetDomainSuggestionsAsync(string term = "", CancellationToken cancellationToken = default)
    {
        var rows = (await _domainService.GetAll(
            new GetDomainsQuery(
                new DesignPagedSettings { PageNumber = 1, PageSize = 20, Sorts = [new ApplicationSort("displayName", false), new ApplicationSort("key", false)] },
                term ?? string.Empty, ActiveOnly: true),
            cancellationToken)).Rows
            .Select(x => new
            {
                x.Id,
                x.Key,
                x.DisplayName,
                x.Description,
            });

        return new JsonResult(rows);
    }

    /// <summary>
    /// Returns team suggestions for orchestration modal autocomplete.
    /// </summary>
    /// <param name="term">Optional search term.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Json suggestions list.</returns>
    public async Task<IActionResult> OnGetTeamSuggestionsAsync(string term = "", CancellationToken cancellationToken = default)
    {
        var rows = (await _teamService.GetAll(
                new GetTeamsQuery(
                    new SecurityPagedSettings { PageNumber = 1, PageSize = 20 },
                    term ?? string.Empty, ActiveOnly: true),
                cancellationToken))
            .Rows
            .Select(x => new
            {
                x.Id,
                x.Key,
                x.DisplayName,
            });

        return new JsonResult(rows);
    }

    private static IEnumerable<string> ParseTags(string tags)
    {
        return string.IsNullOrWhiteSpace(tags)
            ? Array.Empty<string>()
            : tags
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
    }

    private static bool IsValidUlid(string value)
    {
        return !string.IsNullOrWhiteSpace(value) && Ulid.TryParse(value, out _);
    }

    /// <summary>
    /// Represents input values used to create an orchestration definition.
    /// </summary>
    public sealed class CreateOrchestrationInput
    {
        /// <summary>
        /// Gets or sets orchestration id for edit mode.
        /// </summary>
        public string OrchestrationId { get; set; } = string.Empty;

        /// <summary>
        /// Gets or sets the orchestration key.
        /// </summary>
        [Required]
        [MaxLength(128)]
        [RegularExpression(@"^[A-Za-z][A-Za-z0-9]*(?:[._][A-Za-z0-9]+)*$", ErrorMessage = "Use letters or numbers separated by dot or underscore, starting with a letter.")]
        [Display(Name = "Key")]
        public string Key { get; set; } = string.Empty;

        /// <summary>
        /// Gets or sets the orchestration display name.
        /// </summary>
        [Required]
        [MaxLength(256)]
        [Display(Name = "Name")]
        public string Name { get; set; } = string.Empty;

        /// <summary>
        /// Gets or sets the business domain.
        /// </summary>
        [Required]
        [MaxLength(128)]
        [Display(Name = "Domain")]
        public string DomainText { get; set; } = string.Empty;

        /// <summary>
        /// Gets or sets selected domain id.
        /// </summary>
        [Required]
        [Display(Name = "Domain")]
        public string DomainId { get; set; } = string.Empty;

        /// <summary>
        /// Gets or sets optional description.
        /// </summary>
        [Display(Name = "Description")]
        public string Description { get; set; } = string.Empty;

        /// <summary>
        /// Gets or sets team display text.
        /// </summary>
        [Required]
        [Display(Name = "Owner team")]
        public string OwnerTeamText { get; set; } = string.Empty;

        /// <summary>
        /// Gets or sets selected owner team identifier.
        /// </summary>
        [Required]
        [Display(Name = "Owner team")]
        public string OwnerTeamId { get; set; } = string.Empty;

        /// <summary>
        /// Gets or sets comma-separated tags.
        /// </summary>
        [Display(Name = "Tags")]
        public string Tags { get; set; } = string.Empty;

        /// <summary>
        /// Gets or sets actor that creates the definition.
        /// </summary>
        [Required]
        [MaxLength(128)]
        public string CreatedBy { get; set; } = "web-ui";

        /// <summary>
        /// Gets or sets actor that updates the definition.
        /// </summary>
        [Required]
        [MaxLength(128)]
        public string UpdatedBy { get; set; } = "web-ui";
    }
}
