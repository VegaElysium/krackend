using System.Security.Claims;
using Krackend.Sagas.Orchestrations.ControlPlane.Auditing;
using Krackend.Sagas.Orchestrations.ControlPlane.Api.Auditing;
using CPDesign = Krackend.Sagas.Orchestrations.ControlPlane.Application.Design;
using DesignPagedSettings = Krackend.Sagas.Orchestrations.ControlPlane.Application.Design.ApplicationPagedSettings;
using CPDistribution = Krackend.Sagas.Orchestrations.ControlPlane.Application.Distribution;
using DistributionPagedSettings = Krackend.Sagas.Orchestrations.ControlPlane.Application.Distribution.ApplicationPagedSettings;
using CPSecurity = Krackend.Sagas.Orchestrations.ControlPlane.Application.Security;
using SecurityPagedSettings = Krackend.Sagas.Orchestrations.ControlPlane.Application.Security.ApplicationPagedSettings;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Krackend.Sagas.Orchestrations.ControlPlane.Api;

/// <summary>
/// Maps optional REST API endpoints for Control Plane design, distribution, and security workflows.
/// </summary>
public static class EndpointRouteBuilderExtensions
{
    /// <summary>
    /// Maps the Control Plane REST API using the default route prefix.
    /// </summary>
    public static IEndpointRouteBuilder MapKrackendOrchestrationsControlPlaneApi(this IEndpointRouteBuilder endpoints)
        => MapKrackendOrchestrationsControlPlaneApi(endpoints, null);

    /// <summary>
    /// Maps the Control Plane REST API.
    /// </summary>
    public static IEndpointRouteBuilder MapKrackendOrchestrationsControlPlaneApi(
        this IEndpointRouteBuilder endpoints,
        Action<ControlPlaneRestApiOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        var options = new ControlPlaneRestApiOptions();
        configure?.Invoke(options);

        var group = endpoints
            .MapGroup(NormalizePrefix(options.RoutePrefix))
            .WithTags("Krackend Control Plane API");

        group.AddEndpointFilter(async (context, next) =>
        {
            try { return await next(context); }
            catch (BadHttpRequestException exception) when (exception.StatusCode == StatusCodes.Status403Forbidden)
            { return Results.StatusCode(StatusCodes.Status403Forbidden); }
        });
        var auditFilter = new ControlPlaneOperationAuditFilter();
        group.AddEndpointFilter(auditFilter.InvokeAsync);

        if (!string.IsNullOrWhiteSpace(options.AuthorizationPolicy))
        {
            group.RequireAuthorization(options.AuthorizationPolicy);
        }

        group.MapGet("/health", () => Results.Ok(new { status = "Healthy" }));
        var auditGroup = RequireConnectionPolicy(group.MapGroup(string.Empty), options.Authorization.SecurityManagePolicy);
        auditGroup.MapGet("/audit/operations", async (int take, [FromServices] IOperationAuditStore store, CancellationToken cancellationToken)
            => Results.Ok(await store.ReadRecentAsync(take <= 0 ? 25 : take, cancellationToken)));
        auditGroup.MapGet("/audit/operations/verify", async ([FromServices] IOperationAuditStore store, CancellationToken cancellationToken)
            => Results.Ok(new { valid = await store.VerifyChainAsync(cancellationToken) }));
        auditGroup.MapGet("/audit/correlated", async (int? take, string actorId, Guid? correlationId,
            HttpContext http, [FromServices] IOperationAuditStore store, CancellationToken cancellationToken) =>
        {
            var count = take ?? 25;
            if (count is < 1 or > 100 || correlationId == Guid.Empty ||
                actorId is not null && (string.IsNullOrWhiteSpace(actorId) || actorId.Length > 128 || actorId.Any(char.IsControl)))
                return Results.BadRequest();
            var identity = http.RequestServices.GetService<IIdentityAuditSource>();
            return Results.Ok(await new CorrelatedAuditQuery(store, identity).ReadAsync(
                count, actorId, correlationId, cancellationToken));
        });
        MapSecurity(group, options);
        MapDesign(group, options);
        MapDistribution(group, options);

        return endpoints;
    }

    private static void MapSecurity(RouteGroupBuilder group, ControlPlaneRestApiOptions options)
    {
        var readGroup = RequirePolicy(group.MapGroup(string.Empty), options.Authorization.ReadPolicy);
        var manageGroup = RequirePolicy(group.MapGroup(string.Empty), options.Authorization.SecurityManagePolicy);

        readGroup.MapGet("/security/teams", async (
            [FromServices] CPSecurity.ITeamApplicationService service,
            int pageNumber,
            int pageSize,
            string searchText,
            CancellationToken cancellationToken)
            => Results.Ok(await service.GetAll(
                new CPSecurity.GetTeamsQuery(
                    SecurityPaged(options, pageNumber, pageSize),
                    searchText ?? string.Empty),
                cancellationToken)));

        manageGroup.MapPost("/security/teams", async (
            CPSecurity.UpsertTeamCommand command,
            ClaimsPrincipal user,
            [FromServices] CPSecurity.ITeamApplicationService service,
            CancellationToken cancellationToken)
            => ApiEndpointResults.Created(await service.Upsert(command with { Actor = NormalizeActor(command.Actor, user) }, cancellationToken)));

        manageGroup.MapPut("/security/teams/{teamId}", async (
            string teamId,
            CPSecurity.UpsertTeamCommand command,
            ClaimsPrincipal user,
            [FromServices] CPSecurity.ITeamApplicationService service,
            CancellationToken cancellationToken)
            => ApiEndpointResults.Created(await service.Upsert(
                command with { TeamId = teamId, Actor = NormalizeActor(command.Actor, user) },
                cancellationToken)));

        manageGroup.MapPost("/security/teams/{teamId}/status", async (
            string teamId,
            SetActiveRequest request,
            ClaimsPrincipal user,
            [FromServices] CPSecurity.ITeamApplicationService service,
            CancellationToken cancellationToken)
            => await ExecuteStatusChange(() => service.SetIsActive(
                new CPSecurity.SetTeamIsActiveCommand(teamId, request.IsActive, NormalizeActor(request, user)),
                cancellationToken)));

        readGroup.MapGet("/security/teams/{teamId}/members", async (
            string teamId,
            [FromServices] CPSecurity.ITeamApplicationService service,
            CancellationToken cancellationToken)
            => Results.Ok(await service.GetMembers(new CPSecurity.GetTeamMembersQuery(teamId), cancellationToken)));

        manageGroup.MapPost("/security/teams/{teamId}/members", async (
            string teamId,
            AddTeamMemberRequest request,
            [FromServices] CPSecurity.ITeamApplicationService service,
            CancellationToken cancellationToken)
            => ApiEndpointResults.Ok(await service.AddMember(
                new CPSecurity.AddTeamMemberCommand(teamId, request.ExternalUserId, request.DisplayName),
                cancellationToken)));

        manageGroup.MapDelete("/security/teams/{teamId}/members/{externalUserId}", async (
            string teamId,
            string externalUserId,
            [FromServices] CPSecurity.ITeamApplicationService service,
            CancellationToken cancellationToken)
            => ApiEndpointResults.NoContentOrNotFound(
                await service.RemoveMember(new CPSecurity.RemoveTeamMemberCommand(teamId, externalUserId), cancellationToken),
                "Team member was not removed."));
    }

    private static void MapDesign(RouteGroupBuilder group, ControlPlaneRestApiOptions options)
    {
        var readGroup = RequirePolicy(group.MapGroup(string.Empty), options.Authorization.ReadPolicy);
        var writeGroup = RequirePolicy(group.MapGroup(string.Empty), options.Authorization.DesignWritePolicy);

        readGroup.MapGet("/design/domains", async (
            [FromServices] CPDesign.IDomainApplicationService service,
            int pageNumber,
            int pageSize,
            string searchText,
            CancellationToken cancellationToken)
            => Results.Ok(await service.GetAll(
                new CPDesign.GetDomainsQuery(DesignPaged(options, pageNumber, pageSize), searchText ?? string.Empty),
                cancellationToken)));

        readGroup.MapGet("/design/domains/{domainId}", async (
            string domainId,
            [FromServices] CPDesign.IDomainApplicationService service,
            CancellationToken cancellationToken)
            => Results.Ok(await service.GetById(new CPDesign.GetDomainByIdQuery(domainId), cancellationToken)));

        writeGroup.MapPost("/design/domains", async (
            CPDesign.UpsertDomainCommand command,
            [FromServices] CPDesign.IDomainApplicationService service,
            CancellationToken cancellationToken)
            => ApiEndpointResults.Created(await service.Upsert(command, cancellationToken)));

        writeGroup.MapPost("/design/domains/{domainId}/status", async (
            string domainId,
            SetActiveRequest request,
            [FromServices] CPDesign.IDomainApplicationService service,
            CancellationToken cancellationToken)
            => ApiEndpointResults.Ok(await service.SetIsActive(
                new CPDesign.SetDomainIsActiveCommand(domainId, request.IsActive),
                cancellationToken)));

        readGroup.MapGet("/design/metadata", async (
            [FromServices] CPDesign.IMetadataDescriptorApplicationService service,
            int pageNumber,
            int pageSize,
            string searchText,
            CancellationToken cancellationToken)
            => Results.Ok(await service.GetAll(
                new CPDesign.GetMetadataDescriptorsQuery(DesignPaged(options, pageNumber, pageSize), searchText ?? string.Empty),
                cancellationToken)));

        readGroup.MapGet("/design/metadata/{metadataDescriptorId}", async (
            string metadataDescriptorId,
            [FromServices] CPDesign.IMetadataDescriptorApplicationService service,
            CancellationToken cancellationToken)
            => Results.Ok(await service.GetById(new CPDesign.GetMetadataDescriptorByIdQuery(metadataDescriptorId), cancellationToken)));

        writeGroup.MapPost("/design/metadata", async (
            CPDesign.UpsertMetadataDescriptorCommand command,
            [FromServices] CPDesign.IMetadataDescriptorApplicationService service,
            CancellationToken cancellationToken)
            => ApiEndpointResults.Created(await service.Upsert(command, cancellationToken)));

        writeGroup.MapPut("/design/metadata/{metadataDescriptorId}", async (
            string metadataDescriptorId,
            CPDesign.UpsertMetadataDescriptorCommand command,
            [FromServices] CPDesign.IMetadataDescriptorApplicationService service,
            CancellationToken cancellationToken)
            => ApiEndpointResults.Created(await service.Upsert(
                command with { Id = metadataDescriptorId },
                cancellationToken)));

        writeGroup.MapDelete("/design/metadata/{metadataDescriptorId}", async (
            string metadataDescriptorId,
            [FromServices] CPDesign.IMetadataDescriptorApplicationService service,
            CancellationToken cancellationToken)
            => ApiEndpointResults.Ok(await service.Delete(
                new CPDesign.DeleteMetadataDescriptorCommand(metadataDescriptorId),
                cancellationToken)));

        readGroup.MapGet("/design/orchestrations", async (
            [FromServices] CPDesign.IOrchestrationApplicationService service,
            int pageNumber,
            int pageSize,
            CancellationToken cancellationToken)
            => Results.Ok(await service.GetAll(
                new CPDesign.GetOrchestrationDefinitionsQuery(DesignPaged(options, pageNumber, pageSize)),
                cancellationToken)));

        readGroup.MapGet("/design/orchestrations/{orchestrationId}", async (
            string orchestrationId,
            [FromServices] CPDesign.IOrchestrationApplicationService service,
            CancellationToken cancellationToken)
            => Results.Ok(await service.GetById(new CPDesign.GetOrchestrationDefinitionByIdQuery(orchestrationId), cancellationToken)));

        writeGroup.MapPost("/design/orchestrations", async (
            CPDesign.CreateOrchestrationDefinitionCommand command,
            ClaimsPrincipal user,
            [FromServices] CPDesign.IOrchestrationApplicationService service,
            CancellationToken cancellationToken)
            => ApiEndpointResults.Created(await service.Create(command with { CreatedBy = NormalizeActor(command.CreatedBy, user) }, cancellationToken)));

        writeGroup.MapPut("/design/orchestrations/{orchestrationId}", async (
            string orchestrationId,
            CPDesign.UpdateOrchestrationDefinitionCommand command,
            ClaimsPrincipal user,
            [FromServices] CPDesign.IOrchestrationApplicationService service,
            CancellationToken cancellationToken)
            => ApiEndpointResults.Ok(await service.Update(
                command with { Id = orchestrationId, UpdatedBy = NormalizeActor(command.UpdatedBy, user) },
                cancellationToken)));

        writeGroup.MapPost("/design/orchestrations/{orchestrationId}/activate", async (
            string orchestrationId,
            ClaimsPrincipal user,
            [FromServices] CPDesign.IOrchestrationApplicationService service,
            CancellationToken cancellationToken)
            => await ExecuteStatusChange(() => service.Activate(new CPDesign.ActivateOrchestrationDefinitionCommand(
                orchestrationId, NormalizeActor((ActorRequest)null, user)), cancellationToken)));

        writeGroup.MapPost("/design/orchestrations/{orchestrationId}/deactivate", async (
            string orchestrationId,
            ClaimsPrincipal user,
            [FromServices] CPDesign.IOrchestrationApplicationService service,
            CancellationToken cancellationToken)
            => await ExecuteStatusChange(() => service.Deactivate(new CPDesign.DeactivateOrchestrationDefinitionCommand(
                orchestrationId, NormalizeActor((ActorRequest)null, user)), cancellationToken)));

        readGroup.MapGet("/design/orchestrations/{orchestrationId}/versions", async (
            string orchestrationId,
            [FromServices] CPDesign.IOrchestrationVersionApplicationService service,
            int pageNumber,
            int pageSize,
            CancellationToken cancellationToken)
            => Results.Ok(await service.GetAll(
                new CPDesign.GetOrchestrationVersionsQuery(orchestrationId, DesignPaged(options, pageNumber, pageSize)),
                cancellationToken)));

        writeGroup.MapPost("/design/orchestrations/{orchestrationId}/versions", async (
            string orchestrationId,
            CPDesign.CreateOrchestrationVersionCommand command,
            ClaimsPrincipal user,
            [FromServices] CPDesign.IOrchestrationVersionApplicationService service,
            CancellationToken cancellationToken)
            => ApiEndpointResults.Created(await service.Create(
                command with { OrchestrationDefinitionId = orchestrationId, CreatedBy = NormalizeActor(command.CreatedBy, user) },
                cancellationToken)));

        readGroup.MapGet("/design/versions/{versionId}", async (
            string versionId,
            [FromServices] CPDesign.IOrchestrationVersionApplicationService service,
            CancellationToken cancellationToken)
            => Results.Ok(await service.GetById(new CPDesign.GetOrchestrationVersionByIdQuery(versionId), cancellationToken)));

        writeGroup.MapPut("/design/versions/{versionId}", async (
            string versionId,
            CPDesign.UpdateOrchestrationVersionCommand command,
            ClaimsPrincipal user,
            [FromServices] CPDesign.IOrchestrationVersionApplicationService service,
            CancellationToken cancellationToken)
            => ApiEndpointResults.Ok(await service.Update(
                command with { Id = versionId, UpdatedBy = NormalizeActor(command.UpdatedBy, user) },
                cancellationToken)));

        MapVersionActions(group, options);
        MapStageEndpoints(group, options);
        MapTriggerEndpoints(group, options);
        MapTaskEndpoints(group, options);
    }

    private static void MapVersionActions(RouteGroupBuilder group, ControlPlaneRestApiOptions options)
    {
        var readGroup = RequirePolicy(group.MapGroup(string.Empty), options.Authorization.ReadPolicy);
        var writeGroup = RequirePolicy(group.MapGroup(string.Empty), options.Authorization.DesignWritePolicy);
        var releaseGroup = RequirePolicy(group.MapGroup(string.Empty), options.Authorization.ReleaseExecutePolicy);

        readGroup.MapGet("/design/reviews/{reviewId}", async (string reviewId, [FromServices] CPDesign.IOrchestrationVersionReviewApplicationService service, CancellationToken cancellationToken)
            => Results.Ok(await service.GetById(new CPDesign.GetOrchestrationVersionReviewByIdQuery(reviewId), cancellationToken)));
        readGroup.MapGet("/design/versions/{versionId}/review", async (string versionId, [FromServices] CPDesign.IOrchestrationVersionReviewApplicationService service, CancellationToken cancellationToken)
            => Results.Ok(await service.GetPending(new CPDesign.GetPendingOrchestrationVersionReviewQuery(versionId), cancellationToken)));

        writeGroup.MapPost("/design/versions/{versionId}/reviews", async (string versionId, [FromBody] LifecycleReviewRequest request, ClaimsPrincipal user, [FromServices] CPDesign.IOrchestrationVersionReviewApplicationService service, CancellationToken cancellationToken)
            => ApiEndpointResults.Created(await service.Request(new CPDesign.RequestOrchestrationVersionReviewCommand(versionId, request.Operation, NormalizeActor(request, user)), cancellationToken)));
        writeGroup.MapPost("/design/versions/{versionId}/abandon", async (string versionId, [FromBody] ActorRequest request, ClaimsPrincipal user, [FromServices] CPDesign.IOrchestrationVersionApplicationService service, CancellationToken cancellationToken)
            => ApiEndpointResults.Ok(await service.Abandon(new CPDesign.AbandonOrchestrationVersionCommand(versionId, NormalizeActor(request, user)), cancellationToken)));
        releaseGroup.MapPost("/design/reviews/{reviewId}/approve", async (string reviewId, [FromBody] ActorRequest request, ClaimsPrincipal user, [FromServices] CPDesign.IOrchestrationVersionReviewApplicationService service, CancellationToken cancellationToken)
            => ApiEndpointResults.Ok(await service.Approve(new CPDesign.ApproveOrchestrationVersionReviewCommand(reviewId, NormalizeActor(request, user)), cancellationToken)));
        releaseGroup.MapPost("/design/reviews/{reviewId}/reject", async (string reviewId, [FromBody] LifecycleReviewDecisionRequest request, ClaimsPrincipal user, [FromServices] CPDesign.IOrchestrationVersionReviewApplicationService service, CancellationToken cancellationToken)
            => ApiEndpointResults.Ok(await service.Reject(new CPDesign.RejectOrchestrationVersionReviewCommand(reviewId, NormalizeActor(request, user), request.Comment), cancellationToken)));
        releaseGroup.MapPost("/design/reviews/{reviewId}/abort", async (string reviewId, [FromBody] LifecycleReviewDecisionRequest request, ClaimsPrincipal user, [FromServices] CPDesign.IOrchestrationVersionReviewApplicationService service, CancellationToken cancellationToken)
            => ApiEndpointResults.Ok(await service.Abort(new CPDesign.AbortOrchestrationVersionReviewCommand(reviewId, NormalizeActor(request, user), request.Comment), cancellationToken)));
        releaseGroup.MapPost("/design/reviews/{reviewId}/apply", async (string reviewId, [FromBody] LifecycleReviewApplyRequest request, ClaimsPrincipal user, [FromServices] CPDesign.IOrchestrationVersionReviewApplicationService service, CancellationToken cancellationToken)
            => ApiEndpointResults.Ok(await service.Apply(new CPDesign.ApplyOrchestrationVersionReviewCommand(reviewId, NormalizeActor(request, user), request.Version, request.VersionLabel, request.Description, request.Notes), cancellationToken)));
    }

    private static void MapStageEndpoints(RouteGroupBuilder group, ControlPlaneRestApiOptions options)
    {
        var readGroup = RequirePolicy(group.MapGroup(string.Empty), options.Authorization.ReadPolicy);
        var writeGroup = RequirePolicy(group.MapGroup(string.Empty), options.Authorization.DesignWritePolicy);

        readGroup.MapGet("/design/versions/{versionId}/stages", async (string versionId, [FromServices] CPDesign.IStageApplicationService service, CancellationToken cancellationToken)
            => Results.Ok(await service.GetAll(new CPDesign.GetStageDefinitionsQuery(versionId), cancellationToken)));
        writeGroup.MapPost("/design/versions/{versionId}/stages", async (string versionId, CPDesign.CreateStageDefinitionCommand command, [FromServices] CPDesign.IStageApplicationService service, CancellationToken cancellationToken)
            => ApiEndpointResults.Created(await service.Create(command with { OrchestrationVersionId = versionId }, cancellationToken)));
        readGroup.MapGet("/design/stages/{stageId}", async (string stageId, [FromServices] CPDesign.IStageApplicationService service, CancellationToken cancellationToken)
            => Results.Ok(await service.GetById(new CPDesign.GetStageDefinitionByIdQuery(stageId), cancellationToken)));
        writeGroup.MapPut("/design/stages/{stageId}", async (string stageId, CPDesign.UpdateStageDefinitionCommand command, [FromServices] CPDesign.IStageApplicationService service, CancellationToken cancellationToken)
            => ApiEndpointResults.Ok(await service.Update(command with { Id = stageId }, cancellationToken)));
        writeGroup.MapPost("/design/stages/{stageId}/enable", async (string stageId, [FromServices] CPDesign.IStageApplicationService service, CancellationToken cancellationToken)
            => ApiEndpointResults.Ok(await service.Enable(new CPDesign.EnableStageDefinitionCommand(stageId), cancellationToken)));
        writeGroup.MapPost("/design/stages/{stageId}/disable", async (string stageId, [FromServices] CPDesign.IStageApplicationService service, CancellationToken cancellationToken)
            => ApiEndpointResults.Ok(await service.Disable(new CPDesign.DisableStageDefinitionCommand(stageId), cancellationToken)));
        writeGroup.MapDelete("/design/stages/{stageId}", async (string stageId, [FromServices] CPDesign.IStageApplicationService service, CancellationToken cancellationToken)
            => ApiEndpointResults.NoContentOrNotFound(await service.Delete(new CPDesign.DeleteStageDefinitionCommand(stageId), cancellationToken), "Stage was not deleted."));
    }

    private static void MapTriggerEndpoints(RouteGroupBuilder group, ControlPlaneRestApiOptions options)
    {
        var readGroup = RequirePolicy(group.MapGroup(string.Empty), options.Authorization.ReadPolicy);
        var writeGroup = RequirePolicy(group.MapGroup(string.Empty), options.Authorization.DesignWritePolicy);

        readGroup.MapGet("/design/versions/{versionId}/triggers", async (string versionId, [FromServices] CPDesign.ITriggerBindingApplicationService service, CancellationToken cancellationToken)
            => Results.Ok(await service.GetAll(new CPDesign.GetTriggerBindingsQuery(versionId), cancellationToken)));
        writeGroup.MapPost("/design/versions/{versionId}/triggers", async (string versionId, CPDesign.CreateTriggerBindingCommand command, [FromServices] CPDesign.ITriggerBindingApplicationService service, CancellationToken cancellationToken)
            => ApiEndpointResults.Created(await service.Create(command with { OrchestrationVersionId = versionId }, cancellationToken)));
        readGroup.MapGet("/design/triggers/{triggerId}", async (string triggerId, [FromServices] CPDesign.ITriggerBindingApplicationService service, CancellationToken cancellationToken)
            => Results.Ok(await service.GetById(new CPDesign.GetTriggerBindingByIdQuery(triggerId), cancellationToken)));
        writeGroup.MapPut("/design/triggers/{triggerId}", async (string triggerId, CPDesign.UpdateTriggerBindingCommand command, [FromServices] CPDesign.ITriggerBindingApplicationService service, CancellationToken cancellationToken)
            => ApiEndpointResults.Ok(await service.Update(command with { Id = triggerId }, cancellationToken)));
        writeGroup.MapPost("/design/triggers/{triggerId}/enable", async (string triggerId, [FromServices] CPDesign.ITriggerBindingApplicationService service, CancellationToken cancellationToken)
            => ApiEndpointResults.Ok(await service.Enable(new CPDesign.EnableTriggerBindingCommand(triggerId), cancellationToken)));
        writeGroup.MapPost("/design/triggers/{triggerId}/disable", async (string triggerId, [FromServices] CPDesign.ITriggerBindingApplicationService service, CancellationToken cancellationToken)
            => ApiEndpointResults.Ok(await service.Disable(new CPDesign.DisableTriggerBindingCommand(triggerId), cancellationToken)));
        writeGroup.MapDelete("/design/triggers/{triggerId}", async (string triggerId, [FromServices] CPDesign.ITriggerBindingApplicationService service, CancellationToken cancellationToken)
            => ApiEndpointResults.NoContentOrNotFound(await service.Delete(new CPDesign.DeleteTriggerBindingCommand(triggerId), cancellationToken), "Trigger was not deleted."));
    }

    private static void MapTaskEndpoints(RouteGroupBuilder group, ControlPlaneRestApiOptions options)
    {
        var readGroup = RequirePolicy(group.MapGroup(string.Empty), options.Authorization.ReadPolicy);
        var writeGroup = RequirePolicy(group.MapGroup(string.Empty), options.Authorization.DesignWritePolicy);

        readGroup.MapGet("/design/stages/{stageId}/tasks", async (string stageId, [FromServices] CPDesign.ITaskApplicationService service, CancellationToken cancellationToken)
            => Results.Ok(await service.GetAll(new CPDesign.GetTaskDefinitionsQuery(stageId), cancellationToken)));
        writeGroup.MapPost("/design/stages/{stageId}/tasks", async (string stageId, CPDesign.CreateTaskDefinitionCommand command, [FromServices] CPDesign.ITaskApplicationService service, CancellationToken cancellationToken)
            => ApiEndpointResults.Created(await service.Create(command with { StageDefinitionId = stageId }, cancellationToken)));
        readGroup.MapGet("/design/tasks/{taskId}", async (string taskId, [FromServices] CPDesign.ITaskApplicationService service, CancellationToken cancellationToken)
            => Results.Ok(await service.GetById(new CPDesign.GetTaskDefinitionByIdQuery(taskId), cancellationToken)));
        writeGroup.MapPut("/design/tasks/{taskId}", async (string taskId, CPDesign.UpdateTaskDefinitionCommand command, [FromServices] CPDesign.ITaskApplicationService service, CancellationToken cancellationToken)
            => ApiEndpointResults.Ok(await service.Update(command with { Id = taskId }, cancellationToken)));
        writeGroup.MapPost("/design/tasks/{taskId}/enable", async (string taskId, [FromServices] CPDesign.ITaskApplicationService service, CancellationToken cancellationToken)
            => ApiEndpointResults.Ok(await service.Enable(new CPDesign.EnableTaskDefinitionCommand(taskId), cancellationToken)));
        writeGroup.MapPost("/design/tasks/{taskId}/disable", async (string taskId, [FromServices] CPDesign.ITaskApplicationService service, CancellationToken cancellationToken)
            => ApiEndpointResults.Ok(await service.Disable(new CPDesign.DisableTaskDefinitionCommand(taskId), cancellationToken)));
        writeGroup.MapDelete("/design/tasks/{taskId}", async (string taskId, [FromServices] CPDesign.ITaskApplicationService service, CancellationToken cancellationToken)
            => ApiEndpointResults.NoContentOrNotFound(await service.Delete(new CPDesign.DeleteTaskDefinitionCommand(taskId), cancellationToken), "Task was not deleted."));
        readGroup.MapGet("/design/versions/{versionId}/tasks/{taskId}/schema-context", async (string versionId, string taskId, [FromServices] CPDesign.IOrchestrationSchemaContextApplicationService service, CancellationToken cancellationToken)
            => Results.Ok(await service.GetForTask(new CPDesign.GetTaskSchemaContextQuery(versionId, taskId), cancellationToken)));
    }

    private static void MapDistribution(RouteGroupBuilder group, ControlPlaneRestApiOptions options)
    {
        var readGroup = RequirePolicy(group.MapGroup(string.Empty), options.Authorization.ReadPolicy);
        var executeGroup = RequirePolicy(group.MapGroup(string.Empty), options.Authorization.ReleaseExecutePolicy);
        var nodeReadGroup = RequireConnectionPolicy(
            RequirePolicy(group.MapGroup(string.Empty), options.Authorization.ReadPolicy), options.Authorization.ConnectionManagementPolicy);
        var nodeWriteGroup = RequireConnectionPolicy(
            RequirePolicy(group.MapGroup(string.Empty), options.Authorization.ReleaseExecutePolicy), options.Authorization.ConnectionManagementPolicy);

        readGroup.MapGet("/distribution/environments", async ([FromServices] CPDistribution.IDistributionEnvironmentApplicationService service, int pageNumber, int pageSize, CancellationToken cancellationToken)
            => Results.Ok(await service.GetAll(DistributionPaged(options, pageNumber, pageSize), cancellationToken)));
        executeGroup.MapPost("/distribution/environments", async (CPDistribution.UpsertDistributionEnvironmentInput input, [FromServices] CPDistribution.IDistributionEnvironmentApplicationService service, CancellationToken cancellationToken)
            => ApiEndpointResults.Created(await service.Upsert(input, cancellationToken)));
        executeGroup.MapPut("/distribution/environments/{environmentId}", async (string environmentId, CPDistribution.UpsertDistributionEnvironmentInput input, [FromServices] CPDistribution.IDistributionEnvironmentApplicationService service, CancellationToken cancellationToken)
            => !Ulid.TryParse(environmentId, out _)
                ? ApiEndpointResults.BadRequest("A valid environment ID is required.")
                : ApiEndpointResults.Created(await service.Upsert(input with { EnvironmentId = environmentId }, cancellationToken)));

        nodeReadGroup.MapGet("/distribution/runtime-nodes", async ([FromServices] CPDistribution.IRuntimeNodeApplicationService service, int pageNumber, int pageSize, CancellationToken cancellationToken)
            => Results.Ok(await service.GetAll(DistributionPaged(options, pageNumber, pageSize), cancellationToken)));
        nodeWriteGroup.MapPost("/distribution/runtime-nodes", async (CPDistribution.UpsertRuntimeNodeInput input, [FromServices] CPDistribution.IRuntimeNodeApplicationService service, CancellationToken cancellationToken)
            => ApiEndpointResults.Created(await service.Upsert(input, cancellationToken)));
        nodeWriteGroup.MapPut("/distribution/runtime-nodes/{runtimeNodeId}", async (string runtimeNodeId, CPDistribution.UpsertRuntimeNodeInput input, [FromServices] CPDistribution.IRuntimeNodeApplicationService service, CancellationToken cancellationToken)
            => !Ulid.TryParse(runtimeNodeId, out _)
                ? ApiEndpointResults.BadRequest("A valid runtime node ID is required.")
                : ApiEndpointResults.Created(await service.Upsert(input with { RuntimeNodeId = runtimeNodeId }, cancellationToken)));
        nodeWriteGroup.MapPost("/distribution/runtime-nodes/{runtimeNodeId}/status", async (string runtimeNodeId, [FromBody] RuntimeNodeStatusRequest request, [FromServices] CPDistribution.IRuntimeNodeApplicationService service, CancellationToken cancellationToken)
            =>
            {
                if (request is null)
                {
                    return ApiEndpointResults.BadRequest("Runtime node status request is required.");
                }

                await service.SetStatus(runtimeNodeId, request.Status, cancellationToken);
                return Results.NoContent();
            });
        nodeWriteGroup.MapDelete("/distribution/runtime-nodes/{runtimeNodeId}", async (string runtimeNodeId, [FromServices] CPDistribution.IRuntimeNodeApplicationService service, CancellationToken cancellationToken)
            => { await service.Delete(runtimeNodeId, cancellationToken); return Results.NoContent(); });
        nodeWriteGroup.MapPost("/distribution/runtime-nodes/{runtimeNodeId}/credentials/generate", async (string runtimeNodeId, CredentialIssuerRequest request, [FromServices] CPDistribution.IRuntimeNodeConnectionApplicationService service, CancellationToken cancellationToken)
            => Results.Ok(await service.GenerateCredentialPackage(runtimeNodeId, request.IssuerBaseUrl, cancellationToken)));
        nodeWriteGroup.MapPost("/distribution/runtime-nodes/credentials/import", async (CPDistribution.ImportRuntimeNodeCredentialPackageInput input, [FromServices] CPDistribution.IRuntimeNodeConnectionApplicationService service, CancellationToken cancellationToken)
            => { await service.ImportCredentialPackage(input, cancellationToken); return Results.NoContent(); });
        nodeWriteGroup.MapPost("/distribution/runtime-nodes/{runtimeNodeId}/validate", async (string runtimeNodeId, [FromServices] CPDistribution.IRuntimeNodeConnectionApplicationService service, CancellationToken cancellationToken)
            => Results.Ok(await service.ValidateConnection(runtimeNodeId, cancellationToken)));

        readGroup.MapGet("/distribution/artifacts", async ([FromServices] CPDistribution.IArtifactApplicationService service, int pageNumber, int pageSize, CancellationToken cancellationToken)
            => Results.Ok(await service.GetAll(DistributionPaged(options, pageNumber, pageSize), cancellationToken)));
        readGroup.MapGet("/distribution/releases", async ([FromServices] CPDistribution.IReleaseApplicationService service, int pageNumber, int pageSize, CancellationToken cancellationToken)
            => Results.Ok(await service.GetAll(DistributionPaged(options, pageNumber, pageSize), cancellationToken)));
        executeGroup.MapPost("/distribution/releases", async (CPDistribution.CreateReleaseInput input, ClaimsPrincipal user, [FromServices] CPDistribution.IReleaseApplicationService service, CancellationToken cancellationToken)
            => ApiEndpointResults.Created(await service.Create(input with { RequestedBy = NormalizeActor(input.RequestedBy, user, "web-ui") }, cancellationToken)));
        readGroup.MapGet("/distribution/release-targets", async ([FromServices] CPDistribution.IReleaseTargetApplicationService service, int pageNumber, int pageSize, CancellationToken cancellationToken)
            => Results.Ok(await service.GetAll(DistributionPaged(options, pageNumber, pageSize), cancellationToken)));
        readGroup.MapGet("/distribution/release-targets/{releaseTargetId}/attempts", async (string releaseTargetId, [FromServices] CPDistribution.IReleaseTargetApplicationService service, CancellationToken cancellationToken)
            => Results.Ok(await service.GetAttempts(releaseTargetId, cancellationToken)));
        executeGroup.MapPost("/distribution/release-targets/{releaseTargetId}/push", async (string releaseTargetId, [FromBody] ActorRequest request, ClaimsPrincipal user, [FromServices] CPDistribution.IArtifactDeliveryApplicationService service, CancellationToken cancellationToken)
            => Results.Ok(await service.Push(releaseTargetId, NormalizeActor(request, user), cancellationToken)));
    }

    private static DesignPagedSettings DesignPaged(ControlPlaneRestApiOptions options, int pageNumber, int pageSize)
        => new()
        {
            PageNumber = NormalizePageNumber(pageNumber),
            PageSize = NormalizePageSize(options, pageSize)
        };

    private static DistributionPagedSettings DistributionPaged(ControlPlaneRestApiOptions options, int pageNumber, int pageSize)
        => new()
        {
            PageNumber = NormalizePageNumber(pageNumber),
            PageSize = NormalizePageSize(options, pageSize)
        };

    private static SecurityPagedSettings SecurityPaged(ControlPlaneRestApiOptions options, int pageNumber, int pageSize)
        => new()
        {
            PageNumber = NormalizePageNumber(pageNumber),
            PageSize = NormalizePageSize(options, pageSize)
        };

    private static RouteGroupBuilder RequireConnectionPolicy(RouteGroupBuilder group, string policy)
    {
        if (string.IsNullOrWhiteSpace(policy))
            return group.RequireAuthorization(builder => builder.RequireAuthenticatedUser().RequireAssertion(_ => false));
        return group.RequireAuthorization(policy).RequireAuthorization(builder => builder.RequireAuthenticatedUser());
    }

    private static async Task<IResult> ExecuteStatusChange(Func<Task<bool>> operation)
    {
        try { return ApiEndpointResults.Ok(await operation()); }
        catch (NotSupportedException) { return Results.StatusCode(StatusCodes.Status503ServiceUnavailable); }
    }

    private static int NormalizePageNumber(int pageNumber) => pageNumber <= 0 ? 1 : pageNumber;

    private static string NormalizeActor(SetActiveRequest request, ClaimsPrincipal user)
        => NormalizeActor(request?.Actor, user);

    private static string NormalizeActor(ActorRequest request, ClaimsPrincipal user)
        => NormalizeActor(request?.Actor, user);

    internal static string NormalizeActor(string submittedActor, ClaimsPrincipal user, string anonymousFallback = "api")
    {
        var identity = user?.Identities.FirstOrDefault(candidate => candidate.IsAuthenticated);
        if (identity is null)
            return string.IsNullOrWhiteSpace(submittedActor) ? anonymousFallback : submittedActor;

        var actor = identity.FindFirst("krackend:actor_id")?.Value
            ?? identity.FindFirst("oid")?.Value
            ?? identity.FindFirst(ClaimTypes.NameIdentifier)?.Value
            ?? identity.FindFirst("sub")?.Value
            ?? identity.Name;
        if (string.IsNullOrWhiteSpace(actor) || actor.Length > 128 || actor.Any(char.IsControl))
            throw new BadHttpRequestException("The signed-in identity does not provide a valid audit actor.", StatusCodes.Status403Forbidden);

        return actor;
    }

    private static int NormalizePageSize(ControlPlaneRestApiOptions options, int pageSize)
    {
        var requested = pageSize <= 0 ? options.DefaultPageSize : pageSize;
        return Math.Clamp(requested, 1, options.MaxPageSize);
    }

    private static RouteGroupBuilder RequirePolicy(RouteGroupBuilder group, string policy)
    {
        if (!string.IsNullOrWhiteSpace(policy))
        {
            group.RequireAuthorization(policy);
        }

        return group;
    }

    private static string NormalizePrefix(string prefix)
    {
        if (string.IsNullOrWhiteSpace(prefix))
        {
            return "/api/v1/control-plane";
        }

        return "/" + prefix.Trim('/');
    }
}



