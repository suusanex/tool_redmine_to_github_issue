using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace RedmineToGitHub;

internal sealed record Settings
{
    public required Uri RedmineUrl { get; init; }
    [JsonPropertyName("github_api_url")]
    public Uri GitHubApiUrl { get; init; } = new("https://api.github.com/");
    public required string Repository { get; init; }
    [JsonPropertyName("github_labels")]
    public string[] GitHubLabels { get; init; } = [];
    [JsonPropertyName("github_priority")]
    public GitHubPriority? GitHubPriority { get; init; }
    public string RedmineKeyEnv { get; init; } = "REDMINE_API_KEY";
    [JsonPropertyName("github_token_env")]
    public string GitHubTokenEnv { get; init; } = "GITHUB_TOKEN";
    public string StatePath { get; init; } = "sync.state.json";
    public Filters Filters { get; init; } = new();
    public Initial Initial { get; init; } = new();
    public Templates Templates { get; init; } = new();
    public ImportFields? ImportFields { get; init; }

    public static Settings Load(string path)
    {
        var options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
        };
        var settings = JsonInput.Read<Settings>(path, "Configuration", options)
            ?? throw new SyncException("Configuration must be a JSON object.");
        if (settings.Repository is null || !Regex.IsMatch(settings.Repository, @"\A[A-Za-z0-9_-]+/[A-Za-z0-9_.-]+\z") ||
            settings.Repository.Split('/')[1] is "." or "..")
            throw new SyncException("repository must be owner/name.");
        if (settings.GitHubLabels is null || settings.GitHubLabels.Any(string.IsNullOrWhiteSpace))
            throw new SyncException("github_labels must be an array of nonempty label names.");
        if (settings.Filters is null || settings.Initial is null || settings.Templates is null)
            throw new SyncException("filters, initial and templates must be objects.");
        if (string.IsNullOrWhiteSpace(settings.StatePath) ||
            string.IsNullOrWhiteSpace(settings.RedmineKeyEnv) || string.IsNullOrWhiteSpace(settings.GitHubTokenEnv))
            throw new SyncException("State path and credential environment variable names must be nonempty.");

        var statePath = Path.GetFullPath(settings.StatePath, Path.GetDirectoryName(Path.GetFullPath(path))!);
        if (string.Equals(statePath, Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase))
            throw new SyncException("state_path must differ from the configuration path.");

        settings.Filters.Validate();
        settings.Templates.Validate();
        settings.ImportFields?.Validate();
        settings.GitHubPriority?.Validate();
        return settings with
        {
            RedmineUrl = ApiBase(settings.RedmineUrl),
            GitHubApiUrl = ApiBase(settings.GitHubApiUrl),
            StatePath = statePath
        };
    }

    private static Uri ApiBase(Uri? uri)
    {
        if (uri is null || !uri.IsAbsoluteUri || (uri.Scheme != "https" && !(uri.Scheme == "http" && uri.IsLoopback)) ||
            uri.UserInfo != "" || uri.Query != "" || uri.Fragment != "")
            throw new SyncException("API URLs must use HTTPS (HTTP is allowed on loopback) without credentials, query or fragment.");
        return new Uri(uri.AbsoluteUri.TrimEnd('/') + "/");
    }

    public static string Secret(string variable)
    {
        var value = Environment.GetEnvironmentVariable(variable);
        return !string.IsNullOrWhiteSpace(value) && !value.Any(char.IsControl)
            ? value
            : throw new SyncException("A configured credential environment variable is missing or invalid.");
    }
}

internal static class JsonInput
{
    public static T? Read<T>(string path, string source, JsonSerializerOptions? options = null)
    {
        try
        {
            return JsonSerializer.Deserialize<T>(File.ReadAllText(path), options);
        }
        catch (JsonException e)
        {
            if (e.Message.Contains(" Path: ", StringComparison.Ordinal))
                throw new SyncException($"{source} JSON error. {e.Message}");

            var location = e.Path is { Length: > 0 } jsonPath ? $" at {jsonPath}" : "";
            var position = e.LineNumber is long line && e.BytePositionInLine is long offset
                ? $" (line {line + 1}, byte {offset + 1})"
                : "";
            throw new SyncException($"{source} JSON error{location}{position}. {e.Message}");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new SyncException($"{source} file could not be read ({e.GetType().Name}).");
        }
    }
}

internal sealed record ImportFields
{
    public Dictionary<string, string> StandardFields { get; init; } = [];
    public Dictionary<int, string> CustomFields { get; init; } = [];

    public void Validate()
    {
        if (StandardFields is null || CustomFields is null ||
            StandardFields.Any(field => !Regex.IsMatch(field.Key, @"\A[a-z][a-z0-9_]*\z") ||
                field.Key == "custom_fields" || !ValidName(field.Value)) ||
            CustomFields.Any(field => field.Key <= 0 || !ValidName(field.Value)))
            throw new SyncException("import_fields requires standard field keys or positive custom field IDs and single-line output names.");
    }

    private static bool ValidName(string? name) => !string.IsNullOrWhiteSpace(name) && !name.Any(char.IsControl);
}

internal sealed record GitHubPriority
{
    public required long FieldId { get; init; }
    public required Dictionary<int, string> Mapping { get; init; }

    public void Validate()
    {
        if (FieldId <= 0 || Mapping is null || Mapping.Count == 0 ||
            Mapping.Any(entry => entry.Key <= 0 || string.IsNullOrWhiteSpace(entry.Value)))
            throw new SyncException("github_priority requires a positive field_id and a mapping from positive Redmine priority IDs to GitHub option names.");
    }
}

internal sealed record Initial
{
    public Timestamp? UpdatedSince { get; init; }
}

[JsonConverter(typeof(TimestampConverter))]
internal readonly record struct Timestamp(DateTimeOffset Value);

internal sealed class TimestampConverter : JsonConverter<Timestamp>
{
    public override Timestamp Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.String || !reader.TryGetDateTimeOffset(out var value) ||
            !Regex.IsMatch(reader.GetString()!, @"T.+(?:Z|[+-]\d{2}:\d{2})\z"))
            throw new JsonException("Expected an ISO 8601 timestamp with a timezone.");
        return new Timestamp(value);
    }

    public override void Write(Utf8JsonWriter writer, Timestamp timestamp, JsonSerializerOptions options) =>
        writer.WriteStringValue(timestamp.Value);
}

[JsonConverter(typeof(StatusFilterConverter))]
internal readonly record struct StatusFilter(int? Id);

internal sealed class StatusFilterConverter : JsonConverter<StatusFilter>
{
    public override StatusFilter Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String && reader.ValueTextEquals("open"))
            return new StatusFilter(null);
        if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out var id) && id > 0)
            return new StatusFilter(id);
        throw new JsonException("status_id must be a positive integer or \"open\".");
    }

    public override void Write(Utf8JsonWriter writer, StatusFilter filter, JsonSerializerOptions options)
    {
        if (filter.Id is int id)
            writer.WriteNumberValue(id);
        else
            writer.WriteStringValue("open");
    }
}

internal sealed record Filters
{
    public int? ProjectId { get; init; }
    public int? FixedVersionId { get; init; }
    public int? TrackerId { get; init; }
    public int? AssignedToId { get; init; }
    public StatusFilter? StatusId { get; init; }
    public Timestamp? CreatedFrom { get; init; }
    public Timestamp? CreatedTo { get; init; }
    public Timestamp? UpdatedFrom { get; init; }
    public Timestamp? UpdatedTo { get; init; }

    public bool OpenOnly => StatusId is { Id: null };

    public bool HasScope => OpenOnly || Fields.Any(filter => filter.Id.HasValue) ||
        CreatedFrom.HasValue || CreatedTo.HasValue || UpdatedFrom.HasValue || UpdatedTo.HasValue;

    private (string Api, string Json, int? Id)[] Fields =>
        [("project_id", "project", ProjectId), ("fixed_version_id", "fixed_version", FixedVersionId),
         ("tracker_id", "tracker", TrackerId), ("status_id", "status", StatusId?.Id),
         ("assigned_to_id", "assigned_to", AssignedToId)];

    public void Validate()
    {
        if (Fields.Any(field => field.Id <= 0) ||
            CreatedFrom?.Value > CreatedTo?.Value || UpdatedFrom?.Value > UpdatedTo?.Value)
            throw new SyncException("Filter IDs must be positive and date ranges must be ordered.");
    }

    public DateTimeOffset? UpdatedLowerBound(DateTimeOffset? lowerBound) =>
        UpdatedFrom?.Value > lowerBound || lowerBound is null ? UpdatedFrom?.Value : lowerBound;

    public string? FirstMismatch(JsonElement issue, DateTimeOffset? lowerBound, IReadOnlySet<int>? openStatusIds)
    {
        foreach (var (filter, property, id) in Fields)
        {
            if (id.HasValue && (!issue.TryGetProperty(property, out var field) ||
                field.ValueKind != JsonValueKind.Object || field.GetProperty("id").GetInt32() != id))
                return filter;
        }

        if (openStatusIds is not null && (!issue.TryGetProperty("status", out var status) ||
            status.ValueKind != JsonValueKind.Object || !openStatusIds.Contains(status.GetProperty("id").GetInt32())))
            return "status_id";

        var created = issue.GetProperty("created_on").GetDateTimeOffset();
        var updated = issue.GetProperty("updated_on").GetDateTimeOffset();
        if (created < CreatedFrom?.Value || created > CreatedTo?.Value)
            return "created_on";
        if (updated < UpdatedLowerBound(lowerBound) || updated > UpdatedTo?.Value)
            return "updated_on";
        return null;
    }

    public string Query(long firstId, DateTimeOffset? lowerBound)
    {
        var query = new List<KeyValuePair<string, string>>();
        void Add(string key, string value) => query.Add(new(key, value));
        void Filter(string field, string op, params string[] values)
        {
            Add("f[]", field);
            Add($"op[{field}]", op);
            foreach (var value in values)
                Add($"v[{field}][]", value);
        }
        void DateFilter(string field, DateTimeOffset? from, DateTimeOffset? to)
        {
            // Expand to whole seconds on the server. Matches applies the precise bounds.
            static string Format(DateTimeOffset value) =>
                value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

            var until = to?.UtcDateTime;
            if (until is { } end && end.Ticks % TimeSpan.TicksPerSecond != 0)
                until = end.AddTicks(TimeSpan.TicksPerSecond - end.Ticks % TimeSpan.TicksPerSecond);

            if (from.HasValue && until.HasValue)
                Filter(field, "><", Format(from.Value), Format(until.Value));
            else if (from.HasValue)
                Filter(field, ">=", Format(from.Value));
            else if (until.HasValue)
                Filter(field, "<=", Format(until.Value));
        }

        Add("sort", "id:asc");
        Add("limit", "100");
        Filter("issue_id", ">=", firstId.ToString(CultureInfo.InvariantCulture));
        foreach (var (api, _, id) in Fields)
            if (id.HasValue)
                Filter(api, "=", id.Value.ToString(CultureInfo.InvariantCulture));
        if (OpenOnly)
            Filter("status_id", "o");
        else if (!StatusId.HasValue)
            Filter("status_id", "*");
        DateFilter("created_on", CreatedFrom?.Value, CreatedTo?.Value);
        DateFilter("updated_on", UpdatedLowerBound(lowerBound), UpdatedTo?.Value);
        return string.Join('&', query.Select(pair =>
            $"{Uri.EscapeDataString(pair.Key)}={Uri.EscapeDataString(pair.Value)}"));
    }
}

internal sealed record Templates
{
    public string IssueTitle { get; init; } = "[Redmine #{id}] {subject}";
    public string IssueBody { get; init; } = "Source: {url}\n\n{description}\n\n{fields}";
    public string JournalBody { get; init; } = "Redmine journal #{journal_id} by {author} ({created_on})\n\n{notes}\n\n{changes}";

    private static readonly Regex Placeholder = new(@"\{([a-z_]+)\}", RegexOptions.CultureInvariant);

    public void Validate()
    {
        Validate(IssueTitle, "id subject url");
        Validate(IssueBody, "id subject url description fields");
        Validate(JournalBody, "id url journal_id author created_on notes changes");
    }

    private static void Validate(string template, string names)
    {
        if (string.IsNullOrWhiteSpace(template) ||
            Placeholder.Matches(template).Any(match => !names.Split(' ').Contains(match.Groups[1].Value)))
            throw new SyncException("Templates must be nonempty and use supported placeholders.");
    }

    public static string Render(string template, Dictionary<string, string> values) =>
        Placeholder.Replace(template, match => values[match.Groups[1].Value]).Trim();
}

internal sealed class SyncException(string message) : Exception(message);
