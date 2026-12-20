using System.Text;
using System.Text.Encodings.Web;

namespace DockhandCLI.Mcp.OAuth;

public enum ConnectPageMode
{
    /// <summary>Username and password, with the API token option.</summary>
    SignIn,

    /// <summary>The password was accepted; Dockhand wants the second factor.</summary>
    Mfa,
}

/// <summary>Everything the connect page shows and posts back.</summary>
public sealed record ConnectPageModel
{
    public required string ClientName { get; init; }

    public required OAuthClientTrust Trust { get; init; }

    public string? VerifiedHost { get; init; }

    /// <summary>Where the browser goes afterwards: the validated redirect URI's host (and port).</summary>
    public required string RedirectHost { get; init; }

    /// <summary>Every registered redirect is on this computer, so the client could be any local program.</summary>
    public required bool LoopbackOnly { get; init; }

    public required string DockhandName { get; init; }

    public required string DockhandUrl { get; init; }

    public required int TokenLifetimeDays { get; init; }

    public required bool AllowTokenSignIn { get; init; }

    public required string AntiforgeryFieldName { get; init; }

    public required string AntiforgeryToken { get; init; }

    /// <summary>The authorization request's parameters, re-posted as hidden fields.</summary>
    public required IReadOnlyList<KeyValuePair<string, string>> Parameters { get; init; }

    public ConnectPageMode Mode { get; init; } = ConnectPageMode.SignIn;

    public string? Username { get; init; }

    /// <summary>The encrypted username and password, carried from the password step to the MFA step.</summary>
    public string? MfaState { get; init; }

    public string? Error { get; init; }

    /// <summary>Open the API token section (the last attempt used it).</summary>
    public bool TokenSelected { get; init; }
}

/// <summary>
/// The sign-in and consent page, and the error page, as complete static HTML: plain forms, posted once, no script.
/// </summary>
public static class ConnectPage
{
    public const string StylesheetPath = "/connect.css";

    /// <summary>Form fields of the page itself, never part of the OAuth request.</summary>
    public const string DecisionField = "oauth_decision";
    public const string UsernameField = "username";
    public const string PasswordField = "password";
    public const string MfaCodeField = "mfa_code";
    public const string MfaStateField = "mfa_state";
    public const string TokenField = "api_token";

    public const string DecisionPassword = "password";
    public const string DecisionToken = "token";
    public const string DecisionDeny = "deny";

    public static readonly IReadOnlySet<string> OwnFields = new HashSet<string>(StringComparer.Ordinal)
    {
        DecisionField, UsernameField, PasswordField, MfaCodeField, MfaStateField, TokenField,
    };

    /// <summary>Only same-origin forms and styles; no scripts, frames or referrers (the URL carries OAuth state).</summary>
    public const string ContentSecurityPolicy =
        "default-src 'none'; style-src 'self'; img-src 'self' data:; form-action 'self'; frame-ancestors 'none'; base-uri 'none'";

    public static IResult Render(ConnectPageModel model, int statusCode = StatusCodes.Status200OK)
    {
        ArgumentNullException.ThrowIfNull(model);
        var h = HtmlEncoder.Default;
        var html = new StringBuilder();

        html.Append("<h1>Connect <strong>").Append(h.Encode(model.ClientName)).Append("</strong> to Dockhand</h1>");

        html.Append("<dl class=\"facts\"><dt>App</dt><dd>").Append(h.Encode(model.ClientName));
        if (model.Trust == OAuthClientTrust.VerifiedHost && model.VerifiedHost is { } host)
        {
            html.Append(" <span class=\"badge\">Verified: ").Append(h.Encode(host)).Append("</span>");
        }

        html.Append("</dd><dt>Sends you back to</dt><dd><code>").Append(h.Encode(model.RedirectHost)).Append("</code></dd>")
            .Append("<dt>Dockhand</dt><dd>").Append(h.Encode(model.DockhandName))
            .Append(" <span class=\"muted\">(").Append(h.Encode(model.DockhandUrl)).Append(")</span></dd></dl>");

        if (model.LoopbackOnly)
        {
            html.Append("<p class=\"warning\" role=\"alert\">This app only redirects to a program on your own computer (<code>")
                .Append(h.Encode(model.RedirectHost))
                .Append("</code>). Continue only if you just started the connection yourself, for example from Claude Code.</p>");
        }

        html.Append("<p>Sign in with your Dockhand account to allow it. The app can then use Dockhand as you, with exactly your access: ")
            .Append("list and inspect containers and stacks, read logs, and start, stop, restart and update containers and stacks.</p>");

        if (model.Error is { } error)
        {
            html.Append("<p class=\"error\" role=\"alert\">").Append(h.Encode(error)).Append("</p>");
        }

        // Username and password, or the MFA code.
        OpenForm(html, model, h);
        if (model.Mode == ConnectPageMode.Mfa)
        {
            html.Append("<input type=\"hidden\" name=\"").Append(MfaStateField).Append("\" value=\"").Append(h.Encode(model.MfaState ?? "")).Append("\">")
                .Append("<p>Signed in as <strong>").Append(h.Encode(model.Username ?? "")).Append("</strong>. Enter the code from your authenticator app.</p>")
                .Append("<label for=\"mfa\">Verification code</label>")
                .Append("<input id=\"mfa\" name=\"").Append(MfaCodeField).Append("\" inputmode=\"numeric\" autocomplete=\"one-time-code\" required autofocus>");
        }
        else
        {
            html.Append("<label for=\"username\">Username</label>")
                .Append("<input id=\"username\" name=\"").Append(UsernameField).Append("\" autocomplete=\"username\" required")
                .Append(model.Username is null ? " autofocus" : "").Append(" value=\"").Append(h.Encode(model.Username ?? "")).Append("\">")
                .Append("<label for=\"password\">Password</label>")
                .Append("<input id=\"password\" type=\"password\" name=\"").Append(PasswordField).Append("\" autocomplete=\"current-password\" required")
                .Append(model.Username is null ? "" : " autofocus").Append('>');
        }

        html.Append("<div class=\"actions\">")
            .Append("<button type=\"submit\" class=\"primary\" name=\"").Append(DecisionField).Append("\" value=\"").Append(DecisionPassword).Append("\">")
            .Append(model.Mode == ConnectPageMode.Mfa ? "Verify and allow" : "Sign in and allow").Append("</button>")
            .Append("<button type=\"submit\" formnovalidate name=\"").Append(DecisionField).Append("\" value=\"").Append(DecisionDeny).Append("\">Deny</button>")
            .Append("</div></form>");

        if (model.AllowTokenSignIn && model.Mode == ConnectPageMode.SignIn)
        {
            html.Append("<details").Append(model.TokenSelected ? " open" : "").Append("><summary>Use a Dockhand API token instead</summary>")
                .Append("<p class=\"muted\">For accounts that sign in to Dockhand with single sign-on or a passkey. Create a token in Dockhand under your profile, then paste it here. It stays yours to manage: deleting it in Dockhand ends this connection.</p>");
            OpenForm(html, model, h);
            html.Append("<label for=\"token\">API token</label>")
                .Append("<input id=\"token\" type=\"password\" name=\"").Append(TokenField).Append("\" autocomplete=\"off\" spellcheck=\"false\" placeholder=\"dh_…\" required>")
                .Append("<div class=\"actions\"><button type=\"submit\" class=\"primary\" name=\"").Append(DecisionField).Append("\" value=\"").Append(DecisionToken)
                .Append("\">Allow with this token</button></div></form></details>");
        }

        html.Append("<p class=\"muted\">Signing in with a password creates a Dockhand API token for this connection, named after the app")
            .Append(model.TokenLifetimeDays > 0 ? $", that expires in {model.TokenLifetimeDays} days" : "")
            .Append(". Your password is not stored. Disconnecting the app ends the connection.</p>");

        return Page("Connect an app", html.ToString(), statusCode);
    }

    public static IResult Error(string error, string? description)
    {
        var h = HtmlEncoder.Default;
        var html = new StringBuilder()
            .Append("<h1>This connection can't be completed</h1>")
            .Append("<p>").Append(h.Encode(description ?? "The request from the app was not valid.")).Append("</p>")
            .Append("<p class=\"muted\">Error: <code>").Append(h.Encode(error)).Append("</code>. Start the connection again from the app.</p>");
        return Page("Connection error", html.ToString(), StatusCodes.Status400BadRequest);
    }

    public const string Stylesheet = """
        :root { color-scheme: light dark; --fg: #1d2330; --muted: #5d6675; --bg: #f4f6f9; --card: #fff; --line: #d9dee6; --accent: #1f6feb; --warn-bg: #fff6db; --warn: #7a5600; --err-bg: #fde8e8; --err: #9b1c1c; }
        @media (prefers-color-scheme: dark) { :root { --fg: #e6e9ef; --muted: #9aa3b2; --bg: #10141b; --card: #181d26; --line: #2b3240; --accent: #4c8dff; --warn-bg: #3a2f0b; --warn: #f2cc60; --err-bg: #3d1616; --err: #ff9b9b; } }
        * { box-sizing: border-box; }
        body { margin: 0; min-height: 100vh; display: grid; place-items: center; background: var(--bg); color: var(--fg); font: 15px/1.5 system-ui, -apple-system, "Segoe UI", sans-serif; padding: 1.5rem; }
        main { width: 100%; max-width: 30rem; background: var(--card); border: 1px solid var(--line); border-radius: 12px; padding: 1.75rem; }
        .brand { margin: 0 0 .75rem; font-size: .8rem; letter-spacing: .08em; text-transform: uppercase; color: var(--muted); }
        h1 { font-size: 1.3rem; margin: 0 0 1rem; line-height: 1.3; }
        .facts { display: grid; grid-template-columns: max-content 1fr; gap: .25rem .9rem; margin: 0 0 1rem; }
        .facts dt { color: var(--muted); }
        .facts dd { margin: 0; overflow-wrap: anywhere; }
        .badge { display: inline-block; font-size: .75rem; padding: 0 .4rem; border-radius: 999px; border: 1px solid var(--line); color: var(--muted); }
        .muted { color: var(--muted); font-size: .9rem; }
        .warning, .error { padding: .6rem .8rem; border-radius: 8px; }
        .warning { background: var(--warn-bg); color: var(--warn); }
        .error { background: var(--err-bg); color: var(--err); }
        label { display: block; font-weight: 600; margin: .8rem 0 .3rem; }
        input { width: 100%; padding: .55rem .65rem; border: 1px solid var(--line); border-radius: 8px; background: transparent; color: inherit; font: inherit; }
        .actions { display: flex; gap: .6rem; margin-top: 1.1rem; }
        button { font: inherit; padding: .55rem 1rem; border-radius: 8px; border: 1px solid var(--line); background: transparent; color: inherit; cursor: pointer; }
        button.primary { background: var(--accent); border-color: var(--accent); color: #fff; font-weight: 600; }
        details { margin-top: 1.4rem; border-top: 1px solid var(--line); padding-top: 1rem; }
        summary { cursor: pointer; font-weight: 600; }
        code { font-size: .9em; }
        """;

    private static void OpenForm(StringBuilder html, ConnectPageModel model, HtmlEncoder h)
    {
        html.Append("<form method=\"post\" action=\"/").Append(OAuthUris.SignInEndpoint).Append("\">")
            .Append("<input type=\"hidden\" name=\"").Append(h.Encode(model.AntiforgeryFieldName)).Append("\" value=\"").Append(h.Encode(model.AntiforgeryToken)).Append("\">");
        foreach (var (name, value) in model.Parameters)
        {
            html.Append("<input type=\"hidden\" name=\"").Append(h.Encode(name)).Append("\" value=\"").Append(h.Encode(value)).Append("\">");
        }
    }

    private static IResult Page(string title, string body, int statusCode) => new HtmlPage(
        $"""
        <!DOCTYPE html>
        <html lang="en">
        <head>
        <meta charset="utf-8">
        <meta name="viewport" content="width=device-width, initial-scale=1">
        <meta name="robots" content="noindex">
        <title>{HtmlEncoder.Default.Encode(title)} · Dockhand MCP</title>
        <link rel="stylesheet" href="{StylesheetPath}">
        </head>
        <body>
        <main>
        <p class="brand">Dockhand MCP</p>
        {body}
        </main>
        </body>
        </html>
        """,
        statusCode);

    private sealed class HtmlPage(string html, int statusCode) : IResult
    {
        public async Task ExecuteAsync(HttpContext httpContext)
        {
            var response = httpContext.Response;
            response.StatusCode = statusCode;
            response.ContentType = "text/html; charset=utf-8";
            // The page carries antiforgery tokens and OAuth state.
            response.Headers.CacheControl = "no-store";
            response.Headers.Pragma = "no-cache";
            response.Headers.ContentSecurityPolicy = ContentSecurityPolicy;
            await response.WriteAsync(html, httpContext.RequestAborted).ConfigureAwait(false);
        }
    }
}
