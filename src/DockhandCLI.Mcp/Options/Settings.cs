namespace DockhandCLI.Mcp.Options;

/// <summary>Bound from the "App" section.</summary>
public sealed class AppSettings
{
    public const string SectionName = "App";

    /// <summary>
    /// The server's public origin (e.g. https://dockhand-mcp.example.com). It is the OAuth issuer and the base of
    /// the MCP resource (<c>{PublicBaseUrl}/mcp</c>) that AI apps connect to, so it must be exactly the URL users
    /// reach the server on. Never derived from the request's Host header, which a client controls.
    /// </summary>
    public string PublicBaseUrl { get; set; } = string.Empty;

    /// <summary>
    /// An absolute https URL, or http only in Development, at the root of its host: no path, query or fragment,
    /// so relative paths can be appended and the issuer has one spelling.
    /// </summary>
    public static bool IsValidPublicBaseUrl(string? value, bool isDevelopment) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttps || (isDevelopment && uri.Scheme == Uri.UriSchemeHttp))
        && uri.AbsolutePath == "/"
        && string.IsNullOrEmpty(uri.Query)
        && string.IsNullOrEmpty(uri.Fragment);
}

/// <summary>Bound from the "Dockhand" section: the one Dockhand installation this server works with.</summary>
public sealed class DockhandSettings
{
    public const string SectionName = "Dockhand";

    /// <summary>Base URL of the Dockhand server, e.g. https://dockhand.example.com (http is fine on a private network).</summary>
    public string BaseUrl { get; set; } = string.Empty;

    /// <summary>Shown on the sign-in page. Defaults to the host of <see cref="BaseUrl"/>.</summary>
    public string? DisplayName { get; set; }

    /// <summary>
    /// Lifetime of the Dockhand API token created for each connection made with a username and password. When it
    /// expires the connection ends and the user signs in again. 0 creates tokens that never expire.
    /// </summary>
    public int TokenLifetimeDays { get; set; } = 90;

    /// <summary>Timeout of ordinary Dockhand requests. Update checks, updates and stack jobs may take up to 30 minutes.</summary>
    public int RequestTimeoutSeconds { get; set; } = 100;

    /// <summary>Environment used by tools when none is given and Dockhand has more than one.</summary>
    public int? DefaultEnvironment { get; set; }

    public bool HasValidBaseUrl =>
        Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
        && string.IsNullOrEmpty(uri.Query)
        && string.IsNullOrEmpty(uri.Fragment);

    public string EffectiveDisplayName =>
        !string.IsNullOrWhiteSpace(DisplayName) ? DisplayName.Trim()
        : Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri) ? uri.Host
        : "Dockhand";
}

/// <summary>Bound from the "SignIn" section: limits on the sign-in page, which talks to Dockhand on the user's behalf.</summary>
public sealed class SignInSettings
{
    public const string SectionName = "SignIn";

    /// <summary>Sign-in attempts (password or token) one IP address may make in 10 minutes.</summary>
    public int AttemptsPerIpPer10Minutes { get; set; } = 10;

    /// <summary>
    /// Rejected API tokens tolerated across all users in 5 minutes before token sign-in pauses. Dockhand blocks an
    /// IP for 5 minutes after 10 failed Bearer attempts, and every request from this server comes from one IP, so
    /// this keeps one person pasting bad tokens from locking everyone out.
    /// </summary>
    public int TokenFailuresPer5Minutes { get; set; } = 5;

    /// <summary>Offer "paste an API token" next to username and password (for OIDC and passkey users).</summary>
    public bool AllowTokenSignIn { get; set; } = true;
}

/// <summary>Bound from the "Mcp" section: the MCP endpoint at /mcp.</summary>
public sealed class McpSettings
{
    public const string SectionName = "Mcp";

    /// <summary>
    /// Browser origins allowed to call /mcp. A request with any other Origin header is refused (403), which stops a
    /// web page from driving a user's local MCP client against this server. Server-side connectors (claude.ai,
    /// ChatGPT) send no Origin and are unaffected.
    /// </summary>
    public List<string> AllowedOrigins { get; set; } = [];

    /// <summary>Largest request body accepted.</summary>
    public long MaxRequestBodyBytes { get; set; } = 1024 * 1024;

    /// <summary>Requests per minute per connection.</summary>
    public int RateLimitPerMinute { get; set; } = 120;
}

/// <summary>
/// Bound from the "OAuth" section: the embedded OAuth 2.1 authorization server that MCP clients sign in through.
/// The issuer is not configured here; it is always App:PublicBaseUrl.
/// </summary>
public sealed class OAuthSettings
{
    public const string SectionName = "OAuth";

    public int AccessTokenLifetimeMinutes { get; set; } = 30;

    /// <summary>Refresh tokens roll: each use issues a new one with a fresh lifetime.</summary>
    public int RefreshTokenLifetimeDays { get; set; } = 30;

    public int AuthorizationCodeLifetimeMinutes { get; set; } = 5;

    public OAuthCredentialsSettings Credentials { get; set; } = new();

    public CimdSettings Cimd { get; set; } = new();

    public bool HasValidLifetimes =>
        AccessTokenLifetimeMinutes > 0 && RefreshTokenLifetimeDays > 0 && AuthorizationCodeLifetimeMinutes > 0;

    /// <summary>
    /// Outside Development only <see cref="OAuthCredentialsMode.Certificate"/> is accepted, with both certificates
    /// configured: development certificates live in the local user's store, and ephemeral keys invalidate every
    /// issued token on restart.
    /// </summary>
    public static bool AreCredentialsValid(OAuthSettings settings, bool isDevelopment) =>
        settings.Credentials.Mode switch
        {
            OAuthCredentialsMode.Certificate => settings.Credentials.Signing.IsConfigured && settings.Credentials.Encryption.IsConfigured,
            _ => isDevelopment,
        };
}

/// <summary>
/// Client ID Metadata Documents: a client whose client_id is an https URL is registered from the JSON document at
/// that URL on its first authorization request. This is how Claude (claude.ai, Desktop and Code), ChatGPT, Grok and
/// Cursor identify themselves, so no client has to be set up by hand.
/// </summary>
public sealed class CimdSettings
{
    public bool Enabled { get; set; } = true;

    /// <summary>Hosts whose documents are fetched, compared exactly (no subdomains). Others are rejected without a request.</summary>
    public List<string> AllowedHosts { get; set; } = [];

    /// <summary>
    /// Fetch documents from any host. The fetcher still refuses private, loopback, link-local and metadata
    /// addresses, but this lets anyone who can reach the sign-in page make the server issue requests.
    /// </summary>
    public bool AllowAnyHost { get; set; }

    public int TimeoutSeconds { get; set; } = 5;

    public int MaxDocumentBytes { get; set; } = 16 * 1024;

    /// <summary>Cache-Control max-age is honoured within these bounds (absent: the minimum).</summary>
    public int MinCacheMinutes { get; set; } = 5;

    public int MaxCacheHours { get; set; } = 24;

    /// <summary>When a stale document can't be re-fetched, the stored copy is used for up to this long after it was fetched.</summary>
    public int StaleFallbackDays { get; set; } = 7;

    /// <summary>The hosts used when configuration names none (the binder appends to list defaults, so they live here).</summary>
    public static readonly string[] DefaultAllowedHosts = ["claude.ai", "chatgpt.com", "grok.com", "cursor.com"];

    public IReadOnlyList<string> EffectiveAllowedHosts => AllowedHosts.Count > 0 ? AllowedHosts : DefaultAllowedHosts;
}

public enum OAuthCredentialsMode
{
    /// <summary>OpenIddict's self-signed development certificates, kept in the current user's certificate store.</summary>
    Development,

    /// <summary>In-memory keys regenerated on every start. For tests.</summary>
    Ephemeral,

    /// <summary>PFX certificates from <see cref="OAuthCredentialsSettings.Signing"/> and <see cref="OAuthCredentialsSettings.Encryption"/>.</summary>
    Certificate,
}

public sealed class OAuthCredentialsSettings
{
    public OAuthCredentialsMode Mode { get; set; } = OAuthCredentialsMode.Development;

    /// <summary>Signs access and refresh tokens. Required in Certificate mode.</summary>
    public CertificateSettings Signing { get; set; } = new();

    /// <summary>Encrypts access and refresh tokens. Required in Certificate mode.</summary>
    public CertificateSettings Encryption { get; set; } = new();
}

/// <summary>A PFX file, given either as a path or inline as base64. Keep PFX files and their passwords out of source control.</summary>
public sealed class CertificateSettings
{
    public string? Path { get; set; }

    public string? Base64 { get; set; }

    public string? Password { get; set; }

    public bool IsConfigured => !string.IsNullOrWhiteSpace(Path) || !string.IsNullOrWhiteSpace(Base64);
}

/// <summary>
/// Bound from the "DataProtection" section. The key ring protects the stored Dockhand tokens, the antiforgery
/// tokens and the sign-in page's MFA step: if it is lost, every connection has to sign in again.
/// </summary>
public sealed class DataProtectionSettings
{
    public const string SectionName = "DataProtection";

    /// <summary>Where the key ring is kept. The Docker image sets it to a directory meant for a volume.</summary>
    public string? KeyRingPath { get; set; }

    /// <summary>
    /// Optional PFX that encrypts the keys at rest. On Linux (the container) they are stored unencrypted without
    /// one, and the framework logs a warning.
    /// </summary>
    public CertificateSettings Certificate { get; set; } = new();
}
