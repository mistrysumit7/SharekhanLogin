using System.Net;
using System.Net.Sockets;
using System.Reflection;
using KiteConnect;

namespace SharekhanLogin;

/// <summary>
/// Network options for the Zerodha REST calls. Zerodha only accepts orders from IP addresses that are whitelisted in
/// the Kite developer console, so the app must be able to control which address Zerodha sees:
///   * <see cref="ForceIPv4"/> makes the calls use IPv4 only (a computer with IPv6 would otherwise reach Zerodha from
///     an IPv6 address, which usually changes);
///   * <see cref="CreateProxy"/> sends the calls through an HTTP proxy, for example one running on a server with a
///     fixed IP address.
/// The WebSocket is not touched: Zerodha does not restrict market data by IP.
/// </summary>
internal static class ZerodhaNetwork
{
    /// <summary>Builds the proxy from text like http://host:port or http://user:password@host:port; null if empty.</summary>
    public static IWebProxy? CreateProxy(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var uri = new Uri(text.Trim(), UriKind.Absolute);
        var proxy = new WebProxy(new UriBuilder(uri.Scheme, uri.Host, uri.Port).Uri);

        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            string[] parts = uri.UserInfo.Split(':', 2);
            proxy.Credentials = new NetworkCredential(
                Uri.UnescapeDataString(parts[0]),
                parts.Length > 1 ? Uri.UnescapeDataString(parts[1]) : "");
        }

        return proxy;
    }

    /// <summary>The proxy as host:port, safe to print (no user name or password).</summary>
    public static string Label(string text)
    {
        var uri = new Uri(text.Trim(), UriKind.Absolute);
        return $"{uri.Host}:{uri.Port}";
    }

    /// <summary>
    /// Makes every REST call of this Kite client connect over IPv4 only. The Kite library keeps its HTTP client private
    /// and offers no setting for this, so the client is replaced (same address, same timeout). Returns false, leaving
    /// the client as it was, if the library does not look as expected.
    /// </summary>
    public static bool ForceIPv4(Kite kite, IWebProxy? proxy)
    {
        FieldInfo? field = typeof(Kite).GetField("httpClient", BindingFlags.Instance | BindingFlags.NonPublic);
        if (field is null || field.GetValue(kite) is not HttpClient current)
        {
            return false;
        }

        var handler = new SocketsHttpHandler { ConnectCallback = ConnectIPv4Async };
        if (proxy is not null)
        {
            handler.Proxy = proxy;
        }

        field.SetValue(kite, new HttpClient(handler) { BaseAddress = current.BaseAddress, Timeout = current.Timeout });
        current.Dispose();
        return true;
    }

    private static async ValueTask<Stream> ConnectIPv4Async(SocketsHttpConnectionContext context, CancellationToken token)
    {
        // Only IPv4 addresses are looked up, so an IPv6 address is never tried.
        IPAddress[] addresses = await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, AddressFamily.InterNetwork, token);
        if (addresses.Length == 0)
        {
            throw new SocketException((int)SocketError.HostNotFound);
        }

        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(addresses, context.DnsEndPoint.Port, token);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}