using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace SpireAutopilot;

// The native run identity includes its original start time and the local multiplayer seat.
// Keep a separate counter for each save so switching between solo and co-op never resets it.
internal sealed class HexRemovalBudget(string directory, Action<string> warn)
{
    private sealed class Counter(string path, int used)
    {
        internal readonly string Path = path;
        internal int Used = used;
        internal bool Busy;
    }

    private readonly Dictionary<string, Counter> counters = new(StringComparer.Ordinal);

    private Counter Get(string identity)
    {
        if (counters.TryGetValue(identity, out var known)) return known;
        string name = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
        string path = Path.Combine(directory, name + ".count");
        int used;
        try
        {
            if (!int.TryParse(File.ReadAllText(path), NumberStyles.None, CultureInfo.InvariantCulture, out used))
                throw new InvalidDataException("Invalid removal count.");
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { used = 0; }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            warn(ex.GetType().Name);
            used = -1; // An unreadable ledger must never restore an entire allowance.
        }
        return counters[identity] = new Counter(path, used);
    }

    internal int Remaining(string? identity, int limit)
    {
        if (string.IsNullOrEmpty(identity) || limit == 0) return 0;
        var counter = Get(identity);
        if (counter.Busy || counter.Used < 0) return 0;
        return limit < 0 ? -1 : Math.Max(0, limit - counter.Used);
    }

    // Both the presenter and the stock Godot button toggle the slot synchronously.
    // A signal can fire without changing anything, or throw after an actual change.
    internal bool TryRemove(string? identity, int limit, Func<bool?> removed, Action submit)
    {
        if (Remaining(identity, limit) == 0 || removed() is not false) return false;
        var counter = Get(identity!);
        counter.Busy = true;
        bool applied = false;
        try
        {
            try { submit(); }
            finally
            {
                if (removed() is true)
                {
                    applied = true;
                    // Count even with no limit so changing F8 mid-run cannot reset usage.
                    if (counter.Used < int.MaxValue) ++counter.Used;
                    try
                    {
                        Directory.CreateDirectory(directory);
                        string temp = counter.Path + ".tmp";
                        File.WriteAllText(temp, counter.Used.ToString(CultureInfo.InvariantCulture));
                        File.Move(temp, counter.Path, overwrite: true);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        warn(ex.GetType().Name);
                    }
                }
            }
        }
        finally { counter.Busy = false; }
        return applied;
    }
}
