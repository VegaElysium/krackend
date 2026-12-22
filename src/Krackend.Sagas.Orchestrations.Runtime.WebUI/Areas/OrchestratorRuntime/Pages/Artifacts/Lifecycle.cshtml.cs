using Krackend.Sagas.Orchestrations.Runtime.Distribution;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Options;

namespace Krackend.Sagas.Orchestrations.Runtime.WebUI.Areas.OrchestratorRuntime.Pages.Artifacts;

/// <summary>Reviews and confirms an approved lifecycle change for an installed version.</summary>
public sealed class LifecycleModel : PageModel
{
    private readonly ArtifactLifecyclePageService _lifecycle;
    private readonly IAuthorizationService _authorization;
    private readonly OrchestratorRuntimeWebUIOptions _options;

    /// <summary>Creates a lifecycle page with its scoped application service.</summary>
    public LifecycleModel(ArtifactLifecyclePageService lifecycle, IAuthorizationService authorization,
        IOptions<OrchestratorRuntimeWebUIOptions> options)
    {
        _lifecycle = lifecycle ?? throw new ArgumentNullException(nameof(lifecycle));
        _authorization = authorization ?? throw new ArgumentNullException(nameof(authorization));
        _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
    }

    private async Task<IActionResult> CheckOperatorAsync()
    {
        if (User.Identity?.IsAuthenticated != true) return StatusCode(401, "Sign in before managing lifecycle changes.");
        if (string.IsNullOrWhiteSpace(_options.ManagePolicy))
            return StatusCode(403, "Lifecycle management requires the host's configured operator policy.");
        return (await _authorization.AuthorizeAsync(User, null, _options.ManagePolicy)).Succeeded
            ? null : StatusCode(403, "The operator policy does not permit this lifecycle action.");
    }

    /// <summary>Gets the safe installed-version and pending-release view.</summary>
    public ArtifactLifecyclePage Selection { get; private set; }
    /// <summary>Gets a safe operator-visible outcome.</summary>
    [TempData]
    public string Outcome { get; set; }
    /// <summary>Gets or sets the source whose accepted change still needs confirmation.</summary>
    [TempData]
    public string ConfirmationSourceKey { get; set; }
    /// <summary>Gets or sets the immutable release target awaiting acknowledgement.</summary>
    [TempData]
    public string ConfirmationTargetId { get; set; }

    /// <summary>Loads an installed version and one bounded page of reviewed lifecycle releases.</summary>
    public async Task<IActionResult> OnGetAsync(string artifactId, string sourceKey = "", [FromQuery] int pendingPage = 1,
        CancellationToken cancellationToken = default)
    {
        var denied = await CheckOperatorAsync();
        if (denied is not null) return denied;
        try
        {
            Selection = await _lifecycle.GetPageAsync(artifactId, sourceKey, pendingPage, cancellationToken);
            TempData.Keep(nameof(ConfirmationSourceKey));
            TempData.Keep(nameof(ConfirmationTargetId));
            return Page();
        }
        catch (KeyNotFoundException) { return NotFound(); }
        catch (ArgumentException) { return BadRequest(); }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return StatusCode(503, "The lifecycle releases could not be loaded. Check the Control Plane connection and refresh.");
        }
    }

    /// <summary>Applies only a confirmed, applicable change and reports acknowledgement separately.</summary>
    public async Task<IActionResult> OnPostApplyAsync(string artifactId, string sourceKey,
        string releaseTargetId, long expectedGeneration, bool confirmed, int pendingPage = 1,
        CancellationToken cancellationToken = default)
    {
        var actor = User.Identity?.IsAuthenticated == true
            ? User.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? User.FindFirst("sub")?.Value ?? User.Identity.Name
            : null;
        if (string.IsNullOrWhiteSpace(actor))
            return StatusCode(401, "Sign in before applying a lifecycle change.");
        var denied = await CheckOperatorAsync();
        if (denied is not null) return denied;
        try
        {
            var result = await _lifecycle.ApplyAsync(artifactId, sourceKey, releaseTargetId,
                expectedGeneration, confirmed, pendingPage, cancellationToken, actor);
            Outcome = result.Accepted ? $"The lifecycle change was accepted ({result.Status}). Review the current ingress state and history."
                : result.Message;
            return RedirectToPage("./Detail", new { artifactId, view = "ingresses" });
        }
        catch (ArtifactPullAcknowledgementException)
        {
            // Do not repeat a committed lifecycle application because its remote
            // acknowledgement failed. The existing connection view recovers only that acknowledgement.
            ConfirmationSourceKey = sourceKey;
            ConfirmationTargetId = releaseTargetId;
            Outcome = "The change was applied locally, but Control Plane confirmation is pending. Retry confirmation without applying the change again.";
            return RedirectToPage(new { artifactId, sourceKey });
        }
        catch (ArgumentException) { return BadRequest("Confirm and select an available lifecycle change."); }
        catch (InvalidOperationException) { return StatusCode(409, "The version or release changed. Refresh and review the current lifecycle state."); }
        catch (KeyNotFoundException) { return NotFound(); }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return StatusCode(503, "The lifecycle outcome is uncertain. Check version history before retrying.");
        }
    }

    /// <summary>Recovers only an outstanding acknowledgement of an already applied lifecycle change.</summary>
    public async Task<IActionResult> OnPostConfirmAsync(string artifactId, string sourceKey, string releaseTargetId,
        CancellationToken cancellationToken = default)
    {
        var denied = await CheckOperatorAsync();
        if (denied is not null) return denied;
        try
        {
            await _lifecycle.RetryConfirmationAsync(artifactId, sourceKey, releaseTargetId, cancellationToken);
            TempData.Remove(nameof(ConfirmationSourceKey));
            TempData.Remove(nameof(ConfirmationTargetId));
            Outcome = "The lifecycle change is confirmed in Control Plane.";
            return RedirectToPage("./Detail", new { artifactId, view = "ingresses" });
        }
        catch (ArgumentException) { return BadRequest("Select the installed version and pending confirmation."); }
        catch (KeyNotFoundException) { return NotFound(); }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return StatusCode(503, "Confirmation remains pending. Refresh and retry confirmation without applying the change again.");
        }
    }
}
