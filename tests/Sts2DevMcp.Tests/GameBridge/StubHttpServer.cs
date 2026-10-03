using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Sts2DevMcp.Tests.GameBridge;

/// <summary>
/// loopback tcp stub that answers every connection with one canned raw http response, or never answers when
/// <paramref name="hang"/> is set; used to simulate broken or hung bridges.
/// </summary>
internal sealed class StubHttpServer : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _loop;

    /// <summary>the bound loopback port.</summary>
    public int Port { get; }

    /// <summary>starts the stub.</summary>
    /// <param name="rawResponse">full http response text written verbatim</param>
    /// <param name="hang">accept and read but never reply</param>
    public StubHttpServer(string rawResponse, bool hang = false)
    {
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _loop = Task.Run(async () =>
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync(_cts.Token); }
                catch { return; }
                _ = Task.Run(async () =>
                {
                    using (client)
                    {
                        var stream = client.GetStream();
                        var buf = new byte[4096];
                        try { await stream.ReadAtLeastAsync(buf, 1, throwOnEndOfStream: false, _cts.Token); } catch { return; }
                        if (hang)
                        {
                            try { await Task.Delay(Timeout.Infinite, _cts.Token); } catch { }
                            return;
                        }
                        var bytes = Encoding.UTF8.GetBytes(rawResponse);
                        await stream.WriteAsync(bytes);
                    }
                });
            }
        });
    }

    /// <summary>builds a raw response with a correct content-length.</summary>
    public static string Response(int status, string body) =>
        $"HTTP/1.1 {status} X\r\nContent-Type: application/json\r\nContent-Length: {Encoding.UTF8.GetByteCount(body)}\r\nConnection: close\r\n\r\n{body}";

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _listener.Stop();
        try { await _loop; } catch { }
        _cts.Dispose();
    }
}
