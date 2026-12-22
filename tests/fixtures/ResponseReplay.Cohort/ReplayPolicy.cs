using SquirrelBox.Messaging;

/// <summary>Enables inline idempotency for the response replay fixture.</summary>
public sealed class ReplayPolicy : InboxMessagePolicyProfile
{
    public override void Configure(InboxMessagePolicyProfileBuilder builder) => builder.ForTopic("orders");
}
