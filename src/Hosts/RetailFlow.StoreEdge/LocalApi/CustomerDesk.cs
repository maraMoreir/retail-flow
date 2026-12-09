using System.Text.Json;
using Microsoft.Extensions.Options;
using RetailFlow.SharedKernel.Identity;
using RetailFlow.StoreEdge.Customers;
using RetailFlow.StoreEdge.Sync;

namespace RetailFlow.StoreEdge.LocalApi;

/// <summary>A CPF to identify, in the body - never in the URL.</summary>
internal sealed record CustomerLookupRequest(string? Document);

/// <summary>
/// "Identify the customer" at the till (ADR-0027). The cloud first, one customer at a time;
/// the card is kept only until the sale it was asked for closes. Offline, a card already
/// here answers; with none, the till is told so - and can still put the CPF on the NFC-e,
/// which needs no registration, or sell unidentified.
/// </summary>
internal sealed class CustomerDesk(CloudCustomerLookup cloud, EdgeCustomers cache, IOptions<EdgeOptions> options, TimeProvider time)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task<LocalOutcome> LookupAsync(CustomerLookupRequest body, CancellationToken ct = default)
    {
        var document = Digits(body?.Document);
        if (!Cpf.IsValid(document))
        {
            return LocalOutcome.Fail(StatusCodes.Status400BadRequest, "customers.invalid_document", "document must be a valid CPF");
        }

        var (answer, customer) = await cloud.FindAsync(document, options.Value.CustomerLookupTimeout, ct);
        switch (answer)
        {
            case CloudAnswer.Found when customer is not null:
                var card = new CustomerCard(customer.CustomerId, customer.Code, customer.Name);
                await cache.RememberAsync(document, card, time.GetUtcNow(), ct);
                return Card(card, "cloud");

            case CloudAnswer.NotFound:
                await cache.ForgetAsync(document, ct); // the cloud does not know them (any more): neither does the store
                return LocalOutcome.Fail(StatusCodes.Status404NotFound, "customers.not_found");

            default:
                return await cache.GetAsync(document, ct) is { } cached
                    ? Card(cached, "cache")
                    : LocalOutcome.Fail(StatusCodes.Status503ServiceUnavailable, "customers.offline",
                        "The cloud is unreachable and this customer is not cached; the CPF can still go on the NFC-e.");
        }
    }

    public static string Digits(string? document) => new((document ?? string.Empty).Where(char.IsAsciiDigit).ToArray());

    private static LocalOutcome Card(CustomerCard card, string source) =>
        LocalOutcome.Ok(JsonSerializer.Serialize(new { card.CustomerId, card.Code, card.Name, source }, Json), StatusCodes.Status200OK);
}
