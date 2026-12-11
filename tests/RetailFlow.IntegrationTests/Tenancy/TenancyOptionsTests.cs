using System.Security.Claims;
using RetailFlow.Platform.Tenancy;

namespace RetailFlow.IntegrationTests.Tenancy;

/// <summary>ADR-0014: where a request's tenant comes from, and when there is none.</summary>
public sealed class TenancyOptionsTests
{
    private static readonly Guid Ours = Guid.CreateVersion7();
    private static readonly Guid Theirs = Guid.CreateVersion7();

    private static ClaimsPrincipal Token(string? tenant) => new(new ClaimsIdentity(
        tenant is null ? [new Claim("sub", "someone")] : [new Claim("sub", "someone"), new Claim(TenancyOptions.Claim, tenant)], "test"));

    [Fact]
    public void Single_TakesItsOwnChain_FromTheClaimOrInItsAbsence()
    {
        var single = new TenancyOptions { Mode = TenancyMode.Single, TenantId = Ours };
        Assert.Equal(Ours, single.Resolve(Token(Ours.ToString()))?.Value);
        Assert.Equal(Ours, single.Resolve(Token(null))?.Value);
    }

    [Fact]
    public void Single_RefusesATokenNamingAnotherChain()
    {
        var single = new TenancyOptions { Mode = TenancyMode.Single, TenantId = Ours };
        Assert.Null(single.Resolve(Token(Theirs.ToString())));
    }

    [Fact]
    public void Multi_TrustsOnlyTheClaim_AndNothingWithoutIt()
    {
        var multi = new TenancyOptions { Mode = TenancyMode.Multi, TenantId = Ours }; // the configured one is ignored
        Assert.Equal(Theirs, multi.Resolve(Token(Theirs.ToString()))?.Value);
        Assert.Null(multi.Resolve(Token(null)));
        Assert.Null(multi.Resolve(Token("not-a-guid")));
        Assert.Null(multi.Resolve(Token(Guid.Empty.ToString())));
    }
}
