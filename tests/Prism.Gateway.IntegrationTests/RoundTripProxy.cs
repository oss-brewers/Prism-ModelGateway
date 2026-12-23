using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;

namespace Prism.Gateway.IntegrationTests;

/// <summary>A TCP proxy in front of PostgreSQL that counts round trips: each time the client ends what it writes with a <c>Sync</c> of the
/// extended protocol or a <c>Query</c> of the simple one and waits for the server. A pipelined batch is one.</summary>
internal sealed class RoundTripProxy : IAsyncDisposable
{
    private const int SslRequest = 80877103;
    private const int GssEncRequest = 80877104;
    private const int CancelRequest = 80877102;

    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly string _host;
    private readonly int _port;
    private readonly CancellationTokenSource _stop = new();
    private readonly List<Task> _pumps = [];
    private long _roundTrips;

    public RoundTripProxy(string host, int port)
    {
        _host = host;
        _port = port;
        _listener.Start();
        _pumps.Add(AcceptAsync());
    }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    public long RoundTrips => Interlocked.Read(ref _roundTrips);

    /// <summary>The round trips that <paramref name="work"/> takes.</summary>
    public async Task<long> CountAsync(Func<Task> work)
    {
        ArgumentNullException.ThrowIfNull(work);
        var before = RoundTrips;
        await work();
        return RoundTrips - before;
    }

    private async Task AcceptAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_stop.Token);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
            {
                return;
            }

            var server = new TcpClient { NoDelay = true };
            client.NoDelay = true;
            await server.ConnectAsync(_host, _port, _stop.Token);
            lock (_pumps)
            {
                _pumps.Add(PumpAsync(server.GetStream(), client.GetStream(), count: false, client, server));
                _pumps.Add(PumpAsync(client.GetStream(), server.GetStream(), count: true, client, server));
            }
        }
    }

    private async Task PumpAsync(NetworkStream from, NetworkStream to, bool count, TcpClient client, TcpClient server)
    {
        try
        {
            if (!count)
            {
                await from.CopyToAsync(to, _stop.Token);
                return;
            }

            // The client's side: untyped messages until the startup message, then typed ones.
            var header = new byte[8];
            while (true)
            {
                await from.ReadExactlyAsync(header, _stop.Token);
                var length = BinaryPrimitives.ReadInt32BigEndian(header);
                var code = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(4));
                await to.WriteAsync(header, _stop.Token);
                await CopyExactlyAsync(from, to, length - 8);
                if (code is not SslRequest and not GssEncRequest and not CancelRequest)
                {
                    break;
                }
            }

            var typed = new byte[5];
            while (true)
            {
                await from.ReadExactlyAsync(typed, _stop.Token);
                await to.WriteAsync(typed, _stop.Token);
                await CopyExactlyAsync(from, to, BinaryPrimitives.ReadInt32BigEndian(typed.AsSpan(1)) - 4);

                // A Sync or a Query after which the client writes nothing more waits for the server. One that more messages follow in
                // the same write, such as the BEGIN or the reset that Npgsql puts before a command, is pipelined and costs no round trip.
                if (typed[0] is (byte)'S' or (byte)'Q' && !from.DataAvailable)
                {
                    Interlocked.Increment(ref _roundTrips);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or EndOfStreamException or OperationCanceledException or ObjectDisposedException or SocketException)
        {
        }
        finally
        {
            client.Dispose();
            server.Dispose();
        }
    }

    private async Task CopyExactlyAsync(NetworkStream from, NetworkStream to, int count)
    {
        var buffer = new byte[Math.Min(count, 64 * 1024)];
        while (count > 0)
        {
            var read = await from.ReadAsync(buffer.AsMemory(0, Math.Min(count, buffer.Length)), _stop.Token);
            if (read == 0)
            {
                throw new EndOfStreamException();
            }

            await to.WriteAsync(buffer.AsMemory(0, read), _stop.Token);
            count -= read;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener.Stop();
        Task[] pumps;
        lock (_pumps)
        {
            pumps = [.. _pumps];
        }

        await Task.WhenAll(pumps).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        _stop.Dispose();
    }
}
