using RetailFlow.Payments;
using RetailFlow.SharedKernel.Identity;
using RetailFlow.SharedKernel.Payments;
using RetailFlow.SharedKernel.ValueObjects;
using RetailFlow.StockLedger;

namespace RetailFlow.UnitTests.Modules;

public class PaymentsAndStockTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 14, 10, 0, 0, TimeSpan.FromHours(-3));
    private static readonly TenantId Tenant = TenantId.From(Guid.CreateVersion7());
    private static readonly StoreId Store = StoreId.From(Guid.CreateVersion7());
    private static readonly BusinessDate Day = BusinessDate.From(new DateOnly(2026, 11, 14));

    private static Money Brl(decimal v) => new(v, Currency.BRL);

    [Fact]
    public void AnOwedRefund_IsConcludedOnce_SayingWhoAndHow_AndOnlyAnOwedOne()
    {
        var owed = PaymentTransaction.RefundForReturn(Tenant, Day, Guid.CreateVersion7(), PaymentMethod.Debit, Brl(19.80m), null, confirmed: false, T0).Value;
        var sale = PaymentTransaction.ApprovedForSale(Tenant, Day, Guid.CreateVersion7(), PaymentMethod.Pix, Brl(10), null, T0).Value;

        Assert.Equal("payments.resolution_required", owed.ConcludeOwedRefund(null, "ana", " ", T0).Error.Code);
        Assert.True(owed.ConcludeOwedRefund(new TefReference("PNSU-1", "portal:PNSU-1", null), "ana", "Estornado no portal", T0.AddDays(1)).IsSuccess);
        Assert.Equal((PaymentStatus.Refunded, "ana", "Estornado no portal", T0.AddDays(1)), (owed.Status, owed.ResolvedBy, owed.Resolution, owed.RefundedAt));
        Assert.Equal("payments.not_owed", owed.ConcludeOwedRefund(null, "bia", "de novo", T0).Error.Code);
        Assert.Equal("payments.not_owed", sale.ConcludeOwedRefund(null, "bia", "venda não é estorno", T0).Error.Code);
    }

    [Fact]
    public void ACardPayment_WithoutItsTefReference_IsRejected() =>
        Assert.Equal("payments.tef_required",
            PaymentTransaction.ApprovedForSale(Tenant, Day, Guid.CreateVersion7(), PaymentMethod.Credit, Brl(10), null, T0).Error.Code);

    [Fact]
    public void Refund_IsIdempotent_BecauseRecoveryMayRunTheCompensationTwice()
    {
        var payment = PaymentTransaction.ApprovedForSale(
            Tenant, Day, Guid.CreateVersion7(), PaymentMethod.Debit, Brl(10), new TefReference("1", "S1"), T0).Value;

        Assert.True(payment.Refund(T0).IsSuccess);
        Assert.True(payment.Refund(T0.AddMinutes(1)).IsSuccess);
        Assert.Equal(PaymentStatus.Refunded, payment.Status);
        Assert.Equal(T0, payment.RefundedAt);
    }

    [Fact]
    public void ARefundTheAcquirerRefused_IsNotPretendedAway()
    {
        var payment = PaymentTransaction.ApprovedForSale(Tenant, Day, Guid.CreateVersion7(), PaymentMethod.Pix, Brl(10), null, T0).Value;

        payment.MarkRefundFailed();

        Assert.Equal(PaymentStatus.RefundFailed, payment.Status);
        Assert.Equal("payments.not_refundable", payment.Refund(T0).Error.Code);
    }

    [Fact]
    public void ASale_TakesStockOut_AndTheBalanceIsTheSumOfMovements()
    {
        var sku = new ProductCode("7891000100103");
        var movements = new[]
        {
            new StockMovement { Tenant = Tenant, Store = Store, BusinessDate = Day, Product = sku, Kind = MovementKind.Purchase, Quantity = 10m },
            StockMovement.ForSale(Tenant, Store, Day, Guid.CreateVersion7(), sku, Quantity.Of(0.385m), T0),
            StockMovement.ForSale(Tenant, Store, Day, Guid.CreateVersion7(), sku, Quantity.Of(2), T0),
        };

        Assert.Equal(-0.385m, movements[1].Quantity);
        Assert.Equal(7.615m, StockMovement.Balance(movements));
    }

    [Fact]
    public void ADefectiveReturn_GoesToQuarantine_NotToTheSellableBalance()
    {
        var sku = new ProductCode("A");
        var back = StockMovement.ForReturn(Tenant, Store, Day, Guid.CreateVersion7(), sku, Quantity.Of(1), defective: true, T0);

        Assert.Equal(StockLocation.Quarantine, back.Location);
        Assert.Equal(0m, StockMovement.Balance([back]));
        Assert.Equal(1m, StockMovement.Balance([back], StockLocation.Quarantine));
    }

    [Fact]
    public void AReturnRefund_IsItsOwnTransaction_AndAnUnconfirmedOneStaysAwaiting()
    {
        var returnId = Guid.CreateVersion7();

        var confirmed = PaymentTransaction.RefundForReturn(Tenant, Day, returnId, PaymentMethod.Debit, Brl(10), new TefReference("R1", "RS1"), confirmed: true, T0).Value;
        var awaiting = PaymentTransaction.RefundForReturn(Tenant, Day, returnId, PaymentMethod.Credit, Brl(5), null, confirmed: false, T0).Value;

        Assert.Equal((PaymentStatus.Refunded, returnId, (Guid?)null), (confirmed.Status, confirmed.ReturnId!.Value, confirmed.SaleId));
        Assert.Equal(PaymentStatus.RefundFailed, awaiting.Status);
        Assert.Null(awaiting.RefundedAt);
        Assert.Equal("payments.tef_required",
            PaymentTransaction.RefundForReturn(Tenant, Day, returnId, PaymentMethod.Credit, Brl(5), null, confirmed: true, T0).Error.Code);
    }

    [Fact]
    public void ADefectiveReturn_LandsInQuarantine_NotOnTheSalesFloor()
    {
        var movement = StockMovement.ForReturn(Tenant, Store, Day, Guid.CreateVersion7(), new ProductCode("7891000100103"), Quantity.Of(1), defective: true, T0);

        Assert.Equal(StockLocation.Quarantine, movement.Location);
        Assert.Equal(0m, StockMovement.Balance([movement]));
        Assert.Equal(1m, StockMovement.Balance([movement], StockLocation.Quarantine));
    }
}
