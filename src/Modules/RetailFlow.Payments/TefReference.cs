namespace RetailFlow.Payments;

/// <summary>
/// The two identifiers a card or Pix capture produces in Brazil.
///
/// The POS does not integrate the acquirer's SDK; it integrates a TEF concentrator
/// (SiTef, PayGo...) installed in the store, which multiplexes card brands and acquirers.
/// That puts two systems between the till and the money, and each issues its own id: the
/// acquirer's NSU and the concentrator's transaction id. A refund is requested with the
/// concentrator's, so keeping only the NSU leaves the sale saga's compensation step with
/// nothing to cancel against.
/// </summary>
public sealed record TefReference
{
    public string AcquirerNsu { get; }

    public string ConcentratorTransactionId { get; }

    public string? AuthorizationCode { get; }

    public TefReference(string acquirerNsu, string concentratorTransactionId, string? authorizationCode = null)
    {
        if (string.IsNullOrWhiteSpace(acquirerNsu))
        {
            throw new ArgumentException("The acquirer NSU is required.", nameof(acquirerNsu));
        }

        if (string.IsNullOrWhiteSpace(concentratorTransactionId))
        {
            throw new ArgumentException("The concentrator transaction id is required - it is what a refund is issued against.", nameof(concentratorTransactionId));
        }

        AcquirerNsu = acquirerNsu.Trim();
        ConcentratorTransactionId = concentratorTransactionId.Trim();
        AuthorizationCode = authorizationCode?.Trim();
    }
}
