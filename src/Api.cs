using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace RedmineToGitHub;

internal sealed class Api(Uri baseUrl, HttpClient client, string service)
{
    public async Task<JsonElement> SendAsync(
        HttpMethod method, string path, CancellationToken cancellation, object? payload = null, string? apiVersion = null,
        bool readValidationError = false)
    {
        using var request = new HttpRequestMessage(method, new Uri(baseUrl, path));
        if (apiVersion is not null)
            request.Headers.Add("X-GitHub-Api-Version", apiVersion);
        if (payload is not null)
            request.Content = JsonContent.Create(payload);

        var endpoint = $"{service} {method} {path.Split('?', 2)[0]}";
        try
        {
            using var response = await client.SendAsync(request, cancellation);
            if (!response.IsSuccessStatusCode)
            {
                var validation = readValidationError && response.StatusCode == HttpStatusCode.UnprocessableEntity
                    ? await ReadValidationErrorAsync(response, request.Headers.Authorization?.Parameter, cancellation)
                    : null;
                throw new ApiException(endpoint, response.StatusCode, validation);
            }
            await using var stream = await response.Content.ReadAsStreamAsync(cancellation);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellation);
            return document.RootElement.Clone();
        }
        catch (JsonException e)
        {
            throw new SyncException($"{endpoint} returned invalid JSON at line {e.LineNumber + 1}, byte {e.BytePositionInLine + 1}.");
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            throw new SyncException($"{endpoint} timed out.");
        }
        catch (HttpRequestException e)
        {
            throw new SyncException($"{endpoint} request failed ({e.HttpRequestError}).");
        }
    }

    private static async Task<string?> ReadValidationErrorAsync(
        HttpResponseMessage response, string? token, CancellationToken cancellation)
    {
        var details = new List<string>();
        if (response.Headers.TryGetValues("X-GitHub-Request-Id", out var ids))
            AddValue("GitHub request ID", ids.FirstOrDefault());

        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(cancellation);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellation);
            var root = document.RootElement;
            Add("message", root);
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("errors", out var errors) &&
                errors.ValueKind == JsonValueKind.Array)
            {
                foreach (var error in errors.EnumerateArray().Take(3))
                {
                    if (error.ValueKind == JsonValueKind.String)
                        AddValue("error", error.GetString());
                    Add("resource", error);
                    Add("field", error);
                    Add("code", error);
                    Add("message", error);
                }
            }
        }
        catch (Exception e) when (e is JsonException or HttpRequestException or IOException ||
            e is OperationCanceledException && !cancellation.IsCancellationRequested)
        {
            // Preserve HTTP 422 when the optional error body cannot be read.
        }

        return details.Count == 0 ? null : string.Join("; ", details);

        void Add(string key, JsonElement element)
        {
            if (element.ValueKind == JsonValueKind.Object && element.TryGetProperty(key, out var property) &&
                property.ValueKind == JsonValueKind.String)
                AddValue(key, property.GetString());
        }

        void AddValue(string key, string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return;

            if (!string.IsNullOrEmpty(token))
                value = value.Replace(token, "[redacted]", StringComparison.Ordinal);
            value = string.Concat(value.ReplaceLineEndings(" ").Where(c => !char.IsControl(c)));
            details.Add($"{key}: {(value.Length > 400 ? value[..400] + "…" : value)}");
        }
    }
}

internal sealed class ApiException(string endpoint, HttpStatusCode status, string? details)
    : Exception($"{endpoint} returned HTTP {(int)status}.{(details is null ? "" : $" {details}")}")
{
    // Response codes indicating rejection before creation. Treat other write failures as ambiguous.
    public bool Rejected => status is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized
        or HttpStatusCode.Forbidden or HttpStatusCode.NotFound or HttpStatusCode.UnprocessableEntity;
}

internal sealed class RedmineApi(Api api, Filters filters, TextWriter? diagnostics)
{
    public async IAsyncEnumerable<JsonElement> IssuesAsync(DateTimeOffset? lowerBound,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellation)
    {
        if (filters.UpdatedLowerBound(lowerBound) > filters.UpdatedTo?.Value)
        {
            diagnostics?.WriteLine("Redmine scan skipped: effective updated lower bound exceeds updated_to.");
            yield break;
        }

        var openStatusIds = filters.OpenOnly ? await OpenStatusIdsAsync(cancellation) : null;
        if (openStatusIds is not null)
            diagnostics?.WriteLine($"Redmine open status IDs: {string.Join(", ", openStatusIds.Order())}");
        var listed = 0;
        var listMatches = 0;
        var detailMatches = 0;
        long nextId = 1;

        async Task<JsonElement?> NextIssueAsync(JsonElement issue)
        {
            int? id = null;
            try
            {
                var issueId = issue.GetProperty("id").GetInt32();
                id = issueId;
                if (issueId < nextId)
                    throw new SyncException("Redmine did not honor ascending issue ID pagination.");
                nextId = issueId + 1L;
                if (filters.FirstMismatch(issue, lowerBound, openStatusIds) is { } listMismatch)
                {
                    diagnostics?.WriteLine($"Redmine #{id} excluded at list: {listMismatch}");
                    return null;
                }
                listMatches++;

                var details = await DetailsAsync(id.Value, cancellation);
                if (filters.FirstMismatch(details, lowerBound, openStatusIds) is { } detailMismatch)
                {
                    diagnostics?.WriteLine($"Redmine #{id} excluded at detail: {detailMismatch}");
                    return null;
                }
                detailMatches++;
                return details;
            }
            catch (Exception e) when (SyncFailure.ShouldWrap(e, cancellation.IsCancellationRequested))
            {
                throw SyncFailure.Stop(e, id);
            }
        }

        while (true)
        {
            var path = $"issues.json?{filters.Query(nextId, lowerBound)}";
            diagnostics?.WriteLine($"Redmine GET {path}");
            var response = await api.SendAsync(HttpMethod.Get, path, cancellation);
            var page = response.GetProperty("issues");
            var returned = page.GetArrayLength();
            if (diagnostics is not null)
            {
                var total = response.TryGetProperty("total_count", out var count) &&
                    count.ValueKind == JsonValueKind.Number && count.TryGetInt64(out var value)
                    ? value.ToString(System.Globalization.CultureInfo.InvariantCulture) : "unavailable";
                diagnostics.WriteLine($"Redmine page: total_count={total}, returned={returned}");
            }
            if (returned == 0)
            {
                diagnostics?.WriteLine($"Redmine scan: listed={listed}, list matches={listMatches}, detail matches={detailMatches}");
                yield break;
            }
            listed += returned;

            foreach (var issue in page.EnumerateArray())
            {
                if (await NextIssueAsync(issue) is { } details)
                    yield return details;
            }
        }
    }

    private async Task<HashSet<int>> OpenStatusIdsAsync(CancellationToken cancellation)
    {
        var response = await api.SendAsync(HttpMethod.Get, "issue_statuses.json", cancellation);
        var ids = new HashSet<int>();
        foreach (var status in response.GetProperty("issue_statuses").EnumerateArray())
            if (!status.GetProperty("is_closed").GetBoolean())
                ids.Add(status.GetProperty("id").GetInt32());
        return ids;
    }

    private async Task<JsonElement> DetailsAsync(int id, CancellationToken cancellation)
    {
        var response = await api.SendAsync(HttpMethod.Get, $"issues/{id}.json?include=journals", cancellation);
        var issue = response.GetProperty("issue");
        var returned = issue.GetProperty("id").GetInt32();
        if (returned != id)
            throw new SyncException($"Redmine returned issue #{returned} instead of #{id}.");
        return issue;
    }
}

internal sealed class GitHubApi(Api api, string repository)
{
    private const string IssueFieldsApiVersion = "2026-03-10";
    private readonly string issues = $"repos/{repository}/issues";
    private Dictionary<string, int>? issueMarkers;

    public async Task<int?> FindIssueAsync(string marker, CancellationToken cancellation)
    {
        if (issueMarkers is null)
        {
            var markers = new Dictionary<string, int>(StringComparer.Ordinal);
            await foreach (var issue in PagesAsync($"{issues}?state=all&sort=created&direction=asc", cancellation))
            {
                if (issue.TryGetProperty("pull_request", out _))
                    continue;
                var found = ReadMarker(issue);
                if (found is not null)
                    markers.TryAdd(found, issue.GetProperty("number").GetInt32());
            }
            issueMarkers = markers;
        }
        return issueMarkers.TryGetValue(marker, out var number) ? number : null;
    }

    public async Task<HashSet<string>> CommentMarkersAsync(int number, CancellationToken cancellation)
    {
        var markers = new HashSet<string>(StringComparer.Ordinal);
        await foreach (var comment in PagesAsync($"{issues}/{number}/comments?", cancellation))
        {
            if (ReadMarker(comment) is { } marker)
                markers.Add(marker);
        }
        return markers;
    }

    public async Task<int> CreateIssueAsync(string title, string body, string[] labels, CancellationToken cancellation)
    {
        object payload = labels.Length == 0 ? new { title, body } : new { title, body, labels };
        var issue = await api.SendAsync(HttpMethod.Post, issues, cancellation, payload);
        var number = issue.GetProperty("number").GetInt32();
        return number > 0 ? number : throw new SyncException("GitHub returned an invalid issue number.");
    }

    public async Task<bool> SyncIssueContentAsync(
        int number, string title, string body, bool dryRun, CancellationToken cancellation)
    {
        var path = $"{issues}/{number}";
        var issue = await api.SendAsync(HttpMethod.Get, path, cancellation);
        if (issue.GetProperty("title").GetString() == title && issue.GetProperty("body").GetString() == body)
            return false;

        if (!dryRun)
            await api.SendAsync(HttpMethod.Patch, path, cancellation, new { title, body });
        return true;
    }

    public async Task AddCommentAsync(int number, string body, CancellationToken cancellation)
    {
        var comment = await api.SendAsync(HttpMethod.Post, $"{issues}/{number}/comments", cancellation, new { body });
        if (comment.GetProperty("id").GetInt64() <= 0)
            throw new SyncException("GitHub returned an invalid comment ID.");
    }

    public async Task<bool> SyncPriorityAsync(
        int number, long fieldId, string option, bool dryRun, CancellationToken cancellation)
    {
        var path = $"{issues}/{number}";
        var fieldsPath = $"{path}/issue-field-values?per_page=100";
        var current = await api.SendAsync(HttpMethod.Get, fieldsPath, cancellation,
            apiVersion: IssueFieldsApiVersion);
        if (HasPriority(current, fieldId, option))
            return false;

        if (!dryRun)
        {
            await api.SendAsync(HttpMethod.Patch, path, cancellation,
                new { issue_field_values = new[] { new { field_id = fieldId, value = option } } },
                IssueFieldsApiVersion, readValidationError: true);
            var updated = await api.SendAsync(HttpMethod.Get, fieldsPath, cancellation,
                apiVersion: IssueFieldsApiVersion);
            if (!HasPriority(updated, fieldId, option))
                throw new SyncException($"GitHub did not confirm the priority update on issue #{number}.");
        }
        return true;
    }

    private static bool HasPriority(JsonElement fields, long fieldId, string option) =>
        fields.EnumerateArray().Any(field => field.GetProperty("issue_field_id").GetInt64() == fieldId &&
            field.TryGetProperty("single_select_option", out var selection) &&
            selection.ValueKind == JsonValueKind.Object && selection.GetProperty("name").GetString() == option);

    private async IAsyncEnumerable<JsonElement> PagesAsync(string path,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellation)
    {
        for (var page = 1; ; page++)
        {
            var separator = path.EndsWith('?') ? "" : "&";
            var entries = await api.SendAsync(HttpMethod.Get, $"{path}{separator}per_page=100&page={page}", cancellation);
            foreach (var entry in entries.EnumerateArray())
                yield return entry;
            if (entries.GetArrayLength() < 100)
                yield break;
        }
    }

    private static string? ReadMarker(JsonElement resource)
    {
        var body = resource.GetProperty("body").GetString();
        var firstLine = body?.Split('\n', 2)[0].TrimEnd('\r');
        return firstLine?.StartsWith("<!-- redmine-sync:", StringComparison.Ordinal) == true
            ? firstLine
            : null;
    }
}
