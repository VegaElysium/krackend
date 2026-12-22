using Krackend.Sagas.Orchestrations.Runtime.Distribution;

namespace Krackend.Sagas.Orchestrations.Tests.Runtime;

/// <summary>Verifies interactive audit actors remain local to an asynchronous application scope.</summary>
public sealed class RuntimeArtifactApplicationContextTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("actor\nforged")]
    public void MissingOrInvalidActorCannotStartAScope(string? actor)
    {
        var context = new RuntimeArtifactApplicationContext();
        Assert.Throws<ArgumentException>(() => context.Begin(actor!));
        Assert.Null(context.ActorId);
    }

    [Fact]
    public void NestedScopeRestoresThePreviousActorAndDisposesOnlyOnce()
    {
        var context = new RuntimeArtifactApplicationContext();
        using (context.Begin("outer"))
        {
            var inner = context.Begin("inner");
            Assert.Equal("inner", context.ActorId);
            inner.Dispose();
            Assert.Equal("outer", context.ActorId);
            inner.Dispose();
            Assert.Equal("outer", context.ActorId);
        }
        Assert.Null(context.ActorId);
    }

    [Fact]
    public async Task ConcurrentCallFlowsDoNotShareTheirActors()
    {
        var context = new RuntimeArtifactApplicationContext();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var task = Task.Run(async () =>
        {
            using (context.Begin("worker"))
            {
                started.SetResult();
                await release.Task;
                Assert.Equal("worker", context.ActorId);
            }
        });
        await started.Task;
        using (context.Begin("caller"))
        {
            release.SetResult();
            await task;
            Assert.Equal("caller", context.ActorId);
        }
        Assert.Null(context.ActorId);
    }
}
