using System.Net;

namespace SharekhanLogin;

/// <summary>Gets a request token: automatically via the local redirect listener, or by manual paste as a fallback.</summary>
internal static class LoginFlow
{
    public static async Task<string?> AcquireRequestTokenAsync(SharekhanOptions options, SharekhanAuthClient auth)
    {
        // Start listening BEFORE the browser opens, so the redirect can't arrive too early.
        LoginCallbackListener? callback = null;
        if (LoginCallbackListener.TryCreate(options.RedirectUri, out LoginCallbackListener? created, out string reason))
        {
            try
            {
                created.Start();
                callback = created;
            }
            catch (HttpListenerException ex)
            {
                Console.WriteLine($"Couldn't listen on {created.Prefix} ({ex.Message}). Falling back to manual paste.");
            }
        }
        else
        {
            Console.WriteLine($"Automatic capture is off: {reason}");
        }

        string loginUrl = auth.BuildLoginUrl();
        Console.WriteLine();
        Console.WriteLine("Step 1 - sign in to Sharekhan in your browser:");
        Console.WriteLine(loginUrl);
        if (options.OpenBrowser)
        {
            ConsoleHelpers.TryOpenBrowser(loginUrl);
        }

        string? input = null;

        if (callback != null)
        {
            Console.WriteLine();
            Console.WriteLine(
                $"Step 2 - waiting up to {options.CallbackTimeoutSeconds}s for the redirect to {options.RedirectUri} " +
                "(press Enter to paste the token manually instead)...");

            ConsoleHelpers.EnterPressed(); // drop any stray key presses typed earlier
            try
            {
                input = await callback.WaitForRequestTokenAsync(
                    TimeSpan.FromSeconds(options.CallbackTimeoutSeconds), ConsoleHelpers.EnterPressed);
            }
            finally
            {
                callback.Stop();
            }

            if (input != null)
            {
                Console.WriteLine("Request token captured from the browser redirect.");
            }
            else
            {
                Console.WriteLine("No redirect captured; switching to manual entry.");
            }
        }

        if (input == null)
        {
            Console.WriteLine();
            Console.WriteLine("Paste the full redirected URL (or just the request token) and press Enter:");
            Console.Write("> ");
            input = Console.ReadLine();
        }

        return string.IsNullOrWhiteSpace(input) ? null : input;
    }
}
