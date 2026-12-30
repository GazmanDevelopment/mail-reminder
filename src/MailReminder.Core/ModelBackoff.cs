namespace MailReminder.Core;

/// <summary>What to do about warming the model when Ollama may be in use by something else.</summary>
public enum BackoffVerdict
{
    /// <summary>Carry on and warm the model: nothing else is loaded, or ours already is.</summary>
    Go,
    /// <summary>Another model is loaded. Leave this cycle's mail pending and look again next cycle.</summary>
    Hold,
    /// <summary>Another model is still loaded after the allowed number of held-back cycles, so load ours anyway.</summary>
    Force,
}

/// <summary>
/// Decides, from what Ollama says is loaded, whether this cycle should wait for another model to unload, and counts the cycles held back
/// so a permanently busy server cannot starve extraction. It lives in memory only, so a restart starts the count again (like the poll
/// tracker). Only the model names and counts are kept: nothing from any email.
/// </summary>
public sealed class ModelBackoff(TimeProvider clock)
{
    private readonly object _lock = new();
    private readonly List<DateTimeOffset> _held = [];
    private readonly List<DateTimeOffset> _forced = [];
    private int _consecutive;

    /// <summary>Cycles held back in a row, since mail last got the model (or since the app started).</summary>
    public int ConsecutiveHeldBack { get { lock (_lock) return _consecutive; } }

    /// <param name="ourModelLoaded">Our model is already in memory, so warming evicts nothing.</param>
    /// <param name="otherModelsLoaded">How many other models are loaded.</param>
    /// <param name="maxCycles">How many cycles in a row to hold back before loading anyway. 0 means never force.</param>
    public BackoffVerdict Judge(bool ourModelLoaded, int otherModelsLoaded, int maxCycles)
    {
        lock (_lock)
        {
            if (ourModelLoaded || otherModelsLoaded == 0) { _consecutive = 0; return BackoffVerdict.Go; }
            if (maxCycles > 0 && _consecutive >= maxCycles)
            {
                _consecutive = 0;
                Remember(_forced);
                return BackoffVerdict.Force;
            }
            _consecutive++;
            Remember(_held);
            return BackoffVerdict.Hold;
        }
    }

    /// <summary>Cycles held back, and times the model was loaded anyway, since <paramref name="since"/> (and since the app started).</summary>
    public (int HeldBack, int Forced) Since(DateTimeOffset since)
    {
        lock (_lock) return (_held.Count(t => t >= since), _forced.Count(t => t >= since));
    }

    private void Remember(List<DateTimeOffset> list)
    {
        var now = clock.GetUtcNow();
        list.Add(now);
        var oldest = now.AddDays(-2);               // the digest only looks back a day
        _held.RemoveAll(t => t < oldest);
        _forced.RemoveAll(t => t < oldest);
    }

    /// <summary>The same model by name. Ollama writes "name:tag", and "name" alone means "name:latest".</summary>
    public static bool SameModel(string? a, string? b)
    {
        static string Norm(string? s) { var t = (s ?? "").Trim().ToLowerInvariant(); return t.Length == 0 || t.Contains(':') ? t : t + ":latest"; }
        return Norm(a).Length > 0 && Norm(a) == Norm(b);
    }
}
