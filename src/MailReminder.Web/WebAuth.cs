using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace MailReminder.Web;

/// <summary>Compares a typed passphrase with the real one in constant time (both are hashed first, so length does not leak).</summary>
public sealed class PassphraseCheck(string passphrase)
{
    public const int MaxInputLength = 256;
    private readonly byte[] _expected = SHA256.HashData(Encoding.UTF8.GetBytes(passphrase));

    public bool Matches(string? attempt)
    {
        if (attempt is null || attempt.Length > MaxInputLength) return false;
        return CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.UTF8.GetBytes(attempt)), _expected);
    }
}

/// <summary>
/// Locks the login after too many wrong passphrases in a row. The count is for the whole page, not per address: everything arrives
/// through the container network, and a single owner can wait a few minutes (so someone on the network can also keep you out, which is
/// the price of not letting them guess). While locked even the right passphrase is refused. A guess has to reserve a slot before it
/// is checked, and slots plus recorded misses never exceed the limit, so a burst of parallel guesses cannot get past it.
/// </summary>
public sealed class LoginThrottle(int maxFailures, TimeSpan lockout, TimeProvider clock)
{
    private readonly object _gate = new();
    private int _failures;
    private int _inFlight;
    private DateTimeOffset _lockedUntil = DateTimeOffset.MinValue;

    /// <summary>Reserves one guess. False while locked, or while the guesses already being checked could use up the allowance. Pair every true with <see cref="Finish"/>.</summary>
    public bool TryBegin(out TimeSpan retryAfter)
    {
        lock (_gate)
        {
            var remaining = _lockedUntil - clock.GetUtcNow();
            if (remaining > TimeSpan.Zero) { retryAfter = remaining; return false; }
            if (_failures + _inFlight >= maxFailures) { retryAfter = TimeSpan.FromSeconds(1); return false; }
            _inFlight++;
            retryAfter = TimeSpan.Zero;
            return true;
        }
    }

    /// <summary>Gives the slot back. A right passphrase clears the count; a wrong one adds to it. Returns true when this miss started a lockout.</summary>
    public bool Finish(bool success, out int failuresInARow)
    {
        lock (_gate)
        {
            _inFlight = Math.Max(0, _inFlight - 1);
            if (success) { _failures = 0; failuresInARow = 0; return false; }
            failuresInARow = ++_failures;
            if (_failures < maxFailures) return false;
            _failures = 0;
            _lockedUntil = clock.GetUtcNow() + lockout;
            return true;
        }
    }

    /// <summary>How long to hold a wrong answer back: grows with each miss in a row, at most 3 seconds.</summary>
    public static TimeSpan DelayFor(int failuresInARow) => TimeSpan.FromMilliseconds(Math.Min(3000, 400 * Math.Max(1, failuresInARow)));
}

/// <summary>Signed-in browsers. Tokens are random, held only in memory (a restart signs everyone out) and stored as hashes.</summary>
public sealed class SessionStore(TimeSpan lifetime, TimeProvider clock)
{
    public const int MaxSessions = 20;
    private readonly ConcurrentDictionary<string, DateTimeOffset> _sessions = new();

    public string Create()
    {
        Purge();
        if (_sessions.Count >= MaxSessions)
            foreach (var oldest in _sessions.OrderBy(s => s.Value).Take(_sessions.Count - MaxSessions + 1)) _sessions.TryRemove(oldest.Key, out _);
        var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).Replace('+', '-').Replace('/', '_').TrimEnd('=');
        _sessions[Hash(token)] = clock.GetUtcNow() + lifetime;
        return token;
    }

    public bool IsValid(string? token)
    {
        if (string.IsNullOrEmpty(token) || token.Length > 64) return false;
        var key = Hash(token);
        if (!_sessions.TryGetValue(key, out var expires)) return false;
        if (expires > clock.GetUtcNow()) return true;
        _sessions.TryRemove(key, out _);
        return false;
    }

    public void Remove(string? token)
    {
        if (!string.IsNullOrEmpty(token) && token.Length <= 64) _sessions.TryRemove(Hash(token), out _);
    }

    private void Purge()
    {
        var now = clock.GetUtcNow();
        foreach (var s in _sessions.Where(s => s.Value <= now)) _sessions.TryRemove(s.Key, out _);
    }

    private static string Hash(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
}
