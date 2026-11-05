namespace RetailFlow.StoreEdge;

internal sealed class EdgeOptions
{
    public const string SectionName = "Edge";

    /// <summary>The local SQLite database (C4 "Banco local").</summary>
    public string Database { get; init; } = "Data Source=retailflow-edge.db";

    /// <summary>The cloud's API Gateway. The edge talks to nothing else in the cloud.</summary>
    public Uri GatewayUrl { get; init; } = new("http://localhost:5100/");

    /// <summary>Edge-cloud contract version this build speaks (ADR-0023).</summary>
    public int ContractVersion { get; init; } = 1;

    public int SyncIntervalSeconds { get; init; } = 5;

    public int SyncBatchSize { get; init; } = 50;
}
