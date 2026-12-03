using System.Net.Http.Headers;
using System.Text.Json;

namespace RedmineToGitHub;

internal static class Program
{
    private const string Usage = "Usage: redmine-to-github sync --config FILE [--dry-run] [--rescan] [--diagnostics] [--retry-unconfirmed]";

    public static async Task<int> Main(string[] args)
    {
        if (args is ["--help"] or ["-h"] or ["sync", "--help"])
        {
            Console.WriteLine(Usage);
            return 0;
        }

        using var cancellation = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cancellation.Cancel();
        };
        try
        {
            var options = Parse(args);
            var settings = Settings.Load(options.Config);
            using var redmineClient = Client();
            using var githubClient = Client();
            redmineClient.DefaultRequestHeaders.Add("X-Redmine-API-Key", Settings.Secret(settings.RedmineKeyEnv));
            githubClient.DefaultRequestHeaders.Authorization =
                new AuthenticationHeaderValue("Bearer", Settings.Secret(settings.GitHubTokenEnv));
            githubClient.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
            githubClient.DefaultRequestHeaders.UserAgent.ParseAdd("redmine-to-github/1.0");

            var redmine = new RedmineApi(new(settings.RedmineUrl, redmineClient, "Redmine"), settings.Filters,
                options.Diagnostics ? Console.Error : null);
            var github = new GitHubApi(new(settings.GitHubApiUrl, githubClient, "GitHub"), settings.Repository);
            var sync = new Synchronizer(settings, options, redmine, github);
            await sync.RunAsync(cancellation.Token);
            return 0;
        }
        catch (Exception e) when (e is SyncException or ApiException)
        {
            Console.Error.WriteLine(e.Message);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            Console.Error.WriteLine("Sync cancelled.");
            return 130;
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException)
        {
            Console.Error.WriteLine("API request failed or timed out. Run sync again to reconcile any pending write.");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine("Could not read configuration or access sync state.");
        }
        catch (Exception e) when (e is ArgumentException or FormatException or JsonException
            or InvalidOperationException or KeyNotFoundException or OverflowException)
        {
            Console.Error.WriteLine("Invalid configuration, sync state or API response.");
        }
        return 1;
    }

    private static HttpClient Client() =>
        new(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(60) };

    private static SyncOptions Parse(string[] args)
    {
        if (args.Length == 0 || args[0] != "sync")
            throw new SyncException(Usage);

        string? config = null;
        var flags = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--config" when config is null && i + 1 < args.Length && !args[i + 1].StartsWith("--"):
                    config = args[++i];
                    break;
                case "--dry-run" or "--rescan" or "--diagnostics" or "--retry-unconfirmed" when flags.Add(args[i]):
                    break;
                default:
                    throw new SyncException(Usage);
            }
        }

        if (string.IsNullOrWhiteSpace(config) || (flags.Contains("--retry-unconfirmed") && flags.Contains("--dry-run")))
            throw new SyncException(Usage);
        return new(config, flags.Contains("--dry-run"), flags.Contains("--rescan"), flags.Contains("--retry-unconfirmed"),
            flags.Contains("--diagnostics"));
    }
}

internal sealed record SyncOptions(string Config, bool DryRun, bool Rescan, bool RetryUnconfirmed, bool Diagnostics);
