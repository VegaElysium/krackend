using Krackend.Sagas.Orchestrations.WebUI.Shell.Authentication;
using System.ComponentModel.DataAnnotations;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Krackend.Sagas.Orchestrations.Abstractions.Primitives;
using Krackend.Sagas.Orchestrations.ControlPlane.Application.Design;
using Krackend.Sagas.Orchestrations.ControlPlane.Application.Security;
using Krackend.Sagas.Orchestrations.ControlPlane.Design.Core;
using Krackend.Sagas.Orchestrations.ControlPlane.WebUI.Design.Infrastructure;
using DesignPagedSettings = Krackend.Sagas.Orchestrations.ControlPlane.Application.Design.ApplicationPagedSettings;

namespace Krackend.Sagas.Orchestrations.ControlPlane.WebUI.Design.Areas.OrchestratorDesign.Pages.Orchestrations;

/// <summary>
/// Represents orchestration details and version management.
/// </summary>
public sealed class DetailsModel : PageModel
{
    [BindProperty] public string ReturnUrl { get; set; }
    private readonly IOrchestrationApplicationService _orchestrationService;
    private readonly IOrchestrationVersionApplicationService _versionService;
    private readonly IOrchestrationVersionReviewApplicationService _reviewService;
    private readonly IOrchestrationVersionPackageService _packageService;
    private readonly IStageApplicationService _stageService;
    private readonly ITaskApplicationService _taskService;
    private readonly ITriggerBindingApplicationService _triggerBindingService;

    /// <summary>
    /// Initializes a new instance of the <see cref="DetailsModel"/> class.
    /// </summary>
    public DetailsModel(
        IOrchestrationApplicationService orchestrationService,
        IOrchestrationVersionApplicationService versionService,
        IOrchestrationVersionReviewApplicationService reviewService,
        IOrchestrationVersionPackageService packageService,
        IStageApplicationService stageService,
        ITaskApplicationService taskService,
        ITriggerBindingApplicationService triggerBindingService)
    {
        _orchestrationService = orchestrationService ?? throw new ArgumentNullException(nameof(orchestrationService));
        _versionService = versionService ?? throw new ArgumentNullException(nameof(versionService));
        _reviewService = reviewService ?? throw new ArgumentNullException(nameof(reviewService));
        _packageService = packageService ?? throw new ArgumentNullException(nameof(packageService));
        _stageService = stageService ?? throw new ArgumentNullException(nameof(stageService));
        _taskService = taskService ?? throw new ArgumentNullException(nameof(taskService));
        _triggerBindingService = triggerBindingService ?? throw new ArgumentNullException(nameof(triggerBindingService));
    }

    /// <summary>
    /// Gets or sets the orchestration identifier.
    /// </summary>
    [BindProperty(SupportsGet = true)]
    public string OrchestrationId { get; set; } = string.Empty;

    /// <summary>
    /// Gets the orchestration data.
    /// </summary>
    public OrchestrationDefinitionModel Orchestration { get; private set; }

    /// <summary>
    /// Gets available versions for this orchestration.
    /// </summary>
    public IReadOnlyCollection<OrchestrationVersionModel> Versions { get; private set; } = Array.Empty<OrchestrationVersionModel>();

    /// <summary>
    /// Gets or sets input for version creation.
    /// </summary>
    [BindProperty]
    public CreateVersionInput NewVersion { get; set; } = new();

    [BindProperty]
    public IFormFile ImportPackage { get; set; }

    /// <summary>
    /// Gets user-facing error text.
    /// </summary>
    public string ErrorMessage { get; private set; } = string.Empty;

    /// <summary>
    /// Handles GET requests.
    /// </summary>
    public async Task<IActionResult> OnGetAsync(string orchestrationId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(orchestrationId))
        {
            return RedirectToPage("/Orchestrations/Index", new { area = "OrchestratorDesign" });
        }

        OrchestrationId = orchestrationId;
        await LoadDataAsync(cancellationToken);

        return Orchestration is null ? NotFound() : Page();
    }

    /// <summary>Returns a database-filtered page of versions for the selected orchestration.</summary>
    public async Task<IActionResult> OnGetVersionsAsync(string orchestrationId, [FromQuery(Name = "page")] int page = 1, int pageSize = 25, string search = "", CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(orchestrationId)) return BadRequest();
        var term = search?.Trim() ?? string.Empty;
        var settings = new DesignPagedSettings
        {
            PageNumber = Math.Max(page, 1), PageSize = Math.Clamp(pageSize, 1, 100),
            Sorts = [new ApplicationSort("createdOnUtc", true), new ApplicationSort("id", true)]
        };
        var result = await _versionService.GetAll(new GetOrchestrationVersionsQuery(orchestrationId, settings, term), cancellationToken);
        return new JsonResult(new
        {
            items = result.Rows.Select(x => new { id = x.Id, version = x.ToDisplayVersion(),
                x.VersionLabel, x.Description, x.Notes, x.Checksum, x.MaxInstanceDurationSeconds, x.IdleDurationSeconds,
                x.CreatedBy, x.UpdatedBy,
                status = x.Status.ToString(), statusLabel = x.Status.ToDisplayLabel(),
                createdOnUtc = FormatTimestamp(x.CreatedOnUtc), actions = GetAllowedActions(x.Status).ToArray() }),
            totalCount = result.TotalRows, hasMore = result.PageNumber < result.TotalPages
        });
    }

    /// <summary>Returns authoritative properties and roadmap counts for one version.</summary>
    public async Task<IActionResult> OnGetVersionPropertiesAsync(
        string orchestrationId,
        string versionId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(orchestrationId) || string.IsNullOrWhiteSpace(versionId))
            return BadRequest();

        var version = await _versionService.GetById(
            new GetOrchestrationVersionByIdQuery(versionId), cancellationToken);
        if (version is null || !string.Equals(
                version.OrchestrationDefinitionId,
                orchestrationId,
                StringComparison.Ordinal))
            return NotFound();

        var stages = (await _stageService.GetAll(
            new GetStageDefinitionsQuery(versionId), cancellationToken)).ToArray();
        var triggerCount = (await _triggerBindingService.GetAll(
            new GetTriggerBindingsQuery(versionId), cancellationToken)).Count();
        var taskCount = 0;
        foreach (var stage in stages)
        {
            taskCount += (await _taskService.GetAll(
                new GetTaskDefinitionsQuery(stage.Id), cancellationToken)).Count();
        }

        return new JsonResult(new
        {
            version.Id,
            version = version.ToDisplayVersion(),
            version.VersionLabel,
            version.Description,
            version.Notes,
            version.Checksum,
            version.MaxInstanceDurationSeconds,
            version.IdleDurationSeconds,
            version.CreatedBy,
            version.UpdatedBy,
            status = version.Status.ToString(),
            statusLabel = version.Status.ToDisplayLabel(),
            triggerCount,
            stageCount = stages.Length,
            taskCount
        });
    }

    /// <summary>Updates draft-level properties from the version catalog drawer.</summary>
    public async Task<IActionResult> OnPostSaveVersionPropertiesAsync(
        [FromBody] SaveVersionPropertiesRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request is null || string.IsNullOrWhiteSpace(request.OrchestrationId) ||
            string.IsNullOrWhiteSpace(request.VersionId)) return BadRequest();
        var current = await _versionService.GetById(
            new GetOrchestrationVersionByIdQuery(request.VersionId), cancellationToken);
        if (current is null || !string.Equals(current.OrchestrationDefinitionId, request.OrchestrationId, StringComparison.Ordinal))
            return NotFound();
        if (current.Status != OrchestrationVersionStatus.Draft)
            return BadRequest("Only a draft version can change its properties.");
        if (request.MaxInstanceDurationSeconds is < 0 || request.IdleDurationSeconds is <= 0)
            return BadRequest("Maximum lifetime must be non-negative and idle duration must be positive.");

        await _versionService.Update(new UpdateOrchestrationVersionCommand(
            current.Id,
            request.VersionLabel?.Trim() ?? string.Empty,
            request.Description?.Trim() ?? string.Empty,
            current.Checksum,
            request.Notes?.Trim() ?? string.Empty,
            "web-ui")
        {
            UpdateInstanceDurations = true,
            MaxInstanceDurationSeconds = request.MaxInstanceDurationSeconds,
            IdleDurationSeconds = request.IdleDurationSeconds
        }, cancellationToken);
        return new JsonResult(new { success = true });
    }

    /// <summary>
    /// Handles orchestration active state changes.
    /// </summary>
    public async Task<IActionResult> OnPostToggleActiveAsync(string orchestrationId, CancellationToken cancellationToken = default)
    {
        string actor;
        try { actor = User.GetOrchestratorActor(); }
        catch (InvalidOperationException) { return StatusCode(403); }
        try
        {
            var orchestration = await _orchestrationService.GetById(new GetOrchestrationDefinitionByIdQuery(orchestrationId), cancellationToken);
            if (orchestration is null)
            {
                return RedirectToPage("/Orchestrations/Index", new { area = "OrchestratorDesign" });
            }

            if (orchestration.IsActive)
            {
                await _orchestrationService.Deactivate(new DeactivateOrchestrationDefinitionCommand(orchestrationId, actor), cancellationToken);
            }
            else
            {
                await _orchestrationService.Activate(new ActivateOrchestrationDefinitionCommand(orchestrationId, actor), cancellationToken);
            }

            return RedirectToPage("/Orchestrations/Details", new { area = "OrchestratorDesign", orchestrationId });
        }
        catch (NotSupportedException)
        {
            return StatusCode(503, "The configured storage does not support audited status changes.");
        }
        catch (Exception ex)
        {
            OrchestrationId = orchestrationId;
            ErrorMessage = ToFriendlyErrorMessage(ex);
            await LoadDataAsync(cancellationToken);
            return Page();
        }
    }

    /// <summary>
    /// Handles new version creation.
    /// </summary>
    public async Task<IActionResult> OnPostCreateVersionAsync(string orchestrationId, CancellationToken cancellationToken = default)
    {
        try
        {
            if (!ModelState.IsValid)
            {
                OrchestrationId = orchestrationId;
                await LoadDataAsync(cancellationToken);
                return Page();
            }

            if (string.IsNullOrWhiteSpace(NewVersion.CreatedBy))
            {
                NewVersion.CreatedBy = "web-ui";
            }

            var versionId = await _versionService.Create(
                new CreateOrchestrationVersionCommand(
                    orchestrationId,
                    string.Empty,
                    OrchestrationVersionStatus.Draft,
                    string.Empty,
                    string.Empty,
                    string.Empty,
                    string.Empty,
                    NewVersion.CreatedBy),
                cancellationToken);

            return RedirectToPage("/OrchestrationVersions/Details", new { area = "OrchestratorDesign", orchestrationId, versionId });
        }
        catch (Exception ex)
        {
            OrchestrationId = orchestrationId;
            ErrorMessage = ToFriendlyErrorMessage(ex);
            await LoadDataAsync(cancellationToken);
            return Page();
        }
    }

    /// <summary>
    /// Handles version status actions from the listing.
    /// </summary>
    public async Task<IActionResult> OnPostVersionActionAsync(string orchestrationId, string versionId, string action, CancellationToken cancellationToken = default)
    {
        var actor = User.GetOrchestratorActor();
        ModelState.Clear();

        try
        {
            var current = await _versionService.GetById(
                new GetOrchestrationVersionByIdQuery(versionId),
                cancellationToken);
            if (current is null || !string.Equals(current.OrchestrationDefinitionId, orchestrationId, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("The selected orchestration version does not belong to this orchestration.");
            }

            switch (action)
            {
                case "RequestDeployment":
                case "RequestDeprecation":
                case "RequestArchive":
                    var reviewId = await _reviewService.Request(
                        new RequestOrchestrationVersionReviewCommand(versionId, ToReviewOperation(action), actor),
                        cancellationToken);
                    return RedirectToPage("/Reviews/Details", new { area = "OrchestratorDesign", reviewId, returnUrl = ReturnUrl });
                case "OpenReview":
                    var pendingReview = await _reviewService.GetPending(
                        new GetPendingOrchestrationVersionReviewQuery(versionId), cancellationToken);
                    if (pendingReview is not null)
                    {
                        return RedirectToPage("/Reviews/Details", new { area = "OrchestratorDesign", reviewId = pendingReview.Id, returnUrl = ReturnUrl });
                    }

                    throw new InvalidOperationException("This version does not have a review awaiting application.");
                case "Abandon":
                    await _versionService.Abandon(new AbandonOrchestrationVersionCommand(versionId, actor), cancellationToken);
                    break;
                default:
                    throw new InvalidOperationException("The requested lifecycle action is not supported.");
            }

            return RedirectToPage("/Orchestrations/Details", new { area = "OrchestratorDesign", orchestrationId });
        }
        catch (Exception ex)
        {
            OrchestrationId = orchestrationId;
            ErrorMessage = ToFriendlyErrorMessage(ex);
            await LoadDataAsync(cancellationToken);
            return Page();
        }
    }

    /// <summary>Downloads a non-abandoned version as an integrity-protected portable package.</summary>
    public async Task<IActionResult> OnPostExportVersionAsync(string orchestrationId, string versionId, CancellationToken cancellationToken = default)
    {
        var version = await _versionService.GetById(new GetOrchestrationVersionByIdQuery(versionId), cancellationToken);
        if (version is null || !string.Equals(version.OrchestrationDefinitionId, orchestrationId, StringComparison.Ordinal))
        {
            return BadRequest();
        }

        var package = await _packageService.ExportAsync(versionId, cancellationToken);
        var safeKey = string.Concat((package.Source.OrchestrationKey ?? "orchestration").Select(x => char.IsLetterOrDigit(x) ? x : '-'));
        var sourceVersion = string.IsNullOrWhiteSpace(package.Source.Version) ? "draft" : package.Source.Version;
        return File(Encoding.UTF8.GetBytes(_packageService.Serialize(package)), "application/json", $"{safeKey}-{sourceVersion}-{versionId}.krackend.json");
    }

    /// <summary>Validates a package without changing the orchestration.</summary>
    public async Task<IActionResult> OnPostInspectImportAsync(IFormFile importPackage, CancellationToken cancellationToken = default)
    {
        try
        {
            return new JsonResult(_packageService.Inspect(await ReadPackageAsync(importPackage, cancellationToken)));
        }
        catch (Exception ex)
        {
            return new JsonResult(new OrchestrationVersionPackageInspection(false, ToFriendlyErrorMessage(ex)));
        }
    }

    /// <summary>Creates a fresh Draft from a validated portable package.</summary>
    public async Task<IActionResult> OnPostImportDraftAsync(
        string orchestrationId,
        IFormFile importPackage,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var packageJson = await ReadPackageAsync(importPackage, cancellationToken);
            var versionId = await _packageService.ImportAsync(orchestrationId, packageJson, "web-ui", cancellationToken);
            return RedirectToPage("/OrchestrationVersions/Details", new { area = "OrchestratorDesign", orchestrationId, versionId });
        }
        catch (Exception ex)
        {
            OrchestrationId = orchestrationId;
            ErrorMessage = ToFriendlyErrorMessage(ex);
            await LoadDataAsync(cancellationToken);
            return Page();
        }
    }

    /// <summary>
    /// Returns allowed version actions by current status.
    /// </summary>
    public IEnumerable<string> GetAllowedActions(OrchestrationVersionStatus status)
    {
        var actions = new List<string>();
        if (status != OrchestrationVersionStatus.Abandoned)
        {
            actions.Add("ExportVersion");
        }

        actions.AddRange(status switch
        {
            OrchestrationVersionStatus.Draft => ["RequestDeployment", "Abandon"],
            OrchestrationVersionStatus.PendingDeployment or OrchestrationVersionStatus.PendingDeprecation or OrchestrationVersionStatus.PendingArchive => ["OpenReview"],
            OrchestrationVersionStatus.Deployed => ["RequestDeprecation"],
            OrchestrationVersionStatus.Deprecated => ["RequestArchive"],
            _ => []
        });
        return actions;
    }

    private static OrchestrationVersionReviewOperation ToReviewOperation(string action)
        => action switch
        {
            "RequestDeployment" => OrchestrationVersionReviewOperation.Deploy,
            "RequestDeprecation" => OrchestrationVersionReviewOperation.Deprecate,
            "RequestArchive" => OrchestrationVersionReviewOperation.Archive,
            _ => throw new InvalidOperationException("The requested lifecycle action is not supported.")
        };

    private async Task LoadDataAsync(CancellationToken cancellationToken)
    {
        try
        {
            Orchestration = await _orchestrationService.GetById(new GetOrchestrationDefinitionByIdQuery(OrchestrationId), cancellationToken);
            if (Orchestration is null)
            {
                return;
            }

        }
        catch (Exception ex)
        {
            ErrorMessage = ToFriendlyErrorMessage(ex);
        }
    }

    private static string ToFriendlyErrorMessage(Exception exception)
        => exception switch
        {
            OrchestrationArtifactDslValidationException dslException =>
                $"The version cannot be published because the DSL configuration at '{dslException.Path}' is not valid. Review that transformation, validation, or condition and try again.",
            InvalidOperationException invalidOperation when !string.IsNullOrWhiteSpace(invalidOperation.Message) =>
                invalidOperation.Message,
            _ => "The operation could not be completed. Review the captured data and try again."
        };

    private static async Task<string> ReadPackageAsync(IFormFile package, CancellationToken cancellationToken)
    {
        const long maximumBytes = 5 * 1024 * 1024;
        if (package is null || package.Length == 0)
        {
            throw new InvalidOperationException("Select a portable orchestration package.");
        }

        if (package.Length > maximumBytes)
        {
            throw new InvalidOperationException("The orchestration package exceeds the 5 MB import limit.");
        }

        await using var stream = package.OpenReadStream();
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, leaveOpen: false);
        return await reader.ReadToEndAsync(cancellationToken);
    }

    private static string FormatTimestamp(string value)
        => DateTimeOffset.TryParse(value, out var parsed) ? parsed.ToLocalTime().ToString("yyyy-MM-dd HH:mm") : value;

    /// <summary>
    /// Represents UI input for creating orchestration version.
    /// </summary>
    public sealed class CreateVersionInput
    {
        [Obsolete("A semantic version is assigned only when an approved deployment review is applied.")]
        public string Version { get; set; } = string.Empty;

        [Obsolete("A version label is assigned only when an approved deployment review is applied.")]
        public string VersionLabel { get; set; } = string.Empty;

        [Obsolete("A version description is assigned only when an approved deployment review is applied.")]
        public string Description { get; set; } = string.Empty;

        [Obsolete("Deployment notes are assigned only when an approved deployment review is applied.")]
        public string Notes { get; set; } = string.Empty;

        [Obsolete("Draft identity is generated by the control plane.")]
        public string VersionId { get; set; } = string.Empty;

        [Obsolete("Draft checksums are generated by the control plane.")]
        public string Checksum { get; set; } = string.Empty;

        /// <summary>
        /// Gets or sets actor creating the version.
        /// </summary>
        public string CreatedBy { get; set; } = string.Empty;
    }

    public sealed class SaveVersionPropertiesRequest
    {
        public string OrchestrationId { get; set; } = string.Empty;
        public string VersionId { get; set; } = string.Empty;
        public string VersionLabel { get; set; } = string.Empty;
        public string Description { get; set; } = string.Empty;
        public string Notes { get; set; } = string.Empty;
        public int? MaxInstanceDurationSeconds { get; set; }
        public int? IdleDurationSeconds { get; set; }
    }

}
