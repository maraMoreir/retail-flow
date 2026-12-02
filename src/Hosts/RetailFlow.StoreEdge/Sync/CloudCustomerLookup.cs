using System.Net;
using System.Net.Http.Json;

namespace RetailFlow.StoreEdge.Sync;

internal enum CloudAnswer
{
    Found,
    NotFound,
    Unreachable,
}

internal sealed record CloudCustomer(Guid CustomerId, string Code, string Name);

/// <summary>
/// The cloud's customer lookup, on the device token, through the gateway. Short timeout:
/// a till waiting on it has a customer in front of it, and "unreachable" is an answer the
/// desk knows what to do with - the cache, or a sale without identification.
/// </summary>
internal sealed class CloudCustomerLookup(IHttpClientFactory clients)
{
    public const string Path = "edge/v1/customers/lookup";

    public async Task<(CloudAnswer Answer, CloudCustomer? Customer)> FindAsync(string document, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(timeout);
        try
        {
            // The CPF goes in the body: never in the URL (ADR-0027).
            using var response = await clients.CreateClient(CloudSyncWorker.HttpClientName).PostAsJsonAsync(Path, new { document }, cts.Token);
            return response.StatusCode switch
            {
                HttpStatusCode.OK => (CloudAnswer.Found, await response.Content.ReadFromJsonAsync<CloudCustomer>(cts.Token)),
                HttpStatusCode.NotFound or HttpStatusCode.BadRequest => (CloudAnswer.NotFound, null),
                _ => (CloudAnswer.Unreachable, null),
            };
        }
        catch (Exception ex) when (ex is HttpRequestException or System.Text.Json.JsonException || (ex is TaskCanceledException && !cancellationToken.IsCancellationRequested))
        {
            return (CloudAnswer.Unreachable, null);
        }
    }
}
