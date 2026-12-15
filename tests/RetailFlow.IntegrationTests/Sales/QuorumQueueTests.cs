using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;

namespace RetailFlow.IntegrationTests.Sales;

/// <summary>
/// ADR-0008: the queue each host consumes integration events from is a quorum queue, so a
/// confirmed event survives the loss of a broker node. RabbitMQ only accepts a redeclaration
/// whose queue type matches, which makes the type observable without the management API.
/// </summary>
[Collection(nameof(SaleApiGroup))]
public sealed class QuorumQueueTests(SaleApiFixture api)
{
    // Everything Wolverine declares the queue with, except the type: the only argument that
    // can make a redeclaration fail is then the one under test.
    private static Dictionary<string, object?> Arguments(string type) => new()
    {
        ["x-queue-type"] = type,
        ["x-dead-letter-exchange"] = "wolverine-dead-letter-queue",
    };

    private string ListenQueue => api.Services.GetRequiredService<IConfiguration>()["Messaging:ListenQueue"]!;

    [Fact]
    public async Task TheApisListenQueue_IsAQuorumQueue()
    {
        await using var channel = await api.NewChannelAsync();

        var declared = await channel.QueueDeclareAsync(ListenQueue, durable: true, exclusive: false, autoDelete: false,
            arguments: Arguments("quorum"));

        Assert.Equal(ListenQueue, declared.QueueName);
    }

    [Fact]
    public async Task TheApisListenQueue_IsNotClassic()
    {
        await using var channel = await api.NewChannelAsync();

        var refused = await Assert.ThrowsAsync<OperationInterruptedException>(() => channel.QueueDeclareAsync(
            ListenQueue, durable: true, exclusive: false, autoDelete: false,
            arguments: Arguments("classic")));

        Assert.Equal((ushort)406, refused.ShutdownReason!.ReplyCode); // PRECONDITION_FAILED: inequivalent x-queue-type
    }
}
