using Krackend.Sagas.Orchestrations.Abstractions.Primitives;

namespace Krackend.Sagas.Orchestrations.Runtime.Distribution;

/// <summary>Scopes an authenticated interactive actor to one asynchronous artifact application.</summary>
public sealed class RuntimeArtifactApplicationContext
{
    private readonly AsyncLocal<ApplicationState> _state = new();

    /// <summary>Gets the interactive actor, or null for applications without an interactive actor.</summary>
    public string ActorId => _state.Value?.ActorId;

    /// <summary>Gets the installed artifact explicitly reviewed by an interactive operator.</summary>
    public Id? ReviewedArtifactId => _state.Value?.ArtifactId;

    /// <summary>Gets the operator-reviewed generation that must be fenced at mutation time.</summary>
    public long? ExpectedGeneration => _state.Value?.Generation;

    /// <summary>Sets a validated actor for this call flow and restores the prior actor on disposal.</summary>
    public IDisposable Begin(string actorId, Id? artifactId = null, long? expectedGeneration = null)
    {
        if (string.IsNullOrWhiteSpace(actorId) || actorId.Length > 256 || actorId.Any(char.IsControl))
            throw new ArgumentException("An authenticated actor identifier is required.", nameof(actorId));
        if (artifactId.HasValue != expectedGeneration.HasValue || expectedGeneration < 0)
            throw new ArgumentException("The reviewed artifact and nonnegative generation must be supplied together.");
        var previous = _state.Value;
        _state.Value = new ApplicationState(actorId, artifactId, expectedGeneration);
        return new ActorScope(this, previous);
    }

    private sealed record ApplicationState(string ActorId, Id? ArtifactId, long? Generation);

    private sealed class ActorScope(RuntimeArtifactApplicationContext owner, ApplicationState previous) : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                owner._state.Value = previous;
        }
    }
}
