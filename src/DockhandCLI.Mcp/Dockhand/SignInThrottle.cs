using System.Threading.RateLimiting;
using DockhandCLI.Mcp.Options;
using Microsoft.Extensions.Options;

namespace DockhandCLI.Mcp.Dockhand;

/// <summary>
/// Limits on the sign-in page. Every sign-in is a request to Dockhand from this server's single IP address, and
/// Dockhand blocks an IP for 5 minutes after 10 failed Bearer attempts: without limits here, anyone who can open
/// the sign-in page could lock every user of this server out of Dockhand.
/// </summary>
public sealed class SignInThrottle : IDisposable
{
    private readonly PartitionedRateLimiter<string> _attemptsPerIp;
    private readonly FixedWindowRateLimiter _tokenFailures;

    public SignInThrottle(IOptions<SignInSettings> options)
    {
        var settings = options.Value;
        _attemptsPerIp = PartitionedRateLimiter.Create<string, string>(ip => RateLimitPartition.GetFixedWindowLimiter(ip, _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = Math.Max(1, settings.AttemptsPerIpPer10Minutes),
            Window = TimeSpan.FromMinutes(10),
            QueueLimit = 0,
            AutoReplenishment = true,
        }));
        _tokenFailures = new FixedWindowRateLimiter(new FixedWindowRateLimiterOptions
        {
            PermitLimit = Math.Max(1, settings.TokenFailuresPer5Minutes),
            Window = TimeSpan.FromMinutes(5),
            QueueLimit = 0,
            AutoReplenishment = true,
        });
    }

    /// <summary>Counts one sign-in attempt from <paramref name="ip"/>; false when it has used up its allowance.</summary>
    public bool TryAttempt(string ip)
    {
        using var lease = _attemptsPerIp.AttemptAcquire(ip);
        return lease.IsAcquired;
    }

    /// <summary>False while too many API tokens have been rejected recently, across all users.</summary>
    public bool TokenSignInOpen => (_tokenFailures.GetStatistics()?.CurrentAvailablePermits ?? 1) > 0;

    public void RecordTokenFailure()
    {
        using var lease = _tokenFailures.AttemptAcquire();
    }

    public void Dispose()
    {
        _attemptsPerIp.Dispose();
        _tokenFailures.Dispose();
    }
}
