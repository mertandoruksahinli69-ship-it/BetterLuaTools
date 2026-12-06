using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace LuaToolsGui.Services;

/// <summary>Loopback-only HTTPS tunnels with host resolution through 1.1.1.1.
/// TLS remains end-to-end between WebView2 and the website; this never decrypts browser traffic.</summary>
internal sealed class ProviderDnsProxy : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _shutdown = new();
    private readonly SemaphoreSlim _connections = new(64, 64);
    private readonly Func<string, CancellationToken, Task<IPAddress[]>> _resolve;
    private readonly Func<IPAddress[], CancellationToken, Task<Stream>> _connect;
    internal string Address => $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";

    internal ProviderDnsProxy() : this(new DohResolver().ResolveAsync, ConnectAsync) { }

    internal ProviderDnsProxy(Func<string, CancellationToken, Task<IPAddress[]>> resolve,
        Func<IPAddress[], CancellationToken, Task<Stream>> connect)
    {
        _resolve = resolve;
        _connect = connect;
        _listener.Start();
        _ = AcceptAsync();
    }

    private async Task AcceptAsync()
    {
        try
        {
            while (!_shutdown.IsCancellationRequested)
            {
                var client = await _listener.AcceptTcpClientAsync(_shutdown.Token).ConfigureAwait(false);
                if (!_connections.Wait(0)) { client.Dispose(); continue; }
                _ = ServeAsync(client);
            }
        }
        catch (OperationCanceledException) { }
        catch (SocketException) when (_shutdown.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (_shutdown.IsCancellationRequested) { }
    }

    internal static string? TargetHost(string requestLine)
    {
        string[] parts = requestLine.Split(' ');
        if (parts.Length != 3 || parts[0] != "CONNECT" || parts[2] is not ("HTTP/1.1" or "HTTP/1.0")) return null;
        string target = parts[1];
        if (!target.EndsWith(":443", StringComparison.Ordinal)) return null;
        string host = target[..^4];
        // Browsing public HTTPS sites needs neither local addresses nor arbitrary TCP ports.
        if (DohResolver.ShouldBypass(host) || Uri.CheckHostName(host) != UriHostNameType.Dns) return null;
        return host;
    }

    internal static bool IsPublicAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (address.AddressFamily == AddressFamily.InterNetworkV6)
            return address.GetAddressBytes()[0] is >= 0x20 and <= 0x3f;
        byte[] b = address.GetAddressBytes();
        return b[0] is > 0 and < 224 && b[0] is not (10 or 127)
            && !(b[0] == 169 && b[1] == 254)
            && !(b[0] == 172 && b[1] is >= 16 and <= 31)
            && !(b[0] == 192 && b[1] == 168)
            && !(b[0] == 100 && b[1] is >= 64 and <= 127)
            && !(b[0] == 198 && b[1] is 18 or 19);
    }

    private async Task ServeAsync(TcpClient client)
    {
        using (client)
        using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token))
        {
            deadline.CancelAfter(TimeSpan.FromSeconds(15));
            bool established = false;
            var browser = client.GetStream();
            try
            {
                // Read exactly the headers, without consuming any bytes of the TLS tunnel.
                var header = new StringBuilder();
                byte[] one = new byte[1];
                while (header.Length < 16 * 1024)
                {
                    if (await browser.ReadAsync(one, deadline.Token).ConfigureAwait(false) == 0) return;
                    header.Append((char)one[0]);
                    if (header.Length >= 4 && header.ToString(header.Length - 4, 4) == "\r\n\r\n") break;
                }
                string? host = TargetHost(header.ToString().Split("\r\n", 2)[0]);
                if (header.Length >= 16 * 1024 || host is null || Program.OfflineMode)
                {
                    await ReplyAsync(browser, "403 Forbidden", deadline.Token).ConfigureAwait(false);
                    return;
                }
                IPAddress[] addresses = (await _resolve(host, deadline.Token).ConfigureAwait(false))
                    .Where(IsPublicAddress).ToArray();
                if (addresses.Length == 0) throw new IOException("No public DNS answer");
                using Stream upstream = await _connect(addresses, deadline.Token).ConfigureAwait(false);
                await ReplyAsync(browser, "200 Connection Established", deadline.Token).ConfigureAwait(false);
                established = true;
                deadline.CancelAfter(TimeSpan.FromSeconds(90));
                Task outbound = RelayAsync(browser, upstream, deadline);
                Task inbound = RelayAsync(upstream, browser, deadline);
                await Task.WhenAny(outbound, inbound).ConfigureAwait(false);
                deadline.Cancel();
                try { await Task.WhenAll(outbound, inbound).ConfigureAwait(false); }
                catch (OperationCanceledException) { }
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
            {
                if (!established)
                {
                    try { await ReplyAsync(browser, "502 Bad Gateway", deadline.Token).ConfigureAwait(false); }
                    catch { /* the browser or application may already have closed the connection */ }
                }
            }
            finally { _connections.Release(); }
        }
    }

    private static Task ReplyAsync(Stream stream, string status, CancellationToken ct) =>
        stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\n\r\n"), ct).AsTask();

    private static async Task RelayAsync(Stream source, Stream destination, CancellationTokenSource deadline)
    {
        byte[] buffer = new byte[32 * 1024];
        while (true)
        {
            int count = await source.ReadAsync(buffer, deadline.Token).ConfigureAwait(false);
            if (count == 0) return;
            deadline.CancelAfter(TimeSpan.FromSeconds(90));
            await destination.WriteAsync(buffer.AsMemory(0, count), deadline.Token).ConfigureAwait(false);
        }
    }

    private static async Task<Stream> ConnectAsync(IPAddress[] addresses, CancellationToken ct)
    {
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(addresses, 443, ct).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch { socket.Dispose(); throw; }
    }

    public void Dispose()
    {
        _shutdown.Cancel();
        _listener.Stop();
    }
}
