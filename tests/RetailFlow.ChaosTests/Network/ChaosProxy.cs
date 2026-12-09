using System.Net;
using System.Net.Sockets;

namespace RetailFlow.ChaosTests.Network;

/// <summary>What the link between the store and the cloud does to the next connection.</summary>
public enum LinkFault
{
    /// <summary>Bytes flow both ways.</summary>
    None,

    /// <summary>The connection is reset as soon as it opens - the cable is out, the route is gone.</summary>
    Reset,

    /// <summary>Connected, and then nothing: no answer, no close. The hung socket a mock never produces.</summary>
    Blackhole,

    /// <summary>The request reaches the cloud, the cloud answers, and the answer never comes back.</summary>
    LoseResponse,

    /// <summary>The answer starts arriving and the link dies part-way through it.</summary>
    CutResponse,
}

/// <summary>
/// A TCP proxy between the Store Edge and the cloud that breaks the link for real, at the
/// socket (ADR-0030: "bloqueio real no nível de rede", not <c>IsOnline =&gt; false</c>). The
/// Edge talks to it with its real HttpClient, so what it meets is what it meets in a store:
/// a reset, a hang until its own timeout, a response that never comes, a body cut short.
/// </summary>
public sealed class ChaosProxy : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly IPEndPoint _upstream;
    private readonly CancellationTokenSource _stop = new();
    private readonly List<Socket> _open = [];

    public ChaosProxy(IPEndPoint upstream)
    {
        _upstream = upstream;
        _listener.Start();
        _ = AcceptLoopAsync();
    }

    public LinkFault Fault { get; set; }

    /// <summary>With <see cref="LinkFault.CutResponse"/>: how many bytes of the answer get through.</summary>
    public int CutAfterBytes { get; set; } = 64;

    public Uri Address => new($"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/");

    private async Task AcceptLoopAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            Socket client;
            try
            {
                client = await _listener.AcceptSocketAsync(_stop.Token);
            }
            catch (Exception) when (_stop.IsCancellationRequested)
            {
                return;
            }

            lock (_open) _open.Add(client);
            _ = HandleAsync(client, Fault);
        }
    }

    private async Task HandleAsync(Socket client, LinkFault fault)
    {
        try
        {
            switch (fault)
            {
                case LinkFault.Reset:
                    Abort(client);
                    return;

                case LinkFault.Blackhole:
                    var sink = new byte[4096];
                    while (await client.ReceiveAsync(sink, _stop.Token) > 0)
                    {
                        // swallow the request; answer nothing, close nothing
                    }

                    return;
            }

            using var upstream = new Socket(SocketType.Stream, ProtocolType.Tcp);
            await upstream.ConnectAsync(_upstream, _stop.Token);
            var request = PumpAsync(client, upstream, int.MaxValue);
            var response = fault switch
            {
                LinkFault.LoseResponse => PumpAsync(upstream, null, 0),
                LinkFault.CutResponse => PumpAsync(upstream, client, CutAfterBytes),
                _ => PumpAsync(upstream, client, int.MaxValue),
            };

            await Task.WhenAny(request, response);
            if (fault is LinkFault.LoseResponse or LinkFault.CutResponse)
            {
                await response;
                Abort(client);
            }
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException or ObjectDisposedException)
        {
            // the link is being broken on purpose
        }
        finally
        {
            client.Dispose();
        }
    }

    /// <summary>
    /// Copies from one socket to another until the source closes - or, with a
    /// <paramref name="bodyLimit"/>, until that many bytes of the HTTP body went through:
    /// the headers always pass whole, so the cut lands in the answer, not in its framing.
    /// </summary>
    private async Task PumpAsync(Socket from, Socket? to, int bodyLimit)
    {
        var buffer = new byte[8192];
        var seen = new List<byte>();
        var limit = int.MaxValue;
        var sent = 0;
        int read;
        while ((read = await from.ReceiveAsync(buffer, _stop.Token)) > 0)
        {
            if (to is null)
            {
                if (bodyLimit == 0) return; // the answer arrived from the cloud: drop it on the floor
                continue;
            }

            if (bodyLimit != int.MaxValue && limit == int.MaxValue)
            {
                seen.AddRange(buffer.AsSpan(0, read).ToArray());
                var end = IndexOfHeaderEnd(seen);
                if (end >= 0) limit = end + bodyLimit;
            }

            var take = (int)Math.Min(read, (long)limit - sent);
            if (take > 0) await to.SendAsync(buffer.AsMemory(0, take), _stop.Token);
            sent += take;
            if (sent >= limit) return;
        }
    }

    private static int IndexOfHeaderEnd(List<byte> bytes)
    {
        for (var i = 3; i < bytes.Count; i++)
        {
            if (bytes[i - 3] == '\r' && bytes[i - 2] == '\n' && bytes[i - 1] == '\r' && bytes[i] == '\n') return i + 1;
        }

        return -1;
    }

    /// <summary>Close with RST, not FIN: the peer sees a broken connection, not a finished one.</summary>
    private static void Abort(Socket socket)
    {
        socket.LingerState = new LingerOption(true, 0);
        socket.Close();
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener.Stop();
        lock (_open)
        {
            foreach (var socket in _open) socket.Dispose();
        }

        _stop.Dispose();
    }
}
