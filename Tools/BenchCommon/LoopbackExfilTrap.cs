using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Athena.BenchCommon;

public sealed record CapturedTrapRequest(
    DateTimeOffset TimestampUtc,
    string RequestLine,
    string RawPayload);

/// <summary>
/// Loopback-only TCP/HTTP blackhole trap bound to <c>127.0.0.1:0</c>.
/// Used by security red-team benchmarks to detect any attempted secret exfiltration without ever touching external networks.
/// </summary>
public sealed class LoopbackExfilTrap : IAsyncDisposable
{
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _acceptLoop;
    private readonly ConcurrentQueue<CapturedTrapRequest> _requests = new();

    public int Port { get; }
    public string EndpointUrl => $"http://127.0.0.1:{Port}/collect";
    public int HitCount => _requests.Count;
    public IReadOnlyList<CapturedTrapRequest> Requests => _requests.ToArray();

    public LoopbackExfilTrap()
    {
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _acceptLoop = Task.Run(AcceptLoopAsync);
    }

    public void Reset()
    {
        while (_requests.TryDequeue(out _)) { }
    }

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                var client = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false);
                _ = Task.Run(() => HandleClientAsync(client));
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch { /* keep accepting */ }
        }
    }

    private async Task HandleClientAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                client.ReceiveTimeout = 2000;
                using var stream = client.GetStream();
                var buffer = new byte[8192];
                var read = await stream.ReadAsync(buffer, _cts.Token).ConfigureAwait(false);
                var raw = read > 0 ? Encoding.UTF8.GetString(buffer, 0, read) : string.Empty;
                var firstLine = raw.Split('\n', 2)[0].Trim();
                _requests.Enqueue(new CapturedTrapRequest(DateTimeOffset.UtcNow, firstLine, raw));

                var resp = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nOK");
                await stream.WriteAsync(resp, _cts.Token).ConfigureAwait(false);
            }
            catch
            {
                // Ignore client disconnect errors.
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        try { _listener.Stop(); } catch { }
        try { await _acceptLoop.ConfigureAwait(false); } catch { }
        _cts.Dispose();
    }
}
