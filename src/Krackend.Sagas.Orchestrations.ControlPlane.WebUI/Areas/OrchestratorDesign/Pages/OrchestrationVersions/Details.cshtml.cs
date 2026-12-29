using Krackend.Sagas.Orchestrations.WebUI.Shell.Authentication;
using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.Extensions.Options;
using Krackend.Sagas.Orchestrations.Abstractions.Primitives;
using Krackend.Sagas.Orchestrations.ControlPlane.Design.Core;
using Krackend.Sagas.Orchestrations.ControlPlane.Design.Core.ConditionConfigurations;
using Krackend.Sagas.Orchestrations.ControlPlane.Design.Core.RetryStrategies;
using Krackend.Sagas.Orchestrations.ControlPlane.Design.Core.TimeoutBehaviorPolicies;
using Krackend.Sagas.Orchestrations.ControlPlane.Design.Core.TriggerChannels;
using Krackend.Sagas.Orchestrations.ControlPlane.Design.Core.TransformationConfigurations;
using Krackend.Sagas.Orchestrations.ControlPlane.Design.Core.ValidationConfigurations;
using Krackend.Sagas.Orchestrations.ControlPlane.Design.Storage;
using Krackend.Sagas.Orchestrations.ControlPlane.Application.Design;
using Krackend.Sagas.Orchestrations.ControlPlane.WebUI.Design;
using Krackend.Sagas.Orchestrations.ControlPlane.WebUI.Design.Infrastructure;
using Krackend.Sagas.Orchestrations.SchemaRegistry;
using Krackend.Sagas.Orchestrations.WebUI.Roadmaps;

namespace Krackend.Sagas.Orchestrations.ControlPlane.WebUI.Design.Areas.OrchestratorDesign.Pages.OrchestrationVersions;

/// <summary>
/// Represents roadmap management for one orchestration version.
/// </summary>
public sealed class DetailsModel : PageModel
{
    [BindProperty] public string ReturnUrl { get; set; }
    public async Task<IActionResult> OnGetRoadmapElementAsync(string elementType, string elementId, string versionId,
        [FromServices] RoadmapElementPackageService service, CancellationToken cancellationToken)
    {
        try { return new JsonResult(new { package = await service.CopyAsync(elementType, elementId, versionId, cancellationToken) }); }
        catch (Exception error) when (error is InvalidOperationException or FormatException or KeyNotFoundException or System.Text.Json.JsonException)
        { return BadRequest(new { message = error.Message }); }
    }

    public async Task<IActionResult> OnPostPasteRoadmapElementAsync([FromBody] RoadmapElementPasteRequest request,
        [FromServices] RoadmapElementPackageService service, CancellationToken cancellationToken)
    {
        if (request is null || request.ElementType is not ("stage" or "trigger")) return BadRequest(new { message = "Only stages or triggers can be pasted here." });
        try { return new JsonResult(new { id = await service.PasteAsync(request.Package, request.ElementType, request.VersionId, null, cancellationToken) }); }
        catch (Exception error) when (error is InvalidOperationException or FormatException or KeyNotFoundException or FluentValidation.ValidationException or System.Text.Json.JsonException)
        { return BadRequest(new { message = error.Message }); }
    }

    public IActionResult OnGetButterMorphContext(string context,
        [FromServices] Krackend.Sagas.Orchestrations.ControlPlane.WebUI.Design.ButterMorph.IOrchestrationButterMorphDesignerContextParser parser)
    {
        var stable = Krackend.Sagas.Orchestrations.ControlPlane.WebUI.Design.ButterMorph.OrchestrationButterMorphContextCompatibility.Resolve(context, parser);
        return stable is null ? BadRequest() : new JsonResult(new { context = stable });
    }

    private readonly IOrchestrationApplicationService _orchestrationService;
    private readonly IOrchestrationVersionApplicationService _versionService;
    private readonly IOrchestrationVersionReviewApplicationService _reviewService;
    private readonly IStageApplicationService _stageService;
    private readonly ITaskApplicationService _taskService;
    private readonly ITriggerBindingApplicationService _triggerBindingService;
    private readonly IBranchRuleApplicationService _branchRuleService;
    private readonly IParallelGroupApplicationService _parallelGroupService;
    private readonly ISchemaContractCatalog _schemaContractCatalog;
    private readonly string _defaultSchemaRegistryProviderKey;
    private readonly ICompensationPlanRepository _compensationPlanRepository;
    private readonly ReviewRoadmapBuilder _roadmapBuilder;
    private readonly IOrchestrationArtifactPayloadFactory _artifactPayloads;
    private readonly ArtifactRoadmapSetBuilder _roadmapSets;

    public DetailsModel(
        IOrchestrationApplicationService orchestrationService,
        IOrchestrationVersionApplicationService versionService,
        IOrchestrationVersionReviewApplicationService reviewService,
        IStageApplicationService stageService,
        ITaskApplicationService taskService,
        ITriggerBindingApplicationService triggerBindingService,
        ISchemaContractCatalog schemaContractCatalog,
        IOptions<OrchestratorDesignWebUIOptions> uiOptions,
        ICompensationPlanRepository compensationPlanRepository = null,
        ReviewRoadmapBuilder roadmapBuilder = null,
        IOrchestrationArtifactPayloadFactory artifactPayloads = null,
        ArtifactRoadmapSetBuilder roadmapSets = null,
        IBranchRuleApplicationService branchRuleService = null,
        IParallelGroupApplicationService parallelGroupService = null)
    {
        _orchestrationService = orchestrationService ?? throw new ArgumentNullException(nameof(orchestrationService));
        _versionService = versionService ?? throw new ArgumentNullException(nameof(versionService));
        _reviewService = reviewService ?? throw new ArgumentNullException(nameof(reviewService));
        _stageService = stageService ?? throw new ArgumentNullException(nameof(stageService));
        _taskService = taskService ?? throw new ArgumentNullException(nameof(taskService));
        _triggerBindingService = triggerBindingService ?? throw new ArgumentNullException(nameof(triggerBindingService));
        _branchRuleService = branchRuleService;
        _parallelGroupService = parallelGroupService;
        _schemaContractCatalog = schemaContractCatalog ?? throw new ArgumentNullException(nameof(schemaContractCatalog));
        _defaultSchemaRegistryProviderKey = NormalizeProviderKey(uiOptions?.Value?.DefaultSchemaRegistryProviderKey);
        _compensationPlanRepository = compensationPlanRepository;
        _roadmapBuilder = roadmapBuilder ?? new ReviewRoadmapBuilder();
        _artifactPayloads = artifactPayloads;
        _roadmapSets = roadmapSets ?? new ArtifactRoadmapSetBuilder();
    }

    [BindProperty(SupportsGet = true)]
    public string OrchestrationId { get; set; } = string.Empty;

    [BindProperty(SupportsGet = true)]
    public string VersionId { get; set; } = string.Empty;

    [BindProperty(SupportsGet = true)]
    public string DesignView { get; set; } = "forward";

    public OrchestrationDefinitionModel Orchestration { get; private set; }

    public OrchestrationVersionModel SelectedVersion { get; private set; }

    public bool CanEdit => SelectedVersion?.Status == OrchestrationVersionStatus.Draft;

    /// <summary>Updates the instance lifetime policy of an editable roadmap.</summary>
    public async Task<IActionResult> OnPostInstanceDurationsAsync(
        string orchestrationId, string versionId, int? maxInstanceDurationSeconds,
        int? idleDurationSeconds, CancellationToken cancellationToken = default)
    {
        if ((ModelState.TryGetValue(nameof(maxInstanceDurationSeconds), out var maxState) && maxState.Errors.Count != 0) ||
            (ModelState.TryGetValue(nameof(idleDurationSeconds), out var idleState) && idleState.Errors.Count != 0))
            return BadRequest("Duration values must be valid whole numbers of seconds.");
        var current = await _versionService.GetById(new GetOrchestrationVersionByIdQuery(versionId), cancellationToken);
        if (current is null || !string.Equals(current.OrchestrationDefinitionId, orchestrationId, StringComparison.Ordinal))
            return NotFound();
        if (current.Status != OrchestrationVersionStatus.Draft)
            return BadRequest("Only a draft version can be edited.");
        if (maxInstanceDurationSeconds is < 0 || idleDurationSeconds is <= 0)
            return BadRequest("Maximum lifetime must be non-negative and idle duration must be positive.");

        await _versionService.Update(new UpdateOrchestrationVersionCommand(
            versionId, current.VersionLabel, current.Description, current.Checksum, current.Notes, User.GetOrchestratorActor())
        {
            UpdateInstanceDurations = true,
            MaxInstanceDurationSeconds = maxInstanceDurationSeconds,
            IdleDurationSeconds = idleDurationSeconds
        }, cancellationToken);
        return RedirectToPage("/OrchestrationVersions/Details", new { area = "OrchestratorDesign", orchestrationId, versionId });
    }

    public IReadOnlyCollection<StageDefinitionModel> Stages { get; private set; } = Array.Empty<StageDefinitionModel>();

    public IReadOnlyCollection<TriggerBindingModel> TriggerBindings { get; private set; } = Array.Empty<TriggerBindingModel>();

    public IReadOnlyDictionary<string, int> StageTaskCounts { get; private set; } = new Dictionary<string, int>(StringComparer.Ordinal);

    public IReadOnlyCollection<TaskDefinitionModel> ForwardTasks { get; private set; } = Array.Empty<TaskDefinitionModel>();

    public CompensationPlanDefinition CompensationPlan { get; private set; }

    public OrchestrationRoadmapSet Roadmaps { get; private set; }

    [BindProperty]
    public CreateStageInput NewStage { get; set; } = new();

    [BindProperty]
    public UpsertTriggerInput TriggerInput { get; set; } = new();

    public IEnumerable<SelectListItem> TriggerTypes =>
        new[] { TriggerType.Event }.Select(x => new SelectListItem(x.ToString(), x.ToString()));

    public IEnumerable<SelectListItem> CompensationTaskKinds =>
        new[] { TaskKind.Messaging }.Select(x => new SelectListItem(x.ToString(), x.ToString()));

    public IEnumerable<SelectListItem> CompensationDispatchTypes =>
        new[] { TaskDispatchType.FireAndForget }.Select(x => new SelectListItem(x.ToString(), x.ToString()));

    public IEnumerable<SelectListItem> CompensationOnErrorPolicies =>
        new[] { OnErrorPolicy.Stop, OnErrorPolicy.Continue }.Select(x => new SelectListItem(x.ToString(), x.ToString()));

    public static string ConditionExpression(ExecutionCondition condition)
        => (condition?.Configuration as DslConditionConfiguration)?.Expression.ToString() ?? string.Empty;

    public IEnumerable<SelectListItem> RetryStrategyTypes => new[] { RetryStrategyType.Fixed }.Select(x => new SelectListItem(x.ToString(), x.ToString()));

    public IEnumerable<SelectListItem> TimeoutBehaviors => Enum.GetValues<TimeoutBehavior>().Select(x => new SelectListItem(x.ToString(), x.ToString()));

    public IEnumerable<SelectListItem> TimeoutActions => Enum.GetValues<OrchestrationActionOnTimeout>().Select(x => new SelectListItem(x.ToString(), x.ToString()));

    public string ErrorMessage { get; private set; } = string.Empty;

    public async Task<IActionResult> OnGetAsync(string orchestrationId, string versionId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(orchestrationId) || string.IsNullOrWhiteSpace(versionId))
        {
            return RedirectToPage("/Orchestrations/Index", new { area = "OrchestratorDesign" });
        }

        OrchestrationId = orchestrationId;
        VersionId = versionId;

        await LoadDataAsync(cancellationToken);
        if (Orchestration is null || SelectedVersion is null)
        {
            return NotFound();
        }

        return Page();
    }

    public async Task<IActionResult> OnPostTransitionVersionAsync(string orchestrationId, string versionId, string action, CancellationToken cancellationToken = default)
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

            return RedirectToPage("/OrchestrationVersions/Details", new { area = "OrchestratorDesign", orchestrationId, versionId });
        }
        catch (Exception ex)
        {
            OrchestrationId = orchestrationId;
            VersionId = versionId;
            ErrorMessage = ToFriendlyErrorMessage(ex);
            await LoadDataAsync(cancellationToken);
            return Page();
        }
    }

    public async Task<IActionResult> OnPostUpsertStageAsync(string orchestrationId, string versionId, CancellationToken cancellationToken = default)
    {
        ModelState.Clear();
        ValidateInputModel(NewStage, nameof(NewStage));

        if (!ModelState.IsValid)
        {
            OrchestrationId = orchestrationId;
            VersionId = versionId;
            await LoadDataAsync(cancellationToken);
            return Page();
        }

        if (!string.IsNullOrWhiteSpace(NewStage.StageId))
        {
            var current = await _stageService.GetById(new GetStageDefinitionByIdQuery(NewStage.StageId), cancellationToken);
            if (current is null)
            {
                return RedirectToPage("/OrchestrationVersions/Details", new { area = "OrchestratorDesign", orchestrationId, versionId });
            }

            await _stageService.Update(
                new UpdateStageDefinitionCommand(
                    current.Id,
                    string.IsNullOrWhiteSpace(NewStage.Key) ? current.Key : NewStage.Key.Trim(),
                    string.IsNullOrWhiteSpace(NewStage.Name) ? current.Name : NewStage.Name.Trim(),
                    NewStage.Description ?? string.Empty,
                    current.Order,
                    current.ExecutionCondition,
                    NewStage.HasExecutionCondition),
                cancellationToken);

            return RedirectToPage("/OrchestrationVersions/Details", new { area = "OrchestratorDesign", orchestrationId, versionId });
        }

        var currentStages = (await _stageService.GetAll(new GetStageDefinitionsQuery(versionId), cancellationToken)).ToArray();

        await _stageService.Create(
            new CreateStageDefinitionCommand(
                versionId,
                NewStage.Key,
                NewStage.Name,
                NewStage.Description ?? string.Empty,
                currentStages.Length,
                null),
            cancellationToken);

        return RedirectToPage("/OrchestrationVersions/Details", new { area = "OrchestratorDesign", orchestrationId, versionId });
    }

    public async Task<IActionResult> OnGetStageForEditAsync(string stageId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(stageId))
        {
            return BadRequest();
        }

        var stage = await _stageService.GetById(new GetStageDefinitionByIdQuery(stageId), cancellationToken);
        if (stage is null)
        {
            return NotFound();
        }

        return new JsonResult(new
        {
            stageId = stage.Id,
            key = stage.Key,
            name = stage.Name,
            description = stage.Description ?? string.Empty,
            isEnabled = stage.IsEnabled,
            hasExecutionCondition = stage.HasExecutionCondition,
            conditionExpression = ConditionExpression(stage.ExecutionCondition),
        });
    }

    /// <summary>Creates or updates a forward stage from the unified visual editor.</summary>
    public async Task<IActionResult> OnPostSaveStageAsync(
        [FromBody] SaveStageRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request is null || string.IsNullOrWhiteSpace(request.VersionId) ||
            string.IsNullOrWhiteSpace(request.Key) || string.IsNullOrWhiteSpace(request.Name))
            return BadRequest("Capture the stage key and name.");

        var condition = request.HasExecutionCondition
            ? BuildExecutionCondition(request.ConditionExpression)
            : null;
        string id;
        if (string.IsNullOrWhiteSpace(request.StageId))
        {
            var stages = (await _stageService.GetAll(
                new GetStageDefinitionsQuery(request.VersionId), cancellationToken)).ToArray();
            id = await _stageService.Create(new CreateStageDefinitionCommand(
                request.VersionId,
                request.Key.Trim(),
                request.Name.Trim(),
                request.Description?.Trim() ?? string.Empty,
                stages.Length,
                condition), cancellationToken);
        }
        else
        {
            var current = await _stageService.GetById(
                new GetStageDefinitionByIdQuery(request.StageId), cancellationToken);
            if (current is null) return NotFound();
            id = current.Id;
            await _stageService.Update(new UpdateStageDefinitionCommand(
                current.Id,
                request.Key.Trim(),
                request.Name.Trim(),
                request.Description?.Trim() ?? string.Empty,
                current.Order,
                condition,
                request.HasExecutionCondition), cancellationToken);
        }

        if (request.IsEnabled) await _stageService.Enable(new EnableStageDefinitionCommand(id), cancellationToken);
        else await _stageService.Disable(new DisableStageDefinitionCommand(id), cancellationToken);
        return new JsonResult(new { success = true, id });
    }

    /// <summary>Returns conditional routes owned by one forward stage.</summary>
    public async Task<IActionResult> OnGetStageRoutesAsync(
        string stageId,
        string versionId,
        CancellationToken cancellationToken = default)
    {
        if (_branchRuleService is null || string.IsNullOrWhiteSpace(stageId)) return new JsonResult(Array.Empty<object>());
        var stage = await _stageService.GetById(new GetStageDefinitionByIdQuery(stageId), cancellationToken);
        if (stage is null) return NotFound();
        var stages = (await _stageService.GetAll(new GetStageDefinitionsQuery(versionId), cancellationToken))
            .OrderBy(candidate => candidate.Order).ToArray();
        var tasks = (await _taskService.GetAll(new GetTaskDefinitionsQuery(stageId), cancellationToken))
            .OrderBy(task => task.Order).ToArray();
        var routes = (await _branchRuleService.GetAll(new GetBranchRuleDefinitionsQuery(stageId), cancellationToken)).ToArray();
        return new JsonResult(new
        {
            routes = routes.Select(route => new
            {
                id = route.Id,
                source = $"{route.FromType}:{route.FromId}",
                targetStageId = route.NavigateToId,
                conditionExpression = ConditionExpression(route.Condition)
            }),
            sourceOptions = new[] { new { value = $"Stage:{stage.Id}", label = $"Stage / {stage.Name}" } }
                .Concat(tasks.Select(task => new { value = $"Task:{task.Id}", label = $"Task / {task.Name}" })),
            targetOptions = stages.Where(candidate => candidate.Order > stage.Order)
                .Select(candidate => new { id = candidate.Id, label = candidate.Name })
        });
    }

    /// <summary>Creates or updates a route in the forward roadmap.</summary>
    public async Task<IActionResult> OnPostSaveStageRouteAsync(
        [FromBody] SaveStageRouteRequest request,
        CancellationToken cancellationToken = default)
    {
        if (_branchRuleService is null) return BadRequest("Branch editing is not configured.");
        if (request is null || string.IsNullOrWhiteSpace(request.Source) || string.IsNullOrWhiteSpace(request.TargetStageId))
            return BadRequest("Select a route source and target.");
        var parts = request.Source.Split(':', 2, StringSplitOptions.TrimEntries);
        if (parts.Length != 2 || !Enum.TryParse<ElementType>(parts[0], true, out var sourceType))
            return BadRequest("Select a valid route source.");
        var condition = BuildExecutionCondition(request.ConditionExpression);
        string id;
        if (string.IsNullOrWhiteSpace(request.RouteId))
        {
            id = await _branchRuleService.Create(new CreateBranchRuleDefinitionCommand(
                sourceType, parts[1], condition, ElementType.Stage, request.TargetStageId), cancellationToken);
        }
        else
        {
            id = request.RouteId;
            await _branchRuleService.Update(new UpdateBranchRuleDefinitionCommand(
                request.RouteId, sourceType, parts[1], condition, ElementType.Stage, request.TargetStageId), cancellationToken);
        }
        return new JsonResult(new { success = true, id });
    }

    /// <summary>Deletes a route from the forward roadmap.</summary>
    public async Task<IActionResult> OnPostDeleteStageRouteAsync(
        [FromBody] DeleteStageRouteRequest request,
        CancellationToken cancellationToken = default)
    {
        if (_branchRuleService is null || request is null || string.IsNullOrWhiteSpace(request.RouteId)) return BadRequest();
        var deleted = await _branchRuleService.Delete(
            new DeleteBranchRuleDefinitionCommand(request.RouteId), cancellationToken);
        return new JsonResult(new { success = deleted });
    }

    /// <summary>Removes one visual gate without rewriting unrelated roadmap state.</summary>
    public async Task<IActionResult> OnPostDeleteGateAsync(
        [FromBody] DeleteGateRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request is null || string.IsNullOrWhiteSpace(request.GateType) || string.IsNullOrWhiteSpace(request.OwnerId))
            return BadRequest("Select a gate to delete.");

        var ownerId = RoadmapElementId(request.OwnerId);
        if (string.Equals(request.View, "compensation", StringComparison.OrdinalIgnoreCase))
        {
            var plan = await GetEditableCompensationPlanAsync(
                request.OrchestrationId, request.VersionId, cancellationToken);
            var stage = plan.StageDefinitions.SingleOrDefault(candidate => candidate.Id == ParseId(
                string.IsNullOrWhiteSpace(request.StageId) ? ownerId : request.StageId));
            if (request.OwnerId.StartsWith("stage-", StringComparison.OrdinalIgnoreCase))
            {
                stage ??= plan.StageDefinitions.SingleOrDefault(candidate => candidate.Id == ParseId(ownerId));
                if (stage is null) return NotFound();
                stage.ExecutionCondition = null;
                stage.HasExecutionCondition = false;
            }
            else if (request.OwnerId.StartsWith("parallel-group-", StringComparison.OrdinalIgnoreCase))
            {
                var group = plan.StageDefinitions.SelectMany(candidate => candidate.ParallelGroups)
                    .SingleOrDefault(candidate => candidate.Id == ParseId(ownerId));
                if (group is null) return NotFound();
                group.ExecutionCondition = null;
                group.HasExecutionCondition = false;
            }
            else
            {
                stage ??= plan.StageDefinitions.SingleOrDefault(candidate =>
                    candidate.TaskDefinitions.Any(task => task.Id == ParseId(ownerId)));
                var task = stage?.TaskDefinitions.SingleOrDefault(candidate => candidate.Id == ParseId(ownerId));
                if (task is null) return NotFound();
                RemoveTaskGate(task, request);
            }

            await _compensationPlanRepository.Upsert(plan, cancellationToken);
            return new JsonResult(new { success = true });
        }

        if (string.Equals(request.GateType, "condition", StringComparison.OrdinalIgnoreCase))
        {
            if (request.OwnerId.StartsWith("parallel-group-", StringComparison.OrdinalIgnoreCase) &&
                _parallelGroupService is null)
                return BadRequest("Parallel-group design services are not configured.");
            var updated = request.OwnerId.StartsWith("stage-", StringComparison.OrdinalIgnoreCase)
                ? await _stageService.SetExecutionCondition(new SetStageExecutionConditionCommand(ownerId, null), cancellationToken)
                : request.OwnerId.StartsWith("parallel-group-", StringComparison.OrdinalIgnoreCase)
                    ? await _parallelGroupService.SetExecutionCondition(new SetParallelGroupExecutionConditionCommand(ownerId, null), cancellationToken)
                    : await _taskService.SetExecutionCondition(new SetTaskExecutionConditionCommand(ownerId, null), cancellationToken);
            return new JsonResult(new { success = updated });
        }

        if (string.Equals(request.GateType, "transformation", StringComparison.OrdinalIgnoreCase))
        {
            var updated = await _taskService.SetTransformation(new SetTaskTransformationCommand(ownerId, null), cancellationToken);
            return new JsonResult(new { success = updated });
        }

        if (request.OwnerId.StartsWith("trigger-", StringComparison.OrdinalIgnoreCase))
        {
            var trigger = await _triggerBindingService.GetById(new GetTriggerBindingByIdQuery(ownerId), cancellationToken);
            if (trigger is null || trigger.TriggerChannel is not EventTriggerChannel channel) return NotFound();
            if (request.GateId.Contains("schema", StringComparison.OrdinalIgnoreCase))
            {
                channel.HasSchemaValidation = false;
                if (channel.SchemaBinding is not null) channel.SchemaBinding.IsValidationEnabled = false;
            }
            else
            {
                channel.HasValidation = false;
                channel.Validation = null;
            }
            var updated = await _triggerBindingService.Update(new UpdateTriggerBindingCommand(
                trigger.Id, trigger.Key, trigger.TriggerType, channel, trigger.IsEnabled,
                trigger.Description ?? string.Empty, trigger.CompensationDefinition), cancellationToken);
            return new JsonResult(new { success = updated });
        }

        var current = await _taskService.GetById(new GetTaskDefinitionByIdQuery(ownerId), cancellationToken);
        if (current is null) return NotFound();
        RemoveValidationGate(current.Configuration, request);
        var taskUpdated = await _taskService.Update(new UpdateTaskDefinitionCommand(
            current.Id, current.Key, current.Name, current.Order, current.Notes ?? string.Empty,
            current.Kind, current.ExecutionMode, current.ParallelGroupId, current.ExecutionCondition,
            current.Transformation, current.Configuration, current.RetryPolicy, current.TimeoutPolicy,
            current.OnErrorPolicy, current.CompensationDefinition, current.DispatchType, current.IsEnabled,
            current.HasExecutionCondition, current.HasTransformation), cancellationToken);
        return new JsonResult(new { success = taskUpdated });
    }

    /// <summary>
    /// Searches schema contracts available to trigger configuration.
    /// </summary>
    public async Task<IActionResult> OnGetSchemaContractsAsync(
        string contractKind = "",
        string term = "",
        int take = 25,
        CancellationToken cancellationToken = default)
    {
        var items = await _schemaContractCatalog.SearchAsync(
            new SchemaContractCatalogSearchRequest
            {
                ProviderKey = _defaultSchemaRegistryProviderKey,
                ContractKind = ParseEnum(contractKind, SchemaContractKind.Event),
                SearchText = term ?? string.Empty,
                Take = take
            },
            cancellationToken);

        return new JsonResult(items.Select(item => new
        {
            providerKey = item.ProviderKey,
            contractId = item.ContractId,
            contractKey = item.ContractKey,
            contractVersion = item.ContractVersion,
            contractKind = item.ContractKind.ToString(),
            contentHash = item.ContentHash,
            displayName = string.IsNullOrWhiteSpace(item.DisplayName)
                ? $"{item.ContractKey} v{item.ContractVersion}"
                : item.DisplayName
        }));
    }

    public async Task<IActionResult> OnPostDeleteStageAsync(string orchestrationId, string versionId, string stageId, CancellationToken cancellationToken = default)
    {
        await _stageService.Delete(new DeleteStageDefinitionCommand(stageId), cancellationToken);
        return RedirectToPage("/OrchestrationVersions/Details", new { area = "OrchestratorDesign", orchestrationId, versionId });
    }

    /// <summary>
    /// Sets enabled state of one stage from roadmap card toggle.
    /// </summary>
    public async Task<IActionResult> OnPostSetStageEnabledAsync([FromBody] SetStageEnabledRequest request, CancellationToken cancellationToken = default)
    {
        if (request is null || string.IsNullOrWhiteSpace(request.StageId))
        {
            return BadRequest();
        }

        var updated = request.IsEnabled
            ? await _stageService.Enable(new EnableStageDefinitionCommand(request.StageId), cancellationToken)
            : await _stageService.Disable(new DisableStageDefinitionCommand(request.StageId), cancellationToken);

        return new JsonResult(new { success = updated });
    }

    public async Task<IActionResult> OnPostUpsertTriggerAsync(string orchestrationId, string versionId, CancellationToken cancellationToken = default)
    {
        ModelState.Clear();

        TriggerBindingModel existingTrigger = null;
        if (!string.IsNullOrWhiteSpace(TriggerInput.TriggerId))
        {
            existingTrigger = await _triggerBindingService.GetById(new GetTriggerBindingByIdQuery(TriggerInput.TriggerId), cancellationToken);
            if (existingTrigger is null)
            {
                return RedirectToPage("/OrchestrationVersions/Details", new { area = "OrchestratorDesign", orchestrationId, versionId });
            }
        }

        ValidateInputModel(TriggerInput, nameof(TriggerInput));

        ValidateTriggerInput();
        if (!ModelState.IsValid)
        {
            OrchestrationId = orchestrationId;
            VersionId = versionId;
            await LoadDataAsync(cancellationToken);
            return Page();
        }

        var key = TriggerInput.Key.Trim();
        var triggerType = ResolveTriggerType(ParseEnum(TriggerInput.TriggerType, TriggerType.Event));
        var triggerChannel = BuildTriggerChannel(triggerType, TriggerInput, orchestrationId, _defaultSchemaRegistryProviderKey);
        var description = TriggerInput.Description ?? string.Empty;
        var compensation = BuildTriggerCompensationDefinition(
            TriggerInput,
            orchestrationId,
            _defaultSchemaRegistryProviderKey,
            existingTrigger?.CompensationDefinition);

        if (existingTrigger is not null)
        {
            await _triggerBindingService.Update(
                new UpdateTriggerBindingCommand(
                    existingTrigger.Id,
                    key,
                    triggerType,
                    triggerChannel,
                    existingTrigger.IsEnabled,
                    description,
                    compensation),
                cancellationToken);

            return RedirectToPage("/OrchestrationVersions/Details", new { area = "OrchestratorDesign", orchestrationId, versionId });
        }

        await _triggerBindingService.Create(
            new CreateTriggerBindingCommand(
                versionId,
                key,
                triggerType,
                triggerChannel,
                true,
                description,
                compensation),
            cancellationToken);

        return RedirectToPage("/OrchestrationVersions/Details", new { area = "OrchestratorDesign", orchestrationId, versionId });
    }

    public async Task<IActionResult> OnPostDeleteTriggerAsync(string orchestrationId, string versionId, string triggerId, CancellationToken cancellationToken = default)
    {
        if (!string.IsNullOrWhiteSpace(triggerId))
        {
            await _triggerBindingService.Delete(new DeleteTriggerBindingCommand(triggerId), cancellationToken);
        }

        return RedirectToPage("/OrchestrationVersions/Details", new { area = "OrchestratorDesign", orchestrationId, versionId });
    }

    /// <summary>
    /// Sets enabled state of one trigger from board card toggle.
    /// </summary>
    public async Task<IActionResult> OnPostSetTriggerEnabledAsync([FromBody] SetTriggerEnabledRequest request, CancellationToken cancellationToken = default)
    {
        if (request is null || string.IsNullOrWhiteSpace(request.TriggerId))
        {
            return BadRequest();
        }

        var updated = request.IsEnabled
            ? await _triggerBindingService.Enable(new EnableTriggerBindingCommand(request.TriggerId), cancellationToken)
            : await _triggerBindingService.Disable(new DisableTriggerBindingCommand(request.TriggerId), cancellationToken);

        return new JsonResult(new { success = updated });
    }

    public async Task<IActionResult> OnGetTriggerForEditAsync(string triggerId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(triggerId))
        {
            return BadRequest();
        }

        var trigger = await _triggerBindingService.GetById(new GetTriggerBindingByIdQuery(triggerId), cancellationToken);
        if (trigger is null)
        {
            return NotFound();
        }

        return new JsonResult(BuildTriggerEditPayload(trigger));
    }

    /// <summary>Creates or updates a forward trigger from the unified visual editor.</summary>
    public async Task<IActionResult> OnPostSaveTriggerAsync(
        string orchestrationId,
        string versionId,
        [FromBody] UpsertTriggerInput request,
        CancellationToken cancellationToken = default)
    {
        if (request is null) return BadRequest();
        TriggerInput = request;
        ModelState.Clear();
        ValidateInputModel(TriggerInput, nameof(TriggerInput));
        ValidateTriggerInput();
        if (!ModelState.IsValid)
        {
            var message = ModelState.Values.SelectMany(state => state.Errors)
                .Select(error => error.ErrorMessage)
                .FirstOrDefault(error => !string.IsNullOrWhiteSpace(error))
                ?? "Review the trigger configuration.";
            return BadRequest(message);
        }

        TriggerBindingModel existing = null;
        if (!string.IsNullOrWhiteSpace(request.TriggerId))
        {
            existing = await _triggerBindingService.GetById(
                new GetTriggerBindingByIdQuery(request.TriggerId), cancellationToken);
            if (existing is null) return NotFound();
        }
        var key = request.Key.Trim();
        var triggerType = ResolveTriggerType(ParseEnum(request.TriggerType, TriggerType.Event));
        var channel = BuildTriggerChannel(triggerType, request, orchestrationId, _defaultSchemaRegistryProviderKey);
        var compensation = BuildTriggerCompensationDefinition(
            request, orchestrationId, _defaultSchemaRegistryProviderKey, existing?.CompensationDefinition);
        string id;
        if (existing is null)
        {
            id = await _triggerBindingService.Create(new CreateTriggerBindingCommand(
                versionId, key, triggerType, channel, request.IsEnabled,
                request.Description ?? string.Empty, compensation), cancellationToken);
        }
        else
        {
            id = existing.Id;
            await _triggerBindingService.Update(new UpdateTriggerBindingCommand(
                existing.Id, key, triggerType, channel, request.IsEnabled,
                request.Description ?? string.Empty, compensation), cancellationToken);
        }
        return new JsonResult(new { success = true, id });
    }

    /// <summary>
    /// Reorders stages using drag and drop sequence.
    /// </summary>
    public async Task<IActionResult> OnPostReorderStagesAsync([FromBody] ReorderStagesRequest request, CancellationToken cancellationToken = default)
    {
        if (request is null || string.IsNullOrWhiteSpace(request.VersionId) || request.StageIds is null || request.StageIds.Count == 0)
        {
            return BadRequest();
        }

        var stages = (await _stageService.GetAll(new GetStageDefinitionsQuery(request.VersionId), cancellationToken))
            .ToDictionary(x => x.Id, StringComparer.Ordinal);

        var ordered = request.StageIds.Where(stages.ContainsKey).ToArray();
        for (var index = 0; index < ordered.Length; index++)
        {
            await _stageService.Reorder(
                new ReorderStageDefinitionCommand(ordered[index], index),
                cancellationToken);
        }

        if (_compensationPlanRepository is not null)
        {
            var compensation = await _compensationPlanRepository.GetByVersionId(ParseId(request.VersionId), cancellationToken);
            if (compensation is not null)
            {
                await SynchronizeInverseBackboneAsync(compensation, request.VersionId, cancellationToken);
                await _compensationPlanRepository.Upsert(compensation, cancellationToken);
            }
        }

        return new JsonResult(new { success = true });
    }

    public async Task<IActionResult> OnPostCreateCompensationStageAsync(
        string orchestrationId,
        string versionId,
        string key,
        string name,
        string description,
        CancellationToken cancellationToken = default)
    {
        var plan = await GetEditableCompensationPlanAsync(orchestrationId, versionId, cancellationToken);
        var normalizedKey = (key ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(normalizedKey) ||
            plan.StageDefinitions.Any(stage => string.Equals(stage.Key, normalizedKey, StringComparison.OrdinalIgnoreCase)))
        {
            return BadRequest("Capture a unique compensation stage key.");
        }

        plan.StageDefinitions.Add(new CompensationStageDefinition
        {
            Id = Id.New(),
            CompensationPlanId = plan.Id,
            Key = normalizedKey,
            Name = string.IsNullOrWhiteSpace(name) ? normalizedKey : name.Trim(),
            Description = (description ?? string.Empty).Trim(),
            Order = plan.StageDefinitions.Count,
            IsEnabled = true
        });
        await _compensationPlanRepository.Upsert(plan, cancellationToken);
        return CompensationRedirect(orchestrationId, versionId);
    }

    /// <summary>
    /// Activates one projected inverse-backbone anchor. Projection itself is read-only and is
    /// never persisted; only this explicit action creates compensation configuration.
    /// </summary>
    public async Task<IActionResult> OnPostActivateCompensationAnchorAsync(
        [FromBody] ActivateCompensationAnchorRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request is null || string.IsNullOrWhiteSpace(request.OrchestrationId) ||
            string.IsNullOrWhiteSpace(request.VersionId) || string.IsNullOrWhiteSpace(request.ForwardNodeId))
        {
            return BadRequest(new { message = "Select a forward trigger, stage, or task." });
        }

        var plan = await GetEditableCompensationPlanAsync(
            request.OrchestrationId, request.VersionId, cancellationToken);
        var forwardNodeId = request.ForwardNodeId.Trim();

        if (forwardNodeId.StartsWith("stage-", StringComparison.OrdinalIgnoreCase))
        {
            var forwardStageId = ParseId(forwardNodeId["stage-".Length..]);
            var forwardStage = (await _stageService.GetAll(
                    new GetStageDefinitionsQuery(request.VersionId), cancellationToken))
                .SingleOrDefault(stage => ParseId(stage.Id) == forwardStageId);
            if (forwardStage is null) return NotFound(new { message = "The forward stage was not found." });
            var stage = EnsureMappedCompensationStage(plan, forwardStage);
            await SynchronizeInverseBackboneAsync(plan, request.VersionId, cancellationToken);
            await _compensationPlanRepository.Upsert(plan, cancellationToken);
            return new JsonResult(new
            {
                success = true,
                elementType = "stage",
                elementId = stage.Id.ToString(),
                nodeId = $"stage-{stage.Id}",
                view = "compensation"
            });
        }

        ForwardElementType sourceType;
        string sourceIdText;
        CompensationStageDefinition owner;
        Id? forwardParallelGroupId = null;
        string forwardParallelGroupName = string.Empty;
        string sourceKey;
        string sourceName;
        if (forwardNodeId.StartsWith("task-", StringComparison.OrdinalIgnoreCase))
        {
            sourceType = ForwardElementType.Task;
            sourceIdText = forwardNodeId["task-".Length..];
            var stages = (await _stageService.GetAll(
                    new GetStageDefinitionsQuery(request.VersionId), cancellationToken))
                .OrderBy(stage => stage.Order)
                .ToArray();
            StageDefinitionModel forwardStage = null;
            TaskDefinitionModel forwardTask = null;
            foreach (var candidate in stages)
            {
                forwardTask = (await _taskService.GetAll(
                        new GetTaskDefinitionsQuery(candidate.Id), cancellationToken))
                    .SingleOrDefault(task => string.Equals(task.Id, sourceIdText, StringComparison.Ordinal));
                if (forwardTask is null) continue;
                forwardStage = candidate;
                break;
            }
            if (forwardTask is null || forwardStage is null)
                return NotFound(new { message = "The forward task was not found." });
            owner = EnsureMappedCompensationStage(plan, forwardStage);
            forwardParallelGroupId = ParseOptionalId(forwardTask.ParallelGroupId);
            if (forwardParallelGroupId.HasValue && _parallelGroupService is not null)
            {
                var groups = await _parallelGroupService.GetAll(
                    new GetParallelGroupDefinitionsQuery(forwardStage.Id), cancellationToken);
                forwardParallelGroupName = groups.SingleOrDefault(group =>
                    ParseId(group.Id) == forwardParallelGroupId.Value)?.Name ?? string.Empty;
            }
            sourceKey = forwardTask.Key;
            sourceName = forwardTask.Name;
        }
        else if (forwardNodeId.StartsWith("trigger-", StringComparison.OrdinalIgnoreCase))
        {
            sourceType = ForwardElementType.Trigger;
            sourceIdText = forwardNodeId["trigger-".Length..];
            var trigger = await _triggerBindingService.GetById(
                new GetTriggerBindingByIdQuery(sourceIdText), cancellationToken);
            if (trigger is null || !string.Equals(trigger.OrchestrationVersionId, request.VersionId, StringComparison.Ordinal))
                return NotFound(new { message = "The forward trigger was not found." });
            owner = EnsureTriggerCompensationStage(plan);
            sourceKey = trigger.Key;
            sourceName = trigger.Key;
        }
        else
        {
            return BadRequest(new { message = "Only trigger, stage, and task anchors can be activated." });
        }

        var sourceId = ParseId(sourceIdText);
        var existingRelation = plan.Relations.FirstOrDefault(relation =>
            relation.ForwardElementType == sourceType && relation.ForwardElementId == sourceId);
        var task = existingRelation is null
            ? null
            : plan.StageDefinitions.SelectMany(stage => stage.TaskDefinitions)
                .SingleOrDefault(candidate => candidate.Id == existingRelation.CompensationTaskId);
        CompensationParallelGroupDefinition mappedGroup = null;
        if (forwardParallelGroupId.HasValue)
        {
            mappedGroup = owner.ParallelGroups.SingleOrDefault(group =>
                group.ForwardParallelGroupId == forwardParallelGroupId.Value);
            if (mappedGroup is null)
            {
                mappedGroup = new CompensationParallelGroupDefinition
                {
                    Id = Id.New(),
                    CompensationStageDefinitionId = owner.Id,
                    Order = owner.ParallelGroups.Count,
                    ForwardParallelGroupId = forwardParallelGroupId,
                    Name = string.IsNullOrWhiteSpace(forwardParallelGroupName)
                        ? "Parallel compensation"
                        : forwardParallelGroupName,
                    JoinPolicy = ParallelJoinPolicy.WaitAll
                };
                owner.ParallelGroups.Add(mappedGroup);
            }
        }
        if (task is null)
        {
            task = CreateAnchoredCompensationTask(owner, sourceKey, sourceName, mappedGroup?.Id);
            plan.Relations.Add(new CompensationRelation
            {
                Id = Id.New(),
                CompensationPlanId = plan.Id,
                CompensationTaskId = task.Id,
                ForwardElementType = sourceType,
                ForwardElementId = sourceId,
                ActivationPolicy = CompensationActivationPolicy.AnyCompleted
            });
        }
        else if (mappedGroup is not null)
        {
            task.ParallelGroupId = mappedGroup.Id;
            task.ExecutionMode = TaskExecutionMode.Parallel;
        }

        await SynchronizeInverseBackboneAsync(plan, request.VersionId, cancellationToken);
        await _compensationPlanRepository.Upsert(plan, cancellationToken);
        return new JsonResult(new
        {
            success = true,
            elementType = "task",
            elementId = task.Id.ToString(),
            nodeId = $"task-{task.Id}",
            view = "compensation"
        });
    }

    public async Task<IActionResult> OnPostUpdateCompensationStageAsync(
        string orchestrationId,
        string versionId,
        string stageId,
        string key,
        string name,
        string description,
        int order,
        bool isEnabled,
        bool hasExecutionCondition,
        string conditionExpression,
        CancellationToken cancellationToken = default)
    {
        var plan = await GetEditableCompensationPlanAsync(orchestrationId, versionId, cancellationToken);
        var id = ParseId(stageId);
        var stage = plan.StageDefinitions.SingleOrDefault(candidate => candidate.Id == id)
            ?? throw new KeyNotFoundException("The compensation stage was not found.");
        var normalizedKey = (key ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(normalizedKey) || plan.StageDefinitions.Any(candidate =>
                candidate.Id != id && string.Equals(candidate.Key, normalizedKey, StringComparison.OrdinalIgnoreCase)))
        {
            return BadRequest("Capture a unique compensation stage key.");
        }

        stage.Key = normalizedKey;
        stage.Name = string.IsNullOrWhiteSpace(name) ? normalizedKey : name.Trim();
        stage.Description = (description ?? string.Empty).Trim();
        stage.Order = Math.Max(0, order);
        stage.IsEnabled = isEnabled;
        stage.HasExecutionCondition = hasExecutionCondition;
        stage.ExecutionCondition = hasExecutionCondition ? BuildExecutionCondition(conditionExpression) : null;
        NormalizeCompensationStageOrder(plan);
        await _compensationPlanRepository.Upsert(plan, cancellationToken);
        return CompensationRedirect(orchestrationId, versionId);
    }

    public async Task<IActionResult> OnPostDeleteCompensationStageAsync(
        string orchestrationId,
        string versionId,
        string stageId,
        CancellationToken cancellationToken = default)
    {
        var plan = await GetEditableCompensationPlanAsync(orchestrationId, versionId, cancellationToken);
        var id = ParseId(stageId);
        var stage = plan.StageDefinitions.SingleOrDefault(candidate => candidate.Id == id)
            ?? throw new KeyNotFoundException("The compensation stage was not found.");
        var taskIds = stage.TaskDefinitions.Select(task => task.Id).ToHashSet();
        plan.Relations.RemoveAll(relation => taskIds.Contains(relation.CompensationTaskId));
        foreach (var candidate in plan.StageDefinitions)
        {
            candidate.BranchRules.RemoveAll(rule =>
                rule.NavigateToType == ElementType.Stage && rule.NavigateToId == stage.Id);
        }
        plan.StageDefinitions.Remove(stage);
        NormalizeCompensationStageOrder(plan);
        await PersistOrDeleteCompensationPlanAsync(plan, cancellationToken);
        return CompensationRedirect(orchestrationId, versionId);
    }

    public async Task<IActionResult> OnPostCreateCompensationTaskAsync(
        string orchestrationId,
        string versionId,
        string stageId,
        string key,
        string name,
        string topic,
        string messagingVersion,
        string executionMode,
        string parallelGroupId,
        string onErrorPolicy,
        bool isEnabled,
        bool hasExecutionCondition,
        string conditionExpression,
        CancellationToken cancellationToken = default)
    {
        var plan = await GetEditableCompensationPlanAsync(orchestrationId, versionId, cancellationToken);
        var stage = plan.StageDefinitions.SingleOrDefault(candidate => candidate.Id == ParseId(stageId))
            ?? throw new KeyNotFoundException("The compensation stage was not found.");
        var normalizedKey = (key ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(normalizedKey) || string.IsNullOrWhiteSpace(topic) ||
            stage.TaskDefinitions.Any(task => string.Equals(task.Key, normalizedKey, StringComparison.OrdinalIgnoreCase)))
        {
            return BadRequest("Capture a unique task key and a messaging destination.");
        }

        var selectedGroupId = ParseOptionalId(parallelGroupId);
        if (selectedGroupId.HasValue && stage.ParallelGroups.All(group => group.Id != selectedGroupId.Value))
        {
            return BadRequest("Select a parallel group that belongs to this compensation stage.");
        }

        stage.TaskDefinitions.Add(new CompensationTaskDefinition
        {
            Id = Id.New(),
            CompensationStageDefinitionId = stage.Id,
            Key = normalizedKey,
            Name = string.IsNullOrWhiteSpace(name) ? normalizedKey : name.Trim(),
            Order = stage.TaskDefinitions.Count,
            Kind = TaskKind.Messaging,
            ExecutionMode = selectedGroupId.HasValue ? TaskExecutionMode.Parallel : TaskExecutionMode.Sequential,
            ParallelGroupId = selectedGroupId,
            HasExecutionCondition = hasExecutionCondition,
            ExecutionCondition = hasExecutionCondition ? BuildExecutionCondition(conditionExpression) : null,
            Configuration = new MessagingTaskConfiguration
            {
                Topic = topic.Trim(),
                Version = ParseSemanticVersion(messagingVersion, new SemanticVersion(1, 0, 0))
            },
            OnErrorPolicy = Enum.TryParse<OnErrorPolicy>(onErrorPolicy, true, out var errorPolicy)
                ? errorPolicy
                : OnErrorPolicy.Stop,
            DispatchType = TaskDispatchType.FireAndForget,
            IsEnabled = isEnabled
        });
        await _compensationPlanRepository.Upsert(plan, cancellationToken);
        return CompensationRedirect(orchestrationId, versionId);
    }

    public async Task<IActionResult> OnPostUpdateCompensationTaskAsync(
        string orchestrationId,
        string versionId,
        string taskId,
        string key,
        string name,
        string topic,
        string messagingVersion,
        int order,
        string executionMode,
        string parallelGroupId,
        string onErrorPolicy,
        bool isEnabled,
        bool hasExecutionCondition,
        string conditionExpression,
        CancellationToken cancellationToken = default)
    {
        var plan = await GetEditableCompensationPlanAsync(orchestrationId, versionId, cancellationToken);
        var id = ParseId(taskId);
        var stage = plan.StageDefinitions.SingleOrDefault(candidate => candidate.TaskDefinitions.Any(task => task.Id == id))
            ?? throw new KeyNotFoundException("The compensation task was not found.");
        var task = stage.TaskDefinitions.Single(candidate => candidate.Id == id);
        var normalizedKey = (key ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(normalizedKey) || string.IsNullOrWhiteSpace(topic) || stage.TaskDefinitions.Any(candidate =>
                candidate.Id != id && string.Equals(candidate.Key, normalizedKey, StringComparison.OrdinalIgnoreCase)))
        {
            return BadRequest("Capture a unique task key and a messaging destination.");
        }

        task.Key = normalizedKey;
        task.Name = string.IsNullOrWhiteSpace(name) ? normalizedKey : name.Trim();
        task.Order = Math.Max(0, order);
        var selectedGroupId = ParseOptionalId(parallelGroupId);
        if (selectedGroupId.HasValue && stage.ParallelGroups.All(group => group.Id != selectedGroupId.Value))
        {
            return BadRequest("Select a parallel group that belongs to this compensation stage.");
        }
        task.ExecutionMode = selectedGroupId.HasValue ? TaskExecutionMode.Parallel : TaskExecutionMode.Sequential;
        task.ParallelGroupId = selectedGroupId;
        task.HasExecutionCondition = hasExecutionCondition;
        task.ExecutionCondition = hasExecutionCondition ? BuildExecutionCondition(conditionExpression) : null;
        task.OnErrorPolicy = Enum.TryParse<OnErrorPolicy>(onErrorPolicy, true, out var errorPolicy)
            ? errorPolicy
            : OnErrorPolicy.Stop;
        task.IsEnabled = isEnabled;
        task.Configuration = new MessagingTaskConfiguration
        {
            Topic = topic.Trim(),
            Version = ParseSemanticVersion(messagingVersion, new SemanticVersion(1, 0, 0))
        };
        NormalizeCompensationTaskOrder(stage);
        await _compensationPlanRepository.Upsert(plan, cancellationToken);
        return CompensationRedirect(orchestrationId, versionId);
    }

    public async Task<IActionResult> OnPostDeleteCompensationTaskAsync(
        string orchestrationId,
        string versionId,
        string taskId,
        CancellationToken cancellationToken = default)
    {
        var plan = await GetEditableCompensationPlanAsync(orchestrationId, versionId, cancellationToken);
        var id = ParseId(taskId);
        var stage = plan.StageDefinitions.SingleOrDefault(candidate => candidate.TaskDefinitions.Any(task => task.Id == id))
            ?? throw new KeyNotFoundException("The compensation task was not found.");
        stage.TaskDefinitions.RemoveAll(task => task.Id == id);
        stage.BranchRules.RemoveAll(rule => rule.FromType == ElementType.Task && rule.FromId == id);
        plan.Relations.RemoveAll(relation => relation.CompensationTaskId == id);
        NormalizeCompensationTaskOrder(stage);
        await _compensationPlanRepository.Upsert(plan, cancellationToken);
        return CompensationRedirect(orchestrationId, versionId);
    }

    public async Task<IActionResult> OnPostCreateCompensationParallelGroupAsync(
        string orchestrationId,
        string versionId,
        string stageId,
        string name,
        int? maxParallelAgents,
        CancellationToken cancellationToken = default)
    {
        var plan = await GetEditableCompensationPlanAsync(orchestrationId, versionId, cancellationToken);
        var stage = plan.StageDefinitions.SingleOrDefault(candidate => candidate.Id == ParseId(stageId))
            ?? throw new KeyNotFoundException("The compensation stage was not found.");
        if (maxParallelAgents is <= 0)
        {
            return BadRequest("The parallelism ceiling must be greater than zero when specified.");
        }

        stage.ParallelGroups.Add(new CompensationParallelGroupDefinition
        {
            Id = Id.New(),
            CompensationStageDefinitionId = stage.Id,
            Name = string.IsNullOrWhiteSpace(name) ? $"Parallel group {stage.ParallelGroups.Count + 1}" : name.Trim(),
            JoinPolicy = ParallelJoinPolicy.WaitAll,
            MaxParallelAgents = maxParallelAgents
        });
        await _compensationPlanRepository.Upsert(plan, cancellationToken);
        return CompensationRedirect(orchestrationId, versionId);
    }

    public async Task<IActionResult> OnPostDeleteCompensationParallelGroupAsync(
        string orchestrationId,
        string versionId,
        string groupId,
        CancellationToken cancellationToken = default)
    {
        var plan = await GetEditableCompensationPlanAsync(orchestrationId, versionId, cancellationToken);
        var id = ParseId(groupId);
        var stage = plan.StageDefinitions.SingleOrDefault(candidate => candidate.ParallelGroups.Any(group => group.Id == id))
            ?? throw new KeyNotFoundException("The compensation parallel group was not found.");
        foreach (var task in stage.TaskDefinitions.Where(task => task.ParallelGroupId == id))
        {
            task.ParallelGroupId = null;
            task.ExecutionMode = TaskExecutionMode.Sequential;
        }
        stage.ParallelGroups.RemoveAll(group => group.Id == id);
        await _compensationPlanRepository.Upsert(plan, cancellationToken);
        return CompensationRedirect(orchestrationId, versionId);
    }

    public async Task<IActionResult> OnPostCreateCompensationBranchAsync(
        string orchestrationId,
        string versionId,
        string stageId,
        string fromType,
        string fromId,
        string navigateToStageId,
        string conditionExpression,
        CancellationToken cancellationToken = default)
    {
        var plan = await GetEditableCompensationPlanAsync(orchestrationId, versionId, cancellationToken);
        var stage = plan.StageDefinitions.SingleOrDefault(candidate => candidate.Id == ParseId(stageId))
            ?? throw new KeyNotFoundException("The compensation stage was not found.");
        var sourceType = Enum.TryParse<ElementType>(fromType, true, out var parsedType) ? parsedType : ElementType.Stage;
        if (sourceType is not (ElementType.Stage or ElementType.Task))
        {
            return BadRequest("A compensation branch must start at a stage or task.");
        }
        var sourceId = ParseId(fromId);
        if (sourceType == ElementType.Stage && sourceId != stage.Id ||
            sourceType == ElementType.Task && stage.TaskDefinitions.All(task => task.Id != sourceId))
        {
            return BadRequest("The branch source does not belong to this compensation stage.");
        }
        var targetId = ParseId(navigateToStageId);
        var target = plan.StageDefinitions.SingleOrDefault(candidate => candidate.Id == targetId);
        if (target is null || target.Order <= stage.Order)
        {
            return BadRequest("A compensation branch must target a later stage.");
        }

        stage.BranchRules.Add(new CompensationBranchRuleDefinition
        {
            Id = Id.New(),
            CompensationStageDefinitionId = stage.Id,
            FromType = sourceType,
            FromId = sourceId,
            Condition = BuildExecutionCondition(conditionExpression),
            NavigateToType = ElementType.Stage,
            NavigateToId = target.Id
        });
        await _compensationPlanRepository.Upsert(plan, cancellationToken);
        return CompensationRedirect(orchestrationId, versionId);
    }

    public async Task<IActionResult> OnPostDeleteCompensationBranchAsync(
        string orchestrationId,
        string versionId,
        string branchId,
        CancellationToken cancellationToken = default)
    {
        var plan = await GetEditableCompensationPlanAsync(orchestrationId, versionId, cancellationToken);
        var id = ParseId(branchId);
        if (plan.StageDefinitions.Sum(stage => stage.BranchRules.RemoveAll(rule => rule.Id == id)) == 0)
        {
            return NotFound();
        }
        await _compensationPlanRepository.Upsert(plan, cancellationToken);
        return CompensationRedirect(orchestrationId, versionId);
    }

    public async Task<IActionResult> OnPostAddCompensationRelationAsync(
        string orchestrationId,
        string versionId,
        string compensationTaskId,
        string forwardElementType,
        string forwardElementId,
        string activationPolicy,
        CancellationToken cancellationToken = default)
    {
        var plan = await GetEditableCompensationPlanAsync(orchestrationId, versionId, cancellationToken);
        var taskId = ParseId(compensationTaskId);
        if (!plan.StageDefinitions.SelectMany(stage => stage.TaskDefinitions).Any(task => task.Id == taskId))
        {
            return NotFound();
        }

        var sourceType = Enum.TryParse<ForwardElementType>(forwardElementType, true, out var parsedSourceType)
            ? parsedSourceType
            : throw new InvalidOperationException("Select a valid forward element type.");
        var sourceId = ParseId(forwardElementId);
        if (!plan.Relations.Any(relation => relation.CompensationTaskId == taskId &&
                                           relation.ForwardElementType == sourceType &&
                                           relation.ForwardElementId == sourceId))
        {
            plan.Relations.Add(new CompensationRelation
            {
                Id = Id.New(),
                CompensationPlanId = plan.Id,
                CompensationTaskId = taskId,
                ForwardElementType = sourceType,
                ForwardElementId = sourceId,
                ActivationPolicy = Enum.TryParse<CompensationActivationPolicy>(activationPolicy, true, out var policy)
                    ? policy
                    : CompensationActivationPolicy.AnyCompleted
            });
            HarmonizeActivationPolicy(plan, taskId);
            await _compensationPlanRepository.Upsert(plan, cancellationToken);
        }
        return CompensationRedirect(orchestrationId, versionId);
    }

    public async Task<IActionResult> OnPostDeleteCompensationRelationAsync(
        string orchestrationId,
        string versionId,
        string relationId,
        CancellationToken cancellationToken = default)
    {
        var plan = await GetEditableCompensationPlanAsync(orchestrationId, versionId, cancellationToken);
        plan.Relations.RemoveAll(relation => relation.Id == ParseId(relationId));
        await _compensationPlanRepository.Upsert(plan, cancellationToken);
        return CompensationRedirect(orchestrationId, versionId);
    }

    public async Task<IActionResult> OnPostDeleteCompensationPlanAsync(
        string orchestrationId,
        string versionId,
        CancellationToken cancellationToken = default)
    {
        await GetEditableCompensationPlanAsync(orchestrationId, versionId, cancellationToken);
        await _compensationPlanRepository.DeleteByVersionId(ParseId(versionId), cancellationToken);
        return CompensationRedirect(orchestrationId, versionId);
    }

    /// <summary>Reorders compensation stages from the shared visual designer.</summary>
    public async Task<IActionResult> OnPostReorderCompensationStagesAsync(
        [FromBody] ReorderCompensationStagesRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request is null || request.StageIds.Count == 0 && request.Items.Count == 0) return BadRequest();
        var plan = await GetEditableCompensationPlanAsync(
            request.OrchestrationId,
            request.VersionId,
            cancellationToken);
        var stages = plan.StageDefinitions.ToDictionary(stage => stage.Id.ToString(), StringComparer.Ordinal);
        var requestedIds = request.Items.Count > 0
            ? request.Items.Select(item => item.StageId).ToList()
            : request.StageIds;
        var ordered = requestedIds
            .Where(stages.ContainsKey)
            .Distinct(StringComparer.Ordinal)
            .Select(id => stages[id])
            .Concat(plan.StageDefinitions.Where(stage => !requestedIds.Contains(stage.Id.ToString(), StringComparer.Ordinal)))
            .ToList();
        if (!await PreservesInverseStageOrderAsync(ordered, request.VersionId, cancellationToken))
            return BadRequest(new { message = "Forward-linked compensation stages must remain in reverse forward order." });
        plan.StageDefinitions = ordered;
        foreach (var item in request.Items)
        {
            if (!stages.TryGetValue(item.StageId, out var stage) || stage.ForwardStageId.HasValue) continue;
            stage.InsertBeforeForwardStageId = ParseOptionalId(item.InsertBeforeForwardStageId);
        }
        NormalizeCompensationStageOrder(plan);
        await _compensationPlanRepository.Upsert(plan, cancellationToken);
        return new JsonResult(new { success = true });
    }

    /// <summary>Moves a compensation task within or between stages.</summary>
    public async Task<IActionResult> OnPostMoveCompensationTaskAsync(
        [FromBody] MoveCompensationTaskRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request is null || string.IsNullOrWhiteSpace(request.TaskId) ||
            string.IsNullOrWhiteSpace(request.TargetStageId)) return BadRequest();
        var plan = await GetEditableCompensationPlanAsync(
            request.OrchestrationId,
            request.VersionId,
            cancellationToken);
        var taskId = ParseId(request.TaskId);
        var source = plan.StageDefinitions.SingleOrDefault(stage => stage.TaskDefinitions.Any(task => task.Id == taskId));
        var target = plan.StageDefinitions.SingleOrDefault(stage => stage.Id == ParseId(request.TargetStageId));
        if (source is null || target is null) return NotFound();
        var task = source.TaskDefinitions.Single(item => item.Id == taskId);
        var anchored = plan.Relations.Any(relation => relation.CompensationTaskId == taskId);
        if (anchored && source.Id != target.Id)
            return BadRequest(new { message = "A forward-linked compensation task cannot move outside its inverse-backbone stage." });
        var requestedGroup = ParseOptionalId(request.ParallelGroupId);
        var parallelGroupId = requestedGroup.HasValue && target.ParallelGroups.Any(group => group.Id == requestedGroup.Value)
            ? requestedGroup
            : null;
        var targetId = ParseOptionalId(request.TargetTaskId);
        var proposedTarget = target.TaskDefinitions.Where(item => item.Id != taskId).ToList();
        var targetIndex = targetId.HasValue
            ? proposedTarget.FindIndex(item => item.Id == targetId.Value)
            : -1;
        if (targetIndex < 0) proposedTarget.Add(task);
        else proposedTarget.Insert(request.Before ? targetIndex : targetIndex + 1, task);
        if (!await PreservesInverseTaskOrderAsync(plan, target, request.VersionId, cancellationToken, proposedTarget))
            return BadRequest(new { message = "Forward-linked compensation tasks must remain in reverse forward order." });

        task.ParallelGroupId = parallelGroupId;
        task.ExecutionMode = parallelGroupId.HasValue ? TaskExecutionMode.Parallel : TaskExecutionMode.Sequential;
        task.InsertBeforeForwardTaskId = anchored ? null : ParseOptionalId(request.InsertBeforeForwardTaskId);
        if (source.Id != target.Id)
        {
            source.TaskDefinitions.Remove(task);
            NormalizeCompensationTaskOrder(source);
        }
        target.TaskDefinitions = proposedTarget;
        NormalizeCompensationTaskOrder(target);
        await _compensationPlanRepository.Upsert(plan, cancellationToken);
        return new JsonResult(new { success = true });
    }

    /// <summary>Persists the complete ordered task flow of one compensation stage.</summary>
    public async Task<IActionResult> OnPostReorderCompensationTasksAsync(
        [FromBody] ReorderCompensationTasksRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request is null || string.IsNullOrWhiteSpace(request.StageId)) return BadRequest();
        var plan = await GetEditableCompensationPlanAsync(
            request.OrchestrationId, request.VersionId, cancellationToken);
        var stage = plan.StageDefinitions.SingleOrDefault(candidate => candidate.Id == ParseId(request.StageId));
        if (stage is null) return NotFound();
        var tasks = stage.TaskDefinitions.ToDictionary(task => task.Id);
        if (request.Items.Count != tasks.Count || request.Items.Any(item => !tasks.ContainsKey(ParseId(item.TaskId))))
            return BadRequest("The compensation task order is incomplete.");
        var groups = stage.ParallelGroups.Select(group => group.Id).ToHashSet();
        var requestedTasks = request.Items.Select(item => tasks[ParseId(item.TaskId)]).ToArray();
        if (!await PreservesInverseTaskOrderAsync(plan, stage, request.VersionId, cancellationToken, requestedTasks))
            return BadRequest(new { message = "Forward-linked compensation tasks must remain in reverse forward order." });
        stage.TaskDefinitions = request.Items.Select((item, index) =>
        {
            var task = tasks[ParseId(item.TaskId)];
            var groupId = ParseOptionalId(item.ParallelGroupId);
            task.Order = index;
            task.ParallelGroupId = groupId.HasValue && groups.Contains(groupId.Value) ? groupId : null;
            task.ExecutionMode = task.ParallelGroupId.HasValue ? TaskExecutionMode.Parallel : TaskExecutionMode.Sequential;
            task.InsertBeforeForwardTaskId = plan.Relations.Any(relation => relation.CompensationTaskId == task.Id)
                ? null
                : ParseOptionalId(item.InsertBeforeForwardTaskId);
            return task;
        }).ToList();
        var groupOrder = 0;
        foreach (var groupItems in request.Items.Where(item => !string.IsNullOrWhiteSpace(item.ParallelGroupId))
                     .GroupBy(item => item.ParallelGroupId, StringComparer.Ordinal))
        {
            var group = stage.ParallelGroups.SingleOrDefault(candidate => candidate.Id == ParseId(groupItems.Key));
            if (group is null) continue;
            group.Order = groupOrder++;
            if (!group.ForwardParallelGroupId.HasValue)
                group.InsertBeforeForwardTaskId = ParseOptionalId(groupItems.First().InsertBeforeForwardTaskId);
        }
        foreach (var placement in request.Groups.OrderBy(item => item.Order))
        {
            var group = stage.ParallelGroups.SingleOrDefault(candidate =>
                string.Equals(candidate.Id.ToString(), placement.GroupId, StringComparison.Ordinal));
            if (group is null || group.ForwardParallelGroupId.HasValue) continue;
            group.Order = placement.Order;
            group.InsertBeforeForwardTaskId = ParseOptionalId(placement.InsertBeforeForwardTaskId);
        }
        await _compensationPlanRepository.Upsert(plan, cancellationToken);
        return new JsonResult(new { success = true });
    }

    /// <summary>Returns one compensation element for the progressive visual editor.</summary>
    public async Task<IActionResult> OnGetCompensationElementAsync(
        string orchestrationId,
        string versionId,
        string elementType,
        string elementId,
        string stageId,
        CancellationToken cancellationToken = default)
    {
        var plan = await GetEditableCompensationPlanAsync(orchestrationId, versionId, cancellationToken);
        var stages = plan.StageDefinitions.OrderBy(stage => stage.Order).ToArray();
        var forwardStages = (await _stageService.GetAll(
                new GetStageDefinitionsQuery(versionId),
                cancellationToken))
            .OrderBy(stage => stage.Order)
            .ToArray();
        var forwardTasks = new List<object>();
        foreach (var forwardStage in forwardStages)
        {
            var tasks = await _taskService.GetAll(
                new GetTaskDefinitionsQuery(forwardStage.Id),
                cancellationToken);
            forwardTasks.AddRange(tasks.OrderBy(task => task.Order).Select(task => new
            {
                id = task.Id,
                label = $"{forwardStage.Name} / {task.Name}",
                type = ForwardElementType.Task.ToString()
            }));
        }
        var triggers = await _triggerBindingService.GetAll(
            new GetTriggerBindingsQuery(versionId),
            cancellationToken);
        var forwardElements = triggers.Select(trigger => new
            {
                id = trigger.Id,
                label = $"Trigger / {trigger.Key}",
                type = ForwardElementType.Trigger.ToString()
            })
            .Cast<object>()
            .Concat(forwardTasks)
            .ToArray();

        if (string.Equals(elementType, "stage", StringComparison.OrdinalIgnoreCase))
        {
            var stage = string.IsNullOrWhiteSpace(elementId)
                ? null
                : stages.SingleOrDefault(candidate => candidate.Id == ParseId(elementId));
            return new JsonResult(new
            {
                kind = "stage",
                id = stage?.Id.ToString() ?? string.Empty,
                key = stage?.Key ?? string.Empty,
                name = stage?.Name ?? string.Empty,
                description = stage?.Description ?? string.Empty,
                order = stage?.Order ?? stages.Length,
                insertBeforeForwardStageId = stage?.InsertBeforeForwardStageId?.ToString() ?? string.Empty,
                isEnabled = stage?.IsEnabled ?? true,
                hasExecutionCondition = stage?.HasExecutionCondition ?? false,
                conditionExpression = ConditionExpression(stage?.ExecutionCondition),
                parallelGroups = stage?.ParallelGroups.Select(group => new
                {
                    id = group.Id.ToString(),
                    name = group.Name,
                    maxParallelAgents = group.MaxParallelAgents,
                    taskCount = stage.TaskDefinitions.Count(task => task.ParallelGroupId == group.Id)
                }).ToArray() ?? [],
                branches = stage?.BranchRules.Select(branch => new
                {
                    id = branch.Id.ToString(),
                    fromType = branch.FromType.ToString(),
                    fromId = branch.FromId.ToString(),
                    targetStageId = branch.NavigateToId.ToString(),
                    conditionExpression = ConditionExpression(branch.Condition)
                }).ToArray() ?? [],
                sourceOptions = stage is null
                    ? []
                    : new[] { new { value = $"Stage:{stage.Id}", label = $"Stage / {stage.Name}" } }
                        .Concat(stage.TaskDefinitions.OrderBy(task => task.Order).Select(task => new
                        {
                            value = $"Task:{task.Id}",
                            label = $"Task / {task.Name}"
                        })).ToArray(),
                stageOptions = stages.Select(candidate => new
                {
                    id = candidate.Id.ToString(),
                    label = candidate.Name,
                    order = candidate.Order
                }).ToArray()
            });
        }

        if (string.Equals(elementType, "parallelGroup", StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(elementId)) return BadRequest("Select a compensation parallel group.");
            var groupId = ParseId(elementId);
            var groupOwner = stages.SingleOrDefault(candidate => candidate.ParallelGroups.Any(group => group.Id == groupId));
            var group = groupOwner?.ParallelGroups.SingleOrDefault(candidate => candidate.Id == groupId);
            if (groupOwner is null || group is null) return NotFound();
            return new JsonResult(new
            {
                kind = "parallelGroup",
                id = group.Id.ToString(),
                stageId = groupOwner.Id.ToString(),
                name = group.Name,
                joinPolicy = group.JoinPolicy.ToString(),
                maxParallelAgents = group.MaxParallelAgents,
                order = group.Order,
                forwardParallelGroupId = group.ForwardParallelGroupId?.ToString() ?? string.Empty,
                insertBeforeForwardTaskId = group.InsertBeforeForwardTaskId?.ToString() ?? string.Empty,
                taskCount = groupOwner.TaskDefinitions.Count(task => task.ParallelGroupId == group.Id)
            });
        }

        if (!string.Equals(elementType, "task", StringComparison.OrdinalIgnoreCase))
        {
            return BadRequest("Select a compensation stage or task.");
        }

        var owner = string.IsNullOrWhiteSpace(elementId)
            ? stages.SingleOrDefault(candidate => candidate.Id == ParseId(stageId))
            : stages.SingleOrDefault(candidate => candidate.TaskDefinitions.Any(task => task.Id == ParseId(elementId)));
        if (owner is null) return NotFound();
        var task = string.IsNullOrWhiteSpace(elementId)
            ? null
            : owner.TaskDefinitions.Single(candidate => candidate.Id == ParseId(elementId));
        var messaging = task?.Configuration as MessagingTaskConfiguration;
        var http = task?.Configuration as HttpTaskConfiguration;
        var plugin = task?.Configuration as PluginTaskConfiguration;
        var transformation = task?.Transformation?.Configuration as DslTransformationConfiguration;
        var requestValidation = messaging?.RequestValidation?.Configuration as DslValidationConfiguration;
        var responseValidation = messaging?.ResponseValidation?.Configuration as DslValidationConfiguration;
        var retry = task?.RetryPolicy;
        var timeout = task?.TimeoutPolicy;
        var fail = timeout?.TimeoutBehaviorPolicy as FailTimeoutBehaviorPolicy;
        var wait = timeout?.TimeoutBehaviorPolicy as WaitTimeoutBehaviorPolicy;
        var reconcile = timeout?.TimeoutBehaviorPolicy as ReconcileTimeoutBehaviorPolicy;
        var relations = task is null
            ? []
            : plan.Relations.Where(relation => relation.CompensationTaskId == task.Id)
                .Select(relation => $"{relation.ForwardElementType}:{relation.ForwardElementId}")
                .ToArray();

        return new JsonResult(new
        {
            kind = "task",
            id = task?.Id.ToString() ?? string.Empty,
            stageId = owner.Id.ToString(),
            key = task?.Key ?? string.Empty,
            name = task?.Name ?? string.Empty,
            notes = task?.Notes ?? string.Empty,
            order = task?.Order ?? owner.TaskDefinitions.Count,
            insertBeforeForwardTaskId = task?.InsertBeforeForwardTaskId?.ToString() ?? string.Empty,
            taskKind = task?.Kind.ToString() ?? TaskKind.Messaging.ToString(),
            dispatchType = task?.DispatchType.ToString() ?? TaskDispatchType.FireAndForget.ToString(),
            topic = messaging?.Topic ?? string.Empty,
            routingScope = messaging?.RoutingScope ?? string.Empty,
            messagingVersion = messaging?.Version.ToString() ?? "1.0.0",
            hasMessagingSchemaValidation = messaging?.HasSchemaValidation ?? false,
            messagingSchemaContractKey = messaging?.SchemaBinding?.ContractKey ?? string.Empty,
            messagingSchemaContractVersion = messaging?.SchemaBinding?.ContractVersion.ToString() ?? "1.0.0",
            messagingSchemaRegistryProviderId = messaging?.SchemaBinding?.RegistryProviderId.ToString() ?? string.Empty,
            messagingSchemaStrictMode = messaging?.SchemaBinding?.StrictMode ?? false,
            httpBaseUrlVariableRef = http?.BaseUrlVariableRef ?? string.Empty,
            httpRelativePath = http?.RelativePath ?? string.Empty,
            httpMethod = http?.Method ?? "POST",
            httpExpectedStatusCodes = string.Join(',', http?.ExpectedStatusCodes ?? [200]),
            httpAllowSyncResponse = http?.AllowSyncResponse ?? false,
            hasHttpSchemaValidation = http?.HasSchemaValidation ?? false,
            httpSchemaContractKey = http?.SchemaBinding?.ContractKey ?? string.Empty,
            httpSchemaContractVersion = http?.SchemaBinding?.ContractVersion.ToString() ?? "1.0.0",
            httpSchemaRegistryProviderId = http?.SchemaBinding?.RegistryProviderId.ToString() ?? string.Empty,
            httpSchemaStrictMode = http?.SchemaBinding?.StrictMode ?? false,
            pluginId = plugin?.PluginId.ToString() ?? string.Empty,
            parallelGroupId = task?.ParallelGroupId?.ToString() ?? string.Empty,
            onErrorPolicy = task?.OnErrorPolicy.ToString() ?? OnErrorPolicy.Stop.ToString(),
            isEnabled = task?.IsEnabled ?? true,
            hasExecutionCondition = task?.HasExecutionCondition ?? false,
            conditionExpression = ConditionExpression(task?.ExecutionCondition),
            hasTransformation = task?.HasTransformation ?? false,
            transformationDsl = transformation?.Dsl ?? string.Empty,
            hasRequestValidation = messaging?.HasRequestValidation ?? false,
            requestValidationDsl = requestValidation?.Dsl ?? string.Empty,
            requestValidationErrorCode = messaging?.RequestValidation?.ErrorCode ?? "RequestValidationFailed",
            hasResponseValidation = messaging?.HasResponseValidation ?? false,
            responseValidationDsl = responseValidation?.Dsl ?? string.Empty,
            responseValidationErrorCode = messaging?.ResponseValidation?.ErrorCode ?? "ResponseValidationFailed",
            hasRetryPolicy = retry is not null,
            retryMaxRetries = retry?.MaxRetries ?? 0,
            retryDelaySeconds = (retry?.Strategy as FixedRetryStrategy)?.Delay.Value.TotalSeconds ?? 1d,
            retryableErrorCodes = string.Join(',', retry?.RetryableErrorCodes ?? []),
            retryStopOnNonRetryableError = retry?.StopOnNonRetryableError ?? false,
            hasTimeoutPolicy = timeout is not null,
            timeoutSeconds = timeout?.Timeout.Value.TotalSeconds ?? 30d,
            timeoutBehavior = timeout?.TimeoutBehavior.ToString() ?? TimeoutBehavior.Fail.ToString(),
            timeoutFailErrorCode = fail?.ErrorCode ?? "TIMEOUT",
            timeoutWaitSeconds = wait?.WaitingTime.Value.TotalSeconds ?? 15d,
            timeoutAction = (wait?.OrchestrationAction ?? reconcile?.OrchestrationAction ?? OrchestrationActionOnTimeout.Block).ToString(),
            timeoutReconcileRetries = reconcile?.RetryPolicy?.MaxRetries ?? 3,
            timeoutReconcileDelaySeconds = (reconcile?.RetryPolicy?.Strategy as FixedRetryStrategy)?.Delay.Value.TotalSeconds ?? 5d,
            timeoutReconcileRetryableErrorCodes = string.Join(',', reconcile?.RetryPolicy?.RetryableErrorCodes ?? []),
            parallelGroups = owner.ParallelGroups.Select(group => new { id = group.Id.ToString(), label = group.Name }).ToArray(),
            relations,
            activationPolicy = task is null
                ? CompensationActivationPolicy.AnyCompleted.ToString()
                : plan.Relations.FirstOrDefault(relation => relation.CompensationTaskId == task.Id)?.ActivationPolicy.ToString()
                    ?? CompensationActivationPolicy.AnyCompleted.ToString(),
            forwardElements
        });
    }

    /// <summary>Creates or updates a compensation stage from the unified visual editor.</summary>
    public async Task<IActionResult> OnPostSaveCompensationStageAsync(
        [FromBody] SaveCompensationStageRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request is null || string.IsNullOrWhiteSpace(request.Key)) return BadRequest("Capture a stage key.");
        var plan = await GetEditableCompensationPlanAsync(request.OrchestrationId, request.VersionId, cancellationToken);
        var id = ParseOptionalId(request.StageId);
        var stage = id.HasValue
            ? plan.StageDefinitions.SingleOrDefault(candidate => candidate.Id == id.Value)
            : null;
        if (id.HasValue && stage is null) return NotFound();
        var key = request.Key.Trim();
        if (plan.StageDefinitions.Any(candidate => candidate.Id != id &&
                string.Equals(candidate.Key, key, StringComparison.OrdinalIgnoreCase)))
        {
            return BadRequest("The compensation stage key must be unique.");
        }
        if (stage is null)
        {
            stage = new CompensationStageDefinition
            {
                Id = Id.New(),
                CompensationPlanId = plan.Id,
                Key = key,
                Name = string.IsNullOrWhiteSpace(request.Name) ? key : request.Name.Trim(),
                Order = plan.StageDefinitions.Count,
                InsertBeforeForwardStageId = ParseOptionalId(request.InsertBeforeForwardStageId)
            };
            plan.StageDefinitions.Add(stage);
        }
        stage.Key = key;
        stage.Name = string.IsNullOrWhiteSpace(request.Name) ? key : request.Name.Trim();
        stage.Description = request.Description?.Trim() ?? string.Empty;
        if (!stage.ForwardStageId.HasValue)
            stage.InsertBeforeForwardStageId = ParseOptionalId(request.InsertBeforeForwardStageId);
        stage.IsEnabled = request.IsEnabled;
        stage.HasExecutionCondition = request.HasExecutionCondition;
        stage.ExecutionCondition = request.HasExecutionCondition
            ? BuildExecutionCondition(request.ConditionExpression)
            : null;
        NormalizeCompensationStageOrder(plan);
        await _compensationPlanRepository.Upsert(plan, cancellationToken);
        return new JsonResult(new { success = true, id = stage.Id.ToString() });
    }

    /// <summary>Creates or updates a compensation task and its forward relations.</summary>
    public async Task<IActionResult> OnPostSaveCompensationTaskAsync(
        [FromBody] SaveCompensationTaskRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request is null || string.IsNullOrWhiteSpace(request.StageId) ||
            string.IsNullOrWhiteSpace(request.Key))
        {
            return BadRequest("Capture the task key.");
        }
        if (!string.Equals(request.TaskKind, TaskKind.Messaging.ToString(), StringComparison.OrdinalIgnoreCase))
            return BadRequest("Explicit compensation tasks currently support Messaging only.");
        var plan = await GetEditableCompensationPlanAsync(request.OrchestrationId, request.VersionId, cancellationToken);
        var stage = plan.StageDefinitions.SingleOrDefault(candidate => candidate.Id == ParseId(request.StageId));
        if (stage is null) return NotFound();
        var id = ParseOptionalId(request.TaskId);
        var task = id.HasValue
            ? plan.StageDefinitions.SelectMany(candidate => candidate.TaskDefinitions)
                .SingleOrDefault(candidate => candidate.Id == id.Value)
            : null;
        if (id.HasValue && task is null) return NotFound();
        var key = request.Key.Trim();
        if (stage.TaskDefinitions.Any(candidate => candidate.Id != id &&
                string.Equals(candidate.Key, key, StringComparison.OrdinalIgnoreCase)))
        {
            return BadRequest("The compensation task key must be unique within its stage.");
        }
        if (task is null)
        {
            task = new CompensationTaskDefinition
            {
                Id = Id.New(),
                CompensationStageDefinitionId = stage.Id,
                Key = key,
                Name = key,
                Order = stage.TaskDefinitions.Count,
                Kind = TaskKind.Messaging,
                DispatchType = TaskDispatchType.FireAndForget,
                InsertBeforeForwardTaskId = ParseOptionalId(request.InsertBeforeForwardTaskId)
            };
            stage.TaskDefinitions.Add(task);
        }
        else if (task.CompensationStageDefinitionId != stage.Id)
        {
            return BadRequest("Move the task to this stage before editing it.");
        }

        var selectedGroup = ParseOptionalId(request.ParallelGroupId);
        if (selectedGroup.HasValue && stage.ParallelGroups.All(group => group.Id != selectedGroup.Value))
            return BadRequest("Select a parallel group that belongs to this stage.");
        task.Key = key;
        task.Name = string.IsNullOrWhiteSpace(request.Name) ? key : request.Name.Trim();
        task.Notes = request.Notes?.Trim() ?? string.Empty;
        if (plan.Relations.All(relation => relation.CompensationTaskId != task.Id))
            task.InsertBeforeForwardTaskId = ParseOptionalId(request.InsertBeforeForwardTaskId);
        else
            task.InsertBeforeForwardTaskId = null;
        task.Kind = TaskKind.Messaging;
        var configurationError = ValidateCompensationTaskConfiguration(request, task.Kind);
        if (configurationError is not null) return BadRequest(configurationError);
        task.DispatchType = ParseEnum(request.DispatchType, TaskDispatchType.FireAndForget);
        task.Configuration = BuildExplicitCompensationTaskConfiguration(
            request,
            task.Kind,
            task.Id,
            _defaultSchemaRegistryProviderKey);
        task.ParallelGroupId = selectedGroup;
        task.ExecutionMode = selectedGroup.HasValue ? TaskExecutionMode.Parallel : TaskExecutionMode.Sequential;
        task.OnErrorPolicy = ParseEnum(request.OnErrorPolicy, OnErrorPolicy.Stop);
        task.IsEnabled = request.IsEnabled;
        task.HasExecutionCondition = request.HasExecutionCondition;
        task.ExecutionCondition = request.HasExecutionCondition ? BuildExecutionCondition(request.ConditionExpression) : null;
        task.HasTransformation = request.HasTransformation;
        task.Transformation = request.HasTransformation ? BuildTransformation(request.TransformationDsl) : null;
        task.RetryPolicy = request.HasRetryPolicy
            ? BuildRetryPolicy("Fixed", request.RetryMaxRetries, request.RetryDelaySeconds,
                request.RetryableErrorCodes, request.RetryStopOnNonRetryableError)
            : null;
        task.TimeoutPolicy = request.HasTimeoutPolicy
            ? BuildTimeoutPolicy(request.TimeoutSeconds, request.TimeoutBehavior, request.TimeoutFailErrorCode,
                request.TimeoutWaitSeconds, request.TimeoutAction, "Fixed", request.TimeoutReconcileRetries,
                request.TimeoutReconcileDelaySeconds, request.TimeoutReconcileRetryableErrorCodes, false)
            : null;

        plan.Relations.RemoveAll(relation => relation.CompensationTaskId == task.Id);
        foreach (var relationValue in request.Relations.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var parts = relationValue.Split(':', 2, StringSplitOptions.TrimEntries);
            if (parts.Length != 2 || !Enum.TryParse<ForwardElementType>(parts[0], true, out var forwardType)) continue;
            plan.Relations.Add(new CompensationRelation
            {
                Id = Id.New(),
                CompensationPlanId = plan.Id,
                CompensationTaskId = task.Id,
                ForwardElementType = forwardType,
                ForwardElementId = ParseId(parts[1]),
                ActivationPolicy = ParseEnum(request.ActivationPolicy, CompensationActivationPolicy.AnyCompleted)
            });
        }
        NormalizeCompensationTaskOrder(stage);
        await _compensationPlanRepository.Upsert(plan, cancellationToken);
        return new JsonResult(new { success = true, id = task.Id.ToString() });
    }

    /// <summary>Creates a parallel lane in one compensation stage.</summary>
    public async Task<IActionResult> OnPostSaveCompensationParallelGroupAsync(
        [FromBody] SaveCompensationParallelGroupRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request is null || string.IsNullOrWhiteSpace(request.StageId)) return BadRequest();
        var plan = await GetEditableCompensationPlanAsync(request.OrchestrationId, request.VersionId, cancellationToken);
        var stage = plan.StageDefinitions.SingleOrDefault(candidate => candidate.Id == ParseId(request.StageId));
        if (stage is null) return NotFound();
        if (request.MaxParallelAgents is <= 0) return BadRequest("Maximum parallel agents must be greater than zero.");
        CompensationParallelGroupDefinition group;
        if (string.IsNullOrWhiteSpace(request.GroupId))
        {
            group = new CompensationParallelGroupDefinition
            {
                Id = Id.New(),
                CompensationStageDefinitionId = stage.Id,
                Order = stage.ParallelGroups.Count,
                ForwardParallelGroupId = ParseOptionalId(request.ForwardParallelGroupId),
                InsertBeforeForwardTaskId = ParseOptionalId(request.InsertBeforeForwardTaskId)
            };
            stage.ParallelGroups.Add(group);
        }
        else
        {
            group = stage.ParallelGroups.SingleOrDefault(candidate => candidate.Id == ParseId(request.GroupId));
            if (group is null) return NotFound();
        }
        group.Name = string.IsNullOrWhiteSpace(request.Name)
            ? $"Parallel group {Math.Max(1, stage.ParallelGroups.Count)}"
            : request.Name.Trim();
        group.JoinPolicy = ParseEnum(request.JoinPolicy, ParallelJoinPolicy.WaitAll);
        group.MaxParallelAgents = request.MaxParallelAgents;
        if (!group.ForwardParallelGroupId.HasValue)
            group.InsertBeforeForwardTaskId = ParseOptionalId(request.InsertBeforeForwardTaskId);
        await _compensationPlanRepository.Upsert(plan, cancellationToken);
        return new JsonResult(new { success = true, id = group.Id.ToString() });
    }

    /// <summary>Creates or updates a conditional route in the compensation graph.</summary>
    public async Task<IActionResult> OnPostSaveCompensationBranchAsync(
        [FromBody] SaveCompensationBranchRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request is null || string.IsNullOrWhiteSpace(request.StageId) ||
            string.IsNullOrWhiteSpace(request.Source) || string.IsNullOrWhiteSpace(request.TargetStageId))
            return BadRequest("Select a route source and target.");
        var plan = await GetEditableCompensationPlanAsync(request.OrchestrationId, request.VersionId, cancellationToken);
        var stage = plan.StageDefinitions.SingleOrDefault(candidate => candidate.Id == ParseId(request.StageId));
        var target = plan.StageDefinitions.SingleOrDefault(candidate => candidate.Id == ParseId(request.TargetStageId));
        if (stage is null || target is null) return NotFound();
        if (target.Order <= stage.Order) return BadRequest("A route must target a later compensation stage.");
        var sourceParts = request.Source.Split(':', 2, StringSplitOptions.TrimEntries);
        if (sourceParts.Length != 2 || !Enum.TryParse<ElementType>(sourceParts[0], true, out var sourceType) ||
            sourceType is not (ElementType.Stage or ElementType.Task))
            return BadRequest("Select a valid route source.");
        var sourceId = ParseId(sourceParts[1]);
        if (sourceType == ElementType.Stage && sourceId != stage.Id ||
            sourceType == ElementType.Task && stage.TaskDefinitions.All(task => task.Id != sourceId))
            return BadRequest("The route source does not belong to this stage.");
        var branchId = ParseOptionalId(request.BranchId);
        var branch = branchId.HasValue
            ? stage.BranchRules.SingleOrDefault(candidate => candidate.Id == branchId.Value)
            : null;
        if (branchId.HasValue && branch is null) return NotFound();
        if (branch is null)
        {
            branch = new CompensationBranchRuleDefinition
            {
                Id = Id.New(),
                CompensationStageDefinitionId = stage.Id,
                Condition = BuildExecutionCondition(request.ConditionExpression),
                NavigateToType = ElementType.Stage
            };
            stage.BranchRules.Add(branch);
        }
        branch.FromType = sourceType;
        branch.FromId = sourceId;
        branch.Condition = BuildExecutionCondition(request.ConditionExpression);
        branch.NavigateToType = ElementType.Stage;
        branch.NavigateToId = target.Id;
        await _compensationPlanRepository.Upsert(plan, cancellationToken);
        return new JsonResult(new { success = true, id = branch.Id.ToString() });
    }

    /// <summary>Deletes one compensation stage, task, or unused parallel lane.</summary>
    public async Task<IActionResult> OnPostDeleteCompensationElementAsync(
        [FromBody] DeleteCompensationElementRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request is null || string.IsNullOrWhiteSpace(request.ElementId)) return BadRequest();
        var plan = await GetEditableCompensationPlanAsync(request.OrchestrationId, request.VersionId, cancellationToken);
        var id = ParseId(request.ElementId);
        switch (request.ElementType?.Trim().ToLowerInvariant())
        {
            case "stage":
            {
                var stage = plan.StageDefinitions.SingleOrDefault(candidate => candidate.Id == id);
                if (stage is null) return NotFound();
                var taskIds = stage.TaskDefinitions.Select(task => task.Id).ToHashSet();
                plan.Relations.RemoveAll(relation => taskIds.Contains(relation.CompensationTaskId));
                plan.StageDefinitions.Remove(stage);
                foreach (var candidate in plan.StageDefinitions)
                    candidate.BranchRules.RemoveAll(branch => branch.NavigateToId == id);
                NormalizeCompensationStageOrder(plan);
                break;
            }
            case "task":
            {
                var stage = plan.StageDefinitions.SingleOrDefault(candidate => candidate.TaskDefinitions.Any(task => task.Id == id));
                if (stage is null) return NotFound();
                stage.TaskDefinitions.RemoveAll(task => task.Id == id);
                stage.BranchRules.RemoveAll(branch => branch.FromType == ElementType.Task && branch.FromId == id);
                plan.Relations.RemoveAll(relation => relation.CompensationTaskId == id);
                NormalizeCompensationTaskOrder(stage);
                break;
            }
            case "parallelgroup":
            {
                var stage = plan.StageDefinitions.SingleOrDefault(candidate => candidate.ParallelGroups.Any(group => group.Id == id));
                if (stage is null) return NotFound();
                foreach (var task in stage.TaskDefinitions.Where(task => task.ParallelGroupId == id))
                {
                    task.ParallelGroupId = null;
                    task.ExecutionMode = TaskExecutionMode.Sequential;
                }
                stage.ParallelGroups.RemoveAll(group => group.Id == id);
                break;
            }
            case "branch":
            {
                var stage = plan.StageDefinitions.SingleOrDefault(candidate => candidate.BranchRules.Any(branch => branch.Id == id));
                if (stage is null) return NotFound();
                stage.BranchRules.RemoveAll(branch => branch.Id == id);
                break;
            }
            default:
                return BadRequest("Select a compensation stage, task, branch, or parallel group.");
        }
        await PersistOrDeleteCompensationPlanAsync(plan, cancellationToken);
        return new JsonResult(new { success = true });
    }

    public IEnumerable<string> GetAllowedActions(OrchestrationVersionStatus status)
    {
        return status switch
        {
            OrchestrationVersionStatus.Draft => new[] { "RequestDeployment", "Abandon" },
            OrchestrationVersionStatus.PendingDeployment or OrchestrationVersionStatus.PendingDeprecation or OrchestrationVersionStatus.PendingArchive => new[] { "OpenReview" },
            OrchestrationVersionStatus.Deployed => new[] { "RequestDeprecation" },
            OrchestrationVersionStatus.Deprecated => new[] { "RequestArchive" },
            _ => Array.Empty<string>()
        };
    }

    private static OrchestrationVersionReviewOperation ToReviewOperation(string action)
        => action switch
        {
            "RequestDeployment" => OrchestrationVersionReviewOperation.Deploy,
            "RequestDeprecation" => OrchestrationVersionReviewOperation.Deprecate,
            "RequestArchive" => OrchestrationVersionReviewOperation.Archive,
            _ => throw new InvalidOperationException("The requested lifecycle action is not supported.")
        };

    private async Task<CompensationPlanDefinition> GetEditableCompensationPlanAsync(
        string orchestrationId,
        string versionId,
        CancellationToken cancellationToken)
    {
        if (_compensationPlanRepository is null)
        {
            throw new InvalidOperationException("Compensation graph storage is not configured.");
        }

        var version = await _versionService.GetById(
            new GetOrchestrationVersionByIdQuery(versionId),
            cancellationToken);
        if (version is null || !string.Equals(version.OrchestrationDefinitionId, orchestrationId, StringComparison.Ordinal))
        {
            throw new KeyNotFoundException("The orchestration version was not found.");
        }
        if (version.Status != OrchestrationVersionStatus.Draft)
        {
            throw new InvalidOperationException("Only a draft version can change its compensation graph.");
        }

        return await _compensationPlanRepository.GetByVersionId(ParseId(versionId), cancellationToken)
            ?? new CompensationPlanDefinition
            {
                Id = Id.New(),
                OrchestrationVersionId = ParseId(versionId)
            };
    }

    private IActionResult CompensationRedirect(string orchestrationId, string versionId)
        => RedirectToPage(
            "/OrchestrationVersions/Details",
            pageHandler: null,
            new { area = "OrchestratorDesign", orchestrationId, versionId, designView = "compensation" },
            "compensation-designer");

    private Task PersistOrDeleteCompensationPlanAsync(
        CompensationPlanDefinition plan,
        CancellationToken cancellationToken)
        => plan.StageDefinitions.Count == 0
            ? _compensationPlanRepository.DeleteByVersionId(plan.OrchestrationVersionId, cancellationToken)
            : _compensationPlanRepository.Upsert(plan, cancellationToken);

    private static CompensationStageDefinition EnsureMappedCompensationStage(
        CompensationPlanDefinition plan,
        StageDefinitionModel forwardStage)
    {
        var forwardStageId = ParseId(forwardStage.Id);
        var existing = plan.StageDefinitions.SingleOrDefault(stage => stage.ForwardStageId == forwardStageId);
        if (existing is not null) return existing;
        var baseKey = $"compensate-{NormalizeCompensationKey(forwardStage.Key)}";
        var stage = new CompensationStageDefinition
        {
            Id = Id.New(),
            CompensationPlanId = plan.Id,
            ForwardStageId = forwardStageId,
            Key = UniqueCompensationStageKey(plan, baseKey),
            Name = $"Compensate {forwardStage.Name}",
            Description = $"Compensation anchored to forward stage {forwardStage.Name}.",
            Order = plan.StageDefinitions.Count,
            IsEnabled = true
        };
        plan.StageDefinitions.Add(stage);
        return stage;
    }

    private static CompensationStageDefinition EnsureTriggerCompensationStage(CompensationPlanDefinition plan)
    {
        const string key = "trigger-compensation";
        var existing = plan.StageDefinitions.SingleOrDefault(stage =>
            !stage.ForwardStageId.HasValue && string.Equals(stage.Key, key, StringComparison.OrdinalIgnoreCase));
        if (existing is not null) return existing;
        var stage = new CompensationStageDefinition
        {
            Id = Id.New(),
            CompensationPlanId = plan.Id,
            Key = UniqueCompensationStageKey(plan, key),
            Name = "Trigger compensation",
            Description = "Compensation tasks anchored to forward triggers.",
            Order = plan.StageDefinitions.Count,
            IsEnabled = true
        };
        plan.StageDefinitions.Add(stage);
        return stage;
    }

    private static CompensationTaskDefinition CreateAnchoredCompensationTask(
        CompensationStageDefinition owner,
        string sourceKey,
        string sourceName,
        Id? parallelGroupId = null)
    {
        var normalized = NormalizeCompensationKey(sourceKey);
        var baseKey = $"compensate-{normalized}";
        var key = baseKey;
        for (var suffix = 2; owner.TaskDefinitions.Any(task =>
                 string.Equals(task.Key, key, StringComparison.OrdinalIgnoreCase)); suffix++)
        {
            key = $"{baseKey}-{suffix}";
        }
        var task = new CompensationTaskDefinition
        {
            Id = Id.New(),
            CompensationStageDefinitionId = owner.Id,
            Key = key,
            Name = $"Compensate {sourceName}",
            Notes = $"Anchored compensation for {sourceName}.",
            Order = owner.TaskDefinitions.Count,
            Kind = TaskKind.Messaging,
            ExecutionMode = parallelGroupId.HasValue ? TaskExecutionMode.Parallel : TaskExecutionMode.Sequential,
            ParallelGroupId = parallelGroupId,
            Configuration = new MessagingTaskConfiguration
            {
                Topic = $"compensations.{normalized}",
                Version = new SemanticVersion(1, 0, 0)
            },
            DispatchType = TaskDispatchType.FireAndForget,
            OnErrorPolicy = OnErrorPolicy.Stop,
            IsEnabled = true
        };
        owner.TaskDefinitions.Add(task);
        return task;
    }

    private static string UniqueCompensationStageKey(CompensationPlanDefinition plan, string baseKey)
    {
        var key = baseKey;
        for (var suffix = 2; plan.StageDefinitions.Any(stage =>
                 string.Equals(stage.Key, key, StringComparison.OrdinalIgnoreCase)); suffix++)
        {
            key = $"{baseKey}-{suffix}";
        }
        return key;
    }

    private static string NormalizeCompensationKey(string value)
    {
        var normalized = new string((value ?? string.Empty).Trim().ToLowerInvariant()
            .Select(character => char.IsLetterOrDigit(character) ? character : '-')
            .ToArray()).Trim('-');
        return string.IsNullOrWhiteSpace(normalized) ? "element" : normalized;
    }

    private async Task<bool> PreservesInverseStageOrderAsync(
        IReadOnlyList<CompensationStageDefinition> orderedStages,
        string versionId,
        CancellationToken cancellationToken)
    {
        var forwardOrder = (await _stageService.GetAll(
                new GetStageDefinitionsQuery(versionId), cancellationToken))
            .ToDictionary(stage => ParseId(stage.Id), stage => stage.Order);
        var linked = orderedStages.Where(stage => stage.ForwardStageId.HasValue)
            .Select(stage => stage.ForwardStageId!.Value)
            .Where(forwardOrder.ContainsKey)
            .ToArray();
        var expected = linked.OrderByDescending(stageId => forwardOrder[stageId]).ToArray();
        return linked.SequenceEqual(expected);
    }

    private async Task SynchronizeInverseBackboneAsync(
        CompensationPlanDefinition plan,
        string versionId,
        CancellationToken cancellationToken)
    {
        var forwardStages = (await _stageService.GetAll(
                new GetStageDefinitionsQuery(versionId), cancellationToken))
            .OrderBy(stage => stage.Order)
            .ToArray();
        var stageOrder = forwardStages.ToDictionary(stage => ParseId(stage.Id), stage => stage.Order);
        var stageSlots = plan.StageDefinitions.Select((stage, index) => (stage, index))
            .Where(item => item.stage.ForwardStageId.HasValue && stageOrder.ContainsKey(item.stage.ForwardStageId.Value))
            .Select(item => item.index)
            .ToArray();
        var mappedStages = stageSlots.Select(index => plan.StageDefinitions[index])
            .OrderByDescending(stage => stageOrder[stage.ForwardStageId!.Value])
            .ToArray();
        for (var index = 0; index < stageSlots.Length; index++)
            plan.StageDefinitions[stageSlots[index]] = mappedStages[index];
        NormalizeCompensationStageOrder(plan);

        foreach (var compensationStage in plan.StageDefinitions.Where(stage => stage.ForwardStageId.HasValue))
        {
            var forwardStage = forwardStages.SingleOrDefault(stage =>
                ParseId(stage.Id) == compensationStage.ForwardStageId!.Value);
            if (forwardStage is null) continue;
            var forwardTasks = (await _taskService.GetAll(
                    new GetTaskDefinitionsQuery(forwardStage.Id), cancellationToken))
                .ToDictionary(task => ParseId(task.Id), task => task.Order);
            var forwardByCompensation = plan.Relations
                .Where(relation => relation.ForwardElementType == ForwardElementType.Task &&
                                   forwardTasks.ContainsKey(relation.ForwardElementId))
                .GroupBy(relation => relation.CompensationTaskId)
                .ToDictionary(group => group.Key, group => group.First().ForwardElementId);
            var taskSlots = compensationStage.TaskDefinitions.Select((task, index) => (task, index))
                .Where(item => forwardByCompensation.ContainsKey(item.task.Id))
                .Select(item => item.index)
                .ToArray();
            var anchored = taskSlots.Select(index => compensationStage.TaskDefinitions[index])
                .OrderByDescending(task => forwardTasks[forwardByCompensation[task.Id]])
                .ToArray();
            for (var index = 0; index < taskSlots.Length; index++)
                compensationStage.TaskDefinitions[taskSlots[index]] = anchored[index];
            for (var index = 0; index < compensationStage.TaskDefinitions.Count; index++)
                compensationStage.TaskDefinitions[index].Order = index;
        }
    }

    private async Task<bool> PreservesInverseTaskOrderAsync(
        CompensationPlanDefinition plan,
        CompensationStageDefinition stage,
        string versionId,
        CancellationToken cancellationToken,
        IReadOnlyList<CompensationTaskDefinition> orderedTasks = null)
    {
        if (!stage.ForwardStageId.HasValue) return true;
        var forwardStage = (await _stageService.GetAll(
                new GetStageDefinitionsQuery(versionId), cancellationToken))
            .SingleOrDefault(candidate => ParseId(candidate.Id) == stage.ForwardStageId.Value);
        if (forwardStage is null) return true;
        var forwardOrder = (await _taskService.GetAll(
                new GetTaskDefinitionsQuery(forwardStage.Id), cancellationToken))
            .ToDictionary(task => ParseId(task.Id), task => task.Order);
        var forwardByCompensation = plan.Relations
            .Where(relation => relation.ForwardElementType == ForwardElementType.Task &&
                               forwardOrder.ContainsKey(relation.ForwardElementId))
            .GroupBy(relation => relation.CompensationTaskId)
            .ToDictionary(group => group.Key, group => group.First().ForwardElementId);
        var linked = (orderedTasks ?? stage.TaskDefinitions.OrderBy(task => task.Order).ToArray())
            .Where(task => forwardByCompensation.ContainsKey(task.Id))
            .Select(task => task.Id)
            .ToArray();
        var expected = linked.OrderByDescending(taskId => forwardOrder[forwardByCompensation[taskId]]).ToArray();
        return linked.SequenceEqual(expected);
    }

    private static void NormalizeCompensationStageOrder(CompensationPlanDefinition plan)
    {
        var ordered = plan.StageDefinitions.OrderBy(stage => stage.Order).ThenBy(stage => stage.Key, StringComparer.OrdinalIgnoreCase).ToArray();
        for (var index = 0; index < ordered.Length; index++) ordered[index].Order = index;
        plan.StageDefinitions = ordered.ToList();
    }

    private static void NormalizeCompensationTaskOrder(CompensationStageDefinition stage)
    {
        var ordered = stage.TaskDefinitions.OrderBy(task => task.Order).ThenBy(task => task.Key, StringComparer.OrdinalIgnoreCase).ToArray();
        for (var index = 0; index < ordered.Length; index++) ordered[index].Order = index;
        stage.TaskDefinitions = ordered.ToList();
    }

    private static void HarmonizeActivationPolicy(CompensationPlanDefinition plan, Id taskId)
    {
        var relations = plan.Relations.Where(relation => relation.CompensationTaskId == taskId).ToArray();
        if (relations.Length == 0) return;
        var policy = relations[^1].ActivationPolicy;
        foreach (var relation in relations) relation.ActivationPolicy = policy;
    }

    private static Id? ParseOptionalId(string value)
        => string.IsNullOrWhiteSpace(value) ? null : ParseId(value);

    private static string NormalizeRoutingScope(string value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private async Task LoadDataAsync(CancellationToken cancellationToken)
    {
        try
        {
            Orchestration = await _orchestrationService.GetById(new GetOrchestrationDefinitionByIdQuery(OrchestrationId), cancellationToken);
            if (Orchestration is null)
            {
                return;
            }

            SelectedVersion = await _versionService.GetById(new GetOrchestrationVersionByIdQuery(VersionId), cancellationToken);
            if (SelectedVersion is null)
            {
                return;
            }

            Stages = (await _stageService.GetAll(new GetStageDefinitionsQuery(SelectedVersion.Id), cancellationToken))
                .OrderBy(x => x.Order)
                .ToArray();

            var stageTaskCounts = new Dictionary<string, int>(StringComparer.Ordinal);
            var tasksByStage = new Dictionary<string, IReadOnlyCollection<TaskDefinitionModel>>(StringComparer.Ordinal);
            var branchesByStage = new Dictionary<string, IReadOnlyCollection<BranchRuleDefinitionModel>>(StringComparer.Ordinal);
            var parallelGroupsByStage = new Dictionary<string, IReadOnlyCollection<ParallelGroupDefinitionModel>>(StringComparer.Ordinal);
            var forwardTasks = new List<TaskDefinitionModel>();
            foreach (var stage in Stages)
            {
                var tasks = (await _taskService.GetAll(new GetTaskDefinitionsQuery(stage.Id), cancellationToken))
                    .OrderBy(task => task.Order)
                    .ToArray();
                stageTaskCounts[stage.Id] = tasks.Length;
                tasksByStage[stage.Id] = tasks;
                forwardTasks.AddRange(tasks);
                branchesByStage[stage.Id] = _branchRuleService is null
                    ? Array.Empty<BranchRuleDefinitionModel>()
                    : (await _branchRuleService.GetAll(
                        new GetBranchRuleDefinitionsQuery(stage.Id), cancellationToken)).ToArray();
                parallelGroupsByStage[stage.Id] = _parallelGroupService is null
                    ? Array.Empty<ParallelGroupDefinitionModel>()
                    : (await _parallelGroupService.GetAll(
                        new GetParallelGroupDefinitionsQuery(stage.Id), cancellationToken)).ToArray();
            }

            StageTaskCounts = stageTaskCounts;
            ForwardTasks = forwardTasks;

            TriggerBindings = (await _triggerBindingService.GetAll(new GetTriggerBindingsQuery(SelectedVersion.Id), cancellationToken))
                .ToArray();

            CompensationPlan = _compensationPlanRepository is null
                ? null
                : await _compensationPlanRepository.GetByVersionId(ParseId(SelectedVersion.Id), cancellationToken);

            var forwardRoadmap = _roadmapBuilder.Build(
                SelectedVersion.Version,
                Orchestration.Name,
                TriggerBindings,
                Stages,
                tasksByStage,
                branchesByStage,
                parallelGroupsByStage);
            Roadmaps = _roadmapSets.Build(
                forwardRoadmap,
                _artifactPayloads?.CreateCompensationPlanArtifact(CompensationPlan),
                SelectedVersion.Version,
                Orchestration.Name,
                projectForwardBackbone: true);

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

    private async Task NormalizeStageOrderAsync(string versionId, CancellationToken cancellationToken)
    {
        var stages = (await _stageService.GetAll(new GetStageDefinitionsQuery(versionId), cancellationToken))
            .OrderBy(x => x.Order)
            .ToArray();

        for (var index = 0; index < stages.Length; index++)
        {
            var stage = stages[index];
            if (stage.Order == index)
            {
                continue;
            }

            await _stageService.Update(
                new UpdateStageDefinitionCommand(
                    stage.Id,
                    stage.Key,
                    stage.Name,
                    stage.Description,
                    index,
                    stage.ExecutionCondition,
                    stage.HasExecutionCondition),
                cancellationToken);
        }
    }

    private void ValidateTriggerInput()
    {
        if (string.IsNullOrWhiteSpace(TriggerInput.EventTopic))
        {
            ModelState.AddModelError(nameof(TriggerInput.EventTopic), "Capture the event topic.");
        }

        if (TriggerInput.HasEventValidation && string.IsNullOrWhiteSpace(TriggerInput.EventValidationDsl))
        {
            ModelState.AddModelError(nameof(TriggerInput.EventValidationDsl), "Capture the event validation DSL.");
        }

        if (TriggerInput.HasCompensation && string.IsNullOrWhiteSpace(TriggerInput.CompensationMessagingTopic))
        {
            ModelState.AddModelError(nameof(TriggerInput.CompensationMessagingTopic), "Capture the compensation topic.");
        }

        if (TriggerInput.HasCompensation && TriggerInput.HasCompensationRetryPolicy)
        {
            ValidateRetryPolicy(
                nameof(TriggerInput.CompensationRetryMaxRetries),
                TriggerInput.CompensationRetryMaxRetries,
                nameof(TriggerInput.CompensationRetryDelaySeconds),
                TriggerInput.CompensationRetryDelaySeconds,
                nameof(TriggerInput.CompensationRetryableErrorCodes),
                TriggerInput.CompensationRetryableErrorCodes);
        }

        if (TriggerInput.HasCompensation && TriggerInput.HasCompensationTimeoutPolicy)
        {
            ValidateTimeoutPolicy(
                nameof(TriggerInput.CompensationTimeoutSeconds),
                TriggerInput.CompensationTimeoutSeconds,
                TriggerInput.CompensationTimeoutBehavior,
                nameof(TriggerInput.CompensationTimeoutWaitSeconds),
                TriggerInput.CompensationTimeoutWaitSeconds,
                nameof(TriggerInput.CompensationTimeoutReconcileRetries),
                TriggerInput.CompensationTimeoutReconcileRetries,
                nameof(TriggerInput.CompensationTimeoutReconcileDelaySeconds),
                TriggerInput.CompensationTimeoutReconcileDelaySeconds,
                nameof(TriggerInput.CompensationTimeoutReconcileRetryableErrorCodes),
                TriggerInput.CompensationTimeoutReconcileRetryableErrorCodes);
        }

        if (!string.IsNullOrWhiteSpace(TriggerInput.EventSchemaRegistryProviderId) &&
            !Ulid.TryParse(TriggerInput.EventSchemaRegistryProviderId, out _))
        {
            ModelState.AddModelError(nameof(TriggerInput.EventSchemaRegistryProviderId), "Capture a valid schema registry provider id.");
        }

        if (!string.IsNullOrWhiteSpace(TriggerInput.CompensationSchemaRegistryProviderId) &&
            !Ulid.TryParse(TriggerInput.CompensationSchemaRegistryProviderId, out _))
        {
            ModelState.AddModelError(nameof(TriggerInput.CompensationSchemaRegistryProviderId), "Capture a valid schema registry provider id.");
        }
    }

    private void ValidateInputModel<TInput>(TInput input, string modelName)
        where TInput : class
    {
        var validationResults = new List<ValidationResult>();
        var validationContext = new ValidationContext(input);
        Validator.TryValidateObject(input, validationContext, validationResults, validateAllProperties: true);

        foreach (var validationResult in validationResults)
        {
            var memberNames = validationResult.MemberNames.Where(memberName => !string.IsNullOrWhiteSpace(memberName)).ToArray();
            if (memberNames.Length == 0)
            {
                ModelState.AddModelError(modelName, validationResult.ErrorMessage ?? "The value is invalid.");
                continue;
            }

            foreach (var memberName in memberNames)
            {
                ModelState.AddModelError($"{modelName}.{memberName}", validationResult.ErrorMessage ?? "The value is invalid.");
            }
        }
    }

    private static object BuildTriggerEditPayload(TriggerBindingModel trigger)
    {
        var eventChannel = trigger.TriggerChannel as EventTriggerChannel;
        var schema = eventChannel?.SchemaBinding;
        var compensationMessaging = trigger.CompensationDefinition?.Configuration as MessagingTaskConfiguration;
        var compensationSchema = compensationMessaging?.SchemaBinding;

        return new
        {
            TriggerId = trigger.Id,
            Key = trigger.Key ?? string.Empty,
            TriggerType = trigger.TriggerType.ToString(),
            Description = trigger.Description ?? string.Empty,
            IsEnabled = trigger.IsEnabled,
            EventTopic = eventChannel?.Topic ?? string.Empty,
            EventVersion = eventChannel?.Version.ToString() ?? "1.0.0",
            HasEventSchemaValidation = eventChannel?.HasSchemaValidation ?? false,
            EventSchemaContractKey = schema?.ContractKey ?? string.Empty,
            EventSchemaContractVersion = schema?.ContractVersion.ToString() ?? "1.0.0",
            EventSchemaRegistryProviderId = schema is null || schema.RegistryProviderId == default ? string.Empty : schema.RegistryProviderId.ToString(),
            EventSchemaStrictMode = schema?.StrictMode ?? false,
            HasEventValidation = eventChannel?.HasValidation ?? false,
            EventValidationDsl = (eventChannel?.Validation?.Configuration as DslValidationConfiguration)?.Dsl ?? string.Empty,
            EventValidationErrorCode = eventChannel?.Validation?.ErrorCode ?? "TriggerValidationFailed",
            HasCompensation = trigger.CompensationDefinition is not null,
            CompensationKind = trigger.CompensationDefinition?.CompensationTaskKind.ToString() ?? TaskKind.Messaging.ToString(),
            CompensationDispatchType = trigger.CompensationDefinition?.DispatchType.ToString() ?? TaskDispatchType.FireAndForget.ToString(),
            CompensationOnErrorPolicy = ResolveCompensationOnErrorPolicy(trigger.CompensationDefinition?.OnErrorPolicy ?? OnErrorPolicy.Stop).ToString(),
            CompensationMessagingTopic = compensationMessaging?.Topic ?? string.Empty,
            CompensationMessagingRoutingScope = compensationMessaging?.RoutingScope ?? string.Empty,
            CompensationMessagingVersion = compensationMessaging?.Version.ToString() ?? "1.0.0",
            HasCompensationSchemaValidation = compensationMessaging?.HasSchemaValidation ?? false,
            CompensationSchemaContractKey = compensationSchema?.ContractKey ?? string.Empty,
            CompensationSchemaContractVersion = compensationSchema?.ContractVersion.ToString() ?? "1.0.0",
            CompensationSchemaRegistryProviderId = compensationSchema is null || compensationSchema.RegistryProviderId == default ? string.Empty : compensationSchema.RegistryProviderId.ToString(),
            CompensationSchemaStrictMode = compensationSchema?.StrictMode ?? false,
            HasCompensationExecutionCondition = trigger.CompensationDefinition?.HasExecutionCondition ?? false,
            CompensationConditionDslExpression = (trigger.CompensationDefinition?.ExecutionCondition?.Configuration as DslConditionConfiguration)?.Expression.ToString() ?? "true",
            HasCompensationTransformation = trigger.CompensationDefinition?.HasTransformation ?? false,
            CompensationTransformationDsl = (trigger.CompensationDefinition?.Transformation?.Configuration as DslTransformationConfiguration)?.Dsl ?? string.Empty,
            HasCompensationRetryPolicy = trigger.CompensationDefinition?.RetryPolicy is not null,
            CompensationRetryStrategyType = trigger.CompensationDefinition?.RetryPolicy?.StrategyType.ToString() ?? RetryStrategyType.Fixed.ToString(),
            CompensationRetryMaxRetries = trigger.CompensationDefinition?.RetryPolicy?.MaxRetries ?? 0,
            CompensationRetryDelaySeconds = (trigger.CompensationDefinition?.RetryPolicy?.Strategy as FixedRetryStrategy)?.Delay.Value.TotalSeconds ?? 1d,
            CompensationRetryableErrorCodes = string.Join(',', trigger.CompensationDefinition?.RetryPolicy?.RetryableErrorCodes ?? new List<string>()),
            CompensationRetryStopOnNonRetryableError = trigger.CompensationDefinition?.RetryPolicy?.StopOnNonRetryableError ?? false,
            HasCompensationTimeoutPolicy = trigger.CompensationDefinition?.TimeoutPolicy is not null,
            CompensationTimeoutSeconds = trigger.CompensationDefinition?.TimeoutPolicy?.Timeout.Value.TotalSeconds ?? 30d,
            CompensationTimeoutBehavior = trigger.CompensationDefinition?.TimeoutPolicy?.TimeoutBehavior.ToString() ?? TimeoutBehavior.Fail.ToString(),
            CompensationTimeoutAction = ResolveTimeoutAction(trigger.CompensationDefinition?.TimeoutPolicy),
            CompensationTimeoutFailErrorCode = ResolveTimeoutFailErrorCode(trigger.CompensationDefinition?.TimeoutPolicy),
            CompensationTimeoutWaitSeconds = ResolveTimeoutWaitSeconds(trigger.CompensationDefinition?.TimeoutPolicy),
            CompensationTimeoutReconcileRetryStrategyType = ResolveTimeoutReconcileRetryStrategyType(trigger.CompensationDefinition?.TimeoutPolicy),
            CompensationTimeoutReconcileRetries = ResolveTimeoutReconcileRetries(trigger.CompensationDefinition?.TimeoutPolicy),
            CompensationTimeoutReconcileDelaySeconds = ResolveTimeoutReconcileDelaySeconds(trigger.CompensationDefinition?.TimeoutPolicy),
            CompensationTimeoutReconcileRetryableErrorCodes = ResolveTimeoutReconcileRetryableErrorCodes(trigger.CompensationDefinition?.TimeoutPolicy),
            CompensationTimeoutReconcileStopOnNonRetryableError = ResolveTimeoutReconcileStopOnNonRetryableError(trigger.CompensationDefinition?.TimeoutPolicy),
        };
    }

    private static ITriggerChannel BuildTriggerChannel(
        TriggerType triggerType,
        UpsertTriggerInput input,
        string orchestrationId,
        string defaultSchemaRegistryProviderKey)
    {
        var hasSchemaBinding = !string.IsNullOrWhiteSpace(input.EventSchemaContractKey);

        return triggerType switch
        {
            TriggerType.Event => new EventTriggerChannel
            {
                HasSchemaValidation = input.HasEventSchemaValidation,
                HasValidation = input.HasEventValidation,
                Validation = input.HasEventValidation
                    ? BuildValidation(input.EventValidationDsl, input.EventValidationErrorCode)
                    : null,
                Topic = input.EventTopic.Trim(),
                Version = ParseSemanticVersion(input.EventVersion, new SemanticVersion(1, 0, 0)),
                SchemaBinding = hasSchemaBinding ? CreateSchemaBinding(
                    input.EventSchemaContractKey,
                    input.EventSchemaContractVersion,
                    input.EventSchemaRegistryProviderId,
                    input.EventSchemaStrictMode,
                    input.HasEventSchemaValidation,
                    orchestrationId,
                    defaultSchemaRegistryProviderKey) : null,
            },
            _ => new EventTriggerChannel
            {
                HasSchemaValidation = false,
                HasValidation = false,
                Topic = input.EventTopic.Trim(),
                Version = new SemanticVersion(1, 0, 0),
            },
        };
    }

    private static ValidationDefinition BuildValidation(string dsl, string errorCode)
        => new()
        {
            Engine = EngineType.DSL,
            ErrorCode = string.IsNullOrWhiteSpace(errorCode) ? "TriggerValidationFailed" : errorCode.Trim(),
            Configuration = new DslValidationConfiguration
            {
                Dsl = dsl ?? string.Empty
            }
        };

    private static CompensationDefinition BuildTriggerCompensationDefinition(
        UpsertTriggerInput input,
        string orchestrationId,
        string defaultSchemaRegistryProviderKey)
        => BuildTriggerCompensationDefinition(input, orchestrationId, defaultSchemaRegistryProviderKey, null);

    private static CompensationDefinition BuildTriggerCompensationDefinition(
        UpsertTriggerInput input,
        string orchestrationId,
        string defaultSchemaRegistryProviderKey,
        CompensationDefinition existingCompensation)
    {
        if (!input.HasCompensation)
        {
            return null;
        }

        var compensationKind = ResolveCompensationTaskKind(ParseEnum(input.CompensationKind, TaskKind.Messaging));
        var compensationDispatchType = ResolveCompensationDispatchType(compensationKind, ParseEnum(input.CompensationDispatchType, TaskDispatchType.FireAndForget));
        var hasSchemaBinding = !string.IsNullOrWhiteSpace(input.CompensationSchemaContractKey);
        var compensation = DefinitionDefaults.CreateCompensationDefinition(compensationKind);
        compensation.DispatchType = compensationDispatchType;
        compensation.OnErrorPolicy = ResolveCompensationOnErrorPolicy(ParseEnum(input.CompensationOnErrorPolicy, OnErrorPolicy.Stop));
        compensation.Configuration = new MessagingTaskConfiguration
        {
            Topic = input.CompensationMessagingTopic.Trim(),
            RoutingScope = NormalizeRoutingScope(input.CompensationMessagingRoutingScope),
            Version = ParseSemanticVersion(input.CompensationMessagingVersion, new SemanticVersion(1, 0, 0)),
            HasSchemaValidation = input.HasCompensationSchemaValidation,
            SchemaBinding = hasSchemaBinding
                ? CreateSchemaBinding(
                    input.CompensationSchemaContractKey,
                    input.CompensationSchemaContractVersion,
                    input.CompensationSchemaRegistryProviderId,
                    input.CompensationSchemaStrictMode,
                    input.HasCompensationSchemaValidation,
                    orchestrationId,
                    defaultSchemaRegistryProviderKey,
                    SchemaContractKind.Command)
                : null,
        };
        compensation.HasExecutionCondition = input.HasCompensationExecutionCondition;
        compensation.ExecutionCondition = input.HasCompensationExecutionCondition
            ? existingCompensation?.ExecutionCondition ?? DefinitionDefaults.CreateExecutionCondition()
            : existingCompensation?.ExecutionCondition;
        compensation.HasTransformation = input.HasCompensationTransformation;
        compensation.Transformation = input.HasCompensationTransformation
            ? existingCompensation?.Transformation ?? DefinitionDefaults.CreateTransformationDefinition()
            : existingCompensation?.Transformation;
        compensation.RetryPolicy = input.HasCompensationRetryPolicy
            ? BuildRetryPolicy(
                input.CompensationRetryStrategyType,
                input.CompensationRetryMaxRetries,
                input.CompensationRetryDelaySeconds,
                input.CompensationRetryableErrorCodes,
                input.CompensationRetryStopOnNonRetryableError)
            : null;
        compensation.TimeoutPolicy = input.HasCompensationTimeoutPolicy
            ? BuildTimeoutPolicy(
                input.CompensationTimeoutSeconds,
                input.CompensationTimeoutBehavior,
                input.CompensationTimeoutFailErrorCode,
                input.CompensationTimeoutWaitSeconds,
                input.CompensationTimeoutAction,
                input.CompensationTimeoutReconcileRetryStrategyType,
                input.CompensationTimeoutReconcileRetries,
                input.CompensationTimeoutReconcileDelaySeconds,
                input.CompensationTimeoutReconcileRetryableErrorCodes,
                input.CompensationTimeoutReconcileStopOnNonRetryableError)
            : null;

        return compensation;
    }

    private static ExecutionCondition BuildExecutionCondition(string expression)
        => new()
        {
            Engine = EngineType.DSL,
            Configuration = new DslConditionConfiguration
            {
                Expression = new Expression(string.IsNullOrWhiteSpace(expression) ? "true" : expression)
            }
        };

    private static TransformationDefinition BuildTransformation(string dsl)
        => string.IsNullOrWhiteSpace(dsl)
            ? null
            : new TransformationDefinition
            {
                Engine = EngineType.DSL,
                Configuration = new DslTransformationConfiguration
                {
                    Dsl = dsl,
                    SourceContextHash = string.Empty,
                    TargetSchemaHash = string.Empty,
                    SemanticDiagnosticsJson = "{}"
                }
            };

    private static string ValidateCompensationTaskConfiguration(
        SaveCompensationTaskRequest request,
        TaskKind kind)
        => kind switch
        {
            TaskKind.Messaging when string.IsNullOrWhiteSpace(request.Topic)
                => "Capture the messaging destination.",
            TaskKind.Http when string.IsNullOrWhiteSpace(request.HttpBaseUrlVariableRef) ||
                               string.IsNullOrWhiteSpace(request.HttpRelativePath)
                => "Capture the HTTP base URL variable and relative path.",
            TaskKind.Http when ParseIntList(request.HttpExpectedStatusCodes, []).Count == 0
                => "Capture at least one valid HTTP status code.",
            TaskKind.Plugin when !Ulid.TryParse(request.PluginId, out _)
                => "Capture a valid plugin id.",
            _ => null
        };

    private static ITaskConfiguration BuildExplicitCompensationTaskConfiguration(
        SaveCompensationTaskRequest request,
        TaskKind kind,
        Id taskId,
        string defaultSchemaRegistryProviderKey)
        => kind switch
        {
            TaskKind.Http => new HttpTaskConfiguration
            {
                BaseUrlVariableRef = request.HttpBaseUrlVariableRef.Trim(),
                RelativePath = request.HttpRelativePath.Trim(),
                Method = string.IsNullOrWhiteSpace(request.HttpMethod)
                    ? "POST"
                    : request.HttpMethod.Trim().ToUpperInvariant(),
                ExpectedStatusCodes = ParseIntList(request.HttpExpectedStatusCodes, [200]),
                AllowSyncResponse = request.HttpAllowSyncResponse,
                HasSchemaValidation = request.HasHttpSchemaValidation,
                SchemaBinding = HasExplicitSchemaBinding(
                    request.HttpSchemaContractKey,
                    request.HasHttpSchemaValidation)
                    ? CreateTaskSchemaBinding(
                        taskId,
                        request.HttpSchemaContractKey,
                        request.HttpSchemaContractVersion,
                        request.HttpSchemaRegistryProviderId,
                        request.HttpSchemaStrictMode,
                        request.HasHttpSchemaValidation,
                        defaultSchemaRegistryProviderKey,
                        SchemaContractKind.CommandRequest)
                    : null
            },
            TaskKind.Plugin => new PluginTaskConfiguration
            {
                PluginId = ParseId(request.PluginId)
            },
            TaskKind.HumanApproval => new HumanApprovalTaskConfiguration(),
            _ => new MessagingTaskConfiguration
            {
                Topic = request.Topic.Trim(),
                RoutingScope = NormalizeRoutingScope(request.RoutingScope),
                Version = ParseSemanticVersion(request.MessagingVersion, new SemanticVersion(1, 0, 0)),
                HasSchemaValidation = request.HasMessagingSchemaValidation,
                SchemaBinding = HasExplicitSchemaBinding(
                    request.MessagingSchemaContractKey,
                    request.HasMessagingSchemaValidation)
                    ? CreateTaskSchemaBinding(
                        taskId,
                        request.MessagingSchemaContractKey,
                        request.MessagingSchemaContractVersion,
                        request.MessagingSchemaRegistryProviderId,
                        request.MessagingSchemaStrictMode,
                        request.HasMessagingSchemaValidation,
                        defaultSchemaRegistryProviderKey,
                        SchemaContractKind.Command)
                    : null,
                HasRequestValidation = request.HasRequestValidation,
                RequestValidation = request.HasRequestValidation
                    ? BuildValidation(request.RequestValidationDsl, request.RequestValidationErrorCode)
                    : null,
                HasResponseValidation = request.HasResponseValidation,
                ResponseValidation = request.HasResponseValidation
                    ? BuildValidation(request.ResponseValidationDsl, request.ResponseValidationErrorCode)
                    : null
            }
        };

    private static bool HasExplicitSchemaBinding(string contractKey, bool validationEnabled)
        => validationEnabled || !string.IsNullOrWhiteSpace(contractKey);

    private static SchemaBinding CreateTaskSchemaBinding(
        Id taskId,
        string contractKey,
        string contractVersion,
        string registryProviderId,
        bool strictMode,
        bool validationEnabled,
        string defaultSchemaRegistryProviderKey,
        SchemaContractKind contractKind)
        => new()
        {
            Id = Id.New(),
            ElementType = ElementType.Task,
            ElementId = taskId,
            ContractId = Id.New(),
            ContractKey = contractKey?.Trim() ?? string.Empty,
            ContractVersion = ParseSemanticVersion(contractVersion, new SemanticVersion(1, 0, 0)),
            RegistryProviderId = ParseId(registryProviderId),
            RegistryProviderKey = defaultSchemaRegistryProviderKey,
            ContractKind = contractKind,
            StrictMode = strictMode,
            IsValidationEnabled = validationEnabled
        };

    private void ValidateRetryPolicy(
        string retriesField,
        int retries,
        string delayField,
        double delaySeconds,
        string retryableErrorCodesField,
        string retryableErrorCodes)
    {
        if (retries < 0)
        {
            ModelState.AddModelError(retriesField, "Retries cannot be negative.");
        }

        if (delaySeconds < 0)
        {
            ModelState.AddModelError(delayField, "Delay cannot be negative.");
        }

        if (retries > 0 && !ParseStringList(retryableErrorCodes).Any())
        {
            ModelState.AddModelError(retryableErrorCodesField, "Capture at least one retryable error code.");
        }
    }

    private void ValidateTimeoutPolicy(
        string timeoutField,
        double timeoutSeconds,
        string timeoutBehavior,
        string waitField,
        double waitSeconds,
        string reconcileRetriesField,
        int reconcileRetries,
        string reconcileDelayField,
        double reconcileDelaySeconds,
        string reconcileRetryableErrorCodesField,
        string reconcileRetryableErrorCodes)
    {
        if (timeoutSeconds <= 0)
        {
            ModelState.AddModelError(timeoutField, "Timeout must be greater than zero.");
        }

        if (waitSeconds <= 0)
        {
            ModelState.AddModelError(waitField, "Wait time must be greater than zero.");
        }

        if (reconcileRetries < 0)
        {
            ModelState.AddModelError(reconcileRetriesField, "Reconcile retries cannot be negative.");
        }

        if (reconcileDelaySeconds < 0)
        {
            ModelState.AddModelError(reconcileDelayField, "Reconcile delay cannot be negative.");
        }

        if (ParseEnum(timeoutBehavior, TimeoutBehavior.Fail) == TimeoutBehavior.Reconcile &&
            reconcileRetries > 0 &&
            !ParseStringList(reconcileRetryableErrorCodes).Any())
        {
            ModelState.AddModelError(reconcileRetryableErrorCodesField, "Capture at least one reconcile retryable error code.");
        }
    }

    private static RetryPolicy BuildRetryPolicy(
        string strategyType,
        int maxRetries,
        double fixedDelaySeconds,
        string retryableErrorCodes,
        bool stopOnNonRetryableError)
    {
        var requestedStrategy = ParseEnum(strategyType, RetryStrategyType.Fixed);

        return new RetryPolicy
        {
            MaxRetries = Math.Max(0, maxRetries),
            StrategyType = requestedStrategy == RetryStrategyType.Fixed ? requestedStrategy : RetryStrategyType.Fixed,
            Strategy = new FixedRetryStrategy
            {
                Delay = Duration.FromSeconds(Math.Max(0, fixedDelaySeconds))
            },
            RetryableErrorCodes = ParseStringList(retryableErrorCodes),
            StopOnNonRetryableError = stopOnNonRetryableError
        };
    }

    private static TimeoutPolicy BuildTimeoutPolicy(
        double timeoutSeconds,
        string timeoutBehavior,
        string failErrorCode,
        double waitSeconds,
        string timeoutAction,
        string reconcileRetryStrategyType,
        int reconcileRetries,
        double reconcileDelaySeconds,
        string reconcileRetryableErrorCodes,
        bool reconcileStopOnNonRetryableError)
    {
        var behavior = ParseEnum(timeoutBehavior, TimeoutBehavior.Fail);
        var action = ParseEnum(timeoutAction, OrchestrationActionOnTimeout.Block);

        return behavior switch
        {
            TimeoutBehavior.Wait => new TimeoutPolicy
            {
                Timeout = Duration.FromSeconds(Math.Max(1, timeoutSeconds)),
                TimeoutBehavior = behavior,
                TimeoutBehaviorPolicy = new WaitTimeoutBehaviorPolicy
                {
                    OrchestrationAction = action,
                    WaitingTime = Duration.FromSeconds(Math.Max(1, waitSeconds))
                }
            },
            TimeoutBehavior.Reconcile => new TimeoutPolicy
            {
                Timeout = Duration.FromSeconds(Math.Max(1, timeoutSeconds)),
                TimeoutBehavior = behavior,
                TimeoutBehaviorPolicy = new ReconcileTimeoutBehaviorPolicy
                {
                    OrchestrationAction = action,
                    RetryPolicy = BuildRetryPolicy(
                        reconcileRetryStrategyType,
                        reconcileRetries,
                        reconcileDelaySeconds,
                        reconcileRetryableErrorCodes,
                        reconcileStopOnNonRetryableError)
                }
            },
            _ => new TimeoutPolicy
            {
                Timeout = Duration.FromSeconds(Math.Max(1, timeoutSeconds)),
                TimeoutBehavior = TimeoutBehavior.Fail,
                TimeoutBehaviorPolicy = new FailTimeoutBehaviorPolicy
                {
                    ErrorCode = string.IsNullOrWhiteSpace(failErrorCode) ? "TIMEOUT" : failErrorCode
                }
            }
        };
    }

    private static TaskKind ResolveCompensationTaskKind(TaskKind requested)
        => requested == TaskKind.Messaging ? requested : TaskKind.Messaging;

    private static TaskDispatchType ResolveCompensationDispatchType(TaskKind kind, TaskDispatchType requested)
    {
        var allowed = kind == TaskKind.Messaging
            ? new[] { TaskDispatchType.FireAndForget }
            : new[] { TaskDispatchType.FireAndForget };

        return allowed.Contains(requested) ? requested : allowed[0];
    }

    private static OnErrorPolicy ResolveCompensationOnErrorPolicy(OnErrorPolicy requested)
        => requested == OnErrorPolicy.Continue ? OnErrorPolicy.Continue : OnErrorPolicy.Stop;

    private static string ResolveTimeoutAction(TimeoutPolicy timeoutPolicy)
        => timeoutPolicy?.TimeoutBehaviorPolicy switch
        {
            WaitTimeoutBehaviorPolicy wait => wait.OrchestrationAction.ToString(),
            ReconcileTimeoutBehaviorPolicy reconcile => reconcile.OrchestrationAction.ToString(),
            _ => OrchestrationActionOnTimeout.Block.ToString()
        };

    private static string ResolveTimeoutFailErrorCode(TimeoutPolicy timeoutPolicy)
        => timeoutPolicy?.TimeoutBehaviorPolicy is FailTimeoutBehaviorPolicy fail && !string.IsNullOrWhiteSpace(fail.ErrorCode)
            ? fail.ErrorCode
            : "TIMEOUT";

    private static double ResolveTimeoutWaitSeconds(TimeoutPolicy timeoutPolicy)
        => timeoutPolicy?.TimeoutBehaviorPolicy is WaitTimeoutBehaviorPolicy wait
            ? wait.WaitingTime.Value.TotalSeconds
            : 15d;

    private static string ResolveTimeoutReconcileRetryStrategyType(TimeoutPolicy timeoutPolicy)
        => timeoutPolicy?.TimeoutBehaviorPolicy is ReconcileTimeoutBehaviorPolicy reconcile
            ? reconcile.RetryPolicy?.StrategyType.ToString() ?? RetryStrategyType.Fixed.ToString()
            : RetryStrategyType.Fixed.ToString();

    private static int ResolveTimeoutReconcileRetries(TimeoutPolicy timeoutPolicy)
        => timeoutPolicy?.TimeoutBehaviorPolicy is ReconcileTimeoutBehaviorPolicy reconcile
            ? reconcile.RetryPolicy?.MaxRetries ?? 0
            : 3;

    private static double ResolveTimeoutReconcileDelaySeconds(TimeoutPolicy timeoutPolicy)
        => timeoutPolicy?.TimeoutBehaviorPolicy is ReconcileTimeoutBehaviorPolicy reconcile
            ? (reconcile.RetryPolicy?.Strategy as FixedRetryStrategy)?.Delay.Value.TotalSeconds ?? 5d
            : 5d;

    private static string ResolveTimeoutReconcileRetryableErrorCodes(TimeoutPolicy timeoutPolicy)
        => timeoutPolicy?.TimeoutBehaviorPolicy is ReconcileTimeoutBehaviorPolicy reconcile
            ? string.Join(',', reconcile.RetryPolicy?.RetryableErrorCodes ?? new List<string>())
            : string.Empty;

    private static bool ResolveTimeoutReconcileStopOnNonRetryableError(TimeoutPolicy timeoutPolicy)
        => timeoutPolicy?.TimeoutBehaviorPolicy is ReconcileTimeoutBehaviorPolicy reconcile &&
           (reconcile.RetryPolicy?.StopOnNonRetryableError ?? false);

    private static SchemaBinding CreateSchemaBinding(
        string contractKey,
        string contractVersion,
        string registryProviderId,
        bool strictMode,
        bool isValidationEnabled,
        string orchestrationId,
        string defaultSchemaRegistryProviderKey,
        SchemaContractKind contractKind = SchemaContractKind.Event)
    {
        return new SchemaBinding
        {
            Id = Id.New(),
            ElementType = ElementType.Orchestration,
            ElementId = ParseId(orchestrationId),
            ContractId = Id.New(),
            ContractKey = contractKey.Trim(),
            ContractVersion = ParseSemanticVersion(contractVersion, new SemanticVersion(1, 0, 0)),
            RegistryProviderId = ParseId(registryProviderId),
            RegistryProviderKey = defaultSchemaRegistryProviderKey,
            ContractKind = contractKind,
            StrictMode = strictMode,
            IsValidationEnabled = isValidationEnabled,
        };
    }

    private static string NormalizeProviderKey(string providerKey)
        => string.IsNullOrWhiteSpace(providerKey) ? "knowl" : providerKey.Trim();

    private static TriggerType ResolveTriggerType(TriggerType requested)
        => requested == TriggerType.Event ? requested : TriggerType.Event;

    private static TEnum ParseEnum<TEnum>(string value, TEnum fallback)
        where TEnum : struct, Enum
    {
        return Enum.TryParse<TEnum>(value, true, out var parsed) ? parsed : fallback;
    }

    private static SemanticVersion ParseSemanticVersion(string value, SemanticVersion fallback)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return fallback;
        }

        var parts = value.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length != 3)
        {
            return fallback;
        }

        if (!int.TryParse(parts[0], out var major) || !int.TryParse(parts[1], out var minor) || !int.TryParse(parts[2], out var patch))
        {
            return fallback;
        }

        return new SemanticVersion(Math.Max(0, major), Math.Max(0, minor), Math.Max(0, patch));
    }

    private static void RemoveTaskGate(CompensationTaskDefinition task, DeleteGateRequest request)
    {
        if (string.Equals(request.GateType, "condition", StringComparison.OrdinalIgnoreCase))
        {
            task.ExecutionCondition = null;
            task.HasExecutionCondition = false;
        }
        else if (string.Equals(request.GateType, "transformation", StringComparison.OrdinalIgnoreCase))
        {
            task.Transformation = null;
            task.HasTransformation = false;
        }
        else
        {
            RemoveValidationGate(task.Configuration, request);
        }
    }

    private static void RemoveValidationGate(ITaskConfiguration configuration, DeleteGateRequest request)
    {
        if (configuration is MessagingTaskConfiguration messaging)
        {
            if (request.GateType.Contains("schema", StringComparison.OrdinalIgnoreCase))
            {
                messaging.HasSchemaValidation = false;
                if (messaging.SchemaBinding is not null)
                    messaging.SchemaBinding.IsValidationEnabled = false;
                return;
            }

            if (string.Equals(request.Phase, "Response", StringComparison.OrdinalIgnoreCase))
            {
                messaging.HasResponseValidation = false;
                messaging.ResponseValidation = null;
                return;
            }

            messaging.HasRequestValidation = false;
            messaging.RequestValidation = null;
        }
        else if (configuration is HttpTaskConfiguration http &&
                 request.GateType.Contains("schema", StringComparison.OrdinalIgnoreCase))
        {
            http.HasSchemaValidation = false;
            if (http.SchemaBinding is not null)
                http.SchemaBinding.IsValidationEnabled = false;
        }
    }

    private static string RoadmapElementId(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        if (value.StartsWith("parallel-group-", StringComparison.OrdinalIgnoreCase))
            return value["parallel-group-".Length..];
        var separator = value.IndexOf('-');
        return separator < 0 ? value : value[(separator + 1)..];
    }

    private static Id ParseId(string value)
    {
        return Ulid.TryParse(value, out var parsed)
            ? new Id(parsed)
            : Id.New();
    }

    private static List<string> ParseStringList(string value)
    {
        return string.IsNullOrWhiteSpace(value)
            ? new List<string>()
            : value
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
    }

    private static List<int> ParseIntList(string value, IEnumerable<int> fallback)
    {
        var parsed = string.IsNullOrWhiteSpace(value)
            ? []
            : value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(item => int.TryParse(item, out var number) ? number : 0)
                .Where(number => number is >= 100 and <= 599)
                .Distinct()
                .ToList();
        return parsed.Count > 0 ? parsed : fallback.Distinct().ToList();
    }

    public sealed class CreateStageInput
    {
        public string StageId { get; set; } = string.Empty;

        [Required]
        [RegularExpression(@"^[A-Za-z][A-Za-z0-9]*(?:[._][A-Za-z0-9]+)*$", ErrorMessage = "Use letters or numbers separated by dot or underscore, starting with a letter.")]
        public string Key { get; set; } = string.Empty;

        [Required]
        public string Name { get; set; } = string.Empty;

        public string Description { get; set; } = string.Empty;

        public bool HasExecutionCondition { get; set; }
    }

    public sealed class UpsertTriggerInput
    {
        public string TriggerId { get; set; } = string.Empty;

        [Required]
        [RegularExpression(@"^[A-Za-z][A-Za-z0-9]*(?:[._][A-Za-z0-9]+)*$", ErrorMessage = "Use letters or numbers separated by dot or underscore, starting with a letter.")]
        public string Key { get; set; } = string.Empty;

        [Required]
        public string TriggerType { get; set; } = Krackend.Sagas.Orchestrations.Abstractions.Primitives.TriggerType.Event.ToString();

        public string Description { get; set; } = string.Empty;

        public bool IsEnabled { get; set; } = true;

        [Required]
        [MaxLength(512)]
        public string EventTopic { get; set; } = string.Empty;

        [RegularExpression(@"^\d+\.\d+\.\d+$", ErrorMessage = "Use semantic version format, for example 1.0.0.")]
        public string EventVersion { get; set; } = "1.0.0";

        public bool HasEventSchemaValidation { get; set; }

        public string EventSchemaContractKey { get; set; } = string.Empty;

        [RegularExpression(@"^\d+\.\d+\.\d+$", ErrorMessage = "Use semantic version format, for example 1.0.0.")]
        public string EventSchemaContractVersion { get; set; } = "1.0.0";

        public string EventSchemaRegistryProviderId { get; set; } = string.Empty;

        public bool EventSchemaStrictMode { get; set; }

        public bool HasEventValidation { get; set; }

        public string EventValidationDsl { get; set; } = string.Empty;

        public string EventValidationErrorCode { get; set; } = "TriggerValidationFailed";

        public bool HasCompensation { get; set; }

        [Required]
        public string CompensationKind { get; set; } = TaskKind.Messaging.ToString();

        [Required]
        public string CompensationDispatchType { get; set; } = TaskDispatchType.FireAndForget.ToString();

        [Required]
        public string CompensationOnErrorPolicy { get; set; } = OnErrorPolicy.Stop.ToString();

        [MaxLength(512)]
        public string CompensationMessagingTopic { get; set; } = string.Empty;

        [MaxLength(256)]
        public string CompensationMessagingRoutingScope { get; set; } = string.Empty;

        [RegularExpression(@"^\d+\.\d+\.\d+$", ErrorMessage = "Use semantic version format, for example 1.0.0.")]
        public string CompensationMessagingVersion { get; set; } = "1.0.0";

        public bool HasCompensationSchemaValidation { get; set; }

        public string CompensationSchemaContractKey { get; set; } = string.Empty;

        [RegularExpression(@"^\d+\.\d+\.\d+$", ErrorMessage = "Use semantic version format, for example 1.0.0.")]
        public string CompensationSchemaContractVersion { get; set; } = "1.0.0";

        public string CompensationSchemaRegistryProviderId { get; set; } = string.Empty;

        public bool CompensationSchemaStrictMode { get; set; }

        public bool HasCompensationExecutionCondition { get; set; }

        public string CompensationConditionDslExpression { get; set; } = "true";

        public bool HasCompensationTransformation { get; set; }

        public string CompensationTransformationDsl { get; set; } = string.Empty;

        public bool HasCompensationRetryPolicy { get; set; }

        [Required]
        public string CompensationRetryStrategyType { get; set; } = RetryStrategyType.Fixed.ToString();

        public int CompensationRetryMaxRetries { get; set; } = 0;

        public double CompensationRetryDelaySeconds { get; set; } = 1;

        public string CompensationRetryableErrorCodes { get; set; } = string.Empty;

        public bool CompensationRetryStopOnNonRetryableError { get; set; }

        public bool HasCompensationTimeoutPolicy { get; set; }

        public double CompensationTimeoutSeconds { get; set; } = 30;

        [Required]
        public string CompensationTimeoutBehavior { get; set; } = TimeoutBehavior.Fail.ToString();

        public string CompensationTimeoutFailErrorCode { get; set; } = "TIMEOUT";

        public double CompensationTimeoutWaitSeconds { get; set; } = 15;

        [Required]
        public string CompensationTimeoutAction { get; set; } = OrchestrationActionOnTimeout.Block.ToString();

        [Required]
        public string CompensationTimeoutReconcileRetryStrategyType { get; set; } = RetryStrategyType.Fixed.ToString();

        public int CompensationTimeoutReconcileRetries { get; set; } = 3;

        public double CompensationTimeoutReconcileDelaySeconds { get; set; } = 5;

        public string CompensationTimeoutReconcileRetryableErrorCodes { get; set; } = string.Empty;

        public bool CompensationTimeoutReconcileStopOnNonRetryableError { get; set; }
    }

    /// <summary>
    /// Represents reorder request payload for stage drag and drop.
    /// </summary>
    public sealed class ReorderStagesRequest
    {
        /// <summary>
        /// Gets or sets version identifier.
        /// </summary>
        public string VersionId { get; set; } = string.Empty;

        /// <summary>
        /// Gets or sets ordered stage identifiers.
        /// </summary>
        public List<string> StageIds { get; set; } = new();
    }

    public sealed class SaveStageRequest
    {
        public string VersionId { get; set; } = string.Empty;
        public string StageId { get; set; } = string.Empty;
        public string Key { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string Description { get; set; } = string.Empty;
        public bool IsEnabled { get; set; } = true;
        public bool HasExecutionCondition { get; set; }
        public string ConditionExpression { get; set; } = "true";
    }

    public sealed class SaveStageRouteRequest
    {
        public string RouteId { get; set; } = string.Empty;
        public string Source { get; set; } = string.Empty;
        public string TargetStageId { get; set; } = string.Empty;
        public string ConditionExpression { get; set; } = "true";
    }

    public sealed class DeleteStageRouteRequest
    {
        public string RouteId { get; set; } = string.Empty;
    }

    public sealed class ReorderCompensationStagesRequest
    {
        public string OrchestrationId { get; set; } = string.Empty;
        public string VersionId { get; set; } = string.Empty;
        public List<string> StageIds { get; set; } = new();
        public List<ReorderCompensationStageItem> Items { get; set; } = new();
    }

    public sealed class ReorderCompensationStageItem
    {
        public string StageId { get; set; } = string.Empty;
        public string InsertBeforeForwardStageId { get; set; } = string.Empty;
    }

    public sealed class ActivateCompensationAnchorRequest
    {
        public string OrchestrationId { get; set; } = string.Empty;
        public string VersionId { get; set; } = string.Empty;
        public string ForwardNodeId { get; set; } = string.Empty;
    }

    public sealed class MoveCompensationTaskRequest
    {
        public string OrchestrationId { get; set; } = string.Empty;
        public string VersionId { get; set; } = string.Empty;
        public string TaskId { get; set; } = string.Empty;
        public string TargetStageId { get; set; } = string.Empty;
        public string TargetTaskId { get; set; } = string.Empty;
        public string ParallelGroupId { get; set; } = string.Empty;
        public string InsertBeforeForwardTaskId { get; set; } = string.Empty;
        public bool Before { get; set; }
    }

    public sealed class ReorderCompensationTasksRequest
    {
        public string OrchestrationId { get; set; } = string.Empty;
        public string VersionId { get; set; } = string.Empty;
        public string StageId { get; set; } = string.Empty;
        public List<ReorderCompensationTaskItem> Items { get; set; } = new();
        public List<ReorderCompensationGroupItem> Groups { get; set; } = new();
    }

    public sealed class ReorderCompensationTaskItem
    {
        public string TaskId { get; set; } = string.Empty;
        public string ParallelGroupId { get; set; } = string.Empty;
        public string InsertBeforeForwardTaskId { get; set; } = string.Empty;
    }

    public sealed class ReorderCompensationGroupItem
    {
        public string GroupId { get; set; } = string.Empty;
        public int Order { get; set; }
        public string InsertBeforeForwardTaskId { get; set; } = string.Empty;
    }

    public sealed class SaveCompensationStageRequest
    {
        public string OrchestrationId { get; set; } = string.Empty;
        public string VersionId { get; set; } = string.Empty;
        public string StageId { get; set; } = string.Empty;
        public string Key { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string Description { get; set; } = string.Empty;
        public string InsertBeforeForwardStageId { get; set; } = string.Empty;
        public bool IsEnabled { get; set; } = true;
        public bool HasExecutionCondition { get; set; }
        public string ConditionExpression { get; set; } = "true";
    }

    public sealed class SaveCompensationTaskRequest
    {
        public string OrchestrationId { get; set; } = string.Empty;
        public string VersionId { get; set; } = string.Empty;
        public string StageId { get; set; } = string.Empty;
        public string TaskId { get; set; } = string.Empty;
        public string Key { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string Notes { get; set; } = string.Empty;
        public string TaskKind { get; set; } = nameof(Krackend.Sagas.Orchestrations.Abstractions.Primitives.TaskKind.Messaging);
        public string DispatchType { get; set; } = nameof(TaskDispatchType.FireAndForget);
        public string Topic { get; set; } = string.Empty;
        [MaxLength(256)]
        public string RoutingScope { get; set; } = string.Empty;
        public string MessagingVersion { get; set; } = "1.0.0";
        public bool HasMessagingSchemaValidation { get; set; }
        public string MessagingSchemaContractKey { get; set; } = string.Empty;
        public string MessagingSchemaContractVersion { get; set; } = "1.0.0";
        public string MessagingSchemaRegistryProviderId { get; set; } = string.Empty;
        public bool MessagingSchemaStrictMode { get; set; }
        public string HttpBaseUrlVariableRef { get; set; } = string.Empty;
        public string HttpRelativePath { get; set; } = string.Empty;
        public string HttpMethod { get; set; } = "POST";
        public string HttpExpectedStatusCodes { get; set; } = "200";
        public bool HttpAllowSyncResponse { get; set; }
        public bool HasHttpSchemaValidation { get; set; }
        public string HttpSchemaContractKey { get; set; } = string.Empty;
        public string HttpSchemaContractVersion { get; set; } = "1.0.0";
        public string HttpSchemaRegistryProviderId { get; set; } = string.Empty;
        public bool HttpSchemaStrictMode { get; set; }
        public string PluginId { get; set; } = string.Empty;
        public string ParallelGroupId { get; set; } = string.Empty;
        public string InsertBeforeForwardTaskId { get; set; } = string.Empty;
        public string OnErrorPolicy { get; set; } = "Stop";
        public bool IsEnabled { get; set; } = true;
        public bool HasExecutionCondition { get; set; }
        public string ConditionExpression { get; set; } = "true";
        public bool HasTransformation { get; set; }
        public string TransformationDsl { get; set; } = string.Empty;
        public bool HasRequestValidation { get; set; }
        public string RequestValidationDsl { get; set; } = string.Empty;
        public string RequestValidationErrorCode { get; set; } = "RequestValidationFailed";
        public bool HasResponseValidation { get; set; }
        public string ResponseValidationDsl { get; set; } = string.Empty;
        public string ResponseValidationErrorCode { get; set; } = "ResponseValidationFailed";
        public bool HasRetryPolicy { get; set; }
        public int RetryMaxRetries { get; set; }
        public double RetryDelaySeconds { get; set; } = 1;
        public string RetryableErrorCodes { get; set; } = string.Empty;
        public bool RetryStopOnNonRetryableError { get; set; }
        public bool HasTimeoutPolicy { get; set; }
        public double TimeoutSeconds { get; set; } = 30;
        public string TimeoutBehavior { get; set; } = "Fail";
        public string TimeoutFailErrorCode { get; set; } = "TIMEOUT";
        public double TimeoutWaitSeconds { get; set; } = 15;
        public string TimeoutAction { get; set; } = "Block";
        public int TimeoutReconcileRetries { get; set; } = 3;
        public double TimeoutReconcileDelaySeconds { get; set; } = 5;
        public string TimeoutReconcileRetryableErrorCodes { get; set; } = string.Empty;
        public List<string> Relations { get; set; } = new();
        public string ActivationPolicy { get; set; } = nameof(CompensationActivationPolicy.AnyCompleted);
    }

    public sealed class SaveCompensationParallelGroupRequest
    {
        public string OrchestrationId { get; set; } = string.Empty;
        public string VersionId { get; set; } = string.Empty;
        public string StageId { get; set; } = string.Empty;
        public string GroupId { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string ForwardParallelGroupId { get; set; } = string.Empty;
        public string InsertBeforeForwardTaskId { get; set; } = string.Empty;
        public string JoinPolicy { get; set; } = nameof(ParallelJoinPolicy.WaitAll);
        public int? MaxParallelAgents { get; set; }
    }

    public sealed class SaveCompensationBranchRequest
    {
        public string OrchestrationId { get; set; } = string.Empty;
        public string VersionId { get; set; } = string.Empty;
        public string StageId { get; set; } = string.Empty;
        public string BranchId { get; set; } = string.Empty;
        public string Source { get; set; } = string.Empty;
        public string TargetStageId { get; set; } = string.Empty;
        public string ConditionExpression { get; set; } = "true";
    }

    public sealed class DeleteCompensationElementRequest
    {
        public string OrchestrationId { get; set; } = string.Empty;
        public string VersionId { get; set; } = string.Empty;
        public string ElementType { get; set; } = string.Empty;
        public string ElementId { get; set; } = string.Empty;
    }

    public sealed class DeleteGateRequest
    {
        public string OrchestrationId { get; set; } = string.Empty;
        public string VersionId { get; set; } = string.Empty;
        public string View { get; set; } = "forward";
        public string GateType { get; set; } = string.Empty;
        public string GateId { get; set; } = string.Empty;
        public string OwnerId { get; set; } = string.Empty;
        public string StageId { get; set; } = string.Empty;
        public string Phase { get; set; } = string.Empty;
    }

    /// <summary>
    /// Represents toggle payload for trigger enabled state.
    /// </summary>
    public sealed class SetTriggerEnabledRequest
    {
        /// <summary>
        /// Gets or sets trigger identifier.
        /// </summary>
        public string TriggerId { get; set; } = string.Empty;

        /// <summary>
        /// Gets or sets enabled state.
        /// </summary>
        public bool IsEnabled { get; set; }
    }

    /// <summary>
    /// Represents toggle payload for stage enabled state.
    /// </summary>
    public sealed class SetStageEnabledRequest
    {
        /// <summary>
        /// Gets or sets stage identifier.
        /// </summary>
        public string StageId { get; set; } = string.Empty;

        /// <summary>
        /// Gets or sets enabled state.
        /// </summary>
        public bool IsEnabled { get; set; }
    }

}
