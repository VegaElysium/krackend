using Microsoft.AspNetCore.Mvc.ApplicationModels;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Krackend.Sagas.Orchestrations.Runtime.WebUI.Routing;

internal sealed class ConfigureRuntimeAreaRoutes : IConfigureOptions<RazorPagesOptions>
{
    private readonly OrchestratorRuntimeWebUIOptions _options;

    public ConfigureRuntimeAreaRoutes(IOptions<OrchestratorRuntimeWebUIOptions> options)
    {
        _options = options.Value;
    }

    public void Configure(RazorPagesOptions options)
    {
        var prefix = string.IsNullOrWhiteSpace(_options.RoutePrefix) ? "runtime" : _options.RoutePrefix.Trim('/');
        options.Conventions.AddAreaPageRoute("OrchestratorRuntime", "/Instances/Index", prefix);
        options.Conventions.AddAreaPageRoute("OrchestratorRuntime", "/Dashboard/Index", $"{prefix}/dashboard");
        options.Conventions.AddAreaPageRoute("OrchestratorRuntime", "/Health/Index", $"{prefix}/health");
        options.Conventions.AddAreaPageRoute("OrchestratorRuntime", "/Statistics/Index", $"{prefix}/statistics");
        options.Conventions.AddAreaPageRoute("OrchestratorRuntime", "/Instances/Index", $"{prefix}/instances");
        options.Conventions.AddAreaPageRoute("OrchestratorRuntime", "/Instances/History", $"{prefix}/history");
        options.Conventions.AddAreaPageRoute("OrchestratorRuntime", "/Instances/Detail", $"{prefix}/instances/{{instanceId}}");
        options.Conventions.AddAreaPageRoute("OrchestratorRuntime", "/Artifacts/Index", $"{prefix}/artifacts");
        options.Conventions.AddAreaPageRoute("OrchestratorRuntime", "/Artifacts/Detail", $"{prefix}/artifacts/{{artifactId}}");
        options.Conventions.AddAreaPageRoute("OrchestratorRuntime", "/Artifacts/Lifecycle", $"{prefix}/artifacts/{{artifactId}}/lifecycle");
        options.Conventions.AddAreaPageRoute("OrchestratorRuntime", "/DesignNodes/Index", $"{prefix}/design-nodes");
        options.Conventions.AddAreaPageRoute("OrchestratorRuntime", "/DesignNodes/PendingReleases", $"{prefix}/design-nodes/releases");
    }
}
