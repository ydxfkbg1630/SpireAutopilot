using System.Text.Json;

namespace SpireAutopilot;

public sealed record DecisionEntry(long Id, int Floor, string Scene, string Source, string Action, string Reason, string Outcome);

// A single journal follows the current save, including a quit and continue.
internal sealed class RunDecisionJournal(string path)
{
    private sealed record SavedRun(string Run, List<DecisionEntry> Entries);
    private readonly List<DecisionEntry> entries = new();
    private string? run;
    private long nextId;
    public bool Dirty { get; private set; }
    public IReadOnlyList<DecisionEntry> Entries => entries;
    public string? StorageError { get; private set; }

    public void Begin(string identity)
    {
        if (run == identity) return;
        Flush();
        run = identity;
        entries.Clear();
        nextId = 0;
        Dirty = false;
        try
        {
            if (File.Exists(path) && JsonSerializer.Deserialize<SavedRun>(File.ReadAllText(path)) is { } saved
                && saved.Run == identity && saved.Entries != null)
            {
                entries.AddRange(saved.Entries);
                nextId = entries.Count == 0 ? 0 : entries.Max(e => e.Id);
            }
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { StorageError = e.GetType().Name; }
    }

    public long Add(int floor, string scene, string source, string action, string reason, string outcome)
    {
        entries.Add(new(++nextId, floor, scene, source, action, reason, outcome));
        Dirty = true;
        return nextId;
    }

    public bool SetExplanation(long id, string reason)
    {
        int index = entries.FindLastIndex(e => e.Id == id && e.Source == "SpireAdvisor");
        if (index < 0) return false;
        entries[index] = entries[index] with { Reason = reason };
        Dirty = true;
        return true;
    }

    public void SetOutcome(long id, string outcome)
    {
        int index = entries.FindLastIndex(e => e.Id == id);
        if (index < 0 || entries[index].Outcome == outcome) return;
        entries[index] = entries[index] with { Outcome = outcome };
        Dirty = true;
    }

    public void Flush()
    {
        if (!Dirty || run == null) return;
        try
        {
            File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(new SavedRun(run, entries)));
            File.Move(path + ".tmp", path, true);
            StorageError = null;
            Dirty = false;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { StorageError = e.GetType().Name; }
    }
}
