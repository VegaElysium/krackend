# Retained response source cohort

This opt-in fixture exercises EC-108 across the Krackend and SquirrelBox source
adapters. It is separate from the normal solution because the published
SquirrelBox 4.2.1 adapter predates completion metadata replay.

Check out the matching SquirrelBox change alongside this repository, or pass its
absolute root explicitly. No broker, database, container, credentials or package
publication is required. The fixture uses the real SquirrelBox in-memory inbox,
decision/execution interceptors, Krackend publisher and terminal observer, with
an instrumented producer boundary.

```powershell
dotnet test tests/fixtures/ResponseReplay.Cohort/Cohort.Tests.csproj -p:SquirrelBoxSourceRoot=C:/path/to/SquirrelBox -p:RestoreSources=https://api.nuget.org/v3/index.json -m:1
```

Both cases complete the first delivery and process a duplicate through the
retained completion decision. They verify one business-handler execution, equal
serialized responses, the duplicate's reply topic/attempt, and a fresh trace.
The cases cover a business object with web naming and a legitimate null result.
A third test runs the actual in-memory Pigeon broker, registered business handler,
orchestration client and runtime callback consumer, asserting the business payload
survives the duplicate callback without another handler execution.
The regular adapter tests additionally cover unavailable/corrupt snapshots,
original failures, publishing failures, rejected deliveries and scope restoration.
