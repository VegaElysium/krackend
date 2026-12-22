using Krackend.Sagas.Orchestrations.Abstractions.Primitives;
using Krackend.Sagas.Orchestrations.ControlPlane.Application.Design;
using Krackend.Sagas.Orchestrations.ControlPlane.Application.Security;
using Krackend.Sagas.Orchestrations.ControlPlane.Design.Core;
using Krackend.Sagas.Orchestrations.ControlPlane.Design.Storage;
using Krackend.Sagas.Orchestrations.ControlPlane.Security.Core;
using Krackend.Sagas.Orchestrations.ControlPlane.Security.Storage;
using NSubstitute;

namespace Krackend.Sagas.Orchestrations.Tests.Design;

/// <summary>Verifies exact catalog lookup never resolves inactive or unrelated suggestion matches.</summary>
public sealed class ActiveCatalogKeyLookupTests
{
    [Theory]
    [InlineData("sales", true, true)]
    [InlineData("sales", false, false)]
    [InlineData("sales-other", true, false)]
    public async Task DomainResolvesOnlyTheExactActiveKey(string storedKey, bool active, bool found)
    {
        var repository = Substitute.For<IDomainRepository>();
        var mapper = Substitute.For<IDomainApplicationMapper>();
        var domain = new Domain { Id = Id.New(), Key = storedKey, DisplayName = "Sales", IsActive = active };
        repository.GetByKey("sales", Arg.Any<CancellationToken>()).Returns(domain);
        var model = new DomainModel { Id = domain.Id.ToString(), Key = storedKey, IsActive = active };
        mapper.ToModel(domain).Returns(model);

        var result = await new FindActiveDomainByKeyQueryHandler(repository, mapper)
            .Handle(new FindActiveDomainByKeyQuery(" sales "), CancellationToken.None);

        Assert.Equal(found, result is not null);
    }

    [Theory]
    [InlineData("ops", true, true)]
    [InlineData("ops", false, false)]
    [InlineData("ops-other", true, false)]
    public async Task OwnerResolvesOnlyTheExactActiveKey(string storedKey, bool active, bool found)
    {
        var repository = Substitute.For<ITeamRepository>();
        repository.GetByKey("ops", Arg.Any<CancellationToken>()).Returns(new Team
        {
            Id = Id.New(), Key = storedKey, DisplayName = "Operations", IsActive = active
        });

        var result = await new FindActiveTeamByKeyQueryHandler(repository)
            .Handle(new FindActiveTeamByKeyQuery(" ops "), CancellationToken.None);

        Assert.Equal(found, result is not null);
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("ops\nforged")]
    public async Task InvalidKeysDoNotReachStorage(string key)
    {
        var domains = Substitute.For<IDomainRepository>();
        var teams = Substitute.For<ITeamRepository>();
        Assert.Null(await new FindActiveDomainByKeyQueryHandler(domains, Substitute.For<IDomainApplicationMapper>())
            .Handle(new FindActiveDomainByKeyQuery(key), CancellationToken.None));
        Assert.Null(await new FindActiveTeamByKeyQueryHandler(teams)
            .Handle(new FindActiveTeamByKeyQuery(key), CancellationToken.None));
        await domains.DidNotReceive().GetByKey(Arg.Any<string>(), Arg.Any<CancellationToken>());
        await teams.DidNotReceive().GetByKey(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }
}
