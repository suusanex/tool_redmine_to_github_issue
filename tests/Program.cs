using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;

var scratch = Directory.CreateTempSubdirectory("redmine-sync-test-");
try
{
    var builder = WebApplication.CreateSlimBuilder();
    builder.Logging.ClearProviders();
    builder.WebHost.UseUrls("http://127.0.0.1:0");
    await using var app = builder.Build();

    var now = DateTimeOffset.UtcNow.AddSeconds(-10);
    var source = new[]
    {
        new Ticket(1, 4, 5, now.AddYears(-1), now, [new(11, "old ticket update"), new(12, "")]),
        new Ticket(2, 4, 5, now.AddYears(-3), now, [new(21, "excluded by creation date")]),
        new Ticket(3, 9, 5, now.AddYears(-1), now, [new(31, "excluded by project")]),
        new Ticket(4, 4, 5, now.AddYears(-1), now.AddDays(-2), [new(41, "excluded until rescan")]),
        new Ticket(5, 4, 5, now.AddYears(-1), now, [])
    };
    var remote = new List<GitHubIssue>();
    var detailReads = new List<int>();
    var writes = 0;
    var contentWrites = 0;
    var contentFailure = "";
    var issueFailure = "";
    var commentFailure = "";
    var listCalls = 0;
    var honorUpdatedFilter = false;
    var invalidRedmineResponse = false;
    var expectedStatusOperator = "*";
    int? expectedAssigneeId = null;
    var statusListCalls = 0;
    int? rescanTicketDetailStatus = null;
    var priorityWrites = 0;
    var failAfterPriorityWrite = false;
    var rejectNewIssuePriority = false;
    string? requestedUpdatedLowerBound = null;

    app.MapGet("/redmine/issue_statuses.json", () =>
    {
        statusListCalls++;
        return Results.Json(new
        {
            issue_statuses = new[]
            {
                new { id = 6, is_closed = true },
                new { id = 7, is_closed = false },
                new { id = 8, is_closed = false }
            }
        });
    });
    app.MapGet("/redmine/issues.json", (HttpRequest request) =>
    {
        if (invalidRedmineResponse)
            return Results.Text("<html>private response</html>", "text/html");

        Check(request.Headers["X-Redmine-API-Key"] == "redmine-test-key", "Redmine authentication");
        Check(request.Query["sort"] == "id:asc", "stable sort");
        Check(request.Query["op[status_id]"] == expectedStatusOperator, "Redmine status operator");
        if (expectedStatusOperator == "=")
            Check(request.Query["v[status_id][]"] == "7", "numeric status filter");
        Check(request.Query["op[project_id]"] == "=" && request.Query["v[project_id][]"] == "4", "server project filter");
        Check(request.Query["op[tracker_id]"] == "=" && request.Query["v[tracker_id][]"] == "5", "server tracker filter");
        if (expectedAssigneeId is int assigneeId)
            Check(request.Query["op[assigned_to_id]"] == "=" &&
                request.Query["v[assigned_to_id][]"] == assigneeId.ToString(), "server assignee filter");
        else
            Check(!request.Query.ContainsKey("op[assigned_to_id]"), "omitted assignee does not filter Redmine");
        Check(request.Query["op[issue_id]"] == ">=", "ID continuation");
        var firstId = int.Parse(request.Query["v[issue_id][]"].ToString());
        listCalls++;
        // Return one row per page and deliberately ignore scope filters to exercise the
        // client's fallback check. A later assertion checks the incremental query value.
        requestedUpdatedLowerBound = request.Query["v[updated_on][]"].FirstOrDefault();
        var rows = source.Where(ticket => ticket.Id >= firstId && (!honorUpdatedFilter ||
            requestedUpdatedLowerBound is null || ticket.Updated >= DateTimeOffset.Parse(requestedUpdatedLowerBound)))
            .Take(1).Select(ticket => ticket.Json(includeJournals: false));
        return Results.Json(new { issues = rows });
    });
    app.MapGet("/redmine/issues/{id:int}.json", (int id, HttpRequest request) =>
    {
        Check(request.Query["include"] == "journals", "journal detail request");
        detailReads.Add(id);
        return Results.Json(new
        {
            issue = source.Single(ticket => ticket.Id == id).Json(
                includeJournals: true, statusOverride: id == 4 ? rescanTicketDetailStatus : null)
        });
    });
    app.MapGet("/repos/demo/sync/issues", (HttpRequest request) =>
    {
        Check(request.Headers.Authorization == "Bearer github-test-token", "GitHub authentication");
        Check(request.Query["state"] == "all", "closed issue recovery");
        return Results.Json(remote.Select(issue => new { issue.Number, issue.Body, issue.State }));
    });
    app.MapPost("/repos/demo/sync/issues", async (Payload payload, HttpContext context) =>
    {
        writes++;
        if (issueFailure == "reject")
        {
            issueFailure = "";
            return Results.UnprocessableEntity();
        }
        var issue = new GitHubIssue(remote.Count + 1, payload.Title!, payload.Body) { Labels = payload.Labels };
        remote.Add(issue);
        if (issueFailure == "disconnect")
        {
            issueFailure = "";
            await context.Response.StartAsync();
            context.Abort();
        }
        return Results.Json(new { issue.Number }, statusCode: 201);
    });
    app.MapGet("/repos/demo/sync/issues/{number:int}", (int number) =>
    {
        var issue = remote.Single(issue => issue.Number == number);
        return Results.Json(new { issue.Title, issue.Body });
    });
    app.MapPatch("/repos/demo/sync/issues/{number:int}", (int number, JsonElement payload, HttpContext context) =>
    {
        if (payload.TryGetProperty("issue_field_values", out var fields))
        {
            Check(payload.EnumerateObject().Count() == 1 && fields.GetArrayLength() == 1 &&
                fields[0].GetProperty("field_id").GetInt64() == 123, "only the priority field is updated");
            if (rejectNewIssuePriority && number == 4)
            {
                context.Response.Headers["X-GitHub-Request-Id"] = "TEST:422";
                return Results.Json(new
                {
                    message = "Validation Failed",
                    errors = new[]
                    {
                        new
                        {
                            field = "issue_field_values",
                            code = "invalid",
                            message = "Unknown priority option for github-test-token",
                            value = "private response value"
                        }
                    }
                }, statusCode: 422);
            }
            remote.Single(issue => issue.Number == number).Priority = fields[0].GetProperty("value").GetString();
            priorityWrites++;
            if (failAfterPriorityWrite)
            {
                failAfterPriorityWrite = false;
                return Results.StatusCode(503);
            }
            return Results.Json(new { number });
        }

        contentWrites++;
        Check(payload.EnumerateObject().Count() == 2 && payload.TryGetProperty("title", out _) &&
            payload.TryGetProperty("body", out _), "content update only sends title and body");
        var failure = contentFailure;
        contentFailure = "";
        if (failure == "before")
            return Results.StatusCode(503);

        var issue = remote.Single(issue => issue.Number == number);
        issue.Title = payload.GetProperty("title").GetString()!;
        issue.Body = payload.GetProperty("body").GetString()!;
        return failure == "after" ? Results.StatusCode(503) : Results.Json(new { issue.Number });
    });
    app.MapGet("/repos/demo/sync/issues/{number:int}/comments", (int number) =>
        Results.Json(remote.Single(issue => issue.Number == number).Comments
            .Select((body, index) => new { body, id = index + 1 })));
    app.MapGet("/repos/demo/sync/issues/{number:int}/issue-field-values", (int number, HttpRequest request) =>
    {
        Check(request.Headers["X-GitHub-Api-Version"] == "2026-03-10", "issue fields API version");
        var priority = remote.Single(issue => issue.Number == number).Priority;
        return Results.Json(priority is null ? [] : new[]
        {
            new { issue_field_id = 123, single_select_option = new { name = priority } }
        });
    });
    app.MapPost("/repos/demo/sync/issues/{number:int}/comments", (int number, Payload payload) =>
    {
        writes++;
        if (commentFailure == "before")
        {
            commentFailure = "";
            return Results.StatusCode(503);
        }
        var comments = remote.Single(issue => issue.Number == number).Comments;
        comments.Add(payload.Body);
        if (commentFailure == "after")
        {
            commentFailure = "";
            return Results.StatusCode(503);
        }
        return Results.Json(new { id = comments.Count }, statusCode: 201);
    });

    await app.StartAsync();
    var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
    var config = Path.Combine(scratch.FullName, "config.json");
    var state = Path.Combine(scratch.FullName, "sync.state.json");
    await File.WriteAllTextAsync(config, JsonSerializer.Serialize(new
    {
        redmine_url = address + "/redmine",
        github_api_url = address,
        repository = "demo/sync",
        github_labels = new[] { "redmine", "要確認" },
        filters = new { project_id = 4, tracker_id = 5, created_from = now.AddYears(-2) },
        initial = new { updated_since = now.AddDays(-1) },
        templates = new { issue_title = "{subject} (#{id})" }
    }));
    var appDll = Path.Combine(AppContext.BaseDirectory, "RedmineToGitHub.dll");

    await RunAsync(0, "--dry-run");
    Check(writes == 0 && !File.Exists(state) && !File.Exists(state + ".lock"), "dry-run leaves destination and state untouched");
    Check(detailReads.SequenceEqual([1, 5]) && listCalls > 2, "selective paged candidate details");
    detailReads.Clear();

    issueFailure = "reject";
    var rejectedCreate = await RunAsync(1);
    Check(remote.Count == 0 && rejectedCreate.Contains("Sync stopped while processing Redmine #1") &&
        rejectedCreate.Contains("HTTP 422") && !rejectedCreate.Contains("Added:"),
        "create rejection names the Redmine ticket on stdout and does not look successful");
    issueFailure = "disconnect";
    await RunAsync(1);
    Check(remote.Count == 1 && remote[0].Comments.Count == 0, "create accepted despite disconnected response");
    remote[0].State = "closed";
    commentFailure = "after";
    await RunAsync(1);
    Check(remote.Count == 1 && remote[0].Comments.Count == 1, "issue recovery and ambiguous comment");
    await RunAsync(0);
    Check(remote.Count == 2 && remote[0].Comments.Count == 2, "comment recovery without duplicate");
    Check(remote.All(issue => issue.Labels?.SequenceEqual(["redmine", "要確認"]) == true),
        "issue creation sends configured label names");
    Check(remote[0].Title == "Ticket 1 (#1)" && remote[0].Comments[1].Contains("status_id"), "external template and attribute history");
    Check(contentWrites == 0 && remote[0].Body.Contains("- Project: Example\n- Tracker: Task\n- Status: Example status") &&
        remote[0].Body.Contains("- Created: ") && remote[0].Body.Contains("- Updated: "),
        "omitting import_fields uses the default standard fields");
    var issueMarker = remote[0].Body.Split('\n')[0];
    using var checkpoint = JsonDocument.Parse(File.ReadAllText(state));
    var firstCheckpoint = checkpoint.RootElement.GetProperty("Checkpoint").GetDateTimeOffset();

    remote[0].Body = "Human edited body";
    remote[0].Title = "Human title";
    remote[0].Comments.Add("Human investigation");
    remote[0].Assignee = "octocat";
    source[0].History.Add(new(13, "latest"));
    source[0].Updated = DateTimeOffset.UtcNow;
    source[1].Updated = source[0].Updated;
    source[3].Updated = source[3].Updated.AddMinutes(1);

    var writesBefore = writes;
    commentFailure = "before";
    await RunAsync(1);
    await RunAsync(1);
    Check(writes == writesBefore + 1, "unconfirmed absent write is not repeated automatically");
    using var failedState = JsonDocument.Parse(File.ReadAllText(state));
    Check(failedState.RootElement.GetProperty("Checkpoint").GetDateTimeOffset() == firstCheckpoint,
        "failure preserves checkpoint");
    Check(DateTimeOffset.Parse(requestedUpdatedLowerBound!) >= firstCheckpoint.AddSeconds(-61),
        "delta query uses the checkpoint instead of initial.updated_since");
    await RunAsync(0, "--retry-unconfirmed");
    Check(remote[0].Title == "Ticket 1 (#1)" && remote[0].Body.StartsWith(issueMarker + "\n") &&
        !remote[0].Body.Contains("Human edited body"), "delta replaces GitHub edits and restores marker");
    Check(remote[0].Comments.Count == 4 && remote[0].Comments.Contains("Human investigation") &&
        remote[0].State == "closed" && remote[0].Assignee == "octocat" &&
        remote[0].Labels?.SequenceEqual(["redmine", "要確認"]) == true,
        "delta preserves GitHub metadata and existing comments while appending a journal");

    using var stateBeforeRescan = JsonDocument.Parse(File.ReadAllText(state));
    var beforeRescan = stateBeforeRescan.RootElement.GetProperty("Checkpoint").GetString();
    var configWithoutLabels = JsonNode.Parse(await File.ReadAllTextAsync(config))!.AsObject();
    configWithoutLabels.Remove("github_labels");
    await File.WriteAllTextAsync(config, configWithoutLabels.ToJsonString());
    await RunAsync(0, "--rescan");
    using var afterRescan = JsonDocument.Parse(File.ReadAllText(state));
    Check(afterRescan.RootElement.GetProperty("Checkpoint").GetString() == beforeRescan, "rescan preserves delta cursor");
    Check(remote.Count == 3 && remote[2].Title == "Ticket 4 (#4)", "rescan imports previously outside the initial bound");
    Check(remote[2].Labels is null, "issue creation omits labels when the setting is absent");

    writesBefore = writes;
    await RunAsync(0);
    Check(writes == writesBefore, "re-run avoids duplicate updates");
    Check(!detailReads.Contains(2) && !detailReads.Contains(3), "excluded tickets never fetched");
    foreach (var ticket in source)
        ticket.Updated = now.AddMinutes(-5);
    honorUpdatedFilter = true;
    detailReads.Clear();
    listCalls = 0;
    await RunAsync(0);
    Check(listCalls == 1 && detailReads.Count == 0 && writes == writesBefore, "empty delta is a single list call");
    Check(statusListCalls == 0, "omitted status filter does not fetch statuses");

    var filters = configWithoutLabels["filters"]!.AsObject();
    filters["status_id"] = "open";
    await File.WriteAllTextAsync(config, configWithoutLabels.ToJsonString());
    expectedStatusOperator = "o";
    source[0].StatusId = 7;
    source[3].StatusId = 8;
    source[0].History.Add(new(14, "open ticket update"));
    source[3].History.Add(new(42, "other open status update"));
    source[4].History.Add(new(51, "closed ticket update"));
    await RunAsync(0, "--rescan");
    Check(statusListCalls == 1 && detailReads.SequenceEqual([1, 4]), "open filter accepts multiple open status IDs");
    Check(writes == writesBefore + 2 && remote[1].Comments.Count == 0, "open filter skips closed ticket journals");

    rescanTicketDetailStatus = 6;
    source[3].History.Add(new(43, "closed after listing"));
    await RunAsync(0, "--rescan");
    Check(statusListCalls == 2 && writes == writesBefore + 2, "detail status recheck skips newly closed ticket");

    filters["status_id"] = 7;
    await File.WriteAllTextAsync(config, configWithoutLabels.ToJsonString());
    expectedStatusOperator = "=";
    detailReads.Clear();
    await RunAsync(0, "--rescan");
    Check(statusListCalls == 2 && detailReads.SequenceEqual([1]), "numeric status filter matches only that ID");
    var importFields = JsonNode.Parse("""
        {
          "standard_fields": { "project": "RedmineProject", "fixed_version": "RedmineVersion" },
          "custom_fields": { "12": "RedmineCategory", "18": "RedmineSeverity", "25": "CustomerTicket" }
        }
        """)!.AsObject();
    configWithoutLabels["import_fields"] = importFields;
    configWithoutLabels["templates"]!["issue_title"] = "Redmine {id}: {subject}";
    configWithoutLabels["templates"]!["issue_body"] = "{description}\n\n### Redmine data\n{fields}";
    await File.WriteAllTextAsync(config, configWithoutLabels.ToJsonString());
    source[0].Version = "Release A";
    source[0].CustomFields[12] = new string?[] { "Network", "", "Storage", null };
    source[0].CustomFields[18] = "High";
    source[0].CustomFields[25] = "";
    var updatesBefore = contentWrites;
    await RunAsync(0, "--rescan");
    Check(contentWrites == updatesBefore + 1 && remote[0].Title == "Redmine 1: Ticket 1" &&
        remote[0].Body.Contains("### Redmine data") && remote[0].Body.Contains("- RedmineProject: Example") &&
        remote[0].Body.Contains("- RedmineVersion: Release A") && !remote[0].Body.Contains("- Tracker:"),
        "rescan applies edited templates and standard field selection");
    Check(remote[0].Body.Contains("- RedmineCategory: Network\n- RedmineCategory: Storage\n- RedmineSeverity: High") &&
        !remote[0].Body.Contains("CustomerTicket"), "rescan formats individual custom values and skips empty values");
    Check(remote[1].Title == "Ticket 5 (#5)" && remote[2].Title == "Ticket 4 (#4)",
        "rescan leaves out-of-scope issues unchanged");

    source[0].Subject = "Updated subject";
    source[0].Description = "Updated description";
    source[0].Version = null;
    source[0].CustomFields[12] = Array.Empty<string>();
    source[0].CustomFields[18] = null;
    source[0].CustomFields[25] = "ACME-42";
    source[0].Updated = DateTimeOffset.UtcNow;
    var originalBody = remote[0].Body;
    var originalState = await File.ReadAllTextAsync(state);
    var plan = await RunAsync(0, "--dry-run");
    Check(plan.Contains("Would update issue for Redmine #1") && contentWrites == updatesBefore + 1 &&
        remote[0].Body == originalBody && await File.ReadAllTextAsync(state) == originalState,
        "dry-run reports a content update without writing issue or state");

    contentFailure = "before";
    await RunAsync(1);
    Check(remote[0].Body == originalBody && await File.ReadAllTextAsync(state) == originalState,
        "failed update leaves the issue and checkpoint available for retry");
    await RunAsync(0);
    Check(remote[0].Title == "Redmine 1: Updated subject" &&
        remote[0].Body.Contains("Updated description") && remote[0].Body.Contains("- CustomerTicket: ACME-42") &&
        !remote[0].Body.Contains("Synthetic issue") && !remote[0].Body.Contains("RedmineVersion") &&
        !remote[0].Body.Contains("RedmineCategory") && !remote[0].Body.Contains("RedmineSeverity"),
        "retry applies latest title, description and fields and removes empty values");

    importFields["standard_fields"]!.AsObject().Remove("project");
    await File.WriteAllTextAsync(config, configWithoutLabels.ToJsonString());
    contentFailure = "after";
    await RunAsync(1, "--rescan");
    Check(!remote[0].Body.Contains("RedmineProject") && remote[0].Body.StartsWith(issueMarker + "\n"),
        "rescan strips removed fields while preserving the issue marker");
    updatesBefore = contentWrites;
    await RunAsync(0, "--rescan");
    Check(contentWrites == updatesBefore, "retry of an applied update and unchanged rescan do not PATCH");

    filters.Remove("status_id");
    filters["created_from"] = now.AddYears(-4);
    expectedStatusOperator = "*";
    configWithoutLabels["github_priority"] = JsonSerializer.SerializeToNode(new
    {
        field_id = 123,
        mapping = new Dictionary<int, string> { [3] = "P2", [4] = "緊急" }
    });
    await File.WriteAllTextAsync(config, configWithoutLabels.ToJsonString());
    source[0].PriorityId = 4;
    source[1].PriorityId = 3;
    remote[1].Priority = "Manual priority";
    await RunAsync(0, "--rescan", "--dry-run");
    Check(priorityWrites == 0 && remote.Count == 3, "priority dry-run does not write issues or fields");
    failAfterPriorityWrite = true;
    await RunAsync(1, "--rescan");
    Check(priorityWrites == 1 && remote[0].Priority == "緊急", "priority write accepted before API failure");
    rejectNewIssuePriority = true;
    var rejectedPriority = await RunAsync(1, "--rescan");
    Check(remote.Count == 4 && remote[3].Priority is null, "issue creation survives a rejected priority update");
    Check(rejectedPriority.Contains("Priority sync failed for Redmine #2 and GitHub issue #4") &&
        rejectedPriority.Contains("GitHub field ID 123") && rejectedPriority.Contains("HTTP 422") &&
        rejectedPriority.Contains("field: issue_field_values") && rejectedPriority.Contains("code: invalid") &&
        rejectedPriority.Contains("Unknown priority option") && rejectedPriority.Contains("TEST:422") &&
        !rejectedPriority.Contains("github-test-token") && !rejectedPriority.Contains("private response value"),
        "priority failure reports the operation and GitHub validation details without disclosing token or value");
    rejectNewIssuePriority = false;
    await RunAsync(0, "--rescan");
    Check(priorityWrites == 2 && remote.Count == 4 && remote[3].Priority == "P2",
        "retry skips the applied priority and sets priority on a new issue");
    Check(remote[0].Title == "Redmine 1: Updated subject" && remote[1].Priority == "Manual priority",
        "priority sync preserves the title and skips unmapped priorities");
    source[0].PriorityId = 3;
    source[0].Updated = DateTimeOffset.UtcNow;
    await RunAsync(0);
    await RunAsync(0);
    Check(priorityWrites == 3 && remote[0].Priority == "P2",
        "incremental sync updates a changed priority exactly once");

    expectedAssigneeId = 42;
    filters["assigned_to_id"] = expectedAssigneeId;
    await File.WriteAllTextAsync(config, configWithoutLabels.ToJsonString());
    source[0].AssignedToId = 42;
    source[0].Subject = "Assigned ticket";
    source[1].AssignedToId = 7;
    source[3].AssignedToId = 42;
    source[3].Subject = "No longer assigned on detail read";
    source[3].UnassignedInDetail = true;
    detailReads.Clear();
    var assigneePlan = await RunAsync(0, "--rescan", "--dry-run");
    Check(detailReads.SequenceEqual([1, 4]) && assigneePlan.Contains("Would update issue for Redmine #1") &&
        !assigneePlan.Contains("Would update issue for Redmine #4"),
        "assignee filter skips other and unassigned tickets and rechecks the assignee in details");

    filters.Remove("assigned_to_id");
    expectedAssigneeId = null;
    filters["unknown_filter"] = 42;
    await File.WriteAllTextAsync(config, configWithoutLabels.ToJsonString());
    var unknownFilter = await RunAsync(1, "--dry-run");
    Check(unknownFilter.Contains("Configuration JSON error") && unknownFilter.Contains("unknown_filter"),
        "unknown filter is identified in the configuration error");
    filters.Remove("unknown_filter");
    await File.WriteAllTextAsync(config, configWithoutLabels.ToJsonString());

    var longSubject = "先頭\n" + new string('あ', 300);
    source[0].Subject = longSubject;
    source[0].Updated = DateTimeOffset.UtcNow;
    var fullTitle = $"Redmine 1: {longSubject}";
    var longTitleWrites = contentWrites;
    await RunAsync(0);
    Check(contentWrites == longTitleWrites + 1 && remote[0].Title.Length == 256 &&
        remote[0].Title == fullTitle[..255] + "…" &&
        remote[0].Body.Contains("- CustomerTicket: ACME-42\n- Title: " + fullTitle.ReplaceLineEndings("\n  ")),
        "titles over 256 characters are truncated for GitHub and the full title is kept with the other fields");
    await RunAsync(0);
    Check(contentWrites == longTitleWrites + 1, "truncated title is stable on the next sync");

    var boundarySubject = new string('あ', 243) + "😀" + new string('い', 30);
    source[0].Subject = boundarySubject;
    source[0].Updated = DateTimeOffset.UtcNow;
    fullTitle = $"Redmine 1: {boundarySubject}";
    await RunAsync(0);
    Check(fullTitle.Length > 256 && char.IsHighSurrogate(fullTitle[254]) &&
        remote[0].Title == fullTitle[..254] + "…" && !remote[0].Title.Any(char.IsSurrogate) &&
        remote[0].Body.Contains("- Title: " + fullTitle),
        "title truncation does not split a surrogate pair");

    var exactSubject = new string('あ', 256 - "Redmine 1: ".Length);
    source[0].Subject = exactSubject;
    source[0].Updated = DateTimeOffset.UtcNow;
    fullTitle = $"Redmine 1: {exactSubject}";
    await RunAsync(0);
    Check(fullTitle.Length == 256 && remote[0].Title == fullTitle && !remote[0].Body.Contains("- Title:"),
        "a 256-character title is stored as the GitHub title without a body copy");

    var savedSubject = source[0].Subject;
    var savedTitle = configWithoutLabels["templates"]!["issue_title"]!.GetValue<string>();
    source[0].Subject = "";
    source[0].Updated = DateTimeOffset.UtcNow;
    configWithoutLabels["templates"]!["issue_title"] = "{subject}";
    await File.WriteAllTextAsync(config, configWithoutLabels.ToJsonString());
    var dryStop = await RunAsync(1, "--dry-run");
    Check(dryStop.Contains("Sync stopped while processing Redmine #1") && !dryStop.Contains("Planned:"),
        "dry-run writes the failing ticket and the stop to stdout");
    var liveStop = await RunAsync(1);
    Check(liveStop.Contains("Sync stopped while processing Redmine #1") && !liveStop.Contains("Added:"),
        "a normal run writes the failing ticket and the stop to stdout");
    source[0].Subject = savedSubject;
    source[0].Updated = DateTimeOffset.UtcNow;
    configWithoutLabels["templates"]!["issue_title"] = savedTitle;
    await File.WriteAllTextAsync(config, configWithoutLabels.ToJsonString());

    source[0].History.Add(new(0, "invalid journal"));
    var journalDry = await RunAsync(1, "--dry-run");
    Check(journalDry.Contains("Sync stopped while processing Redmine #1 journal #0") && !journalDry.Contains("Planned:"),
        "dry-run names the journal that stopped the sync");
    var journalLive = await RunAsync(1);
    Check(journalLive.Contains("Sync stopped while processing Redmine #1 journal #0") && !journalLive.Contains("Added:"),
        "a normal run names the journal that stopped the sync");
    source[0].History.RemoveAt(source[0].History.Count - 1);

    invalidRedmineResponse = true;
    var invalidResponse = await RunAsync(1, "--dry-run");
    Check(invalidResponse.Contains("Redmine GET issues.json returned invalid JSON") &&
        !invalidResponse.Contains("private response"), "invalid response identifies the endpoint without logging its body");

    await File.WriteAllTextAsync(state, "{");
    var invalidState = await RunAsync(1, "--dry-run");
    Check(invalidState.Contains("Sync state JSON error"), "malformed state is identified before contacting Redmine");
    Console.WriteLine("Integration smoke tests passed.");

    async Task<string> RunAsync(int expectedExit, params string[] flags)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        foreach (var arg in new[] { appDll, "sync", "--config", config }.Concat(flags))
            start.ArgumentList.Add(arg);
        start.Environment["REDMINE_API_KEY"] = "redmine-test-key";
        start.Environment["GITHUB_TOKEN"] = "github-test-token";
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        var stdout = await output;
        var stderr = await error;
        Check(process.ExitCode == expectedExit,
            $"expected exit {expectedExit}, got {process.ExitCode}: {stdout}{stderr}");
        if (expectedExit != 0)
        {
            Check(stdout.Contains("Sync stopped"),
                $"failure must be reported on stdout: stdout={stdout} stderr={stderr}");
            Check(!stdout.Contains("Planned:") && !stdout.Contains("Added:"),
                $"aborted sync must not print the success summary: {stdout}");
        }
        return stdout;
    }
}
finally
{
    scratch.Delete(recursive: true);
}

static void Check(bool condition, string message)
{
    if (!condition)
        throw new InvalidOperationException(message);
}

internal sealed record Payload(string Body, string? Title, string[]? Labels);

internal sealed class GitHubIssue(int number, string title, string body)
{
    public int Number { get; } = number;
    public string Title { get; set; } = title;
    public string Body { get; set; } = body;
    public string State { get; set; } = "open";
    public string? Assignee { get; set; }
    public string? Priority { get; set; }
    public string[]? Labels { get; init; }
    public List<string> Comments { get; } = [];
}

internal sealed record Journal(int Id, string Notes);

internal sealed class Ticket(int id, int projectId, int trackerId, DateTimeOffset created,
    DateTimeOffset updated, List<Journal> journals)
{
    public int Id { get; } = id;
    public int StatusId { get; set; } = 6;
    public string Subject { get; set; } = $"Ticket {id}";
    public string Description { get; set; } = "Synthetic issue";
    public string? Version { get; set; }
    public Dictionary<int, object?> CustomFields { get; } = [];
    public int PriorityId { get; set; } = 2;
    public int? AssignedToId { get; set; }
    public bool UnassignedInDetail { get; set; }
    public DateTimeOffset Updated { get; set; } = updated;
    public List<Journal> History { get; } = journals;

    public object Json(bool includeJournals, int? statusOverride = null) => new
    {
        id = Id,
        subject = Subject,
        description = Description,
        fixed_version = Version is null ? null : new { id = 9, name = Version },
        custom_fields = includeJournals ? CustomFields.Select(field => new { id = field.Key, value = field.Value }) : null,
        project = new { id = projectId, name = "Example" },
        tracker = new { id = trackerId, name = "Task" },
        status = new { id = statusOverride ?? StatusId, name = "Example status" },
        priority = new { id = PriorityId, name = "Example priority" },
        assigned_to = AssignedToId is int assigneeId && !(includeJournals && UnassignedInDetail)
            ? new { id = assigneeId, name = "Example assignee" }
            : null,
        created_on = created,
        updated_on = Updated,
        journals = includeJournals ? History.Select(journal => new
        {
            id = journal.Id,
            notes = journal.Notes,
            created_on = Updated,
            user = new { name = "Example User" },
            details = journal.Notes.Length > 0 ? [] : new[]
            {
                new { property = "attr", name = "status_id", old_value = "1", new_value = "6" }
            }
        }) : null
    };
}
