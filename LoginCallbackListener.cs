using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Text;

namespace SharekhanLogin;

/// <summary>
/// One-shot local web server that receives Sharekhan's post-login redirect and pulls the request token out of it,
/// so nothing has to be copied by hand. The redirect URL registered for your Sharekhan API app must point at this
/// listener (for example http://localhost:5000/callback).
/// </summary>
internal sealed class LoginCallbackListener
{
    private readonly HttpListener _listener = new();

    public string Prefix { get; }

    private LoginCallbackListener(string prefix)
    {
        Prefix = prefix;
        _listener.Prefixes.Add(prefix);
    }

    /// <summary>Checks that the redirect URL is something this app can listen on (plain http, loopback host).</summary>
    public static bool TryCreate(
        string redirectUri, [NotNullWhen(true)] out LoginCallbackListener? listener, out string reason)
    {
        listener = null;

        if (!Uri.TryCreate(redirectUri, UriKind.Absolute, out Uri? uri))
        {
            reason = $"RedirectUri '{redirectUri}' is not a valid absolute URL.";
            return false;
        }

        if (uri.Scheme != Uri.UriSchemeHttp)
        {
            reason = "RedirectUri must start with http:// (a local https listener would need a certificate).";
            return false;
        }

        if (!uri.IsLoopback)
        {
            reason = "RedirectUri must point to localhost or 127.0.0.1 so this app can receive the redirect.";
            return false;
        }

        listener = new LoginCallbackListener($"http://{uri.Host}:{uri.Port}/");
        reason = "";
        return true;
    }

    /// <summary>Starts listening. Throws HttpListenerException if the port is taken or not permitted.</summary>
    public void Start() => _listener.Start();

    public void Stop() => _listener.Close();

    /// <summary>
    /// Waits for a redirect that carries a request token. Returns the (still URL-encoded) token, or null if the
    /// timeout passes or <paramref name="cancelRequested"/> returns true. Requests without a token (favicon,
    /// error redirects) are answered and ignored.
    /// </summary>
    public async Task<string?> WaitForRequestTokenAsync(TimeSpan timeout, Func<bool> cancelRequested)
    {
        DateTime deadline = DateTime.UtcNow + timeout;
        Task<HttpListenerContext> pending = _listener.GetContextAsync();

        try
        {
            while (DateTime.UtcNow < deadline)
            {
                if (cancelRequested())
                {
                    return null;
                }

                Task finished = await Task.WhenAny(pending, Task.Delay(250));
                if (!ReferenceEquals(finished, pending))
                {
                    continue;
                }

                HttpListenerContext context = await pending;
                string? token = Handle(context);
                if (token != null)
                {
                    return token;
                }

                pending = _listener.GetContextAsync();
            }

            return null;
        }
        finally
        {
            if (!pending.IsCompleted)
            {
                // The wait faults when Stop() closes the listener; observe that so nothing goes unhandled.
                _ = pending.ContinueWith(task => { _ = task.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
            }
        }
    }

    private static string? Handle(HttpListenerContext context)
    {
        string rawUrl = context.Request.RawUrl ?? "/";

        // Browsers also ask for /favicon.ico etc.; only a redirect with a query string can carry the token.
        if (!rawUrl.Contains('?'))
        {
            Respond(context, 404, "Not found.");
            return null;
        }

        try
        {
            string token = RequestTokenParser.Extract(rawUrl);
            if (string.IsNullOrWhiteSpace(token))
            {
                throw new FormatException("The request-token parameter was empty.");
            }

            Respond(context, 200, "Login complete. You can close this tab and return to the console.");
            return token;
        }
        catch (FormatException ex)
        {
            Console.WriteLine($"Ignored a redirect without a usable request token: {ex.Message}");
            Respond(context, 400, "No request token was found in this redirect. See the console for details.");
            return null;
        }
    }

    private static void Respond(HttpListenerContext context, int statusCode, string text)
    {
        try
        {
            byte[] bytes = Encoding.UTF8.GetBytes(text);
            context.Response.StatusCode = statusCode;
            context.Response.ContentType = "text/plain; charset=utf-8";
            context.Response.ContentLength64 = bytes.Length;
            context.Response.OutputStream.Write(bytes, 0, bytes.Length);
            context.Response.Close();
        }
        catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or IOException)
        {
            // The browser went away before we could answer; nothing to do.
        }
    }
}
