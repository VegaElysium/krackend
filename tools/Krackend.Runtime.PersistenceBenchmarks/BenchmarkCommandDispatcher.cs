using Krackend.Sagas.Orchestrations.Runtime.Engine.Dispatching;

/// <summary>Records synthetic transport publications without mutating runtime state outside its owning transaction.</summary>
internal sealed class BenchmarkCommandDispatcher : IRemoteCommandDispatcher
{
    private readonly List<RemoteCommand> commands = [];

    public IReadOnlyList<RemoteCommand> Commands => commands;

    public Task DispatchAsync(RemoteCommand command, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        commands.Add(command);
        return Task.CompletedTask;
    }
}
