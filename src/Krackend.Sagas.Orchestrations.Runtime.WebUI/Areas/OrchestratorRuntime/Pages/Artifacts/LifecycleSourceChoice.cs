namespace Krackend.Sagas.Orchestrations.Runtime.WebUI.Areas.OrchestratorRuntime.Pages.Artifacts;

/// <summary>Identifies a configured lifecycle source without exposing its connection credentials.</summary>
public sealed record LifecycleSourceChoice(string Key, string Name);
