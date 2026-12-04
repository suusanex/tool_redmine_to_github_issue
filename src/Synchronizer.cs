using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace RedmineToGitHub;

internal sealed class Synchronizer(Settings settings, SyncOptions options, RedmineApi redmine, GitHubApi github)
{
    private readonly StateStore store = new(settings.StatePath, options.DryRun);
    private readonly string source = Hash(settings.RedmineUrl.AbsoluteUri);

    public async Task RunAsync(CancellationToken cancellation)
    {
        using var stateLock = store.Lock();
        var destination = Hash($"{source}\n{settings.GitHubApiUrl.AbsoluteUri}\n{settings.Repository.ToLowerInvariant()}");
        var state = store.Load(destination);
        if (options.Diagnostics)
            Console.Error.WriteLine($"Sync scope: dry-run={options.DryRun}, rescan={options.Rescan}, " +
                $"checkpoint={state.Checkpoint?.ToString("O") ?? "none"}, recorded issues={state.Issues.Count}");
        var started = DateTimeOffset.UtcNow;
        var lowerBound = state.Checkpoint?.AddMinutes(-1) ?? settings.Initial.UpdatedSince?.Value;
        if (options.Rescan)
            lowerBound = null;
        else if (state.Checkpoint is null && lowerBound is null && !settings.Filters.HasScope)
            throw new SyncException("First sync requires filters or initial.updated_since. Use --rescan for an intentional full scan.");

        await ReconcileAsync(state, cancellation);

        var issues = 0;
        var updates = 0;
        var journals = 0;
        var recorded = 0;
        var recovered = 0;
        await foreach (var issue in redmine.IssuesAsync(lowerBound, cancellation))
        {
            int? redmineId = null;
            int? failingJournal = null;
            try
            {
                redmineId = issue.GetProperty("id").GetInt32();
                var id = redmineId.Value;
                var url = new Uri(settings.RedmineUrl, $"issues/{id}").AbsoluteUri;
                var marker = Marker(id);
                var values = IssueValues(issue, url);
                var title = GitHubTitle(Templates.Render(settings.Templates.IssueTitle, values), id, values);
                var body = WithMarker(marker, Templates.Render(settings.Templates.IssueBody, values));

                var history = issue.GetProperty("journals").EnumerateArray()
                    .OrderBy(journal => journal.GetProperty("id").GetInt32()).ToArray();
                ImportedIssue? imported = state.Issues.GetValueOrDefault(id);
                if (imported is not null)
                    recorded++;
                else if (await github.FindIssueAsync(marker, cancellation) is { } number)
                {
                    imported = await ReadImportedAsync(number, id, cancellation);
                    state.Issues.Add(id, imported);
                    store.Save(state);
                    recovered++;
                }

                if (imported is null)
                {
                    await WriteAsync(state, new(id, null), async () =>
                    {
                        var created = await github.CreateIssueAsync(title, body, settings.GitHubLabels, cancellation);
                        imported = new ImportedIssue(created, []);
                        state.Issues.Add(id, imported);
                    });
                    Console.WriteLine(imported is null
                        ? $"Would create issue for Redmine #{id}"
                        : $"Did create issue for Redmine #{id} as GitHub issue #{imported.Number}");
                    issues++;
                }
                // An update can be retried by comparing the saved Issue's content again.
                else if (await github.SyncIssueContentAsync(imported.Number, title, body, options.DryRun, cancellation))
                {
                    Console.WriteLine($"{Verb} update issue for Redmine #{id}");
                    updates++;
                }

                if (settings.GitHubPriority is { } priority &&
                    issue.TryGetProperty("priority", out var sourcePriority) && sourcePriority.ValueKind == JsonValueKind.Object &&
                    sourcePriority.TryGetProperty("id", out var sourcePriorityId) &&
                    priority.Mapping.TryGetValue(sourcePriorityId.GetInt32(), out var option))
                {
                    // The issue is recorded before updating its priority. Retries compare the remote value.
                    try
                    {
                        if (imported is null || await github.SyncPriorityAsync(
                            imported.Number, priority.FieldId, option, options.DryRun, cancellation))
                            Console.WriteLine($"{Verb} set priority for Redmine #{id}");
                    }
                    catch (Exception e) when (e is ApiException or SyncException)
                    {
                        throw new SyncException($"Priority sync failed for Redmine #{id} and GitHub issue #{imported!.Number} " +
                            $"(Redmine priority ID {sourcePriorityId.GetInt32()}, GitHub field ID {priority.FieldId}). {e.Message}");
                    }
                }

                foreach (var journal in history)
                {
                    failingJournal = journal.TryGetProperty("id", out var journalIdValue) && journalIdValue.TryGetInt32(out var parsed)
                        ? parsed : null;
                    var journalId = journal.GetProperty("id").GetInt32();
                    if (journalId <= 0)
                        throw new SyncException("Redmine returned an invalid journal ID.");
                    if (imported?.Journals.Contains(journalId) == true)
                        continue;

                    var journalValues = JournalValues(journal, id, url);
                    if (journalValues["notes"].Length == 0 && journalValues["changes"].Length == 0)
                        continue;
                    var commentBody = WithMarker(Marker(id, journalId), Templates.Render(settings.Templates.JournalBody, journalValues));
                    await WriteAsync(state, new(id, journalId), async () =>
                    {
                        await github.AddCommentAsync(imported!.Number, commentBody, cancellation);
                        imported.Journals.Add(journalId);
                    });
                    imported?.Journals.Add(journalId);
                    Console.WriteLine($"{Verb} append Redmine #{id} journal #{journalId}");
                    journals++;
                }
            }
            catch (Exception e) when (SyncFailure.ShouldWrap(e, cancellation.IsCancellationRequested))
            {
                throw SyncFailure.Stop(e, redmineId, failingJournal);
            }
        }

        if (!options.Rescan && (state.Checkpoint is null || started > state.Checkpoint))
        {
            state.Checkpoint = started;
            store.Save(state);
        }
        if (options.Diagnostics)
            Console.Error.WriteLine($"GitHub matching: recorded={recorded}, found by marker={recovered}, new={issues}");
        Console.WriteLine($"{(options.DryRun ? "Planned" : "Added")}: {issues} issue(s), {journals} journal(s). Issue updates: {updates}.");
    }

    private string Verb => options.DryRun ? "Would" : "Did";

    private async Task ReconcileAsync(SyncState state, CancellationToken cancellation)
    {
        if (state.Pending is not { } pending)
            return;

        var id = pending.IssueId;
        var journalId = pending.JournalId;
        var marker = Marker(id, journalId);
        var confirmed = false;
        if (journalId is { } journal)
        {
            var imported = state.Issues[id];
            var markers = await github.CommentMarkersAsync(imported.Number, cancellation);
            confirmed = markers.Contains(marker);
            if (confirmed)
                imported.Journals.Add(journal);
        }
        else if (await github.FindIssueAsync(marker, cancellation) is { } number)
        {
            state.Issues.Add(id, await ReadImportedAsync(number, id, cancellation));
            confirmed = true;
        }

        if (!confirmed && !options.RetryUnconfirmed)
            throw new SyncException($"Pending GitHub write for Redmine #{id}, journal {journalId?.ToString() ?? "none"}, could not be confirmed. " +
                "Verify the destination before using --retry-unconfirmed.");

        state.Pending = null;
        store.Save(state);
        Console.WriteLine(confirmed ? $"Confirmed pending GitHub write for Redmine #{id}."
            : $"Cleared unconfirmed GitHub write for Redmine #{id}; current sync scope determines whether to retry it.");
    }

    private async Task<ImportedIssue> ReadImportedAsync(int number, int id, CancellationToken cancellation)
    {
        var markers = await github.CommentMarkersAsync(number, cancellation);
        var journals = new HashSet<int>();
        var prefix = $"<!-- redmine-sync:{source}:{id}:";
        const string suffix = " -->";
        foreach (var marker in markers)
        {
            if (marker.StartsWith(prefix, StringComparison.Ordinal) && marker.EndsWith(suffix, StringComparison.Ordinal)
                && int.TryParse(marker.AsSpan(prefix.Length, marker.Length - prefix.Length - suffix.Length), out var journal)
                && journal > 0 && marker == Marker(id, journal))
                journals.Add(journal);
        }
        return new(number, journals);
    }

    private async Task WriteAsync(SyncState state, PendingWrite pending, Func<Task> write)
    {
        if (options.DryRun)
            return;

        state.Pending = pending;
        store.Save(state);
        try
        {
            await write();
        }
        catch (ApiException e) when (e.Rejected)
        {
            state.Pending = null;
            store.Save(state);
            throw;
        }
        state.Pending = null;
        store.Save(state);
    }

    private string Marker(int id, int? journalId = null) =>
        FormattableString.Invariant($"<!-- redmine-sync:{source}:{id}:{journalId?.ToString(CultureInfo.InvariantCulture) ?? "issue"} -->");

    private static string Hash(string value) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private const int GitHubTitleLimit = 256;

    private static string GitHubTitle(string rendered, int id, Dictionary<string, string> values)
    {
        if (rendered.Length < 1)
            throw new SyncException($"Rendered title for Redmine #{id} must contain at least 1 character.");
        if (rendered.Length <= GitHubTitleLimit)
            return rendered;

        var title = TruncateGitHubTitle(rendered);
        var line = $"- Title: {rendered.ReplaceLineEndings("\n  ")}";
        values["fields"] = values["fields"].Length == 0 ? line : $"{values["fields"]}\n{line}";
        return title;
    }

    private static string TruncateGitHubTitle(string rendered)
    {
        const string ellipsis = "…";
        var keep = GitHubTitleLimit - ellipsis.Length;
        if (char.IsHighSurrogate(rendered[keep - 1]))
            keep--;
        return rendered.AsSpan(0, keep).TrimEnd().ToString() + ellipsis;
    }

    private static string WithMarker(string marker, string body)
    {
        var result = $"{marker}\n\n{body}";
        if (result.Length > 65_536)
            throw new SyncException("Rendered GitHub body exceeds 65,536 characters. Adjust the template.");
        return result;
    }

    private static readonly Dictionary<string, string> DefaultFields = new()
    {
        ["project"] = "Project",
        ["tracker"] = "Tracker",
        ["status"] = "Status",
        ["priority"] = "Priority",
        ["assigned_to"] = "Assignee",
        ["fixed_version"] = "Target version",
        ["author"] = "Author",
        ["created_on"] = "Created",
        ["updated_on"] = "Updated"
    };

    private Dictionary<string, string> IssueValues(JsonElement issue, string url) => new()
    {
        ["id"] = issue.GetProperty("id").GetRawText(),
        ["url"] = url,
        ["subject"] = Text(issue, "subject"),
        ["description"] = Text(issue, "description"),
        ["fields"] = string.Join('\n', FieldLines(issue))
    };

    private IEnumerable<string> FieldLines(JsonElement issue)
    {
        var configuration = settings.ImportFields;
        foreach (var (key, name) in configuration?.StandardFields ?? DefaultFields)
        {
            var value = Text(issue, key);
            if (!string.IsNullOrWhiteSpace(value))
                yield return $"- {name}: {value.ReplaceLineEndings("\n  ")}";
        }

        if (configuration is null || configuration.CustomFields.Count == 0 ||
            !issue.TryGetProperty("custom_fields", out var fields) || fields.ValueKind != JsonValueKind.Array)
            yield break;

        foreach (var field in fields.EnumerateArray())
        {
            if (!configuration.CustomFields.TryGetValue(field.GetProperty("id").GetInt32(), out var name) ||
                !field.TryGetProperty("value", out var value))
                continue;

            IEnumerable<JsonElement> entries = value.ValueKind == JsonValueKind.Array ? value.EnumerateArray() : [value];
            foreach (var entry in entries)
            {
                var text = TextValue(entry);
                if (!string.IsNullOrWhiteSpace(text))
                    yield return $"- {name}: {text.ReplaceLineEndings("\n  ")}";
            }
        }
    }

    private static Dictionary<string, string> JournalValues(JsonElement journal, int id, string url)
    {
        var changes = journal.GetProperty("details").EnumerateArray().Select(detail =>
            $"- {Text(detail, "property")}/{Text(detail, "name")}: {Text(detail, "old_value")} → {Text(detail, "new_value")}");
        return new()
        {
            ["id"] = id.ToString(CultureInfo.InvariantCulture),
            ["url"] = url,
            ["journal_id"] = journal.GetProperty("id").GetRawText(),
            ["author"] = Text(journal, "user"),
            ["created_on"] = Text(journal, "created_on"),
            ["notes"] = Text(journal, "notes").Trim(),
            ["changes"] = string.Join('\n', changes)
        };
    }

    private static string Text(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) ? TextValue(value) : "";

    private static string TextValue(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Null => "",
        JsonValueKind.String => value.GetString()!,
        JsonValueKind.Object when value.TryGetProperty("name", out var name) => name.GetString() ?? "",
        _ => value.GetRawText()
    };
}
