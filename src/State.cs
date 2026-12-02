using System.Text.Json;

namespace RedmineToGitHub;

internal sealed class SyncState
{
    public required string Destination { get; init; }
    public DateTimeOffset? Checkpoint { get; set; }
    public Dictionary<int, ImportedIssue> Issues { get; init; } = [];
    public PendingWrite? Pending { get; set; }
}

internal sealed record ImportedIssue(int Number, HashSet<int> Journals);
internal sealed record PendingWrite(int IssueId, int? JournalId);

internal sealed class StateStore(string path, bool dryRun)
{
    public FileStream? Lock()
    {
        if (dryRun)
            return null;

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        try
        {
            // Keep the lock file in place so waiters cannot acquire a different inode on Unix.
            return new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException)
        {
            throw new SyncException("Could not lock the state file. Check access or another running sync.");
        }
    }

    public SyncState Load(string destination)
    {
        if (!File.Exists(path))
            return new SyncState { Destination = destination };
        var state = JsonSerializer.Deserialize<SyncState>(File.ReadAllText(path));
        if (state is null || state.Destination != destination)
            throw new SyncException("State belongs to another source or destination, or is invalid.");
        if (state.Issues is null || state.Issues.Any(pair => pair.Key <= 0 ||
            pair.Value is null || pair.Value.Number <= 0 || pair.Value.Journals is null ||
            pair.Value.Journals.Any(id => id <= 0)) ||
            state.Pending is { } pending && (pending.IssueId <= 0 || pending.JournalId <= 0 ||
                state.Issues.ContainsKey(pending.IssueId) != pending.JournalId.HasValue))
            throw new SyncException("State contains invalid issue, journal or pending write information.");
        return state;
    }

    public void Save(SyncState state)
    {
        if (dryRun)
            return;

        var temporary = path + ".tmp";
        using (var file = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(file, state);
            file.Flush(flushToDisk: true);
        }
        File.Move(temporary, path, overwrite: true);
    }
}
