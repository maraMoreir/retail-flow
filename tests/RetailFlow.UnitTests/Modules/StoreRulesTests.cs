using RetailFlow.Cashier;
using RetailFlow.Payments;
using RetailFlow.Returns;
using RetailFlow.SharedKernel.Legal;
using RetailFlow.SharedKernel.Payments;

namespace RetailFlow.UnitTests.Modules;

public class StoreRulesTests
{
    [Theory]
    [InlineData(3, 0, 2, true)]   // devolução parcial é o caso normal
    [InlineData(3, 2, 1, true)]   // completa o que faltava
    [InlineData(3, 2, 2, false)]  // devolveria mais do que comprou
    [InlineData(3, 0, 0, false)]  // quantidade precisa ser positiva
    public void Return_CannotExceedWhatWasSold(int sold, int already, int requested, bool expected) =>
        Assert.Equal(expected, ReturnPolicy.CanReturn(sold, already, requested));

    [Fact]
    public void OnlyDefectsGoToQuarantine()
    {
        Assert.True(ReturnPolicy.GoesToQuarantine(ReturnReason.Defect));
        Assert.False(ReturnPolicy.GoesToQuarantine(ReturnReason.Regret));
    }

    [Fact]
    public void BlindCount_RecordsTheDifferenceEvenWhenSmall()
    {
        var count = new ClosingCount(PaymentMethod.Cash, Declared: 452.50m, Expected: 455.00m);

        Assert.Equal(-2.50m, count.Difference);
        Assert.False(count.Balances);
        Assert.False(count.RequiresJustification(tolerance: 5m));
        Assert.True(count.RequiresJustification(tolerance: 1m));
    }

    [Fact]
    public void TefReference_RequiresTheConcentratorId_BecauseRefundsUseIt()
    {
        Assert.Throws<ArgumentException>(() => new TefReference("123456", " "));
        Assert.Equal("ABC-9", new TefReference("123456", " ABC-9 ").ConcentratorTransactionId);
    }

    [Fact]
    public void LegalReference_IsALexmlUrn()
    {
        var lc87 = LegalReference.From("urn:lex:br:federal:lei.complementar:1996-09-13;87", "art. 12");

        Assert.Equal("https://normas.leg.br/?urn=urn:lex:br:federal:lei.complementar:1996-09-13;87", lc87.ResolverUri.ToString());
        Assert.Throws<ArgumentException>(() => LegalReference.From("LC 87/96"));
    }
}
