using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Caching.Memory;

namespace Aiursoft.MarkToHtml.Services;

/// <summary>
/// Per-IP rate limiter for AI search queries. Uses sliding-window counters in memory.
/// </summary>
public class SearchRateLimiter(IMemoryCache cache)
{
    private const int MaxRequestsPerMinute = 8;
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(1);

    /// <summary>
    /// Normalizes a validated client IP address into a stable rate-limit key.
    /// IPv4 (including IPv4-mapped IPv6) uses the exact address; non-loopback IPv6 uses its /64 prefix.
    /// </summary>
    public static string NormalizeIpForRateLimit(IPAddress? address, int ipv6PrefixLength = 64)
    {
        if (ipv6PrefixLength is < 1 or > 128)
        {
            throw new ArgumentOutOfRangeException(
                nameof(ipv6PrefixLength),
                ipv6PrefixLength,
                "IPv6 prefix length must be between 1 and 128.");
        }

        if (address is null)
        {
            return "unknown";
        }

        if (address.IsIPv4MappedToIPv6)
        {
            return address.MapToIPv4().ToString();
        }

        if (address.AddressFamily != AddressFamily.InterNetworkV6)
        {
            return address.ToString();
        }

        if (IPAddress.IsLoopback(address))
        {
            return IPAddress.IPv6Loopback.ToString();
        }

        Span<byte> bytes = stackalloc byte[16];
        if (!address.TryWriteBytes(bytes, out var written) || written != 16)
        {
            return address.ToString();
        }

        if (ipv6PrefixLength == 128)
        {
            return new IPAddress(bytes).ToString();
        }

        var fullBytes = ipv6PrefixLength / 8;
        var remainingBits = ipv6PrefixLength % 8;
        if (remainingBits > 0)
        {
            var mask = (byte)(0xFF << (8 - remainingBits));
            bytes[fullBytes] = (byte)(bytes[fullBytes] & mask);
            fullBytes++;
        }

        for (var i = fullBytes; i < bytes.Length; i++)
        {
            bytes[i] = 0;
        }

        return $"{new IPAddress(bytes)}/{ipv6PrefixLength}";
    }

    /// <summary>Returns true if the IP is allowed to search; false if rate limited.</summary>
    public bool TryConsume(string ip)
    {
        var key = $"search-rate:{ip}";
        var now = DateTimeOffset.UtcNow;

        if (cache.TryGetValue(key, out SlidingCounter? counter) && counter != null)
        {
            counter.Prune(now);
            if (counter.Count >= MaxRequestsPerMinute)
            {
                return false;
            }

            counter.Increment(now);
            cache.Set(key, counter, Window);
            return true;
        }

        counter = new SlidingCounter();
        counter.Increment(now);
        cache.Set(key, counter, Window);
        return true;
    }

    private class SlidingCounter
    {
        private readonly List<DateTimeOffset> _hits = [];
        private readonly object _lock = new();

        public int Count { get { lock (_lock) return _hits.Count; } }

        public void Increment(DateTimeOffset now)
        {
            lock (_lock) _hits.Add(now);
        }

        public void Prune(DateTimeOffset now)
        {
            var cutoff = now - Window;
            lock (_lock) _hits.RemoveAll(h => h < cutoff);
        }
    }
}
