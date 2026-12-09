using System.Text;
using RetailFlow.Customers;

namespace RetailFlow.UnitTests.Modules;

public class CustomerPrivacyTests
{
    private static readonly DocumentFingerprint Fingerprints = new(Encoding.UTF8.GetBytes("unit-test-fingerprint-key-of-32-bytes!"));

    [Fact]
    public void AFingerprint_IgnoresPunctuation_AndHoldsNoDigitOfTheCpf()
    {
        var plain = Fingerprints.Of("12345678909");

        Assert.Equal(plain, Fingerprints.Of("123.456.789-09"));
        Assert.Equal(64, plain!.Length);
        Assert.DoesNotContain("12345678909", plain, StringComparison.Ordinal);
    }

    [Fact]
    public void AnotherKey_GivesAnotherFingerprint_SoTheTableAloneRevealsNothing()
    {
        var other = new DocumentFingerprint(Encoding.UTF8.GetBytes("another-key-another-key-another-key!"));

        Assert.NotEqual(Fingerprints.Of("12345678909"), other.Of("12345678909"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("12345678900")] // wrong check digits
    [InlineData("11111111111")] // passes the arithmetic, is not a CPF
    public void WhatIsNotACpf_HasNoFingerprint(string? document) => Assert.Null(Fingerprints.Of(document));

    [Fact]
    public void AShortKey_IsRefused() =>
        Assert.Throws<ArgumentException>(() => new DocumentFingerprint(new byte[16]));

    [Fact]
    public void EveryCategory_HasExactlyOneRule()
    {
        Assert.Equal(
            Enum.GetValues<PersonalDataCategory>().Order(),
            RetentionPolicy.Rules.Select(r => r.Category).Order());
    }

    [Fact]
    public void AnErasure_ReachesTheOperationalData_AndKeepsTheFiscal_NamingTheLaw()
    {
        var answer = ErasureAnswer.For(Guid.CreateVersion7(), foundInReplica: true, DateTimeOffset.UtcNow);

        Assert.Equal([PersonalDataCategory.CustomerReplica, PersonalDataCategory.StoreCache], answer.Erased);
        var fiscal = Assert.Single(answer.Retained, r => r.Category == PersonalDataCategory.FiscalDocument);
        Assert.Equal(LegalBasis.LegalObligation, fiscal.Basis);
        Assert.Contains("5172", fiscal.LegalReference, StringComparison.Ordinal); // CTN
        Assert.All(answer.Retained, r => Assert.False(RetentionPolicy.Of(r.Category).ErasedOnRequest));
    }
}
