using RetailFlow.SharedKernel.Identity;

namespace RetailFlow.UnitTests.Fiscal;

/// <summary>The return NF-e names the consumer by CPF; a mistyped one is caught at the counter, not by SEFAZ.</summary>
public class CpfTests
{
    [Theory]
    [InlineData("12345678909", true)]
    [InlineData("52998224725", true)]
    [InlineData("12345678900", false)]  // wrong second digit
    [InlineData("11111111111", false)]  // passes the arithmetic, is not a CPF
    [InlineData("1234567890", false)]
    [InlineData("123.456.789-09", false)] // digits only: formatting is the till's business
    [InlineData(null, false)]
    public void TheCheckDigits_Decide(string? cpf, bool valid) => Assert.Equal(valid, Cpf.IsValid(cpf));
}
