namespace RetailFlow.StoreEdge.Sync;

/// <summary>
/// What "the link to the cloud failed" looks like from HttpClient. Mostly an
/// <see cref="HttpRequestException"/>, but not always: on Linux a connection reset right
/// after the handshake surfaces as a bare <see cref="System.Net.Sockets.SocketException"/>
/// from SocketsHttpHandler (found by the ADR-0030 chaos suite), and a stream cut mid-body
/// as an <see cref="IOException"/>. All of them mean the same thing to the Edge: offline.
/// </summary>
internal static class LinkFailure
{
    public static bool Is(Exception ex) =>
        ex is HttpRequestException or System.Net.Sockets.SocketException or IOException;
}
