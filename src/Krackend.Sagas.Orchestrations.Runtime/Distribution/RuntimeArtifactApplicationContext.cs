namespace Krackend.Sagas.Orchestrations.Runtime.Distribution;

/// <summary>Scopes an authenticated interactive actor to one asynchronous artifact application.</summary>
public sealed class RuntimeArtifactApplicationContext
{
    private readonly AsyncLocal<string> _actor = new();

    /// <summary>Gets the interactive actor, or null for applications without an interactive actor.</summary>
    public string ActorId => _actor.Value;

    /// <summary>Sets a validated actor for this call flow and restores the prior actor on disposal.</summary>
    public IDisposable Begin(string actorId)
    {
        if (string.IsNullOrWhiteSpace(actorId) || actorId.Length > 256 || actorId.Any(char.IsControl))
            throw new ArgumentException("An authenticated actor identifier is required.", nameof(actorId));
        var previous = _actor.Value;
        _actor.Value = actorId;
        return new ActorScope(this, previous);
    }

    private sealed class ActorScope(RuntimeArtifactApplicationContext owner, string previous) : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                owner._actor.Value = previous;
        }
    }
}
