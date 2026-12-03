using System.Net;
using System.Text;
using RetailFlow.ErpConnector;
using RetailFlow.ErpConnector.Adapters;

namespace RetailFlow.UnitTests.Erp;

public class ErpClientsTests
{
    private static readonly Guid Tenant = Guid.CreateVersion7();

    private sealed class Capture : HttpMessageHandler
    {
        public HttpRequestMessage? Last { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Last = request;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"d\":{\"results\":[]}}", Encoding.UTF8, "application/json"),
            });
        }
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    [Fact]
    public async Task AnSapClient_SendsItsTechnicalUserAndMandanteOnEveryCall()
    {
        var capture = new Capture();
        var clients = new ErpClients(
            [new ErpClientOptions { TenantId = Tenant, Adapter = "SAP", BaseUrl = new Uri("http://erp.test/sap/opu/odata/sap/"), Username = "RFC_RETAIL", Password = "s3cret", Client = "400" }],
            new Factory(capture));

        await ((SapAdapter)clients.All.Single().Adapter).GetStockAsync(null);

        var request = capture.Last!;
        Assert.Equal("Basic", request.Headers.Authorization?.Scheme);
        Assert.Equal("RFC_RETAIL:s3cret", Encoding.UTF8.GetString(Convert.FromBase64String(request.Headers.Authorization!.Parameter!)));
        Assert.Equal("400", Assert.Single(request.Headers.GetValues("sap-client")));
        Assert.StartsWith("http://erp.test/sap/opu/odata/sap/API_MATERIAL_STOCK_SRV/", request.RequestUri!.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void AUsername_WithoutAPassword_StopsTheConnectorAtBoot() =>
        Assert.Throws<InvalidOperationException>(() => new ErpClients(
            [new ErpClientOptions { TenantId = Tenant, Adapter = "SAP", BaseUrl = new Uri("http://erp.test/"), Username = "RFC_RETAIL" }],
            new Factory(new Capture())));
}
