using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using HtmlAgilityPack;
using Microsoft.Extensions.Logging;

namespace Listenarr.Infrastructure.Search.Providers.Torznab;

/// <summary>Optional public catalog route for a single Jackett feed. Never forwards indexer credentials.</summary>
public sealed partial class AudioBookBayDirect(
    IHttpClientFactory clients,
    TimeProvider clock,
    ILogger<AudioBookBayDirect> logger)
{
    public const string Implementation = "AudioBookBayDirect";
    private static readonly Uri Origin = new("https://audiobookbay.lu/");
    private readonly SemaphoreSlim _gate = new(1);
    private DateTimeOffset _retryAt;

    private readonly object _routeLock = new();
    private readonly Dictionary<int, (int Failures, DateTimeOffset RetryAt)> _backupFailures = [];

    internal void CheckBackup(int id)
    {
        lock (_routeLock)
        {
            if (_backupFailures.TryGetValue(id, out var state) && state.RetryAt > clock.GetUtcNow())
                throw NextProbe(state.RetryAt);
        }
    }

    internal void BackupSucceeded(int id)
    {
        lock (_routeLock)
            _backupFailures.Remove(id);
    }

    internal IndexerRouteTimeoutException BackupFailed(int id, Exception error)
    {
        lock (_routeLock)
        {
            var now = clock.GetUtcNow();
            // Concurrent requests can share a single failed Jackett fetch.
            if (!_backupFailures.TryGetValue(id, out var state) || state.RetryAt <= now)
            {
                var minutes = state.Failures switch { 0 => 5, 1 => 10, 2 => 20, _ => 30 };
                var delay = error is IndexerRateLimitException limit ? limit.RetryAfter : TimeSpan.FromMinutes(minutes);
                state = (state.Failures + 1, now + delay);
                _backupFailures[id] = state;
                logger.LogWarning("AudioBook Bay backup unavailable until {RetryAt}. Direct probes remain enabled", state.RetryAt);
            }
            return NextProbe(state.RetryAt, error);
        }
    }

    private IndexerRouteTimeoutException NextProbe(DateTimeOffset backupAt, Exception? error = null)
    {
        var remaining = backupAt - clock.GetUtcNow();
        var direct = TimeSpan.FromMinutes(2);
        return new(remaining > TimeSpan.Zero && remaining < direct ? remaining : direct, error);
    }

    internal static bool Enabled(Indexer indexer)
    {
        if (!string.Equals(indexer.Implementation, "Torznab", StringComparison.OrdinalIgnoreCase)
            || !Uri.TryCreate(indexer.Url, UriKind.Absolute, out var feed)
            || !feed.AbsolutePath.TrimEnd('/').EndsWith("/indexers/audiobookbay/results/torznab", StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(indexer.AdditionalSettings))
        {
            return false;
        }
        try
        {
            using var settings = JsonDocument.Parse(indexer.AdditionalSettings);
            return settings.RootElement.ValueKind == JsonValueKind.Object
                && settings.RootElement.TryGetProperty("audioBookBayDirectFirst", out var value)
                && value.ValueKind == JsonValueKind.True;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    internal async Task<List<IndexerSearchResult>?> TrySearchAsync(
        Indexer indexer, string query, CancellationToken token)
    {
        if (!Enabled(indexer) || string.IsNullOrWhiteSpace(query))
        {
            return null;
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            await _gate.WaitAsync(deadline.Token);
            try
            {
                if (_retryAt > clock.GetUtcNow())
                {
                    return null;
                }
                // Mixed-case queries can redirect to the unfiltered homepage.
                var term = WebUtility.UrlEncode(query.Trim().ToLowerInvariant());
                var uri = new Uri(Origin, "?s=" + term + "&tt=1");
                var document = await GetPageAsync(uri, deadline.Token);
                var results = Parse(document, indexer);
                if (results.Count > 0)
                {
                    await TryReadCreditsAsync(results, query, deadline.Token);
                    token.ThrowIfCancellationRequested();
                    logger.LogInformation("AudioBook Bay direct returned {Count} listings", results.Count);
                    return results;
                }
                logger.LogInformation("No usable direct listings. Trying Jackett");
            }
            catch (Exception ex) when (!token.IsCancellationRequested &&
                ex is HttpRequestException or InvalidDataException or OperationCanceledException or RegexMatchTimeoutException)
            {
                _retryAt = clock.GetUtcNow().AddMinutes(2);
                logger.LogWarning("Direct AudioBook Bay search failed ({Failure}). Checking backup availability",
                    ex is HttpRequestException { StatusCode: { } code } ? $"HTTP {(int)code}" : ex.GetType().Name);
            }
            finally
            {
                _gate.Release();
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            // Another query is still probing the public site.
        }
        token.ThrowIfCancellationRequested();
        return null;
    }

    private async Task<HtmlDocument> GetPageAsync(Uri uri, CancellationToken token)
    {
        using var client = clients.CreateClient(Implementation);
        using var response = await client.GetAsync(uri, token);
        response.EnsureSuccessStatusCode();
        var document = new HtmlDocument();
        document.LoadHtml(await response.Content.ReadAsStringAsync(token));
        return document;
    }

    private static bool IsListing(Uri uri) =>
        uri.Scheme == Uri.UriSchemeHttps && uri.Host == Origin.Host && uri.IsDefaultPort
        && uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0
        && ListingPath().IsMatch(uri.AbsolutePath);

    private static string Text(HtmlNode? node) => WebUtility.HtmlDecode(node?.InnerText ?? "").Trim();

    internal static List<IndexerSearchResult> Parse(HtmlDocument document, Indexer indexer)
    {
        var results = new List<IndexerSearchResult>();
        var title = Text(document.DocumentNode.SelectSingleNode("//title"));
        if (title.Contains("Unabridged Audiobooks Free Online", StringComparison.OrdinalIgnoreCase))
        {
            return results;
        }
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var post in document.DocumentNode.Descendants("div").Where(n => n.HasClass("post")))
        {
            var link = post.SelectSingleNode(".//div[contains(@class,'postTitle')]//h2/a[@href]");
            if (link == null || !Uri.TryCreate(Origin, link.GetAttributeValue("href", ""), out var url)
                || !IsListing(url) || Text(link).Length == 0 || !seen.Add(url.AbsoluteUri))
            {
                continue;
            }

            var info = string.Join(" ", post.Descendants().Where(n => n.NodeType == HtmlNodeType.Text).Select(Text));
            var format = FormatPattern().Match(info).Groups[1].Value;
            var listing = new IndexerSearchResult
            {
                Id = url.AbsoluteUri,
                Title = Text(link),
                Source = indexer.Name,
                Category = "Audiobook",
                DownloadType = "Torrent",
                Quality = format,
                Size = TorznabNewznabValueParser.ParseSize(SizePattern().Match(info).Groups[1].Value),
                IndexerId = indexer.Id,
                IndexerImplementation = Implementation,
                ResultUrl = url.AbsoluteUri,
                TorrentUrl = url.AbsoluteUri
            };
            ReadCredits(post, listing);
            results.Add(listing);
        }
        return results;
    }

    private static void ReadCredits(HtmlNode post, IndexerSearchResult result)
    {
        var content = post.Descendants("div").FirstOrDefault(n => n.HasClass("postContent"));
        if (content == null) return;

        // Only accept labeled lines in this listing. Never treat a sharer or tags as an author.
        var lines = string.Concat(content.Descendants().Select(n => n.Name is "br" or "p" ? "\n"
            : n.NodeType == HtmlNodeType.Text ? WebUtility.HtmlDecode(n.InnerText) : ""))
            .Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var credits = lines.Select(line => Byline().Match(line)).Where(m => m.Success).ToList();
        if (credits.Count == 1)
        {
            result.Artist = credits[0].Groups["name"].Value;
        }
        var readers = lines.Select(line => Reader().Match(line)).Where(m => m.Success).ToList();
        if (readers.Count == 1)
        {
            result.Narrator = readers[0].Groups["name"].Value;
        }
    }

    // A single exact title may lack a byline in the search preview. Stay inside the
    // original deadline and retain every search hit even if the optional page fails.
    private async Task TryReadCreditsAsync(List<IndexerSearchResult> results, string query, CancellationToken token)
    {
        var matches = results.Where(r => r.Title.Equals(query.Trim(), StringComparison.OrdinalIgnoreCase)).Take(2).ToList();
        if (matches.Count != 1 || !string.IsNullOrWhiteSpace(matches[0].Artist)) return;
        var result = matches[0];
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            var page = await GetPageAsync(new Uri(result.Id), budget.Token);
            var posts = page.DocumentNode.Descendants("div").Where(n => n.HasClass("post")).Take(2).ToList();
            if (posts.Count != 1) return;
            var heading = posts[0].SelectSingleNode(".//div[contains(@class,'postTitle')]//h2/a[@href]");
            if (heading != null && Text(heading).Equals(result.Title, StringComparison.OrdinalIgnoreCase)
                && Uri.TryCreate(Origin, heading.GetAttributeValue("href", ""), out var link)
                && link.AbsoluteUri == result.Id)
            {
                ReadCredits(posts[0], result);
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or InvalidDataException or RegexMatchTimeoutException)
        {
            logger.LogDebug("Listing credits unavailable ({Failure})", ex.GetType().Name);
        }
    }

    [GeneratedRegex(@"^Written by[:\s]+(?<name>[\p{L}\p{M} .'\u2019-]{2,100})$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 100)]
    private static partial Regex Byline();

    [GeneratedRegex(@"^(?:Read|Narrated) by[:\s]+(?<name>[\p{L}\p{M} .'\u2019-]{2,100})$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 100)]
    private static partial Regex Reader();

    internal async Task<string> ResolveAsync(string url, CancellationToken token)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || !IsListing(uri))
        {
            throw new InvalidDataException("Invalid AudioBook Bay listing.");
        }
        var page = await GetPageAsync(uri, token);
        var hash = page.DocumentNode.Descendants("td")
            .Where(n => Text(n).Equals("Info Hash:", StringComparison.OrdinalIgnoreCase))
            .Select(n => Text(n.SelectSingleNode("following-sibling::td[1]")))
            .FirstOrDefault(value => value.Length == 40 && value.All(Uri.IsHexDigit));
        return hash == null
            ? throw new InvalidDataException("AudioBook Bay did not supply a valid torrent identifier.")
            : "magnet:?xt=urn:btih:" + hash;
    }

    [GeneratedRegex(@"^/abss/[\w%-]+/?$", RegexOptions.CultureInvariant)]
    private static partial Regex ListingPath();

    [GeneratedRegex(@"File Size:\s*([\d.]+\s*[KMGT]i?B)", RegexOptions.IgnoreCase, 100)]
    private static partial Regex SizePattern();

    [GeneratedRegex(@"Format:\s*(MP3|M4B|M4A|FLAC|AAC|OGG|OPUS)\b", RegexOptions.IgnoreCase, 100)]
    private static partial Regex FormatPattern();
}
