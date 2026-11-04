namespace RetailFlow.Cashier;

/// <summary>A sale requires an open session - the invariant lives in the domain, not on the screen.</summary>
public enum CashSessionStatus
{
    Open,
    Closing,
    Closed,
    Reconciled,
}
