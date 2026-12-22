using Krackend.Sagas.Orchestrations.Abstractions.Runtime.Reactive;
using Krackend.Sagas.Orchestrations.Abstractions.Runtime.Storage;
using Krackend.Sagas.Orchestrations.Runtime.Distribution;
using Krackend.Sagas.Orchestrations.ControlPlane.Application.Design;
using Krackend.Sagas.Orchestrations.ControlPlane.Storage.EntityFramework.Infrastructure;
using Krackend.Sagas.Orchestrations.ControlPlane.WebUI;
using Krackend.Sagas.Orchestrations.ControlPlane.WebUI.Design;
using Krackend.Sagas.Orchestrations.ControlPlane.WebUI.Distribution;
using Krackend.Sagas.Orchestrations.Runtime.WebUI;
using Krackend.Sagas.Orchestrations.Runtime.Diagnostics;
using Krackend.Sagas.Orchestrations.ControlPlane.WebUI.Security;
using Krackend.Sagas.Orchestrations.Runtime.WebUI.Reactive;
using Krackend.Sagas.Orchestrations.WebUI.Shell;
using Krackend.Sagas.Orchestrations.WebUI.Shell.Navigation;
using global::ButterMorph.Web.Razor;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NSubstitute;
using ControlPlaneWebUiServices = Krackend.Sagas.Orchestrations.ControlPlane.WebUI.ServiceCollectionExtensions;
using DesignWebUiServices = Krackend.Sagas.Orchestrations.ControlPlane.WebUI.Design.ServiceCollectionExtensions;
using DistributionWebUiServices = Krackend.Sagas.Orchestrations.ControlPlane.WebUI.Distribution.ServiceCollectionExtensions;
using RuntimeWebUiServices = Krackend.Sagas.Orchestrations.Runtime.WebUI.ServiceCollectionExtensions;
using SecurityWebUiServices = Krackend.Sagas.Orchestrations.ControlPlane.WebUI.Security.ServiceCollectionExtensions;

namespace Krackend.Sagas.Orchestrations.Tests.WebUI;

using System.Reflection;
public sealed class WebUINavigationTests
{
    [Fact]
    public void TopBarNavigationResolverUsesParentForVersionDetails()
    {
        var url = Substitute.For<IUrlHelper>();
        url.ActionContext.Returns(new ActionContext(new DefaultHttpContext(), new RouteData(), new Microsoft.AspNetCore.Mvc.Abstractions.ActionDescriptor()));
        url.RouteUrl(Arg.Any<UrlRouteContext>()).Returns("/admin/design/orchestrations/one");
        var factory = Substitute.For<IUrlHelperFactory>();
        factory.GetUrlHelper(Arg.Any<ActionContext>()).Returns(url);
        var resolver = new DefaultOrchestratorTopBarNavigationResolver(factory,
            Options.Create(new OrchestratorTopBarNavigationOptions()));
        var context = CreateViewContext("OrchestratorDesign", "/OrchestrationVersions/Details",
            ("orchestrationId", "one"));

        var result = resolver.Resolve(context);

        Assert.NotNull(result);
        Assert.True(result.Visible);
        Assert.Equal("Back", result.Label);
        Assert.Equal("/admin/design/orchestrations/one", result.Url);
    }

    [Fact]
    public void TopBarNavigationResolverProvidesTheInstancesParentForSagaInstanceDetails()
    {
        var url = Substitute.For<IUrlHelper>();
        url.ActionContext.Returns(new ActionContext(new DefaultHttpContext(), new RouteData(), new Microsoft.AspNetCore.Mvc.Abstractions.ActionDescriptor()));
        url.RouteUrl(Arg.Any<UrlRouteContext>()).Returns("/runtime/instances");
        var factory = Substitute.For<IUrlHelperFactory>();
        factory.GetUrlHelper(Arg.Any<ActionContext>()).Returns(url);
        var resolver = new DefaultOrchestratorTopBarNavigationResolver(factory,
            Options.Create(new OrchestratorTopBarNavigationOptions()));

        var result = resolver.Resolve(CreateViewContext("OrchestratorRuntime", "/Instances/Detail", ("instanceId", "one")));

        Assert.NotNull(result);
        Assert.True(result.Visible);
        Assert.Equal("Back", result.Label);
        Assert.Equal("/runtime/instances", result.Url);
    }

    [Theory]
    [InlineData("OrchestratorDesign", "/Orchestrations/Create")]
    [InlineData("OrchestratorDistribution", "/ArtifactReleases/Index")]
    [InlineData("OrchestratorDistribution", "/Promotions/Index")]
    [InlineData("OrchestratorDistribution", "/Assignments/Index")]
    public void TopBarNavigationResolverProvidesContextualParentsForNestedCatalogFlows(
        string area,
        string page)
    {
        var url = Substitute.For<IUrlHelper>();
        url.ActionContext.Returns(new ActionContext(new DefaultHttpContext(), new RouteData(), new Microsoft.AspNetCore.Mvc.Abstractions.ActionDescriptor()));
        url.RouteUrl(Arg.Any<UrlRouteContext>()).Returns("/parent");
        var factory = Substitute.For<IUrlHelperFactory>();
        factory.GetUrlHelper(Arg.Any<ActionContext>()).Returns(url);
        var resolver = new DefaultOrchestratorTopBarNavigationResolver(factory,
            Options.Create(new OrchestratorTopBarNavigationOptions()));
        var values = page == "/Orchestrations/Create"
            ? Array.Empty<(string Key, string Value)>()
            : page == "/Assignments/Index" ? new[] { ("assignmentId", "one") }
            : new[] { ("orchestrationId", "sales.sale.created") };

        var result = resolver.Resolve(CreateViewContext(area, page, values));

        Assert.NotNull(result);
        Assert.True(result.Visible);
        Assert.Equal("Back", result.Label);
        Assert.Equal("/parent", result.Url);
    }

    [Fact]
    public void TopBarNavigationResolverHonorsHostOverridesAndCanDisableDefaults()
    {
        var factory = Substitute.For<IUrlHelperFactory>();
        var options = new OrchestratorTopBarNavigationOptions { EnableContextualBackNavigation = false };
        options.Overrides["OrchestratorDesign:/Reviews/Details"] = new OrchestratorTopBarBackOverrideOptions
        {
            Visible = true,
            Label = "Review queue",
            Url = " /ops/reviews "
        };
        var resolver = new DefaultOrchestratorTopBarNavigationResolver(factory, Options.Create(options));

        var overrideResult = resolver.Resolve(CreateViewContext("OrchestratorDesign", "/Reviews/Details"));
        var defaultResult = resolver.Resolve(CreateViewContext("OrchestratorDesign", "/Orchestrations/Details"));

        Assert.NotNull(overrideResult);
        Assert.True(overrideResult.Visible);
        Assert.Equal("Review queue", overrideResult.Label);
        Assert.Equal("/ops/reviews", overrideResult.Url);
        Assert.Null(defaultResult);
    }

    [Theory]
    [InlineData("/runtime/history?status=failed", "/runtime/history?status=failed")]
    [InlineData("https://example.com/outside", "/runtime/instances")]
    [InlineData("//example.com/outside", "/runtime/instances")]
    public void TopBarNavigationUsesSafeExplicitOriginOrParent(string origin, string expected)
    {
        var url = Substitute.For<IUrlHelper>();
        url.ActionContext.Returns(new ActionContext(new DefaultHttpContext(), new RouteData(), new Microsoft.AspNetCore.Mvc.Abstractions.ActionDescriptor()));
        url.RouteUrl(Arg.Any<UrlRouteContext>()).Returns("/runtime/instances");
        url.IsLocalUrl(Arg.Any<string>()).Returns(call => call.Arg<string>().StartsWith('/') && !call.Arg<string>().StartsWith("//"));
        var factory = Substitute.For<IUrlHelperFactory>();
        factory.GetUrlHelper(Arg.Any<ActionContext>()).Returns(url);
        var resolver = new DefaultOrchestratorTopBarNavigationResolver(factory, Options.Create(new OrchestratorTopBarNavigationOptions()));
        var context = CreateViewContext("OrchestratorRuntime", "/Instances/Detail", ("instanceId", "one"));
        context.HttpContext.Request.QueryString = QueryString.Create("returnUrl", origin);

        Assert.Equal(expected, resolver.Resolve(context).Url);
    }

    [Theory]
    [InlineData("/workspace/runtime/history", "/workspace/runtime/history")]
    [InlineData("/other/runtime/history", "/workspace/runtime/instances")]
    public void TopBarNavigationKeepsExplicitOriginsInsideTheHostPathBase(string origin, string expected)
    {
        var url = Substitute.For<IUrlHelper>();
        url.ActionContext.Returns(new ActionContext(new DefaultHttpContext(), new RouteData(), new Microsoft.AspNetCore.Mvc.Abstractions.ActionDescriptor()));
        url.RouteUrl(Arg.Any<UrlRouteContext>()).Returns("/workspace/runtime/instances");
        url.IsLocalUrl(Arg.Any<string>()).Returns(true);
        var factory = Substitute.For<IUrlHelperFactory>();
        factory.GetUrlHelper(Arg.Any<ActionContext>()).Returns(url);
        var resolver = new DefaultOrchestratorTopBarNavigationResolver(factory, Options.Create(new OrchestratorTopBarNavigationOptions()));
        var context = CreateViewContext("OrchestratorRuntime", "/Instances/Detail", ("instanceId", "one"));
        context.HttpContext.Request.PathBase = "/workspace";
        context.HttpContext.Request.QueryString = QueryString.Create("returnUrl", origin);

        Assert.Equal(expected, resolver.Resolve(context).Url);
    }

    [Fact]
    public void WebUiModulesRegisterNavigationContributorsInDeterministicOrder()
    {
        var services = new ServiceCollection();

        services.AddOrchestratorWebUIShell();
        DesignWebUiServices.AddOrchestratorDesignWebUI(services, options => options.RoutePrefix = "admin");
        DistributionWebUiServices.AddOrchestratorDistributionWebUI(services, options => options.RoutePrefix = "admin/distribution");
        SecurityWebUiServices.AddOrchestratorSecurityWebUI(services, options => options.RoutePrefix = "admin/security");
        RuntimeWebUiServices.AddOrchestratorRuntimeWebUI(services, options => options.RoutePrefix = "runtime");

        using var provider = services.BuildServiceProvider();
        var items = provider.GetRequiredService<OrchestratorNavigationRegistry>().GetItems().ToArray();

        Assert.Collection(
            items,
            item => AssertNavigation(item, "Overview", "OrchestratorDesign", "/Index", 0),
            item => AssertNavigation(item, "Orchestrations", "OrchestratorDesign", "/Orchestrations/Index", 10),
            item => AssertNavigation(item, "Reviews", "OrchestratorDesign", "/Reviews/Index", 15),
            item => AssertNavigation(item, "Environments", "OrchestratorDistribution", "/Environments/Index", 19),
            item => AssertNavigation(item, "Domains", "OrchestratorDesign", "/Domains/Index", 20),
            item => AssertNavigation(item, "Runtime Nodes", "OrchestratorDistribution", "/RuntimeNodes/Index", 20),
            item => AssertNavigation(item, "Artifacts", "OrchestratorDistribution", "/ArtifactReleases/Index", 22),
            item => AssertNavigation(item, "Releases", "OrchestratorDistribution", "/Promotions/Index", 23),
            item => AssertNavigation(item, "Metadata", "OrchestratorDesign", "/Metadata/Index", 30),
            item => AssertNavigation(item, "Teams", "OrchestratorSecurity", "/Teams/Index", 30),
            item => AssertNavigation(item, "Health", "OrchestratorRuntime", "/Health/Index", 34),
            item => AssertNavigation(item, "Dashboard", "OrchestratorRuntime", "/Dashboard/Index", 35),
            item => AssertNavigation(item, "Instances", "OrchestratorRuntime", "/Instances/Index", 36),
            item => AssertNavigation(item, "Statistics", "OrchestratorRuntime", "/Statistics/Index", 37),
            item => AssertNavigation(item, "History", "OrchestratorRuntime", "/Instances/History", 38),
            item => AssertNavigation(item, "Artifacts", "OrchestratorRuntime", "/Artifacts/Index", 39),
            item => AssertNavigation(item, "Design Nodes", "OrchestratorRuntime", "/DesignNodes/Index", 40));
    }

    [Fact]
    public void RuntimeWebUiAddsShellWhenRegisteredAlone()
    {
        var services = new ServiceCollection();

        services.AddLogging();
        RuntimeWebUiServices.AddOrchestratorRuntimeWebUI(services);

        using var provider = services.BuildServiceProvider();

        Assert.NotNull(provider.GetRequiredService<OrchestratorNavigationRegistry>());
        Assert.Single(provider.GetServices<IOrchestratorNavigationContributor>());
        Assert.Contains(services, descriptor => descriptor.ServiceType == typeof(IRuntimeDiagnosticsReader));
    }

    [Fact]
    public void WebUiShellRegistersDefaultThemeServices()
    {
        var services = new ServiceCollection();

        services.AddOrchestratorWebUIShell();

        using var provider = services.BuildServiceProvider();
        var theme = provider.GetRequiredService<IOptions<OrchestratorWebUIThemeOptions>>().Value;

        Assert.Equal("Orchestrator", theme.Title);
        Assert.Equal("K", theme.BrandMark);
        Assert.Equal(string.Empty, theme.TopBarContext);
        Assert.Equal(OrchestratorWebUIThemeMode.Light, theme.Mode);
        Assert.Equal("#087a57", theme.PrimaryColor);
        Assert.Equal("#20e7a0", theme.Dark.PrimaryColor);
        Assert.IsType<DefaultOrchestratorThemeCssRenderer>(
            provider.GetRequiredService<IOrchestratorThemeCssRenderer>());
        Assert.IsType<DefaultOrchestratorThemeModeAccessor>(
            provider.GetRequiredService<IOrchestratorThemeModeAccessor>());
    }

    [Fact]
    public void ThemeOptionsExposeTheConfiguredDarkCssMode()
    {
        var theme = new OrchestratorWebUIThemeOptions
        {
            Mode = OrchestratorWebUIThemeMode.Dark
        };

        Assert.Equal("dark", theme.CssMode);
    }

    [Fact]
    public void ThemeOptionsExposeLightCssModeWhenDarkModeIsNotConfigured()
    {
        var theme = new OrchestratorWebUIThemeOptions
        {
            Mode = OrchestratorWebUIThemeMode.Light
        };

        Assert.Equal("light", theme.CssMode);
    }

    [Fact]
    public void ControlPlaneWebUiNormalizesBlankRoutePrefixesAndSchemaRegistryKeys()
    {
        var extensions = typeof(ControlPlaneWebUiServices);
        var normalizePrefix = extensions.GetMethod("NormalizePrefix", BindingFlags.NonPublic | BindingFlags.Static)!;
        var normalizeProvider = extensions.GetMethod("NormalizeSchemaRegistryProviderKey", BindingFlags.NonPublic | BindingFlags.Static)!;

        Assert.Equal("admin/design", normalizePrefix.Invoke(null, ["/", "admin/design"]));
        Assert.Equal("admin/design", normalizePrefix.Invoke(null, [null!, "admin/design"]));
        Assert.Equal("custom/design", normalizePrefix.Invoke(null, ["/custom/design/", "admin/design"]));
        Assert.Equal("knowl", normalizeProvider.Invoke(null, [" "]));
        Assert.Equal("registry", normalizeProvider.Invoke(null, [" registry "]));
    }

    [Fact]
    public void ThemeModeAccessorUsesCookieBeforeConfiguredDefault()
    {
        var services = new ServiceCollection();

        services.AddOrchestratorWebUIShell(options => options.Mode = OrchestratorWebUIThemeMode.Light);

        using var provider = services.BuildServiceProvider();
        var httpContextAccessor = provider.GetRequiredService<IHttpContextAccessor>();
        httpContextAccessor.HttpContext = new DefaultHttpContext();
        httpContextAccessor.HttpContext.Request.Headers.Cookie = ".Krackend.Orchestrator.ThemeMode=dark";

        var accessor = provider.GetRequiredService<IOrchestratorThemeModeAccessor>();
        var theme = provider.GetRequiredService<IOptions<OrchestratorWebUIThemeOptions>>().Value;

        Assert.Equal(OrchestratorWebUIThemeMode.Dark, accessor.GetMode(theme));
        Assert.Equal("dark", accessor.GetCssMode(theme));
    }

    [Fact]
    public void ThemeModeAccessorHandlesLightUnknownMissingContextAndConstructorGuards()
    {
        var httpContextAccessor = new HttpContextAccessor();
        var options = Options.Create(new OrchestratorThemeModeCookieOptions());
        var accessor = new DefaultOrchestratorThemeModeAccessor(httpContextAccessor, options);

        Assert.Equal(OrchestratorWebUIThemeMode.Light, accessor.GetMode(null!));
        Assert.Equal("light", accessor.GetCssMode(null!));

        httpContextAccessor.HttpContext = new DefaultHttpContext();
        httpContextAccessor.HttpContext.Request.Headers.Cookie = ".Krackend.Orchestrator.ThemeMode=light";
        Assert.Equal(OrchestratorWebUIThemeMode.Light, accessor.GetMode(new OrchestratorWebUIThemeOptions
        {
            Mode = OrchestratorWebUIThemeMode.Dark
        }));

        httpContextAccessor.HttpContext.Request.Headers.Cookie = ".Krackend.Orchestrator.ThemeMode=other";
        Assert.Equal(OrchestratorWebUIThemeMode.Dark, accessor.GetMode(new OrchestratorWebUIThemeOptions
        {
            Mode = OrchestratorWebUIThemeMode.Dark
        }));
        Assert.Throws<ArgumentNullException>(() => new DefaultOrchestratorThemeModeAccessor(null!, options));
        Assert.Throws<ArgumentNullException>(() => new DefaultOrchestratorThemeModeAccessor(httpContextAccessor, null!));
        Assert.Throws<ArgumentNullException>(() => new DefaultOrchestratorThemeModeAccessor(
            httpContextAccessor,
            Options.Create<OrchestratorThemeModeCookieOptions>(null!)));
    }

    [Fact]
    public void ControlPlaneWebUiRegistersConfiguredTheme()
    {
        var services = new ServiceCollection();

        ControlPlaneWebUiServices.AddOrchestratorControlPlaneWebUI(services, options =>
        {
            options.Theme.Title = "Atlas";
            options.Theme.Subtitle = "Control Plane";
            options.Theme.TopBarContext = "Operations";
            options.Theme.BrandMark = "A";
            options.Theme.Mode = OrchestratorWebUIThemeMode.Dark;
            options.Theme.PrimaryColor = "#112233";
            options.Theme.Dark.PrimaryColor = "#445566";
            options.Theme.IconCssClass = "bi-box";
        });

        using var provider = services.BuildServiceProvider();
        var theme = provider.GetRequiredService<IOptions<OrchestratorWebUIThemeOptions>>().Value;

        Assert.Equal("Atlas", theme.Title);
        Assert.Equal("Control Plane", theme.Subtitle);
        Assert.Equal("Operations", theme.TopBarContext);
        Assert.Equal("A", theme.BrandMark);
        Assert.Equal(OrchestratorWebUIThemeMode.Dark, theme.Mode);
        Assert.Equal("#112233", theme.PrimaryColor);
        Assert.Equal("#445566", theme.Dark.PrimaryColor);
        Assert.Equal("bi-box", theme.IconCssClass);
    }

    [Fact]
    public void ControlPlaneWebUiPropagatesThemeToButterMorphDesigner()
    {
        var services = new ServiceCollection();

        ControlPlaneWebUiServices.AddOrchestratorControlPlaneWebUI(services, options =>
        {
            options.Theme.Mode = OrchestratorWebUIThemeMode.Dark;
            options.Theme.PrimaryColor = "#0b3d91";
            options.Theme.PrimaryHoverColor = "#082f6f";
            options.Theme.SidebarBackgroundColor = "#061a36";
            options.Theme.SidebarMutedTextColor = "#9fb6d8";
            options.Theme.ContentBackgroundColor = "#f2f6fb";
            options.Theme.SurfaceColor = "#ffffff";
            options.Theme.Light.MutedTextColor = "#52657f";
            options.Theme.Light.SidebarTextColor = "#f0f4ff";
            options.Theme.Light.BorderColor = "#cbd8e8";
            options.Theme.Light.DangerColor = "#ad3040";
            options.Theme.Light.SubtleBackgroundColor = "#eaf1fa";
            options.Theme.Dark.PrimaryColor = "#73a8ff";
            options.Theme.Dark.PrimaryHoverColor = "#96beff";
            options.Theme.Dark.SidebarBackgroundColor = "#031021";
            options.Theme.Dark.SidebarMutedTextColor = "#9eb7d9";
            options.Theme.Dark.SidebarTextColor = "#e0eaff";
            options.Theme.Dark.ContentBackgroundColor = "#07111f";
            options.Theme.Dark.SurfaceColor = "#0d1b2f";
            options.Theme.Dark.TextColor = "#edf6ff";
            options.Theme.Dark.MutedTextColor = "#9fb0c8";
            options.Theme.Dark.BorderColor = "#203654";
            options.Theme.Dark.DangerColor = "#ffacba";
            options.Theme.Dark.SubtleBackgroundColor = "#10243d";
        });

        using var provider = services.BuildServiceProvider();
        var butterMorphOptions = provider.GetRequiredService<IOptions<ButterMorphRazorDesignerOptions>>().Value;

        Assert.False(butterMorphOptions.ShowSchemaActions);
        Assert.Equal(ButterMorphDesignerThemeMode.Dark, butterMorphOptions.Theme.Mode);
        Assert.Equal(ButterMorphDesignerThemeMode.Dark, butterMorphOptions.Theme.DefaultMode);
        Assert.Equal("#0b3d91", butterMorphOptions.Theme.Light.PrimaryColor);
        Assert.Equal("#082f6f", butterMorphOptions.Theme.Light.PrimaryDarkColor);
        Assert.Equal("#f2f6fb", butterMorphOptions.Theme.Light.BackgroundColor);
        Assert.Equal("#eaf1fa", butterMorphOptions.Theme.Light.SurfaceSoftColor);
        Assert.Equal("#e2eaf2", butterMorphOptions.Theme.Light.BorderColor);
        Assert.Equal("#ad3040", butterMorphOptions.Theme.Light.DangerColor);
        Assert.Equal("#253956", butterMorphOptions.Theme.Light.SidebarBorderColor);
        Assert.Equal("#f0f4ff", butterMorphOptions.Theme.Light.SidebarActiveTextColor);
        Assert.Equal("#73a8ff", butterMorphOptions.Theme.Dark.PrimaryColor);
        Assert.Equal("#96beff", butterMorphOptions.Theme.Dark.PrimaryHoverColor);
        Assert.Equal("#07111f", butterMorphOptions.Theme.Dark.BackgroundColor);
        Assert.Equal("#0d1b2f", butterMorphOptions.Theme.Dark.SurfaceColor);
        Assert.Equal("#10243d", butterMorphOptions.Theme.Dark.SurfaceSoftColor);
        Assert.Equal("#172a43", butterMorphOptions.Theme.Dark.BorderColor);
        Assert.Equal("#ffacba", butterMorphOptions.Theme.Dark.DangerColor);
        Assert.Equal("#223146", butterMorphOptions.Theme.Dark.SidebarBorderColor);
        Assert.Equal("#e0eaff", butterMorphOptions.Theme.Dark.SidebarActiveTextColor);
    }

    [Fact]
    public void ButterMorphThemeMapperIgnoresNullsAndFallsBackWhenColorsAreInvalid()
    {
        var mapperType = typeof(ControlPlaneWebUiServices).Assembly.GetType(
            "Krackend.Sagas.Orchestrations.ControlPlane.WebUI.Design.ButterMorph.OrchestrationButterMorphThemeMapper",
            throwOnError: true)!;
        var mapper = Activator.CreateInstance(mapperType, nonPublic: true)!;
        var apply = mapperType.GetMethod("Apply")!;
        var source = new OrchestratorWebUIThemeOptions
        {
            Mode = OrchestratorWebUIThemeMode.Light
        };
        source.Light.BorderColor = " ";
        source.Light.SurfaceColor = "#ffffff";
        source.Light.PrimaryColor = "#zzzzzz";
        source.Light.SidebarBackgroundColor = "blue";
        source.Light.SidebarMutedTextColor = "#ffffff";
        var target = new ButterMorphDesignerThemeOptions();

        apply.Invoke(mapper, [null, target]);
        apply.Invoke(mapper, [source, null]);
        apply.Invoke(mapper, [source, target]);

        Assert.Equal(ButterMorphDesignerThemeMode.Light, target.Mode);
        Assert.Equal(" ", target.Light.BorderColor);
        Assert.Equal("#zzzzzz", target.Light.StrongBorderColor);
        Assert.Equal("blue", target.Light.SidebarBorderColor);
    }

    [Fact]
    public void RuntimeWebUiRegistersConfiguredTheme()
    {
        var services = new ServiceCollection();

        services.AddLogging();
        RuntimeWebUiServices.AddOrchestratorRuntimeWebUI(services, options =>
        {
            options.RoutePrefix = "node";
            options.Theme.Title = "Krackend Node";
            options.Theme.Subtitle = "Runtime";
            options.Theme.PrimaryColor = "#223344";
            options.Theme.Dark.SurfaceColor = "#101820";
        });

        using var provider = services.BuildServiceProvider();
        var runtimeOptions = provider.GetRequiredService<IOptions<OrchestratorRuntimeWebUIOptions>>().Value;
        var theme = provider.GetRequiredService<IOptions<OrchestratorWebUIThemeOptions>>().Value;

        Assert.Equal("node", runtimeOptions.RoutePrefix);
        Assert.Equal("Krackend Node", theme.Title);
        Assert.Equal("Runtime", theme.Subtitle);
        Assert.Equal("#223344", theme.PrimaryColor);
        Assert.Equal("#101820", theme.Dark.SurfaceColor);
    }

    [Fact]
    public void ThemeCssRendererOutputsLightAndDarkPalettes()
    {
        var renderer = new DefaultOrchestratorThemeCssRenderer();
        var theme = new OrchestratorWebUIThemeOptions
        {
            PrimaryColor = "#123456"
        };
        theme.PrimaryHoverColor = " #abc ";
        theme.Dark.PrimaryColor = "#abcdef";
        theme.Dark.PrimaryHoverColor = "#12345678";
        theme.Dark.SurfaceColor = "red";

        var css = renderer.RenderThemeRules(theme);
        var defaultCss = renderer.RenderThemeRules(null);

        Assert.Contains(":root[data-krackend-theme=\"light\"]", css);
        Assert.Contains(":root[data-krackend-theme=\"dark\"]", css);
        Assert.Contains("--krackend-primary:#123456;", css);
        Assert.Contains("--krackend-primary-hover:#abc;", css);
        Assert.Contains("--krackend-primary:#abcdef;", css);
        Assert.Contains("--krackend-primary-hover:#12345678;", css);
        Assert.Contains("--krackend-surface:#0b1613;", css);
        Assert.Contains("--krackend-primary:#087a57;", defaultCss);
        Assert.DoesNotContain("red", css);
    }

    [Fact]
    public void ThemeOptionsApplyFromCopiesValuesAndKeepsCurrentValuesWhenSourceIsNull()
    {
        var target = new OrchestratorWebUIThemeOptions
        {
            Mode = OrchestratorWebUIThemeMode.Light,
            PrimaryColor = "#111111"
        };
        var source = new OrchestratorWebUIThemeOptions
        {
            Title = "Ops",
            Subtitle = "Runtime",
            Mode = OrchestratorWebUIThemeMode.Dark,
            IconCssClass = "bi-lightning",
            IconImageUrl = "/logo.svg",
            PrimaryColor = "#222222"
        };

        target.ApplyFrom(null);
        Assert.Equal("#111111", target.PrimaryColor);

        target.ApplyFrom(source);

        Assert.Equal("Ops", target.Title);
        Assert.Equal("Runtime", target.Subtitle);
        Assert.Equal(OrchestratorWebUIThemeMode.Dark, target.Mode);
        Assert.Equal("dark", target.CssMode);
        Assert.Equal("bi-lightning", target.IconCssClass);
        Assert.Equal("/logo.svg", target.IconImageUrl);
        Assert.Equal("#222222", target.PrimaryColor);
    }

    [Fact]
    public void RuntimeWebUiRegistersSignalRReactivePublisher()
    {
        var services = new ServiceCollection();

        services.AddLogging();
        RuntimeWebUiServices.AddOrchestratorRuntimeWebUI(services);

        using var provider = services.BuildServiceProvider();

        Assert.IsType<SignalRRuntimeReactiveEventPublisher>(
            provider.GetRequiredService<IRuntimeReactiveEventPublisher>());
        Assert.NotNull(typeof(RuntimeReactiveEndpointRouteBuilderExtensions)
            .GetMethod(nameof(RuntimeReactiveEndpointRouteBuilderExtensions.MapOrchestratorRuntimeReactiveHub)));
    }

    [Fact]
    public void WebUiModulesConfigureRazorPageAreaRoutes()
    {
        var services = new ServiceCollection();

        services.AddLogging();
        DesignWebUiServices.AddOrchestratorDesignWebUI(services);
        DistributionWebUiServices.AddOrchestratorDistributionWebUI(services);
        SecurityWebUiServices.AddOrchestratorSecurityWebUI(services);
        RuntimeWebUiServices.AddOrchestratorRuntimeWebUI(services);

        using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptions<RazorPagesOptions>>().Value;

        Assert.Equal(32, options.Conventions.Count);
    }

    [Fact]
    public async Task DistributionWebUiMapsItsCatalogRoutes()
    {
        var builder = WebApplication.CreateBuilder();
        DistributionWebUiServices.AddOrchestratorDistributionWebUI(builder.Services);
        await using var app = builder.Build();
        app.MapRazorPages();

        var routes = ((IEndpointRouteBuilder)app).DataSources
            .SelectMany(source => source.Endpoints)
            .OfType<RouteEndpoint>()
            .Select(endpoint => endpoint.RoutePattern.RawText)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        Assert.Contains("admin/distribution/environments", routes);
        Assert.Contains("admin/distribution/runtime-nodes", routes);
        Assert.Contains("admin/distribution/artifacts", routes);
        Assert.Contains("admin/distribution/releases", routes);
        Assert.Contains("admin/distribution/assignments", routes);
    }

    [Fact]
    public async Task RuntimeWebUiMapsRuntimeRazorPageRoutesWhenRegisteredByExtension()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = "Development"
        });

        builder.Services.AddLogging();
        builder.Services.AddScoped<IRuntimeDiagnosticsReader, NoopRuntimeDiagnosticsReader>();
        builder.Services.AddSingleton(Substitute.For<IRuntimeArtifactRepository>());
        builder.Services.AddSingleton(Substitute.For<IControlPlaneArtifactPullService>());
        RuntimeWebUiServices.AddOrchestratorRuntimeWebUI(builder.Services, options => options.RoutePrefix = "runtime");

        await using var app = builder.Build();

        app.MapRazorPages();

        var routes = ((IEndpointRouteBuilder)app).DataSources
            .SelectMany(dataSource => dataSource.Endpoints)
            .OfType<RouteEndpoint>()
            .Select(endpoint => endpoint.RoutePattern.RawText)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        Assert.Contains("runtime", routes);
        Assert.Contains("runtime/instances", routes);
        Assert.Contains("runtime/dashboard", routes);
        Assert.Contains("runtime/statistics", routes);
        Assert.Contains("runtime/instances/{instanceId}", routes);
        Assert.Contains("runtime/history", routes);
        Assert.Contains("runtime/artifacts", routes);
        Assert.Contains("runtime/artifacts/{artifactId}/lifecycle", routes);
        Assert.Contains("runtime/design-nodes", routes);
        Assert.Contains("runtime/design-nodes/releases", routes);
    }

    [Fact]
    public async Task RuntimeWebUiUsesDefaultRoutesAndLiveHubWhenPrefixIsBlank()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = "Development"
        });

        builder.Services.AddLogging();
        builder.Services.AddScoped<IRuntimeDiagnosticsReader, NoopRuntimeDiagnosticsReader>();
        builder.Services.AddSingleton(Substitute.For<IRuntimeArtifactRepository>());
        builder.Services.AddSingleton(Substitute.For<IControlPlaneArtifactPullService>());
        RuntimeWebUiServices.AddOrchestratorRuntimeWebUI(builder.Services, options => options.RoutePrefix = " ");

        await using var app = builder.Build();
        app.MapRazorPages();
        app.MapOrchestratorRuntimeReactiveHub();

        var endpointDataSources = ((IEndpointRouteBuilder)app).DataSources;
        var routes = endpointDataSources
            .SelectMany(dataSource => dataSource.Endpoints)
            .OfType<RouteEndpoint>()
            .Select(endpoint => endpoint.RoutePattern.RawText)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        Assert.Contains("runtime", routes);
        Assert.NotEmpty(endpointDataSources);
    }

    [Fact]
    public async Task DesignWebUiMapsLifecycleReviewRoutesWhenRegisteredByExtension()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = "Development"
        });

        builder.Services.AddLogging();
        ControlPlaneWebUiServices.AddOrchestratorControlPlane(builder.Services, options =>
        {
            options.AdminRootPath = "admin";
            options.ConfigureStorage = storage => storage.UseInMemoryDatabase($"lifecycle-review-routes-{Guid.NewGuid():N}");
        });

        await using var app = builder.Build();

        app.MapRazorPages();

        var routes = ((IEndpointRouteBuilder)app).DataSources
            .SelectMany(dataSource => dataSource.Endpoints)
            .OfType<RouteEndpoint>()
            .Select(endpoint => endpoint.RoutePattern.RawText)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        Assert.Contains("admin/design/reviews", routes);
        Assert.Contains("admin/design/reviews/{reviewId}", routes);
    }

    [Fact]
    public void DesignAreaRouteHelpersNormalizePrefixesAndRootAliases()
    {
        var configureType = typeof(DesignWebUiServices).GetNestedType(
            "ConfigureDesignAreaRoutes",
            System.Reflection.BindingFlags.NonPublic)!;
        var normalize = configureType.GetMethod(
            "NormalizePrefix",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
        var root = configureType.GetMethod(
            "GetRootPrefix",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;

        Assert.Equal("admin/design", normalize.Invoke(null, [null]));
        Assert.Equal("admin/design", normalize.Invoke(null, [" / "]));
        Assert.Equal("ops/design", normalize.Invoke(null, [" /ops/design/ "]));
        Assert.Equal("ops", root.Invoke(null, ["ops/design"]));
        Assert.Equal("ops", root.Invoke(null, ["ops/Design"]));
        Assert.Equal(string.Empty, root.Invoke(null, ["design"]));
        Assert.Equal(string.Empty, root.Invoke(null, ["ops/runtime"]));
    }

    [Fact]
    public void ControlPlaneWebUiRegistersExpectedDefaultRoutePrefixes()
    {
        var services = new ServiceCollection();

        ControlPlaneWebUiServices.AddOrchestratorControlPlaneWebUI(services);

        using var provider = services.BuildServiceProvider();

        Assert.Equal("admin/design", provider.GetRequiredService<IOptions<OrchestratorDesignWebUIOptions>>().Value.RoutePrefix);
        Assert.Equal("admin/distribution", provider.GetRequiredService<IOptions<OrchestratorDistributionWebUIOptions>>().Value.RoutePrefix);
        Assert.Equal("admin/security", provider.GetRequiredService<IOptions<OrchestratorSecurityWebUIOptions>>().Value.RoutePrefix);
    }

    [Fact]
    public void ControlPlaneAreaRoutesUseDefaultsWhenPrefixesAreBlank()
    {
        var services = new ServiceCollection();

        DistributionWebUiServices.AddOrchestratorDistributionWebUI(services, options => options.RoutePrefix = " ");
        SecurityWebUiServices.AddOrchestratorSecurityWebUI(services, options => options.RoutePrefix = " ");

        using var provider = services.BuildServiceProvider();
        var routes = provider.GetRequiredService<IOptions<RazorPagesOptions>>().Value;

        Assert.NotEmpty(routes.Conventions);
    }

    [Fact]
    public void ControlPlaneWebUiRegistersAggregateDefaultsAndNormalizesOptions()
    {
        var services = new ServiceCollection();

        ControlPlaneWebUiServices.AddOrchestratorControlPlaneWebUI(services, options =>
        {
            options.DesignRoutePrefix = " /control/design/ ";
            options.DistributionRoutePrefix = " /control/distribution/ ";
            options.SecurityRoutePrefix = " /control/security/ ";
            options.DefaultSchemaRegistryProviderKey = " atlas ";
        });

        using var provider = services.BuildServiceProvider();
        var designOptions = provider.GetRequiredService<IOptions<OrchestratorDesignWebUIOptions>>().Value;
        var distributionOptions = provider.GetRequiredService<IOptions<OrchestratorDistributionWebUIOptions>>().Value;
        var securityOptions = provider.GetRequiredService<IOptions<OrchestratorSecurityWebUIOptions>>().Value;

        Assert.Equal("control/design", designOptions.RoutePrefix);
        Assert.Equal("atlas", designOptions.DefaultSchemaRegistryProviderKey);
        Assert.Equal("control/distribution", distributionOptions.RoutePrefix);
        Assert.Equal("control/security", securityOptions.RoutePrefix);
    }

    [Fact]
    public void ControlPlaneAggregateRegistersApplicationStorageAndWebUi()
    {
        var services = new ServiceCollection();

        ControlPlaneWebUiServices.AddOrchestratorControlPlane(services, options =>
        {
            options.AdminRootPath = " /ops/ ";
            options.DefaultSchemaRegistryProviderKey = " ";
            options.ConfigureStorage = db => db.UseInMemoryDatabase($"control-plane-webui-{Guid.NewGuid():N}");
        });

        using var provider = services.BuildServiceProvider();

        Assert.NotNull(provider.GetRequiredService<ControlPlaneDbContext>());
        Assert.NotNull(provider.GetRequiredService<IOrchestrationSchemaContextBuilder>());
        Assert.Equal("ops/design", provider.GetRequiredService<IOptions<OrchestratorDesignWebUIOptions>>().Value.RoutePrefix);
        Assert.Equal("ops/distribution", provider.GetRequiredService<IOptions<OrchestratorDistributionWebUIOptions>>().Value.RoutePrefix);
        Assert.Equal("ops/security", provider.GetRequiredService<IOptions<OrchestratorSecurityWebUIOptions>>().Value.RoutePrefix);
        Assert.Equal("knowl", provider.GetRequiredService<IOptions<OrchestratorDesignWebUIOptions>>().Value.DefaultSchemaRegistryProviderKey);
    }

    [Fact]
    public void WebUiModulesRejectNullConfigurationCallbacks()
    {
        var services = new ServiceCollection();

        Assert.Throws<ArgumentNullException>(() => DesignWebUiServices.AddOrchestratorDesignWebUI(services, null!));
        Assert.Throws<ArgumentNullException>(() => services.AddOrchestratorWebUIShell(null!));
        Assert.Throws<ArgumentNullException>(() => RuntimeWebUiServices.AddOrchestratorRuntimeWebUI(services, null!));
        Assert.Throws<ArgumentNullException>(() => ControlPlaneWebUiServices.AddOrchestratorControlPlaneWebUI(services, null!));
        Assert.Throws<ArgumentNullException>(() => ControlPlaneWebUiServices.AddOrchestratorControlPlane(services, null!));
        Assert.Throws<InvalidOperationException>(() => ControlPlaneWebUiServices.AddOrchestratorControlPlane(services, _ => { }));
    }

    private static void AssertNavigation(
        OrchestratorNavigationItem item,
        string label,
        string area,
        string page,
        int order)
    {
        Assert.Equal(label, item.Label);
        Assert.Equal(area, item.Area);
        Assert.Equal(page, item.Page);
        Assert.Equal(order, item.Order);
    }

    private static ViewContext CreateViewContext(string area, string page, params (string Key, string Value)[] values)
    {
        var routeData = new RouteData();
        routeData.Values["area"] = area;
        routeData.Values["page"] = page;
        foreach (var (key, value) in values)
        {
            routeData.Values[key] = value;
        }

        return new ViewContext
        {
            HttpContext = new DefaultHttpContext(),
            RouteData = routeData,
            ActionDescriptor = new Microsoft.AspNetCore.Mvc.Abstractions.ActionDescriptor()
        };
    }

    private sealed class NoopRuntimeDiagnosticsReader : IRuntimeDiagnosticsReader
    {
        public Task<RuntimeDashboardSnapshotModel> GetSnapshot(CancellationToken cancellationToken = default)
        {
            var summary = EmptySummary();
            return Task.FromResult(new RuntimeDashboardSnapshotModel(summary, [], [], []));
        }

        public Task<RuntimeDashboardSummaryModel> GetSummary(CancellationToken cancellationToken = default)
        {
            var summary = EmptySummary();
            return Task.FromResult(new RuntimeDashboardSummaryModel(summary, [], []));
        }

        public Task<InstanceDetailModel> GetDetail(string instanceId, CancellationToken cancellationToken = default)
        {
            var now = DateTime.UtcNow;
            var row = new InstanceRowModel(
                instanceId,
                "noop",
                "1.0.0",
                "noop",
                "noop",
                "noop",
                "Completed",
                "od-status-active",
                null,
                null,
                now,
                now,
                null,
                now,
                null,
                string.Empty);

            return Task.FromResult(new InstanceDetailModel(row, [], [], [], "{}", "{}", [], [], []));
        }

        private static RuntimeSummaryModel EmptySummary()
        {
            var now = DateTime.UtcNow;
            return new RuntimeSummaryModel(0, 0, 0, 0, 0, 0, now.AddMinutes(-1), now.AddHours(-1));
        }
    }
}
