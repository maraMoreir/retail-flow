namespace RetailFlow.SharedKernel.Payments;

/// <summary>Shared vocabulary: cash count, payment capture and sale all speak it.</summary>

public enum PaymentMethod
{
    Cash,
    Credit,
    Debit,
    Pix,
    Voucher,
    StoreCredit,
}
