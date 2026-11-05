using RetailFlow.Fiscal.Taxation;

namespace RetailFlow.Fiscal.Nfce;

public sealed record Address(string Street, string Number, string District, int CityCode, string City, string State, string ZipCode);

/// <summary>The issuing store. CRT: 1 Simples Nacional, 3 regime normal.</summary>
public sealed record Emitter(string Cnpj, string Name, string StateRegistration, int Crt, Address Address, int StateCode);

/// <summary>tPag codes of the NFC-e layout.</summary>
public enum PaymentCode
{
    Cash = 1,
    Credit = 3,
    Debit = 4,
    StoreCredit = 5,
    MealVoucher = 10,
    Pix = 17,
}

public sealed record NfcePayment(PaymentCode Code, decimal Amount, string? AuthorizationCode = null);

/// <summary>One item, priced by the resolver and taxed by the <see cref="TaxEngine"/>.</summary>
public sealed record NfceItem(
    string ProductCode,
    string? Gtin,
    string Description,
    string Unit,
    decimal Quantity,
    decimal UnitPrice,
    decimal Gross,
    decimal Discount,
    TaxClassification Classification,
    ItemTaxes Taxes)
{
    public decimal Net => Gross - Discount;
}

/// <summary>Everything an NFC-e carries, before it becomes XML.</summary>
public sealed record NfceDocument(
    Emitter Emitter,
    int Series,
    long Number,
    int RandomCode,
    DateTimeOffset IssuedAt,
    EmissionMode Mode,
    int Environment,
    IReadOnlyList<NfceItem> Items,
    IReadOnlyList<NfcePayment> Payments,
    decimal Change,
    string? ConsumerCpf = null,
    DateTimeOffset? ContingencySince = null,
    string? ContingencyReason = null,
    string? AdditionalInfo = null)
{
    public const int Model = 65;

    /// <summary>tpAmb: 1 produção, 2 homologação.</summary>
    public const int Production = 1;

    public const int Homologation = 2;

    public AccessKey Key => AccessKey.Compose(Emitter.StateCode, IssuedAt, Emitter.Cnpj, Model, Series, Number, Mode, RandomCode);

    public decimal Products => Items.Sum(i => i.Gross);

    public decimal Discounts => Items.Sum(i => i.Discount);

    /// <summary>vNF. Taxes are inside the prices (ICMS por dentro), so the total is goods minus discounts.</summary>
    public decimal Total => Products - Discounts;
}
