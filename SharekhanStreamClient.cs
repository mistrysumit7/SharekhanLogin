using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace SharekhanLogin;

/// <summary>
/// Live market data over Sharekhan's WebSocket, built on the framework's ClientWebSocket (no extra package).
/// Protocol as used by Sharekhan's SDK samples:
///   connect  wss://stream.sharekhan.com/skstream/api/stream?ACCESS_TOKEN=...&amp;API_KEY=...
///   send     {"action":"subscribe","key":["feed"],"value":[""]}
///   send     {"action":"feed","key":["ltp"],"value":["NC22,NC2885"]}
/// A heartbeat is sent periodically, and the connection is re-established and re-subscribed if it drops.
/// </summary>
public sealed class SharekhanStreamClient
{
    public const string StreamUrl = "wss://stream.sharekhan.com/skstream/api/stream";

    private const int MaxReconnectAttempts = 5;

    private readonly SharekhanOptions _options;
    private readonly string _accessToken;
    private readonly SemaphoreSlim _sendLock = new(1, 1);

    private int _messagesReceived;

    public SharekhanStreamClient(SharekhanOptions options, string accessToken)
    {
        _options = options;
        _accessToken = accessToken;
    }

    /// <summary>Messages received over the lifetime of this client (heartbeat replies included).</summary>
    public int MessagesReceived => Volatile.Read(ref _messagesReceived);

    /// <summary>
    /// Streams until <paramref name="cancellationToken"/> is cancelled (returns normally) or reconnecting has failed
    /// <see cref="MaxReconnectAttempts"/> times in a row (throws InvalidOperationException).
    /// </summary>
    public async Task RunAsync(
        IReadOnlyList<string> instrumentKeys,
        string feed,
        Action<string> onMessage,
        Action<string> onStatus,
        CancellationToken cancellationToken)
    {
        int consecutiveFailures = 0;

        while (!cancellationToken.IsCancellationRequested)
        {
            int messagesBefore = MessagesReceived;

            try
            {
                await RunConnectionAsync(instrumentKeys, feed, onMessage, onStatus, cancellationToken);

                // A normal return also happens when the user stopped the stream; only report a server-side close.
                if (!cancellationToken.IsCancellationRequested)
                {
                    onStatus("Connection closed by the server.");
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex) when (ex is WebSocketException or IOException or HttpRequestException)
            {
                onStatus($"Connection problem: {ex.Message}");
            }

            if (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            // A connection that delivered data counts as healthy, so the failure counter starts again.
            if (MessagesReceived > messagesBefore)
            {
                consecutiveFailures = 0;
            }

            consecutiveFailures++;
            if (consecutiveFailures > MaxReconnectAttempts)
            {
                throw new InvalidOperationException(
                    $"Gave up after {MaxReconnectAttempts} failed reconnect attempts. " +
                    "Check your network and that the access token is still valid (it expires; sign in again).");
            }

            TimeSpan delay = TimeSpan.FromSeconds(Math.Min(30, 2 * consecutiveFailures));
            onStatus($"Reconnecting in {delay.TotalSeconds:0}s (attempt {consecutiveFailures}/{MaxReconnectAttempts})...");

            try
            {
                await Task.Delay(delay, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    /// <summary>The JSON text sent to the socket, e.g. {"action":"feed","key":["ltp"],"value":["NC22"]}.</summary>
    internal static string BuildMessage(string action, string key, string value) =>
        JsonSerializer.Serialize(new { action, key = new[] { key }, value = new[] { value } });

    private async Task RunConnectionAsync(
        IReadOnlyList<string> instrumentKeys,
        string feed,
        Action<string> onMessage,
        Action<string> onStatus,
        CancellationToken cancellationToken)
    {
        using var socket = new ClientWebSocket();

        try
        {
            await socket.ConnectAsync(BuildUri(), cancellationToken);
            onStatus("Connected to the Sharekhan stream.");

            await SendTextAsync(socket, BuildMessage("subscribe", "feed", ""), cancellationToken);
            await SendTextAsync(socket, BuildMessage("feed", feed, string.Join(",", instrumentKeys)), cancellationToken);
            onStatus($"Subscribed to {instrumentKeys.Count} instrument(s), feed '{feed}'.");

            using var heartbeatCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            Task heartbeat = string.IsNullOrEmpty(_options.HeartbeatMessage)
                ? Task.CompletedTask
                : HeartbeatAsync(socket, heartbeatCts.Token);

            try
            {
                await ReceiveLoopAsync(socket, onMessage, cancellationToken);
            }
            finally
            {
                heartbeatCts.Cancel();
                try
                {
                    await heartbeat;
                }
                catch (Exception ex) when (ex is OperationCanceledException or WebSocketException)
                {
                    // The heartbeat stops when the connection ends; that is expected.
                }
            }
        }
        finally
        {
            await CloseQuietlyAsync(socket);
        }
    }

    private Uri BuildUri() =>
        new($"{StreamUrl}?ACCESS_TOKEN={Uri.EscapeDataString(_accessToken)}&API_KEY={Uri.EscapeDataString(_options.ApiKey)}");

    private async Task HeartbeatAsync(ClientWebSocket socket, CancellationToken cancellationToken)
    {
        TimeSpan interval = TimeSpan.FromSeconds(_options.HeartbeatSeconds);
        string message = _options.HeartbeatMessage ?? "";

        while (!cancellationToken.IsCancellationRequested)
        {
            await Task.Delay(interval, cancellationToken);

            if (socket.State != WebSocketState.Open)
            {
                return;
            }

            await SendTextAsync(socket, message, cancellationToken);
        }
    }

    private async Task SendTextAsync(ClientWebSocket socket, string text, CancellationToken cancellationToken)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(text);

        // ClientWebSocket allows only one send at a time, and the heartbeat sends from its own task.
        await _sendLock.WaitAsync(cancellationToken);
        try
        {
            await socket.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, cancellationToken);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    private async Task ReceiveLoopAsync(ClientWebSocket socket, Action<string> onMessage, CancellationToken cancellationToken)
    {
        byte[] buffer = new byte[16 * 1024];
        using var message = new MemoryStream();

        while (socket.State == WebSocketState.Open && !cancellationToken.IsCancellationRequested)
        {
            message.SetLength(0);
            WebSocketReceiveResult result;

            // A single message can arrive in several frames; collect them all.
            do
            {
                result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), cancellationToken);

                if (result.MessageType == WebSocketMessageType.Close)
                {
                    if (socket.State == WebSocketState.CloseReceived)
                    {
                        await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "closing", CancellationToken.None);
                    }

                    return;
                }

                message.Write(buffer, 0, result.Count);
            }
            while (!result.EndOfMessage);

            Interlocked.Increment(ref _messagesReceived);
            onMessage(Decode(message.GetBuffer(), (int)message.Length, result.MessageType == WebSocketMessageType.Text));
        }
    }

    /// <summary>
    /// Text frames are returned as they are. Sharekhan's SDKs leave binary frames unparsed, so a binary frame is shown
    /// as text if it looks like JSON and otherwise as the start of its hex dump.
    /// </summary>
    internal static string Decode(byte[] buffer, int length, bool isText)
    {
        string text = Encoding.UTF8.GetString(buffer, 0, length);
        if (isText)
        {
            return text;
        }

        string trimmed = text.TrimStart();
        if (trimmed.StartsWith('{') || trimmed.StartsWith('['))
        {
            return text;
        }

        int shown = Math.Min(length, 64);
        return $"[binary frame, {length} bytes] {Convert.ToHexString(buffer, 0, shown)}{(shown < length ? "..." : "")}";
    }

    private static async Task CloseQuietlyAsync(ClientWebSocket socket)
    {
        if (socket.State != WebSocketState.Open && socket.State != WebSocketState.CloseReceived)
        {
            return;
        }

        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "client closing", timeout.Token);
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or IOException)
        {
            // Best effort only; the socket is disposed right after this.
        }
    }
}
