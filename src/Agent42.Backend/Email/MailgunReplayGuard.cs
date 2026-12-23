using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Agent42.Agents;

namespace Agent42.Backend;

/// <summary>
/// Remembers the Mailgun <c>token</c>s already accepted inside <see cref="MailgunWebhook.MaxAge"/>, so a captured
/// signed triple cannot be replayed with a different body (the HMAC does not cover the body — see
/// <see cref="MailgunWebhook"/>). Mailgun's docs recommend exactly this.
///
/// <para>With a silo the claim is a cluster-wide lease on the token's hash (<see cref="IClusterLeaseGrain"/>, ADR 0177), so a replay is
/// refused by every replica. Without one (an endpoint-only host) it is an in-process set, which is empty after a restart and leaves the
/// address token as the remaining gate. The in-process set is bounded: when full after pruning it refuses, so a flood fails closed rather
/// than growing memory.</para>
/// </summary>
public sealed class MailgunReplayGuard(IGrainFactory? grains = null)
{
    private static string LeaseKey(string token) => "mailgun-replay:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    /// <summary>Claims <paramref name="token"/>: true the first time inside the window on ANY replica, false for a replay (or when full).</summary>
    public async Task<bool> TryClaimAsync(string token, DateTimeOffset now)
        => grains is null
            ? TryClaim(token, now)
            : await grains.GetGrain<IClusterLeaseGrain>(LeaseKey(token)).TryClaimOnceAsync(MailgunWebhook.MaxAge + MailgunWebhook.MaxSkew);

    /// <summary>Gives a claimed token back (cluster-wide when there is a silo); see <see cref="Release"/>.</summary>
    public async Task ReleaseAsync(string token)
    {
        if (grains is null)
        {
            Release(token);
            return;
        }

        await grains.GetGrain<IClusterLeaseGrain>(LeaseKey(token)).ClearAsync();
    }

    /// <summary>The most tokens held at once. Personal mail volume is far below this.</summary>
    public const int Capacity = 10_000;

    private readonly ConcurrentDictionary<string, DateTimeOffset> _seen = new(StringComparer.Ordinal);

    /// <summary>
    /// Claims <paramref name="token"/>: true the first time inside the window, false for a replay (or when full).
    /// </summary>
    public bool TryClaim(string token, DateTimeOffset now)
    {
        if (_seen.Count >= Capacity / 2)
        {
            Prune(now);
        }

        return _seen.Count < Capacity && _seen.TryAdd(token, now + MailgunWebhook.MaxAge + MailgunWebhook.MaxSkew);
    }

    /// <summary>
    /// Gives a claimed token back after an unexpected failure, so Mailgun's retry of the same message is not refused
    /// as a replay. Deliberate rejections (406) keep it: Mailgun never retries those.
    /// </summary>
    public void Release(string token) => _seen.TryRemove(token, out _);

    private void Prune(DateTimeOffset now)
    {
        foreach (var (token, expires) in _seen)
        {
            if (expires <= now)
            {
                _seen.TryRemove(token, out _);
            }
        }
    }
}
