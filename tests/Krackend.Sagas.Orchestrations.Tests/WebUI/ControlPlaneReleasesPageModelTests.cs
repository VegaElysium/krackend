using Krackend.Sagas.Orchestrations.Abstractions.Distribution;
using Krackend.Sagas.Orchestrations.Abstractions.Artifacts;
using Krackend.Sagas.Orchestrations.Abstractions.Primitives;
using Krackend.Sagas.Orchestrations.ControlPlane.Application.Distribution;
using Krackend.Sagas.Orchestrations.ControlPlane.Distribution.Enums;
using Krackend.Sagas.Orchestrations.WebUI.Roadmaps;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using NSubstitute;
using System.Security.Claims;
using ArtifactDetailsModel = Krackend.Sagas.Orchestrations.ControlPlane.WebUI.Distribution.Areas.OrchestratorDistribution.Pages.Artifacts.DetailsModel;
using ReleasesIndexModel = Krackend.Sagas.Orchestrations.ControlPlane.WebUI.Distribution.Areas.OrchestratorDistribution.Pages.Releases.IndexModel;

namespace Krackend.Sagas.Orchestrations.Tests.WebUI;

public sealed class ControlPlaneReleasesPageModelTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LifecycleReleaseUsesAuthenticatedOidWithoutTrustingOtherIdentities(bool mixed)
    {
        var fixture = new Fixture();
        fixture.ArtifactService.GetById("lifecycle", Arg.Any<CancellationToken>()).Returns(new ArtifactModel
        {
            Id = "lifecycle", OrchestrationDefinitionId = "sales.sale.created", ArtifactType = "orchestration-version.archived"
        });
        var page = fixture.CreatePage();
        var authenticated = new ClaimsIdentity([new Claim("oid", "trusted-operator")], "test");
        page.HttpContext.User = mixed
            ? new ClaimsPrincipal([new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "untrusted")]), authenticated])
            : new ClaimsPrincipal(authenticated);
        page.Input = new ReleasesIndexModel.ReleaseInput
        {
            OrchestrationDefinitionId = "sales.sale.created", ArtifactId = "lifecycle", RequestedBy = "forged",
            Strategy = "Direct", RuntimeNodeIds = ["runtime-enabled"]
        };

        Assert.IsType<RedirectToPageResult>(await page.OnPostCreateAsync());

        await fixture.ReleaseService.Received(1).Create(Arg.Is<CreateReleaseInput>(input => input.RequestedBy == "trusted-operator"), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(" ")]
    [InlineData("operator\nforged")]
    [InlineData("oversized")]
    public async Task LifecycleReleaseRejectsInvalidAuthenticatedActorsBeforeCreation(string actor)
    {
        var fixture = new Fixture();
        fixture.ArtifactService.GetById("lifecycle", Arg.Any<CancellationToken>()).Returns(new ArtifactModel
        {
            Id = "lifecycle", OrchestrationDefinitionId = "sales.sale.created", ArtifactType = "orchestration-version.archived"
        });
        var page = fixture.CreatePage();
        page.HttpContext.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("oid", actor == "oversized" ? new string('a', 129) : actor)], "test"));
        page.Input = new ReleasesIndexModel.ReleaseInput
        {
            OrchestrationDefinitionId = "sales.sale.created", ArtifactId = "lifecycle", RequestedBy = "forged",
            Strategy = "Direct", RuntimeNodeIds = ["runtime-enabled"]
        };

        Assert.IsType<PageResult>(await page.OnPostCreateAsync());

        Assert.False(page.ModelState.IsValid);
        await fixture.ReleaseService.DidNotReceive().Create(Arg.Any<CreateReleaseInput>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("orchestration-version.deprecated", true)]
    [InlineData("orchestration-version.archived", true)]
    [InlineData("orchestration-version.archived", false)]
    public async Task LifecycleReleaseUsesOnlyAuthenticatedActor(string artifactType, bool authenticated)
    {
        var fixture = new Fixture();
        fixture.ArtifactService.GetById("lifecycle", Arg.Any<CancellationToken>()).Returns(new ArtifactModel
        {
            Id = "lifecycle", OrchestrationDefinitionId = "sales.sale.created", ArtifactType = artifactType
        });
        var page = fixture.CreatePage();
        if (authenticated)
            page.HttpContext.User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, "verified-operator") }, "test"));
        page.Input = new ReleasesIndexModel.ReleaseInput
        {
            OrchestrationDefinitionId = "sales.sale.created", ArtifactId = "lifecycle", RequestedBy = "forged-form-actor",
            Strategy = "Direct", RuntimeNodeIds = ["runtime-enabled"]
        };

        var result = await page.OnPostCreateAsync();

        if (authenticated)
        {
            Assert.IsType<RedirectToPageResult>(result);
            await fixture.ReleaseService.Received(1).Create(Arg.Is<CreateReleaseInput>(x => x.RequestedBy == "verified-operator"), Arg.Any<CancellationToken>());
        }
        else
        {
            Assert.Equal(401, Assert.IsType<ObjectResult>(result).StatusCode);
            await fixture.ReleaseService.DidNotReceive().Create(Arg.Any<CreateReleaseInput>(), Arg.Any<CancellationToken>());
        }
    }
    [Fact]
    public async Task ReleaseCreationIgnoresSubmittedActorAndUsesTheSignedInUser()
    {
        var fixture = new Fixture();
        fixture.ReleaseService.Create(Arg.Any<CreateReleaseInput>(), Arg.Any<CancellationToken>())
            .Returns("release-17");
        var page = fixture.CreatePage();
        page.HttpContext.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "hydra-admin")], "host"));
        page.Input = new ReleasesIndexModel.ReleaseInput
        {
            OrchestrationDefinitionId = "sales.sale.created", ArtifactId = "artifact-sales",
            RequestedBy = "forged-admin", RuntimeNodeIds = ["runtime-enabled"]
        };

        Assert.IsType<RedirectToPageResult>(await page.OnPostCreateAsync());

        await fixture.ReleaseService.Received(1).Create(Arg.Is<CreateReleaseInput>(x => x.RequestedBy == "hydra-admin"), Arg.Any<CancellationToken>());
        Assert.Equal("release-17", page.HttpContext.Items["Krackend.ControlPlane.OperationAuditResourceId"]);
    }

    [Fact]
    public async Task PushUsesTheSignedInUser()
    {
        var fixture = new Fixture();
        var page = fixture.CreatePage();
        page.HttpContext.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", "hydra-admin")], "host"));
        fixture.DeliveryService.Push("target", "hydra-admin", Arg.Any<CancellationToken>())
            .Returns(new RuntimeArtifactDeliveryResult { Succeeded = true });

        Assert.IsType<RedirectToPageResult>(await page.OnPostPushAsync("target", "sales.sale.created"));

        await fixture.DeliveryService.Received(1).Push("target", "hydra-admin", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AllowedNodePolicyIgnoresSubmittedAuditIdentity()
    {
        var fixture = new Fixture();
        var page = fixture.CreatePage();
        page.HttpContext.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "hydra-admin")], "host"));
        page.AllowedNodes = new ReleasesIndexModel.AllowedNodesInput
        {
            OrchestrationDefinitionId = "sales.sale.created", UpdatedBy = "forged-admin", RuntimeNodeIds = ["runtime-enabled"]
        };

        Assert.IsType<RedirectToPageResult>(await page.OnPostSaveAllowedNodesAsync());

        await fixture.PolicyService.Received(1).Replace(Arg.Is<ReplaceOrchestrationNodePolicyInput>(x => x.UpdatedBy == "hydra-admin"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ArtifactDetailsLoadsBothRoadmapViewsInsideOnePageModel()
    {
        var artifacts = Substitute.For<IArtifactApplicationService>();
        var artifactId = Ulid.NewUlid().ToString();
        var payload = System.Text.Json.JsonSerializer.Serialize(
            new OrchestrationArtifact(
                Id.New(),
                Id.New(),
                "sales.order",
                "Sales order",
                "sales",
                new SemanticVersion(1, 0, 0),
                new Checksum("checksum"),
                Array.Empty<TriggerBindingArtifact>(),
                Array.Empty<VariableDefinitionArtifact>(),
                Array.Empty<StageArtifact>()),
            new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
        artifacts.GetById(artifactId, Arg.Any<CancellationToken>()).Returns(new ArtifactModel
        {
            Id = artifactId,
            OrchestrationDefinitionId = "sales.order",
            VersionNumber = "1.0.0",
            Payload = payload
        });
        var page = new ArtifactDetailsModel(
            artifacts,
            new ArtifactRoadmapSetBuilder(new ArtifactRoadmapBuilder()));

        var result = await page.OnGetAsync(artifactId);

        Assert.IsType<PageResult>(result);
        Assert.NotNull(page.Roadmaps);
        Assert.NotNull(page.Roadmaps.Forward);
        Assert.NotNull(page.Roadmaps.Compensation);
        Assert.Same(page.Roadmaps.Forward, page.Roadmap);
        Assert.Contains("sales.order", page.PrettyPayload, StringComparison.Ordinal);
        Assert.Empty(page.PreviewMessage);
    }

    [Fact]
    public async Task ArtifactDetailsKeepsInvalidPayloadAvailableWhileReportingUnavailablePreview()
    {
        var artifacts = Substitute.For<IArtifactApplicationService>();
        var artifactId = Ulid.NewUlid().ToString();
        artifacts.GetById(artifactId, Arg.Any<CancellationToken>()).Returns(new ArtifactModel
        {
            Id = artifactId,
            Payload = "not-json"
        });
        var page = new ArtifactDetailsModel(artifacts, new ArtifactRoadmapBuilder());

        var result = await page.OnGetAsync(artifactId);

        Assert.IsType<PageResult>(result);
        Assert.Equal("not-json", page.PrettyPayload);
        Assert.Contains("does not contain", page.PreviewMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Null(page.Roadmap);
    }

    [Fact]
    public async Task ArtifactDetailsReturnsNotFoundForInvalidOrMissingIdentity()
    {
        var artifacts = Substitute.For<IArtifactApplicationService>();
        var page = new ArtifactDetailsModel(artifacts, new ArtifactRoadmapBuilder());

        Assert.IsType<NotFoundResult>(await page.OnGetAsync("not-an-id"));
        Assert.IsType<NotFoundResult>(await page.OnGetAsync(Ulid.NewUlid().ToString()));
    }

    [Fact]
    public void ArtifactDetailsRejectsMissingDependencies()
    {
        var artifacts = Substitute.For<IArtifactApplicationService>();
        var roadmaps = new ArtifactRoadmapSetBuilder(new ArtifactRoadmapBuilder());

        Assert.Throws<ArgumentNullException>(() => new ArtifactDetailsModel(null!, roadmaps));
        Assert.Throws<ArgumentNullException>(() => new ArtifactDetailsModel(artifacts, (ArtifactRoadmapSetBuilder)null!));
    }

    [Fact]
    public async Task SelectedArtifactStartsReleaseInItsOwnOrchestration()
    {
        var fixture = new Fixture();
        var id = Ulid.NewUlid().ToString();
        fixture.ArtifactService.GetById(id, Arg.Any<CancellationToken>()).Returns(new ArtifactModel
        {
            Id = id, OrchestrationDefinitionId = "sales.sale.created", VersionNumber = "1.0.0"
        });
        var page = fixture.CreatePage();
        page.ArtifactId = id;

        await page.OnGetAsync();

        Assert.Equal("sales.sale.created", page.OrchestrationId);
        Assert.Equal(id, page.Input.ArtifactId);
        Assert.Equal(id, page.SelectedArtifact.Id);
    }

    [Fact]
    public async Task SelectedArtifactCannotBeUsedWithAnotherOrchestration()
    {
        var fixture = new Fixture();
        var id = Ulid.NewUlid().ToString();
        fixture.ArtifactService.GetById(id, Arg.Any<CancellationToken>()).Returns(new ArtifactModel { Id = id, OrchestrationDefinitionId = "other" });
        var page = fixture.CreatePage();
        page.ArtifactId = id;
        page.OrchestrationId = "sales.sale.created";

        await page.OnGetAsync();

        Assert.Null(page.SelectedArtifact);
        Assert.Empty(page.Input.ArtifactId);
    }
    [Fact]
    public async Task OnGetWithoutSelectionDoesNotLoadAllCatalogs()
    {
        var fixture = new Fixture();
        var page = fixture.CreatePage();

        await page.OnGetAsync();

        await fixture.ReleaseService.DidNotReceive().GetAll(Arg.Any<ApplicationPagedSettings>(), Arg.Any<CancellationToken>());
        await fixture.PolicyService.DidNotReceive().GetOrchestrations(Arg.Any<CancellationToken>());
        await fixture.ArtifactService.DidNotReceive().GetAll(Arg.Any<ApplicationPagedSettings>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task OrchestrationListReturnsOnePageWithDatabaseSummaries()
    {
        var fixture = new Fixture();
        fixture.PolicyService.SearchOrchestrations(Arg.Any<ApplicationPagedSettings>(), "Sales", "name", false, Arg.Any<CancellationToken>())
            .Returns(Page(new OrchestrationPolicyDefinitionModel { Id = "sales", Key = "sales", Name = "Sales", IsActive = true }));
        fixture.ReleaseService.GetSummaries(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
            .Returns([new ReleaseCatalogSummaryModel("sales", 3, new DateTime(2026, 1, 1))]);
        var page = fixture.CreatePage();
        page.PageContext.RouteData = new Microsoft.AspNetCore.Routing.RouteData();
        page.Url = Substitute.For<IUrlHelper>();
        page.Url.ActionContext.Returns(page.PageContext);
        page.Url.RouteUrl(Arg.Any<Microsoft.AspNetCore.Mvc.Routing.UrlRouteContext>()).Returns("/releases/sales");

        var result = Assert.IsType<JsonResult>(await page.OnGetOrchestrationListAsync(1, 25, "Sales", "name", false));

        var json = System.Text.Json.JsonSerializer.Serialize(result.Value);
        Assert.Contains("Sales", json);
        Assert.Contains("\"count\":3", json);
        await fixture.PolicyService.Received(1).SearchOrchestrations(Arg.Is<ApplicationPagedSettings>(x => x.PageNumber == 1 && x.PageSize == 25), "Sales", "name", false, Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("orchestration-version.new", "New version")]
    [InlineData("orchestration-version-snapshot", "Snapshot")]
    [InlineData("orchestration-version.deprecated", "Deprecated")]
    [InlineData("orchestration-version.archived", "Archived")]
    [InlineData("custom", "custom")]
    [InlineData("", "Artifact")]
    public async Task ReleaseListUsesReadableArtifactTypes(string type, string label)
    {
        var fixture = new Fixture();
        fixture.ReleaseService.SearchCatalog(Arg.Any<ApplicationPagedSettings>(), "sales", "", "created", false, Arg.Any<CancellationToken>())
            .Returns(Page(new ReleaseModel { Id = "release", ArtifactId = "artifact", OrchestrationDefinitionId = "sales" }));
        fixture.ArtifactService.GetSummariesByIds(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
            .Returns([new ArtifactModel { Id = "artifact", ArtifactType = type, VersionNumber = "1.0.0" }]);
        var result = Assert.IsType<JsonResult>(await fixture.CreatePage().OnGetReleaseListAsync(1, 25, "sales", "", "created", false));
        Assert.Contains(label, System.Text.Json.JsonSerializer.Serialize(result.Value));
    }

    [Theory]
    [InlineData("Activated", "InProgress", "InProgress")]
    [InlineData("Activated", "Activated", "Completed")]
    [InlineData("Activated", "Failed", "Failed")]
    public async Task ReleaseListUsesTheEffectiveStatusOfEveryPlannedTarget(string first, string second, string expected)
    {
        var fixture = new Fixture();
        fixture.ReleaseService.SearchCatalog(Arg.Any<ApplicationPagedSettings>(), "sales", "", "created", false, Arg.Any<CancellationToken>())
            .Returns(Page(new ReleaseModel
            {
                Id = "release", ArtifactId = "artifact", OrchestrationDefinitionId = "sales", Status = expected,
                Strategy = "Direct", RequestedBy = "tester", Targets = [new() { RuntimeNodeId = "node1", Status = "InProgress" }, new() { RuntimeNodeId = "node2", Status = second }]
            }));
        fixture.ArtifactService.GetSummariesByIds(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
            .Returns([new ArtifactModel { Id = "artifact", ArtifactType = "orchestration-version.new", VersionNumber = "1.0.0" }]);
        fixture.ReleaseTargetService.GetByReleases(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
            .Returns([new ReleaseTargetModel { ReleaseId = "release", RuntimeNodeId = "node1", Status = first }]);
        var page = fixture.CreatePage();

        var result = Assert.IsType<JsonResult>(await page.OnGetReleaseListAsync(1, 25, "sales", "", "created", false));

        Assert.Contains($"\"status\":\"{expected}\"", System.Text.Json.JsonSerializer.Serialize(result.Value));
        await fixture.ReleaseService.DidNotReceive().GetAll(Arg.Any<ApplicationPagedSettings>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ReleaseDetailsRejectsAnUnrelatedOrchestration()
    {
        var fixture = new Fixture();
        var id = Ulid.NewUlid().ToString();
        fixture.ReleaseService.GetSummaryById(id, Arg.Any<CancellationToken>()).Returns(new ReleaseModel { Id = id, OrchestrationDefinitionId = "other" });

        Assert.IsType<NotFoundResult>(await fixture.CreatePage().OnGetReleaseDetailsAsync(id, "sales"));
        await fixture.ReleaseTargetService.DidNotReceive().GetByRelease(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ReleaseDetailsPagesTargetsAndKeepsPushAndPullActions()
    {
        var fixture = new Fixture();
        var id = Ulid.NewUlid().ToString();
        fixture.ReleaseService.GetSummaryById(id, Arg.Any<CancellationToken>())
            .Returns(new ReleaseModel { Id = id, ArtifactId = "artifact", OrchestrationDefinitionId = "sales" });
        fixture.ReleaseService.SearchTargetDetails(id, Arg.Any<ApplicationPagedSettings>(), Arg.Any<CancellationToken>())
            .Returns(new ApplicationPagedResult<ReleaseTargetDetailModel>
            {
                PageNumber = 1, PageSize = 1, TotalPages = 2, TotalRows = 2,
                Rows = [new("node", "Node", "node", "Dev", "HybridSync", "Failed", "target",
                    "ActivationFailed", "Runtime endpoint returned 404.", new DateTime(2026, 12, 1, 12, 30, 0, DateTimeKind.Utc))]
            });
        var result = Assert.IsType<JsonResult>(await fixture.CreatePage().OnGetReleaseDetailsAsync(id, "sales", 0, 1));
        var json = System.Text.Json.JsonSerializer.Serialize(result.Value);
        Assert.Contains("\"canPush\":true", json);
        Assert.Contains("\"canPull\":true", json);
        Assert.Contains("\"hasMore\":true", json);
        Assert.Contains("\"failureReason\":\"Runtime endpoint returned 404.\"", json);
        Assert.Contains("\"activationStatus\":\"ActivationFailed\"", json);
        await fixture.ReleaseService.Received(1).SearchTargetDetails(id,
            Arg.Is<ApplicationPagedSettings>(x => x.PageNumber == 1 && x.PageSize == 1), Arg.Any<CancellationToken>());
        await fixture.ReleaseTargetService.DidNotReceive().GetByRelease(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task OnGetLoadsOnlySelectedOrchestration()
    {
        var fixture = new Fixture();
        fixture.OrchestrationId = "sales.sale.created";
        var page = fixture.CreatePage();
        page.OrchestrationId = fixture.OrchestrationId;

        await page.OnGetAsync(CancellationToken.None);

        Assert.Equal("Sales Sale Created", page.SelectedOrchestration!.Name);
        await fixture.ReleaseService.DidNotReceive().GetAll(Arg.Any<ApplicationPagedSettings>(), Arg.Any<CancellationToken>());
        await fixture.ArtifactService.DidNotReceive().GetAll(Arg.Any<ApplicationPagedSettings>(), Arg.Any<CancellationToken>());
        await fixture.RuntimeNodeService.DidNotReceive().GetAll(Arg.Any<ApplicationPagedSettings>(), Arg.Any<CancellationToken>());
        await fixture.ReleaseTargetService.DidNotReceive().GetAll(Arg.Any<ApplicationPagedSettings>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ArtifactOptionsSearchInStorageWithNormalizedPage()
    {
        var fixture = new Fixture();
        fixture.ArtifactService.Search(Arg.Any<ApplicationPagedSettings>(), "sales", "stock", "created", true, Arg.Any<CancellationToken>())
            .Returns(Page(new ArtifactModel { Id = "artifact", ArtifactType = "new", VersionNumber = "1.0.0" }));
        var page = fixture.CreatePage();
        Assert.IsType<BadRequestResult>(await page.OnGetArtifactOptionsAsync("", cancellationToken: CancellationToken.None));
        Assert.IsType<JsonResult>(await page.OnGetArtifactOptionsAsync("sales", 0, " stock ", CancellationToken.None));
        await fixture.ArtifactService.Received(1).Search(Arg.Is<ApplicationPagedSettings>(x => x.PageNumber == 1 && x.PageSize == 25), "sales", "stock", "created", true, Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NodeOptionsUseTheAppropriatePagedStorageQuery(bool allowedOnly)
    {
        var fixture = new Fixture();
        fixture.RuntimeNodeService.SearchAllowed(Arg.Any<ApplicationPagedSettings>(), "sales", "node", Arg.Any<CancellationToken>())
            .Returns(Page(new RuntimeNodeModel { Id = "node", Name = "Node", Code = "node" }));
        fixture.RuntimeNodeService.SearchEnabled(Arg.Any<ApplicationPagedSettings>(), "node", "name", false, Arg.Any<CancellationToken>())
            .Returns(Page(new RuntimeNodeModel { Id = "node", Name = "Node", Code = "node" }));
        var page = fixture.CreatePage();
        Assert.IsType<JsonResult>(await page.OnGetNodeOptionsAsync("sales", allowedOnly, 0, " node ", CancellationToken.None));
        if (allowedOnly)
            await fixture.RuntimeNodeService.Received(1).SearchAllowed(Arg.Is<ApplicationPagedSettings>(x => x.PageNumber == 1 && x.PageSize == 25), "sales", "node", Arg.Any<CancellationToken>());
        else
            await fixture.RuntimeNodeService.Received(1).SearchEnabled(Arg.Is<ApplicationPagedSettings>(x => x.PageNumber == 1 && x.PageSize == 25), "node", "name", false, Arg.Any<CancellationToken>());
        Assert.IsType<BadRequestResult>(await page.OnGetNodeOptionsAsync("", true, cancellationToken: CancellationToken.None));
    }

    [Fact]
    public async Task OnPostCreateRedirectsWhenNoOrchestrationIsSelected()
    {
        var fixture = new Fixture();
        var page = fixture.CreatePage();
        page.Input = new ReleasesIndexModel.ReleaseInput();

        var result = await page.OnPostCreateAsync(CancellationToken.None);

        Assert.IsType<RedirectToPageResult>(result);
        await fixture.ReleaseService.DidNotReceive().Create(Arg.Any<CreateReleaseInput>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task OnPostCreateReportsWhenArtifactDoesNotBelongToSelectedOrchestration()
    {
        var fixture = new Fixture();
        var page = fixture.CreatePage();
        page.Input = new ReleasesIndexModel.ReleaseInput
        {
            OrchestrationDefinitionId = "other.orchestration",
            ArtifactId = "artifact-sales",
            RuntimeNodeIds = ["runtime-enabled"]
        };

        var result = await page.OnPostCreateAsync(CancellationToken.None);

        Assert.IsType<RedirectToPageResult>(result);
        Assert.Equal("Release not created", page.TempData["OrchestratorMessage.Title"]);
        Assert.Contains("selected artifact", (string)page.TempData["OrchestratorMessage.Body"], StringComparison.OrdinalIgnoreCase);
        await fixture.ReleaseService.DidNotReceive().Create(Arg.Any<CreateReleaseInput>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task OnPostCreateRequiresAtLeastOneRuntimeNode()
    {
        var fixture = new Fixture();
        var page = fixture.CreatePage();
        page.Input = new ReleasesIndexModel.ReleaseInput
        {
            OrchestrationDefinitionId = "sales.sale.created",
            ArtifactId = "artifact-sales",
            RuntimeNodeIds = []
        };

        var result = await page.OnPostCreateAsync(CancellationToken.None);

        Assert.IsType<PageResult>(result);
        Assert.False(page.ModelState.IsValid);
        Assert.Contains(nameof(page.Input.RuntimeNodeIds), page.ModelState.Keys);
    }

    [Fact]
    public async Task OnPostCreateCreatesReleaseWithDistinctRuntimeNodes()
    {
        var fixture = new Fixture();
        CreateReleaseInput? captured = null;
        fixture.ReleaseService
            .Create(Arg.Do<CreateReleaseInput>(input => captured = input), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult("release-new"));
        var page = fixture.CreatePage();
        page.Input = new ReleasesIndexModel.ReleaseInput
        {
            OrchestrationDefinitionId = "sales.sale.created",
            ArtifactId = "artifact-sales",
            RequestedBy = "tester",
            Strategy = "Direct",
            RuntimeNodeIds = ["runtime-enabled", "", "runtime-enabled"],
            Notes = "rollout"
        };

        var result = await page.OnPostCreateAsync(CancellationToken.None);

        var redirect = Assert.IsType<RedirectToPageResult>(result);
        Assert.Equal("sales.sale.created", redirect.RouteValues!["OrchestrationId"]);
        Assert.NotNull(captured);
        Assert.Equal("artifact-sales", captured!.ArtifactId);
        Assert.Equal(["runtime-enabled"], captured.RuntimeNodeIds);
        Assert.Equal("rollout", captured.Notes);
    }

    [Fact]
    public async Task OnPostCreateSurfacesReleaseServiceErrors()
    {
        var fixture = new Fixture();
        fixture.ReleaseService
            .Create(Arg.Any<CreateReleaseInput>(), Arg.Any<CancellationToken>())
            .Returns<Task<string>>(_ => throw new InvalidOperationException("node policy missing"));
        var page = fixture.CreatePage();
        page.Input = new ReleasesIndexModel.ReleaseInput
        {
            OrchestrationDefinitionId = "sales.sale.created",
            ArtifactId = "artifact-sales",
            RuntimeNodeIds = ["runtime-enabled"]
        };

        var result = await page.OnPostCreateAsync(CancellationToken.None);

        Assert.IsType<PageResult>(result);
        Assert.Contains(page.ModelState[string.Empty]!.Errors, error => error.ErrorMessage == "node policy missing");
    }

    [Fact]
    public async Task FailedReleaseRetainsSelectionWithoutUnrelatedFormErrors()
    {
        var fixture = new Fixture();
        fixture.ReleaseService.Create(Arg.Any<CreateReleaseInput>(), Arg.Any<CancellationToken>())
            .Returns<Task<string>>(_ => throw new InvalidOperationException("Release already exists"));
        var page = fixture.CreatePage();
        page.Input = new ReleasesIndexModel.ReleaseInput
        {
            OrchestrationDefinitionId = "sales.sale.created", ArtifactId = "artifact-sales",
            Strategy = "Rollout", RuntimeNodeIds = ["runtime-enabled"]
        };
        page.ModelState.AddModelError("OrchestrationDefinitionId", "Unrelated required field");
        page.ModelState.AddModelError("AllowedNodes.OrchestrationDefinitionId", "Unrelated policy field");

        Assert.IsType<PageResult>(await page.OnPostCreateAsync());

        Assert.Equal("artifact-sales", page.SelectedArtifact.Id);
        Assert.Equal("Rollout", page.Input.Strategy);
        Assert.Equal(["runtime-enabled"], page.Input.RuntimeNodeIds);
        Assert.False(page.ModelState.ContainsKey("OrchestrationDefinitionId"));
        Assert.False(page.ModelState.ContainsKey("AllowedNodes.OrchestrationDefinitionId"));
        Assert.Contains(page.ModelState[string.Empty]!.Errors, error => error.ErrorMessage == "Release already exists");
    }

    [Fact]
    public async Task AllowedNodeValidationExcludesErrorsFromReleaseForm()
    {
        var page = new Fixture().CreatePage();
        page.ModelState.AddModelError("Input.ArtifactId", "Unrelated release field");
        page.ModelState.AddModelError("ArtifactId", "Unrelated unprefixed release field");

        Assert.IsType<PageResult>(await page.OnPostSaveAllowedNodesAsync());

        Assert.False(page.ModelState.ContainsKey("Input.ArtifactId"));
        Assert.False(page.ModelState.ContainsKey("ArtifactId"));
        Assert.Contains(page.ModelState[string.Empty]!.Errors, error => error.ErrorMessage.Contains("Select an orchestration"));
    }

    [Fact]
    public async Task OnPostCreateRejectsUnknownReleaseStrategyBeforeCallingApplicationService()
    {
        var fixture = new Fixture();
        var page = fixture.CreatePage();
        page.Input = new ReleasesIndexModel.ReleaseInput
        {
            OrchestrationDefinitionId = "sales.sale.created",
            ArtifactId = "artifact-sales",
            Strategy = "Unsupported",
            RuntimeNodeIds = ["runtime-enabled"]
        };

        var result = await page.OnPostCreateAsync(CancellationToken.None);

        Assert.IsType<PageResult>(result);
        Assert.Contains(page.ModelState[nameof(page.Input.Strategy)]!.Errors, error => error.ErrorMessage.Contains("Direct or Rollout", StringComparison.Ordinal));
        await fixture.ReleaseService.DidNotReceive().Create(Arg.Any<CreateReleaseInput>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task OnPostCreateRejectsRolloutForLifecycleArtifactBeforeCallingApplicationService()
    {
        var fixture = new Fixture();
        fixture.ArtifactService.GetById("artifact-deprecated", Arg.Any<CancellationToken>())
            .Returns(new ArtifactModel
            {
                Id = "artifact-deprecated",
                OrchestrationDefinitionId = "sales.sale.created",
                OrchestrationVersionId = "artifact-deprecated-version",
                OrchestrationDisplayName = "sales.sale.created",
                VersionLabel = "1.0.0",
                VersionNumber = "1.0.0",
                ArtifactType = "orchestration-version.deprecated",
                SchemaVersion = "1.0",
                Payload = "{}",
                Metadata = "{}",
                SourceEvent = "tests",
                SourceVersion = "1.0.0",
                Checksum = "checksum-deprecated",
                CreatedAtUtc = DateTime.UtcNow
            });
        var page = fixture.CreatePage();
        page.HttpContext.User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, "verified-operator") }, "test"));
        page.Input = new ReleasesIndexModel.ReleaseInput
        {
            OrchestrationDefinitionId = "sales.sale.created",
            ArtifactId = "artifact-deprecated",
            Strategy = "Rollout",
            RuntimeNodeIds = ["runtime-enabled"]
        };

        var result = await page.OnPostCreateAsync(CancellationToken.None);

        Assert.IsType<PageResult>(result);
        Assert.Contains(page.ModelState[nameof(page.Input.Strategy)]!.Errors, error => error.ErrorMessage.Contains("Deprecation and archive", StringComparison.Ordinal));
        await fixture.ReleaseService.DidNotReceive().Create(Arg.Any<CreateReleaseInput>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task OnPostCreateAcceptsRolloutForLegacyVersionSnapshotArtifacts()
    {
        var fixture = new Fixture();
        CreateReleaseInput? captured = null;
        fixture.ReleaseService
            .Create(Arg.Do<CreateReleaseInput>(input => captured = input), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult("release-new"));
        var page = fixture.CreatePage();
        page.Input = new ReleasesIndexModel.ReleaseInput
        {
            OrchestrationDefinitionId = "sales.sale.created",
            ArtifactId = "artifact-sales",
            Strategy = "Rollout",
            RuntimeNodeIds = ["runtime-enabled"]
        };

        var result = await page.OnPostCreateAsync(CancellationToken.None);

        Assert.IsType<RedirectToPageResult>(result);
        Assert.NotNull(captured);
        Assert.Equal("Rollout", captured!.Strategy);
    }

    [Fact]
    public async Task OnPostCreateAcceptsRolloutForNewVersionArtifacts()
    {
        var fixture = new Fixture();
        CreateReleaseInput? captured = null;
        fixture.ArtifactService.GetById("artifact-new", Arg.Any<CancellationToken>())
            .Returns(new ArtifactModel
            {
                Id = "artifact-new",
                OrchestrationDefinitionId = "sales.sale.created",
                OrchestrationVersionId = "artifact-new-version",
                OrchestrationDisplayName = "sales.sale.created",
                VersionLabel = "1.0.1",
                VersionNumber = "1.0.1",
                ArtifactType = "orchestration-version.new",
                SchemaVersion = "1.0",
                Payload = "{}",
                Metadata = "{}",
                SourceEvent = "tests",
                SourceVersion = "1.0.1",
                Checksum = "checksum-new",
                CreatedAtUtc = DateTime.UtcNow
            });
        fixture.ReleaseService
            .Create(Arg.Do<CreateReleaseInput>(input => captured = input), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult("release-new"));
        var page = fixture.CreatePage();
        page.Input = new ReleasesIndexModel.ReleaseInput
        {
            OrchestrationDefinitionId = "sales.sale.created",
            ArtifactId = "artifact-new",
            Strategy = "Rollout",
            RuntimeNodeIds = ["runtime-enabled"]
        };

        var result = await page.OnPostCreateAsync(CancellationToken.None);

        Assert.IsType<RedirectToPageResult>(result);
        Assert.NotNull(captured);
        Assert.Equal("Rollout", captured!.Strategy);
    }

    [Fact]
    public async Task OnPostCreatePassesDirectStrategyToApplicationService()
    {
        var fixture = new Fixture();
        CreateReleaseInput? captured = null;
        fixture.ReleaseService
            .Create(Arg.Do<CreateReleaseInput>(input => captured = input), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult("release-new"));
        var page = fixture.CreatePage();
        page.Input = new ReleasesIndexModel.ReleaseInput
        {
            OrchestrationDefinitionId = "sales.sale.created",
            ArtifactId = "artifact-sales",
            Strategy = "Direct",
            RuntimeNodeIds = ["runtime-enabled"]
        };

        await page.OnPostCreateAsync(CancellationToken.None);

        Assert.NotNull(captured);
        Assert.Equal("Direct", captured!.Strategy);
    }

    [Fact]
    public async Task PushSetsMessageForSuccessFailureAndExceptions()
    {
        var fixture = new Fixture();
        fixture.DeliveryService.Push("target-success", "web-ui", Arg.Any<CancellationToken>())
            .Returns(new RuntimeArtifactDeliveryResult { Succeeded = true, Message = "ready" });
        fixture.DeliveryService.Push("target-failed", "web-ui", Arg.Any<CancellationToken>())
            .Returns(new RuntimeArtifactDeliveryResult { Succeeded = false, Message = "not ready" });
        fixture.DeliveryService.Push("target-exception", "web-ui", Arg.Any<CancellationToken>())
            .Returns<RuntimeArtifactDeliveryResult>(_ => throw new InvalidOperationException("runtime unreachable"));
        var page = fixture.CreatePage();

        Assert.IsType<RedirectToPageResult>(await page.OnPostPushAsync("target-success", "sales.sale.created", CancellationToken.None));
        Assert.Equal("Artifact promoted", page.TempData["OrchestratorMessage.Title"]);
        Assert.Equal("success", page.TempData["OrchestratorMessage.Type"]);

        Assert.IsType<RedirectToPageResult>(await page.OnPostPushAsync("target-failed", "sales.sale.created", CancellationToken.None));
        Assert.Equal("Artifact promotion failed", page.TempData["OrchestratorMessage.Title"]);
        Assert.Equal("error", page.TempData["OrchestratorMessage.Type"]);

        Assert.IsType<RedirectToPageResult>(await page.OnPostPushAsync("target-exception", "sales.sale.created", CancellationToken.None));
        Assert.Equal("Artifact promotion failed", page.TempData["OrchestratorMessage.Title"]);
        Assert.Equal("runtime unreachable", page.TempData["OrchestratorMessage.Body"]);
    }

    [Fact]
    public async Task AllowedNodeEndpointsReturnAndSavePolicy()
    {
        var fixture = new Fixture();
        ReplaceOrchestrationNodePolicyInput? captured = null;
        fixture.PolicyService
            .Replace(Arg.Do<ReplaceOrchestrationNodePolicyInput>(input => captured = input), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        var page = fixture.CreatePage();

        var emptyResult = await page.OnGetAllowedNodesAsync(string.Empty, CancellationToken.None);
        var policyResult = await page.OnGetAllowedNodesAsync("sales.sale.created", CancellationToken.None);
        page.AllowedNodes = new ReleasesIndexModel.AllowedNodesInput
        {
            OrchestrationDefinitionId = "sales.sale.created",
            RuntimeNodeIds = ["runtime-enabled", "", "runtime-enabled"],
            UpdatedBy = ""
        };
        var saveResult = await page.OnPostSaveAllowedNodesAsync(CancellationToken.None);

        AssertJsonArrayLength(emptyResult, "runtimeNodeIds", 0);
        AssertJsonArrayLength(policyResult, "runtimeNodeIds", 1);
        var redirect = Assert.IsType<RedirectToPageResult>(saveResult);
        Assert.Equal("sales.sale.created", redirect.RouteValues!["OrchestrationId"]);
        Assert.NotNull(captured);
        Assert.Equal(["runtime-enabled"], captured!.RuntimeNodeIds);
        Assert.Equal("web-ui", captured.UpdatedBy);
    }

    [Fact]
    public async Task SavingAllowedNodesRequiresSelectedOrchestration()
    {
        var fixture = new Fixture();
        var page = fixture.CreatePage();
        page.AllowedNodes = new ReleasesIndexModel.AllowedNodesInput();

        var result = await page.OnPostSaveAllowedNodesAsync(CancellationToken.None);

        Assert.IsType<PageResult>(result);
        Assert.False(page.ModelState.IsValid);
        await fixture.PolicyService.DidNotReceive().Replace(Arg.Any<ReplaceOrchestrationNodePolicyInput>(), Arg.Any<CancellationToken>());
    }

    private static void AssertJsonArrayLength(IActionResult result, string propertyName, int expectedLength)
    {
        var json = Assert.IsType<JsonResult>(result);
        var document = System.Text.Json.JsonSerializer.SerializeToDocument(json.Value);
        Assert.Equal(expectedLength, document.RootElement.GetProperty(propertyName).GetArrayLength());
    }

    private static ApplicationPagedResult<T> Page<T>(params T[] rows)
        => new()
        {
            PageNumber = 1,
            PageSize = 100,
            TotalRows = rows.Length,
            TotalPages = 1,
            Rows = rows
        };

    private sealed class Fixture
    {
        public string OrchestrationId { get; set; } = "sales.sale.created";

        public IReleaseApplicationService ReleaseService { get; } = Substitute.For<IReleaseApplicationService>();

        public IReleaseTargetApplicationService ReleaseTargetService { get; } = Substitute.For<IReleaseTargetApplicationService>();

        public IArtifactApplicationService ArtifactService { get; } = Substitute.For<IArtifactApplicationService>();

        public IRuntimeNodeApplicationService RuntimeNodeService { get; } = Substitute.For<IRuntimeNodeApplicationService>();

        public IOrchestrationNodePolicyApplicationService PolicyService { get; } = Substitute.For<IOrchestrationNodePolicyApplicationService>();

        public IArtifactDeliveryApplicationService DeliveryService { get; } = Substitute.For<IArtifactDeliveryApplicationService>();

        public Fixture()
        {
            ReleaseService.GetAll(Arg.Any<ApplicationPagedSettings>(), Arg.Any<CancellationToken>())
                .Returns(Page(
                    new ReleaseModel
                    {
                        Id = "release-sales",
                        ArtifactId = "artifact-sales",
                        OrchestrationDefinitionId = "sales.sale.created",
                        RequestedBy = "tester",
                        Strategy = "Immediate",
                        Status = "Queued",
                        CreatedAtUtc = DateTime.UtcNow.AddMinutes(-2)
                    },
                    new ReleaseModel
                    {
                        Id = "release-other",
                        ArtifactId = "artifact-other",
                        OrchestrationDefinitionId = "other.orchestration",
                        RequestedBy = "tester",
                        Strategy = "Immediate",
                        Status = "Queued",
                        CreatedAtUtc = DateTime.UtcNow.AddMinutes(-1)
                    }));
            ReleaseService.Create(Arg.Any<CreateReleaseInput>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult("release-created"));
            ArtifactService.GetAll(Arg.Any<ApplicationPagedSettings>(), Arg.Any<CancellationToken>())
                .Returns(Page(
                    Artifact("artifact-sales", "sales.sale.created", DateTime.UtcNow),
                    Artifact("artifact-other", "other.orchestration", DateTime.UtcNow.AddMinutes(1))));
            ArtifactService.GetById("artifact-sales", Arg.Any<CancellationToken>())
                .Returns(Artifact("artifact-sales", "sales.sale.created", DateTime.UtcNow));
            PolicyService.GetOrchestration("sales.sale.created", Arg.Any<CancellationToken>())
                .Returns(new OrchestrationPolicyDefinitionModel { Id = "sales.sale.created", Key = "sales.sale.created", Name = "Sales Sale Created", IsActive = true });
            RuntimeNodeService.GetAll(Arg.Any<ApplicationPagedSettings>(), Arg.Any<CancellationToken>())
                .Returns(Page(
                    RuntimeNode("runtime-enabled", RuntimeNodeStatus.Enabled, false),
                    RuntimeNode("runtime-suspended", RuntimeNodeStatus.Suspend, false),
                    RuntimeNode("runtime-deleted", RuntimeNodeStatus.Enabled, true)));
            ReleaseTargetService.GetAll(Arg.Any<ApplicationPagedSettings>(), Arg.Any<CancellationToken>())
                .Returns(Page(
                    new ReleaseTargetModel
                    {
                        Id = "target-old",
                        ReleaseId = "release-sales",
                        RuntimeNodeId = "runtime-enabled",
                        ArtifactId = "artifact-sales",
                        Status = "Delivered",
                        AssignedAtUtc = DateTime.UtcNow.AddMinutes(-5)
                    },
                    new ReleaseTargetModel
                    {
                        Id = "target-new",
                        ReleaseId = "release-sales",
                        RuntimeNodeId = "runtime-enabled",
                        ArtifactId = "artifact-sales",
                        Status = "Pending",
                        AssignedAtUtc = DateTime.UtcNow
                    },
                    new ReleaseTargetModel
                    {
                        Id = "target-other",
                        ReleaseId = "release-other",
                        RuntimeNodeId = "runtime-enabled",
                        ArtifactId = "artifact-other",
                        Status = "Pending",
                        AssignedAtUtc = DateTime.UtcNow
                    }));
            PolicyService.GetOrchestrations(Arg.Any<CancellationToken>())
                .Returns([
                    new OrchestrationPolicyDefinitionModel
                    {
                        Id = "sales.sale.created",
                        Key = "sales.sale.created",
                        Name = "Sales Sale Created",
                        IsActive = true
                    },
                    new OrchestrationPolicyDefinitionModel
                    {
                        Id = "other.orchestration",
                        Key = "other.orchestration",
                        Name = "Other",
                        IsActive = true
                    }
                ]);
            PolicyService.Get("sales.sale.created", Arg.Any<CancellationToken>())
                .Returns(new OrchestrationNodePolicyModel
                {
                    OrchestrationDefinitionId = "sales.sale.created",
                    RuntimeNodeIds = ["runtime-enabled"]
                });
            PolicyService.GetByOrchestrationIds(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
                .Returns(new Dictionary<string, IReadOnlyCollection<string>>
                {
                    ["sales.sale.created"] = ["runtime-enabled"],
                    ["other.orchestration"] = []
                });
        }

        public ReleasesIndexModel CreatePage()
        {
            var page = new ReleasesIndexModel(
                ReleaseService,
                ReleaseTargetService,
                ArtifactService,
                RuntimeNodeService,
                PolicyService,
                DeliveryService);
            var httpContext = new DefaultHttpContext();
            page.PageContext = new PageContext { HttpContext = httpContext };
            page.TempData = new TempDataDictionary(httpContext, new InMemoryTempDataProvider());
            return page;
        }

        private static ArtifactModel Artifact(string id, string orchestrationDefinitionId, DateTime createdAtUtc)
            => new()
            {
                Id = id,
                OrchestrationDefinitionId = orchestrationDefinitionId,
                OrchestrationVersionId = $"{id}-version",
                OrchestrationDisplayName = orchestrationDefinitionId,
                VersionLabel = "1.0.0",
                VersionNumber = "1.0.0",
                ArtifactType = "orchestration-version-snapshot",
                SchemaVersion = "1.0",
                Payload = "{}",
                Metadata = "{}",
                SourceEvent = "tests",
                SourceVersion = "1.0.0",
                Checksum = $"checksum-{id}",
                CreatedAtUtc = createdAtUtc
            };

        private static RuntimeNodeModel RuntimeNode(string id, RuntimeNodeStatus status, bool isDeleted)
            => new()
            {
                Id = id,
                Name = id,
                Code = id,
                DistributionMode = DistributionMode.HybridSync.ToString(),
                EndpointBaseUri = "https://runtime.local",
                Status = status.ToString(),
                IsEnabled = status == RuntimeNodeStatus.Enabled,
                IsDeleted = isDeleted,
                RegisteredAtUtc = DateTime.UtcNow
            };
    }

    private sealed class InMemoryTempDataProvider : ITempDataProvider
    {
        private IDictionary<string, object> _values = new Dictionary<string, object>(StringComparer.Ordinal);

        public IDictionary<string, object> LoadTempData(HttpContext context)
            => _values;

        public void SaveTempData(HttpContext context, IDictionary<string, object> values)
        {
            _values = new Dictionary<string, object>(values, StringComparer.Ordinal);
        }
    }
}
