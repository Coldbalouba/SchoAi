using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace SchoAI;

internal sealed class SimpleServer
{
    private HttpListener _listener = new();
    private readonly object _sync = new();
    private readonly HttpClient _httpClient = new() { BaseAddress = new Uri("http://localhost:11434/") };
    private readonly HttpClient _webClient = new();
    private readonly string _webRoot;
    private readonly ConfigStore _config;
    private readonly StatsStore _stats;
    private readonly DnsServer _dnsServer;
    private readonly Dictionary<string, List<(string role, string content)>> _conversations = new();
    private readonly JsonSerializerOptions _jsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false
    };
    private CancellationTokenSource? _cts;
    private Task? _loopTask;
    private int _port;
    private string _activeModel = string.Empty;

    internal string StudentLink { get; private set; } = string.Empty;
    internal string AdminLink { get; private set; } = string.Empty;

    internal bool IsRunning => _listener.IsListening;

    internal SimpleServer(string webRoot)
    {
        _webRoot = webRoot;
        _config = new ConfigStore(AppContext.BaseDirectory);
        _stats = new StatsStore(AppContext.BaseDirectory);
        _dnsServer = new DnsServer(_config);
        _webClient.DefaultRequestHeaders.UserAgent.ParseAdd("SchoAI/1.0");
        _webClient.DefaultRequestHeaders.Accept.ParseAdd("application/json");
    }

    internal string Start(int port)
    {
        lock (_sync)
        {
            if (IsRunning)
            {
                return AdminLink;
            }

            _port = port;
            var lanIp = GetLanIp();
            
            _listener = new HttpListener();
            
            // Try binding to all interfaces with + wildcard (matches URL ACL)
            try
            {
                _listener.Prefixes.Add($"http://+:{port}/");
                _listener.Start();
            }
            catch (Exception ex1)
            {
                // Fallback: localhost + specific LAN IP
                try { _listener.Close(); } catch { }
                _listener = new HttpListener();
                _listener.Prefixes.Add($"http://localhost:{port}/");
                if (!string.IsNullOrWhiteSpace(lanIp))
                {
                    _listener.Prefixes.Add($"http://{lanIp}:{port}/");
                }
                try
                {
                    _listener.Start();
                }
                catch (Exception ex2)
                {
                    // Last resort: just localhost
                    try { _listener.Close(); } catch { }
                    _listener = new HttpListener();
                    _listener.Prefixes.Add($"http://127.0.0.1:{port}/");
                    _listener.Start();
                }
            }

            _cts = new CancellationTokenSource();
            _loopTask = Task.Run(() => ListenLoopAsync(_cts.Token));

            var studentHost = lanIp ?? "localhost";
            StudentLink = $"http://{studentHost}:{port}/";
            AdminLink = $"http://localhost:{port}/admin.html";
            return AdminLink;
        }
    }

    internal void Reload()
    {
        lock (_sync)
        {
            if (!IsRunning)
            {
                return;
            }
            var port = _port;
            Stop();
            Start(port);
        }
    }

    internal void Stop()
    {
        lock (_sync)
        {
            if (!IsRunning)
            {
                return;
            }

            try
            {
                _cts?.Cancel();
                _listener.Stop();
            }
            catch
            {
                // ignore shutdown exceptions
            }
        }

        try
        {
            _loopTask?.Wait(500);
        }
        catch
        {
            // ignore
        }
    }

    internal bool StartDnsServer()
    {
        // Don't catch exceptions - let them propagate so MainForm can show proper error messages
        return _dnsServer.Start();
    }

    internal void StopDnsServer()
    {
        _dnsServer.Stop();
    }

    internal bool IsDnsServerRunning => _dnsServer.IsRunning;

    internal string GetDnsServerIp() => _dnsServer.GetDnsServerIp();

    private async Task ListenLoopAsync(CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested && _listener.IsListening)
            {
                var context = await _listener.GetContextAsync().ConfigureAwait(false);
                _ = Task.Run(() => HandleRequestAsync(context), token);
            }
        }
        catch (HttpListenerException)
        {
            // listener stopped
        }
        catch
        {
            // swallow
        }
    }

    private async Task HandleRequestAsync(HttpListenerContext context)
    {
        try
        {
            var pathRaw = context.Request.Url?.AbsolutePath ?? string.Empty;
            var path = pathRaw.Trim('/');
            switch (path.ToLowerInvariant())
            {
                case "":
                case "student":
                case "student.html":
                    _stats.RecordSession(GetConversationKey(context));
                    await ServeFileAsync(context, "student.html").ConfigureAwait(false);
                    break;
                case "admin":
                case "admin.html":
                    await ServeFileAsync(context, "admin.html").ConfigureAwait(false);
                    break;
                    case "api/status":
                        await WriteJsonAsync(context, BuildStatus()).ConfigureAwait(false);
                    break;
                case "api/health":
                    await HealthAsync(context).ConfigureAwait(false);
                    break;
                    case "api/models":
                    await ProxyModelsAsync(context).ConfigureAwait(false);
                    break;
                case "api/pull":
                    await PullModelAsync(context).ConfigureAwait(false);
                    break;
                case "api/set-model":
                    await SetActiveModelAsync(context).ConfigureAwait(false);
                    break;
                    case "api/ollama-config":
                        await SetOllamaConfigAsync(context).ConfigureAwait(false);
                        break;
                    case "api/max-words":
                        await SetMaxWordsAsync(context).ConfigureAwait(false);
                        break;
                case "api/chat":
                    await ChatAsync(context).ConfigureAwait(false);
                    break;
                case "api/announcements":
                    if (context.Request.HttpMethod.Equals("POST", StringComparison.OrdinalIgnoreCase))
                    {
                        await AddAnnouncementAsync(context).ConfigureAwait(false);
                    }
                    else
                    {
                        await ListAnnouncementsAsync(context).ConfigureAwait(false);
                    }
                    break;
                case "api/guidelines":
                    await SetGuidelinesAsync(context).ConfigureAwait(false);
                    break;
                case "api/websearch":
                    await WebSearchAsync(context).ConfigureAwait(false);
                    break;
                case "api/search-config":
                    await SetSearchConfigAsync(context).ConfigureAwait(false);
                    break;
                case "api/config/export":
                    await ExportConfigAsync(context).ConfigureAwait(false);
                    break;
                case "api/config/import":
                    await ImportConfigAsync(context).ConfigureAwait(false);
                    break;
                case "api/stats":
                    await GetStatsAsync(context).ConfigureAwait(false);
                    break;
                case "api/app-config":
                    if (context.Request.HttpMethod.Equals("POST", StringComparison.OrdinalIgnoreCase))
                    {
                        await SetAppConfigAsync(context).ConfigureAwait(false);
                    }
                    else
                    {
                        await GetAppConfigAsync(context).ConfigureAwait(false);
                    }
                    break;
                case "api/icon":
                    await ServeIconAsync(context).ConfigureAwait(false);
                    break;
                case "api/search-websites":
                    await SearchWebsitesAsync(context).ConfigureAwait(false);
                    break;
                case "api/blocked-sites":
                    if (context.Request.HttpMethod.Equals("POST", StringComparison.OrdinalIgnoreCase))
                    {
                        await AddBlockedSitesAsync(context).ConfigureAwait(false);
                    }
                    else
                    {
                        await GetBlockedSitesAsync(context).ConfigureAwait(false);
                    }
                    break;
                case "api/unblock-site":
                    await UnblockSiteAsync(context).ConfigureAwait(false);
                    break;
                case "proxy":
                    await ProxyRequestAsync(context).ConfigureAwait(false);
                    break;
                case "favicon.ico":
                    WriteEmptyIcon(context);
                    break;
                default:
                    await TryServeStaticAsync(context, pathRaw).ConfigureAwait(false);
                    break;
            }
        }
        catch (Exception ex)
        {
            context.Response.StatusCode = 500;
            WriteText(context, $"Error: {ex.Message}");
        }
        finally
        {
            try { context.Response.Close(); } catch { /* ignore */ }
        }
    }

    private object BuildStatus()
    {
        lock (_sync)
        {
            return new
            {
                status = "ok",
                studentLink = StudentLink,
                activeModel = _activeModel,
                searchBaseUrl = _config.State.SearchBaseUrl,
                ollamaBaseUrl = _config.State.OllamaBaseUrl,
                maxWords = _config.State.MaxWords,
                guidelines = _config.State.Guidelines,
                appName = _config.State.AppName ?? "SchoAI"
            };
        }
    }

    private async Task HealthAsync(HttpListenerContext ctx)
    {
        var ollama = await CheckOllamaAsync().ConfigureAwait(false);
        var search = await CheckSearchAsync().ConfigureAwait(false);

        var json = new
        {
            server = "ok",
            ollama = new { ok = ollama.ok, message = ollama.message },
            search = new { ok = search.ok, message = search.message }
        };
        WriteJson(ctx, json);
    }

        private async Task ProxyModelsAsync(HttpListenerContext ctx)
    {
        var response = await _httpClient.GetAsync("api/tags").ConfigureAwait(false);
        var content = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        ctx.Response.StatusCode = (int)response.StatusCode;
            WriteRawJson(ctx, content);
    }

        private async Task PullModelAsync(HttpListenerContext ctx)
    {
        var body = await ReadBodyAsync(ctx).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(body))
        {
            ctx.Response.StatusCode = 400;
            WriteText(ctx, "Missing body");
            return;
        }

        var response = await _httpClient.PostAsync("api/pull", new StringContent(body, Encoding.UTF8, "application/json")).ConfigureAwait(false);
        var content = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        ctx.Response.StatusCode = (int)response.StatusCode;
            WriteRawJson(ctx, content);
    }

    private async Task SetActiveModelAsync(HttpListenerContext ctx)
    {
        var body = await ReadBodyAsync(ctx).ConfigureAwait(false);
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("model", out var modelProp))
            {
                lock (_sync)
                {
                    _activeModel = modelProp.GetString() ?? string.Empty;
                }
                WriteRawJson(ctx, "{\"ok\":true}");
                return;
            }
        }
        catch
        {
            // fall through
        }

        ctx.Response.StatusCode = 400;
        WriteText(ctx, "Missing model");
    }

    private async Task SetSearchConfigAsync(HttpListenerContext ctx)
    {
        var body = await ReadBodyAsync(ctx).ConfigureAwait(false);
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("baseUrl", out var urlProp))
            {
                var val = (urlProp.GetString() ?? string.Empty).Trim();
                if (!string.IsNullOrWhiteSpace(val) &&
                    Uri.TryCreate(val, UriKind.Absolute, out var uri) &&
                    (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
                {
                    var trimmed = uri.ToString().TrimEnd('/');
                    _config.Update(s => s.SearchBaseUrl = trimmed, $"search_base_url set to {trimmed}");
                    WriteRawJson(ctx, "{\"ok\":true}");
                    return;
                }
            }
        }
        catch
        {
            // ignore parse errors
        }

        ctx.Response.StatusCode = 400;
        WriteText(ctx, "Missing baseUrl");
    }

    private async Task WebSearchAsync(HttpListenerContext ctx)
    {
        var q = ctx.Request.QueryString["q"];
        if (string.IsNullOrWhiteSpace(q))
        {
            ctx.Response.StatusCode = 400;
            WriteText(ctx, "Missing q");
            return;
        }

        var baseUrl = _config.State.SearchBaseUrl;

        try
        {
            var url = $"{baseUrl}/search?q={Uri.EscapeDataString(q)}&format=json";
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Accept.ParseAdd("application/json");
            req.Headers.UserAgent.ParseAdd("SchoAI/1.0");
            var res = await _webClient.SendAsync(req).ConfigureAwait(false);
            var txt = await res.Content.ReadAsStringAsync().ConfigureAwait(false);
            ctx.Response.StatusCode = (int)res.StatusCode;
            WriteRawJson(ctx, txt);
        }
        catch (Exception ex)
        {
            ctx.Response.StatusCode = 500;
            WriteText(ctx, $"search failed: {ex.Message}");
        }
    }

    private async Task<(bool ok, string message)> CheckOllamaAsync()
    {
        try
        {
            var baseUrl = _config.State.OllamaBaseUrl.TrimEnd('/');
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
            var res = await client.GetAsync($"{baseUrl}/api/tags").ConfigureAwait(false);
            return res.IsSuccessStatusCode
                ? (true, "ok")
                : (false, $"status {(int)res.StatusCode}");
        }
        catch (TaskCanceledException)
        {
            return (false, "timeout");
        }
        catch (Exception ex)
        {
            return (false, ex.Message.Length > 30 ? ex.Message.Substring(0, 30) + "..." : ex.Message);
        }
    }

    private async Task<(bool ok, string message)> CheckSearchAsync()
    {
        var baseUrl = _config.State.SearchBaseUrl?.TrimEnd('/') ?? "http://localhost:8080";
        try
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36");
            client.DefaultRequestHeaders.Add("Accept-Language", "en-US,en;q=0.9");
            client.DefaultRequestHeaders.Referrer = new Uri(baseUrl);
            
            // Try HTML search (works on all SearxNG instances)
            var searchUrl = $"{baseUrl}/search?q=test&categories=general";
            var res = await client.GetAsync(searchUrl).ConfigureAwait(false);
            
            if (res.IsSuccessStatusCode)
            {
                var html = await res.Content.ReadAsStringAsync().ConfigureAwait(false);
                // Check if we got actual search results
                if (html.Contains("result") || html.Contains("article"))
                {
                    return (true, "ok");
                }
                return (true, "reachable");
            }
            
            // Fallback to root check
            res = await client.GetAsync($"{baseUrl}/").ConfigureAwait(false);
            return res.IsSuccessStatusCode
                ? (true, "reachable")
                : (false, $"status {(int)res.StatusCode}");
        }
        catch (TaskCanceledException)
        {
            return (false, "timeout");
        }
        catch (Exception ex)
        {
            return (false, ex.Message.Length > 30 ? ex.Message.Substring(0, 30) + "..." : ex.Message);
        }
    }

    private async Task<(string snippet, int count, string error)> TrySearchSnippet(string query)
    {
        var baseUrl = _config.State.SearchBaseUrl?.TrimEnd('/');
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            return (string.Empty, 0, "no search URL configured");
        }

        try
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36");
            client.DefaultRequestHeaders.Add("Accept-Language", "en-US,en;q=0.9");
            client.DefaultRequestHeaders.Referrer = new Uri(baseUrl);
            
            // First try JSON format
            var jsonUrl = $"{baseUrl}/search?q={Uri.EscapeDataString(query)}&format=json&categories=general";
            var res = await client.GetAsync(jsonUrl).ConfigureAwait(false);
            
            if (res.IsSuccessStatusCode)
            {
                var jsonResult = await TryParseJsonResults(res).ConfigureAwait(false);
                if (jsonResult.count > 0) return jsonResult;
            }
            
            // Fallback to HTML parsing (works with any SearxNG instance)
            var htmlUrl = $"{baseUrl}/search?q={Uri.EscapeDataString(query)}&categories=general";
            res = await client.GetAsync(htmlUrl).ConfigureAwait(false);
            
            if (!res.IsSuccessStatusCode)
            {
                return (string.Empty, 0, $"search returned {(int)res.StatusCode}");
            }

            var html = await res.Content.ReadAsStringAsync().ConfigureAwait(false);
            return ParseHtmlResults(html);
        }
        catch (TaskCanceledException)
        {
            return (string.Empty, 0, "search timeout");
        }
        catch (Exception ex)
        {
            return (string.Empty, 0, ex.Message.Length > 50 ? ex.Message.Substring(0, 50) : ex.Message);
        }
    }

    private async Task<(string snippet, int count, string error)> TryParseJsonResults(HttpResponseMessage res)
    {
        try
        {
            var txt = await res.Content.ReadAsStringAsync().ConfigureAwait(false);
            using var doc = JsonDocument.Parse(txt);
            if (!doc.RootElement.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array)
            {
                return (string.Empty, 0, "no results in JSON");
            }

            var builder = new StringBuilder();
            int count = 0;
            foreach (var item in results.EnumerateArray())
            {
                if (count >= 5) break;
                var title = item.TryGetProperty("title", out var t) ? t.GetString() : null;
                var urlItem = item.TryGetProperty("url", out var u) ? u.GetString() : null;
                var snippet = item.TryGetProperty("content", out var c) ? c.GetString() : null;
                if (!string.IsNullOrWhiteSpace(title))
                {
                    builder.AppendLine($"Source {count + 1}: {title}");
                    builder.AppendLine($"URL: {urlItem}");
                    if (!string.IsNullOrWhiteSpace(snippet)) builder.AppendLine($"Content: {snippet}");
                    builder.AppendLine();
                    count++;
                }
            }
            return (builder.ToString().Trim(), count, string.Empty);
        }
        catch
        {
            return (string.Empty, 0, "JSON parse error");
        }
    }

    private (string snippet, int count, string error) ParseHtmlResults(string html)
    {
        var builder = new StringBuilder();
        int count = 0;

        // Parse SearxNG HTML results - look for article elements with result class
        var resultPattern = new System.Text.RegularExpressions.Regex(
            @"<article[^>]*class=""[^""]*result[^""]*""[^>]*>.*?</article>",
            System.Text.RegularExpressions.RegexOptions.Singleline | System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        
        var titlePattern = new System.Text.RegularExpressions.Regex(
            @"<h3[^>]*>.*?<a[^>]*href=""([^""]+)""[^>]*>([^<]+)</a>",
            System.Text.RegularExpressions.RegexOptions.Singleline | System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        
        var contentPattern = new System.Text.RegularExpressions.Regex(
            @"<p[^>]*class=""[^""]*content[^""]*""[^>]*>([^<]+)</p>",
            System.Text.RegularExpressions.RegexOptions.Singleline | System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        var resultMatches = resultPattern.Matches(html);
        foreach (System.Text.RegularExpressions.Match resultMatch in resultMatches)
        {
            if (count >= 5) break;
            
            var articleHtml = resultMatch.Value;
            var titleMatch = titlePattern.Match(articleHtml);
            var contentMatch = contentPattern.Match(articleHtml);
            
            if (titleMatch.Success)
            {
                var url = System.Net.WebUtility.HtmlDecode(titleMatch.Groups[1].Value);
                var title = System.Net.WebUtility.HtmlDecode(titleMatch.Groups[2].Value).Trim();
                var content = contentMatch.Success ? System.Net.WebUtility.HtmlDecode(contentMatch.Groups[1].Value).Trim() : "";
                
                builder.AppendLine($"Source {count + 1}: {title}");
                builder.AppendLine($"URL: {url}");
                if (!string.IsNullOrWhiteSpace(content)) builder.AppendLine($"Content: {content}");
                builder.AppendLine();
                count++;
            }
        }

        // If regex didn't work, try simpler pattern for older SearxNG versions
        if (count == 0)
        {
            var simplePattern = new System.Text.RegularExpressions.Regex(
                @"<a[^>]*class=""[^""]*result[_-]?(?:link|url|title)[^""]*""[^>]*href=""([^""]+)""[^>]*>([^<]+)</a>",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            
            var simpleMatches = simplePattern.Matches(html);
            foreach (System.Text.RegularExpressions.Match m in simpleMatches)
            {
                if (count >= 5) break;
                var url = System.Net.WebUtility.HtmlDecode(m.Groups[1].Value);
                var title = System.Net.WebUtility.HtmlDecode(m.Groups[2].Value).Trim();
                
                if (!string.IsNullOrWhiteSpace(title) && !url.StartsWith("#"))
                {
                    builder.AppendLine($"Source {count + 1}: {title}");
                    builder.AppendLine($"URL: {url}");
                    builder.AppendLine();
                    count++;
                }
            }
        }

        if (count == 0)
        {
            return (string.Empty, 0, "no results found in HTML");
        }

        return (builder.ToString().Trim(), count, string.Empty);
    }

    private string GetConversationKey(HttpListenerContext ctx)
    {
        try
        {
            return ctx.Request.RemoteEndPoint?.Address.ToString() ?? "default";
        }
        catch
        {
            return "default";
        }
    }

    private void AppendToHistory(string key, params (string role, string content)[] entries)
    {
        lock (_sync)
        {
            if (!_conversations.TryGetValue(key, out var list))
            {
                list = new List<(string role, string content)>();
                _conversations[key] = list;
            }

            list.AddRange(entries);
            const int maxEntries = 10;
            if (list.Count > maxEntries)
            {
                list.RemoveRange(0, list.Count - maxEntries);
            }
        }
    }

    private static string ExtractMessage(string raw)
    {
        try
        {
            using var doc = JsonDocument.Parse(raw);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                if (doc.RootElement.TryGetProperty("response", out var resp) && resp.ValueKind == JsonValueKind.String)
                    return resp.GetString() ?? raw;
                if (doc.RootElement.TryGetProperty("message", out var msg) && msg.ValueKind == JsonValueKind.String)
                    return msg.GetString() ?? raw;
                if (doc.RootElement.TryGetProperty("output", out var outp) && outp.ValueKind == JsonValueKind.String)
                    return outp.GetString() ?? raw;
            }
        }
        catch
        {
            // ignore
        }
        return raw;
    }

    private static string TrimToWords(string text, int maxWords)
    {
        if (maxWords <= 0) return text;
        var parts = text.Split(new[] { ' ', '\n', '\r', '\t' }, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length <= maxWords) return text;
        return string.Join(" ", parts, 0, maxWords) + "...";
    }

    private async Task ChatAsync(HttpListenerContext ctx)
    {
        string model;
        lock (_sync)
        {
            model = _activeModel;
        }

        if (string.IsNullOrWhiteSpace(model))
        {
            ctx.Response.StatusCode = 400;
            WriteText(ctx, "No active model set");
            return;
        }

        var body = await ReadBodyAsync(ctx).ConfigureAwait(false);
        string message = string.Empty;
        try
        {
            using var doc = JsonDocument.Parse(body);
            message = doc.RootElement.GetProperty("message").GetString() ?? string.Empty;
        }
        catch
        {
            ctx.Response.StatusCode = 400;
            WriteText(ctx, "Invalid body");
            return;
        }

        if (string.IsNullOrWhiteSpace(message))
        {
            ctx.Response.StatusCode = 400;
            WriteText(ctx, "Empty message");
            return;
        }

        string[] guidelines;
        lock (_sync)
        {
            guidelines = _config.State.Guidelines.ToArray();
        }

        int maxWords;
        lock (_sync)
        {
            maxWords = _config.State.MaxWords;
        }

        var historyKey = GetConversationKey(ctx);
        List<(string role, string content)> history = new();
        lock (_sync)
        {
            if (!_conversations.TryGetValue(historyKey, out var existingHistory))
            {
                _conversations[historyKey] = history;
            }
            else
            {
                history = existingHistory;
            }
        }

        var searchResult = await TrySearchSnippet(message).ConfigureAwait(false);
        var searchSnippet = searchResult.snippet;
        var sourcesChecked = searchResult.count;
        var searchError = searchResult.error;

        var promptBuilder = new StringBuilder();
        
        // System instruction
        promptBuilder.AppendLine("You are SchoAI, a helpful school AI assistant. You have access to real-time web search results.");
        promptBuilder.AppendLine();
        
        if (guidelines.Length > 0)
        {
            promptBuilder.AppendLine("GUIDELINES - Follow these exactly:");
            foreach (var g in guidelines)
            {
                promptBuilder.AppendLine($"- {g}");
            }
            promptBuilder.AppendLine();
        }

        if (!string.IsNullOrWhiteSpace(searchSnippet))
        {
            promptBuilder.AppendLine("=== WEB SEARCH RESULTS (USE THIS INFORMATION) ===");
            promptBuilder.AppendLine("The following are real-time search results. USE this information to answer the user's question.");
            promptBuilder.AppendLine("Base your answer on these sources and cite them when relevant:");
            promptBuilder.AppendLine();
            promptBuilder.AppendLine(searchSnippet);
            promptBuilder.AppendLine("=== END OF SEARCH RESULTS ===");
            promptBuilder.AppendLine();
            promptBuilder.AppendLine("IMPORTANT: Use the search results above to provide an accurate, up-to-date answer.");
            promptBuilder.AppendLine();
        }

        if (history.Count > 0)
        {
            promptBuilder.AppendLine("Previous conversation:");
            foreach (var (role, histContent) in history)
            {
                promptBuilder.AppendLine($"{role}: {histContent}");
            }
            promptBuilder.AppendLine();
        }

        promptBuilder.AppendLine($"User question: {message}");
        promptBuilder.AppendLine();
        if (sourcesChecked > 0)
        {
            promptBuilder.AppendLine($"Answer based on the {sourcesChecked} web sources provided above. Be specific and cite information from the sources.");
        }
        else
        {
            promptBuilder.AppendLine("Answer concisely and clearly. Note if you cannot provide current information.");
        }

        var ollamaBase = _config.State.OllamaBaseUrl?.TrimEnd('/') ?? "http://localhost:11434";

        var payload = JsonSerializer.Serialize(new
        {
            model,
            prompt = promptBuilder.ToString(),
            stream = false
        });

        using var ollamaClient = new HttpClient { Timeout = TimeSpan.FromSeconds(120) };
        var response = await ollamaClient.PostAsync($"{ollamaBase}/api/generate", new StringContent(payload, Encoding.UTF8, "application/json")).ConfigureAwait(false);
        var raw = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        ctx.Response.StatusCode = (int)response.StatusCode;

        var answer = ExtractMessage(raw);
        if (maxWords > 0)
        {
            answer = TrimToWords(answer, maxWords);
        }

        // Record stats (before returning)
        var clientIp = GetConversationKey(ctx);
        
        try
        {
            using var doc = JsonDocument.Parse(raw);
            if (doc.RootElement.TryGetProperty("response", out var respProp))
            {
                var txt = respProp.GetString() ?? string.Empty;
                if (maxWords > 0) txt = TrimToWords(txt, maxWords);
                AppendToHistory(historyKey, ("user", message), ("assistant", txt));
                
                // Record stats
                _stats.RecordChat(clientIp);
                
                WriteJson(ctx, new { 
                    message = txt, 
                    sourcesChecked,
                    searchError = string.IsNullOrEmpty(searchError) ? null : searchError
                });
                return;
            }
        }
        catch
        {
            // fall through to raw
        }

        AppendToHistory(historyKey, ("user", message), ("assistant", answer));
        
        // Record stats
        _stats.RecordChat(clientIp);
        
        WriteJson(ctx, new { 
            message = answer, 
            sourcesChecked,
            searchError = string.IsNullOrEmpty(searchError) ? null : searchError
        });
    }

    private async Task AddAnnouncementAsync(HttpListenerContext ctx)
    {
        var body = await ReadBodyAsync(ctx).ConfigureAwait(false);
        string text = string.Empty;
        try
        {
            using var doc = JsonDocument.Parse(body);
            text = doc.RootElement.GetProperty("text").GetString() ?? string.Empty;
        }
        catch
        {
            ctx.Response.StatusCode = 400;
            WriteText(ctx, "Invalid body");
            return;
        }

        if (string.IsNullOrWhiteSpace(text))
        {
            ctx.Response.StatusCode = 400;
            WriteText(ctx, "Empty announcement");
            return;
        }

            var entry = new AnnouncementEntry { Text = text.Trim(), CreatedUtc = DateTime.UtcNow };
            _config.Update(s =>
            {
                s.Announcements.Insert(0, entry);
                if (s.Announcements.Count > 200)
                {
                    s.Announcements.RemoveAt(s.Announcements.Count - 1);
                }
            }, $"announcement added: {entry.Text}");

            WriteRawJson(ctx, "{\"ok\":true}");
    }

    private Task ListAnnouncementsAsync(HttpListenerContext ctx)
    {
            List<AnnouncementEntry> items;
            lock (_sync)
            {
                items = new List<AnnouncementEntry>(_config.State.Announcements);
            }

        WriteJson(ctx, items);
        return Task.CompletedTask;
    }

    private async Task SetGuidelinesAsync(HttpListenerContext ctx)
    {
        var body = await ReadBodyAsync(ctx).ConfigureAwait(false);
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("guidelines", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                var list = new List<string>();
                foreach (var el in arr.EnumerateArray())
                {
                    if (el.ValueKind == JsonValueKind.String)
                    {
                        var val = el.GetString();
                        if (!string.IsNullOrWhiteSpace(val))
                        {
                            list.Add(val.Trim());
                        }
                    }
                }

                _config.Update(s => s.Guidelines = list, $"guidelines set ({list.Count})");
                WriteRawJson(ctx, "{\"ok\":true}");
                return;
            }
        }
        catch
        {
            // ignore
        }

        ctx.Response.StatusCode = 400;
        WriteText(ctx, "Invalid guidelines");
    }

    private async Task SetOllamaConfigAsync(HttpListenerContext ctx)
    {
        var body = await ReadBodyAsync(ctx).ConfigureAwait(false);
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("baseUrl", out var urlProp))
            {
                var val = (urlProp.GetString() ?? string.Empty).Trim();
                if (!string.IsNullOrWhiteSpace(val) &&
                    Uri.TryCreate(val, UriKind.Absolute, out var uri) &&
                    (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
                {
                    var trimmed = uri.ToString().TrimEnd('/');
                    _config.Update(s => s.OllamaBaseUrl = trimmed, $"ollama_base set to {trimmed}");
                    WriteRawJson(ctx, "{\"ok\":true}");
                    return;
                }
            }
        }
        catch
        {
            // ignore
        }

        ctx.Response.StatusCode = 400;
        WriteText(ctx, "Missing baseUrl");
    }

    private async Task SetMaxWordsAsync(HttpListenerContext ctx)
    {
        var body = await ReadBodyAsync(ctx).ConfigureAwait(false);
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("maxWords", out var mwProp))
            {
                if (mwProp.ValueKind == JsonValueKind.Number && mwProp.TryGetInt32(out var val) && val > 0)
                {
                    _config.Update(s => s.MaxWords = val, $"max_words set to {val}");
                    WriteRawJson(ctx, "{\"ok\":true}");
                    return;
                }
            }
        }
        catch
        {
            // ignore
        }

        ctx.Response.StatusCode = 400;
        WriteText(ctx, "Invalid maxWords");
    }

    private Task ExportConfigAsync(HttpListenerContext ctx)
    {
        lock (_sync)
        {
            var exportData = new
            {
                searchBaseUrl = _config.State.SearchBaseUrl,
                ollamaBaseUrl = _config.State.OllamaBaseUrl,
                maxWords = _config.State.MaxWords,
                guidelines = _config.State.Guidelines.ToList(),
                announcements = _config.State.Announcements.Select(a => new
                {
                    text = a.Text,
                    createdUtc = a.CreatedUtc.ToString("O")
                }).ToList(),
                blockedSites = _config.State.BlockedSites.ToList(),
                activeModel = _activeModel
            };
            WriteJson(ctx, exportData);
        }
        return Task.CompletedTask;
    }

    private async Task ImportConfigAsync(HttpListenerContext ctx)
    {
        if (!ctx.Request.HttpMethod.Equals("POST", StringComparison.OrdinalIgnoreCase))
        {
            ctx.Response.StatusCode = 405;
            WriteText(ctx, "Method not allowed");
            return;
        }

        var body = await ReadBodyAsync(ctx).ConfigureAwait(false);
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;

            // Use Update method to persist changes
            _config.Update(state =>
            {
                // Import server URLs
                if (root.TryGetProperty("searchBaseUrl", out var searchUrl) && searchUrl.ValueKind == JsonValueKind.String)
                {
                    state.SearchBaseUrl = searchUrl.GetString() ?? "http://localhost:8080";
                }
                if (root.TryGetProperty("ollamaBaseUrl", out var ollamaUrl) && ollamaUrl.ValueKind == JsonValueKind.String)
                {
                    state.OllamaBaseUrl = ollamaUrl.GetString() ?? "http://localhost:11434";
                }
                
                // Import max words
                if (root.TryGetProperty("maxWords", out var maxWords) && maxWords.ValueKind == JsonValueKind.Number)
                {
                    state.MaxWords = maxWords.GetInt32();
                }
                
                // Import guidelines
                if (root.TryGetProperty("guidelines", out var guidelines) && guidelines.ValueKind == JsonValueKind.Array)
                {
                    state.Guidelines.Clear();
                    foreach (var g in guidelines.EnumerateArray())
                    {
                        if (g.ValueKind == JsonValueKind.String)
                        {
                            var text = g.GetString();
                            if (!string.IsNullOrWhiteSpace(text))
                            {
                                state.Guidelines.Add(text);
                            }
                        }
                    }
                }
                
                // Import announcements
                if (root.TryGetProperty("announcements", out var announcements) && announcements.ValueKind == JsonValueKind.Array)
                {
                    state.Announcements.Clear();
                    foreach (var a in announcements.EnumerateArray())
                    {
                        var text = a.TryGetProperty("text", out var t) ? t.GetString() : null;
                        DateTime createdUtc = DateTime.UtcNow;
                        if (a.TryGetProperty("createdUtc", out var ts) && ts.ValueKind == JsonValueKind.String)
                        {
                            DateTime.TryParse(ts.GetString(), out createdUtc);
                        }
                        if (!string.IsNullOrWhiteSpace(text))
                        {
                            state.Announcements.Add(new AnnouncementEntry
                            {
                                Text = text,
                                CreatedUtc = createdUtc
                            });
                        }
                    }
                }
                
                // Import blocked sites
                if (root.TryGetProperty("blockedSites", out var blockedSites) && blockedSites.ValueKind == JsonValueKind.Array)
                {
                    state.BlockedSites.Clear();
                    foreach (var site in blockedSites.EnumerateArray())
                    {
                        if (site.ValueKind == JsonValueKind.String)
                        {
                            var domain = site.GetString();
                            if (!string.IsNullOrWhiteSpace(domain))
                            {
                                state.BlockedSites.Add(domain);
                            }
                        }
                    }
                }
            }, "Settings imported from file");
            
            // Import active model (outside of config state)
            if (root.TryGetProperty("activeModel", out var activeModel) && activeModel.ValueKind == JsonValueKind.String)
            {
                var modelName = activeModel.GetString();
                if (!string.IsNullOrWhiteSpace(modelName))
                {
                    lock (_sync)
                    {
                        _activeModel = modelName;
                    }
                }
            }

            WriteJson(ctx, new { success = true, message = "Settings imported successfully" });
        }
        catch (JsonException ex)
        {
            ctx.Response.StatusCode = 400;
            WriteText(ctx, $"Invalid JSON: {ex.Message}");
        }
        catch (Exception ex)
        {
            ctx.Response.StatusCode = 500;
            WriteText(ctx, $"Import error: {ex.Message}");
        }
    }

    private async Task ServeFileAsync(HttpListenerContext ctx, string relativePath)
    {
        var fullPath = SafeJoin(relativePath);
        if (fullPath is null || !File.Exists(fullPath))
        {
            ctx.Response.StatusCode = 404;
            WriteText(ctx, "Not Found");
            return;
        }

        var bytes = await File.ReadAllBytesAsync(fullPath).ConfigureAwait(false);
        ctx.Response.ContentType = GetContentType(fullPath);
        ctx.Response.OutputStream.Write(bytes, 0, bytes.Length);
    }

    private async Task TryServeStaticAsync(HttpListenerContext ctx, string rawPath)
    {
        var trimmed = rawPath.TrimStart('/');
        var fullPath = SafeJoin(trimmed);
        if (fullPath is not null && File.Exists(fullPath))
        {
            await ServeFileAsync(ctx, trimmed).ConfigureAwait(false);
            return;
        }

        ctx.Response.StatusCode = 404;
        WriteText(ctx, "Not Found");
    }

    private string? SafeJoin(string relative)
    {
        var combined = Path.GetFullPath(Path.Combine(_webRoot, relative));
        var rootFull = Path.GetFullPath(_webRoot);
        if (!combined.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        return combined;
    }

    private static async Task<string> ReadBodyAsync(HttpListenerContext ctx)
    {
        using var reader = new StreamReader(ctx.Request.InputStream, ctx.Request.ContentEncoding);
        return await reader.ReadToEndAsync().ConfigureAwait(false);
    }

    private static void WriteHtml(HttpListenerContext ctx, string html)
    {
        var bytes = Encoding.UTF8.GetBytes(html);
        ctx.Response.ContentType = "text/html; charset=utf-8";
        ctx.Response.OutputStream.Write(bytes, 0, bytes.Length);
    }

    private void WriteJson(HttpListenerContext ctx, object obj)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(obj, _jsonOptions);
        ctx.Response.ContentType = "application/json; charset=utf-8";
        ctx.Response.OutputStream.Write(bytes, 0, bytes.Length);
    }

    private void WriteRawJson(HttpListenerContext ctx, string json)
    {
        var bytes = Encoding.UTF8.GetBytes(json);
        ctx.Response.ContentType = "application/json; charset=utf-8";
        ctx.Response.OutputStream.Write(bytes, 0, bytes.Length);
    }

    private async Task WriteJsonAsync(HttpListenerContext ctx, object obj)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(obj, _jsonOptions);
        ctx.Response.ContentType = "application/json; charset=utf-8";
        await ctx.Response.OutputStream.WriteAsync(bytes, 0, bytes.Length).ConfigureAwait(false);
    }

    private static void WriteText(HttpListenerContext ctx, string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        ctx.Response.ContentType = "text/plain; charset=utf-8";
        ctx.Response.OutputStream.Write(bytes, 0, bytes.Length);
    }

    private static void WriteEmptyIcon(HttpListenerContext ctx)
    {
        var icoBytes = Convert.FromBase64String(
            "AAABAAEAEBAAAAAAIABoBAAAFgAAACgAAAAQAAAAIAAAAAEAGAAAAAAAAAMAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAD///wAAAAAA");
        ctx.Response.ContentType = "image/x-icon";
        ctx.Response.OutputStream.Write(icoBytes, 0, icoBytes.Length);
    }

    private static string GetContentType(string path)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        return ext switch
        {
            ".html" => "text/html; charset=utf-8",
            ".js" => "application/javascript; charset=utf-8",
            ".css" => "text/css; charset=utf-8",
            ".ico" => "image/x-icon",
            ".png" => "image/png",
            ".jpg" => "image/jpeg",
            ".jpeg" => "image/jpeg",
            ".gif" => "image/gif",
            ".json" => "application/json; charset=utf-8",
            _ => "application/octet-stream"
        };
    }

    private static string? GetLanIp()
    {
        try
        {
            var host = Dns.GetHostEntry(Dns.GetHostName());
            foreach (var ip in host.AddressList)
            {
                if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && !IPAddress.IsLoopback(ip))
                {
                    return ip.ToString();
                }
            }
        }
        catch
        {
            // ignore
        }
        return null;
    }

    private Task GetStatsAsync(HttpListenerContext ctx)
    {
        var stats = _stats.GetStats();
        var uptime = DateTime.UtcNow - stats.FirstActivityUtc;
        
        WriteJson(ctx, new
        {
            totalMessages = stats.TotalMessages,
            totalSessions = stats.TotalSessions,
            uniqueStudents = stats.UniqueClients.Count,
            firstActivity = stats.FirstActivityUtc.ToString("O"),
            lastActivity = stats.LastActivityUtc.ToString("O"),
            uptimeDays = uptime.TotalDays,
            uptimeHours = uptime.TotalHours
        });
        return Task.CompletedTask;
    }

    private Task GetAppConfigAsync(HttpListenerContext ctx)
    {
        lock (_sync)
        {
            WriteJson(ctx, new
            {
                appName = _config.State.AppName ?? "SchoAI",
                iconPath = _config.State.IconPath ?? string.Empty
            });
        }
        return Task.CompletedTask;
    }

    private async Task SetAppConfigAsync(HttpListenerContext ctx)
    {
        var body = await ReadBodyAsync(ctx).ConfigureAwait(false);
        try
        {
            using var doc = JsonDocument.Parse(body);
            var appName = doc.RootElement.TryGetProperty("appName", out var nameProp) 
                ? nameProp.GetString()?.Trim() ?? "SchoAI" 
                : "SchoAI";
            
            // Handle icon upload
            string? iconPath = null;
            if (doc.RootElement.TryGetProperty("iconData", out var iconProp) && iconProp.ValueKind == JsonValueKind.String)
            {
                var iconData = iconProp.GetString();
                if (!string.IsNullOrWhiteSpace(iconData))
                {
                    // Decode base64 image
                    try
                    {
                        var base64Data = iconData;
                        if (base64Data.Contains(","))
                        {
                            base64Data = base64Data.Split(',')[1];
                        }
                        
                        var imageBytes = Convert.FromBase64String(base64Data);
                        
                        // Validate it's an image
                        using var ms = new MemoryStream(imageBytes);
                        using var img = System.Drawing.Image.FromStream(ms);
                        
                        // Save to program root folder
                        var baseDir = AppContext.BaseDirectory;
                        var iconFileName = $"school_icon_{DateTime.UtcNow:yyyyMMddHHmmss}.png";
                        var iconFullPath = Path.Combine(baseDir, iconFileName);
                        
                        // Ensure directory exists
                        Directory.CreateDirectory(baseDir);
                        
                        // Save image
                        img.Save(iconFullPath, System.Drawing.Imaging.ImageFormat.Png);
                        iconPath = iconFileName;
                        
                        // Delete old icon if exists
                        lock (_sync)
                        {
                            var oldIconPath = _config.State.IconPath;
                            if (!string.IsNullOrWhiteSpace(oldIconPath))
                            {
                                var oldIconFullPath = Path.Combine(baseDir, oldIconPath);
                                try
                                {
                                    if (File.Exists(oldIconFullPath) && Path.GetFileName(oldIconFullPath) != iconFileName)
                                    {
                                        File.Delete(oldIconFullPath);
                                    }
                                }
                                catch
                                {
                                    // ignore deletion errors
                                }
                            }
                        }
                    }
                    catch
                    {
                        ctx.Response.StatusCode = 400;
                        WriteText(ctx, "Invalid image data");
                        return;
                    }
                }
            }
            
            var removeIcon = doc.RootElement.TryGetProperty("removeIcon", out var removeProp) && removeProp.GetBoolean();
            
            _config.Update(s =>
            {
                s.AppName = appName;
                if (removeIcon)
                {
                    // Delete old icon
                    var oldIconPath = s.IconPath;
                    if (!string.IsNullOrWhiteSpace(oldIconPath))
                    {
                        var oldIconFullPath = Path.Combine(AppContext.BaseDirectory, oldIconPath);
                        try
                        {
                            if (File.Exists(oldIconFullPath))
                            {
                                File.Delete(oldIconFullPath);
                            }
                        }
                        catch
                        {
                            // ignore deletion errors
                        }
                    }
                    s.IconPath = string.Empty;
                }
                else if (iconPath != null)
                {
                    s.IconPath = iconPath;
                }
            }, $"app config updated: name={appName}");
            
            WriteRawJson(ctx, "{\"ok\":true}");
        }
        catch
        {
            ctx.Response.StatusCode = 400;
            WriteText(ctx, "Invalid config");
        }
    }

    private async Task ServeIconAsync(HttpListenerContext ctx)
    {
        string iconPath;
        lock (_sync)
        {
            iconPath = _config.State.IconPath ?? string.Empty;
        }
        
        if (string.IsNullOrWhiteSpace(iconPath))
        {
            WriteEmptyIcon(ctx);
            return;
        }
        
        var baseDir = AppContext.BaseDirectory;
        var iconFullPath = Path.Combine(baseDir, iconPath);
        
        if (!File.Exists(iconFullPath))
        {
            WriteEmptyIcon(ctx);
            return;
        }
        
        try
        {
            var bytes = await File.ReadAllBytesAsync(iconFullPath).ConfigureAwait(false);
            ctx.Response.ContentType = GetContentType(iconFullPath);
            ctx.Response.OutputStream.Write(bytes, 0, bytes.Length);
        }
        catch
        {
            WriteEmptyIcon(ctx);
        }
    }

    private async Task SearchWebsitesAsync(HttpListenerContext ctx)
    {
        var keyword = ctx.Request.QueryString["keyword"];
        var page = int.TryParse(ctx.Request.QueryString["page"], out var p) ? p : 1;
        var pageSize = 10;
        
        if (string.IsNullOrWhiteSpace(keyword))
        {
            ctx.Response.StatusCode = 400;
            WriteText(ctx, "Missing keyword");
            return;
        }

        var baseUrl = _config.State.SearchBaseUrl?.TrimEnd('/') ?? "http://localhost:8080";
        
        try
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36");
            client.DefaultRequestHeaders.Add("Accept-Language", "en-US,en;q=0.9");
            
            // Try JSON format first
            var jsonUrl = $"{baseUrl}/search?q={Uri.EscapeDataString(keyword)}&format=json&categories=general";
            var res = await client.GetAsync(jsonUrl).ConfigureAwait(false);
            
            var allWebsites = new List<object>();
            
            if (res.IsSuccessStatusCode)
            {
                try
                {
                    var txt = await res.Content.ReadAsStringAsync().ConfigureAwait(false);
                    using var doc = JsonDocument.Parse(txt);
                    if (doc.RootElement.TryGetProperty("results", out var results) && results.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in results.EnumerateArray())
                        {
                            var url = item.TryGetProperty("url", out var u) ? u.GetString() : null;
                            var title = item.TryGetProperty("title", out var t) ? t.GetString() : null;
                            
                            if (!string.IsNullOrWhiteSpace(url) && !string.IsNullOrWhiteSpace(title))
                            {
                                try
                                {
                                    var uri = new Uri(url);
                                    var domain = uri.Host;
                                    
                                    // Skip search engine and internal domains only
                                    var lowerDomain = domain.ToLowerInvariant();
                                    if (lowerDomain.Contains("localhost") || lowerDomain.Contains("127.0.0.1") || 
                                        lowerDomain == "google.com" || lowerDomain.Contains("googleusercontent") ||
                                        lowerDomain == "bing.com" || lowerDomain.Contains("searx") ||
                                        lowerDomain.Contains("wikipedia.org/wiki") || lowerDomain == "wikipedia.org")
                                        continue;
                                    
                                    // Check if already blocked
                                    bool isBlocked = false;
                                    lock (_sync)
                                    {
                                        isBlocked = _config.State.BlockedSites.Any(bs => 
                                            domain.Contains(bs, StringComparison.OrdinalIgnoreCase) || 
                                            bs.Contains(domain, StringComparison.OrdinalIgnoreCase));
                                    }
                                    
                                    // Check for duplicates
                                    if (!allWebsites.Any(w => 
                                    {
                                        var wDomain = w.GetType().GetProperty("domain")?.GetValue(w)?.ToString();
                                        return string.Equals(wDomain, domain, StringComparison.OrdinalIgnoreCase);
                                    }))
                                    {
                                        allWebsites.Add(new
                                        {
                                            domain = domain,
                                            url = url,
                                            title = title,
                                            blocked = isBlocked
                                        });
                                    }
                                }
                                catch
                                {
                                    // Skip invalid URLs
                                }
                            }
                        }
                    }
                }
                catch
                {
                    // Fall through to HTML parsing
                }
            }
            
            // If no results from JSON, try HTML parsing
            if (allWebsites.Count == 0)
            {
                var htmlUrl = $"{baseUrl}/search?q={Uri.EscapeDataString(keyword)}&categories=general";
                res = await client.GetAsync(htmlUrl).ConfigureAwait(false);
                
                if (res.IsSuccessStatusCode)
                {
                    var html = await res.Content.ReadAsStringAsync().ConfigureAwait(false);
                    
                    // Parse HTML using the same patterns as ParseHtmlResults
                    var resultPattern = new System.Text.RegularExpressions.Regex(
                        @"<article[^>]*class=""[^""]*result[^""]*""[^>]*>.*?</article>",
                        System.Text.RegularExpressions.RegexOptions.Singleline | System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                    
                    var titlePattern = new System.Text.RegularExpressions.Regex(
                        @"<h3[^>]*>.*?<a[^>]*href=""([^""]+)""[^>]*>([^<]+)</a>",
                        System.Text.RegularExpressions.RegexOptions.Singleline | System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                    
                    var resultMatches = resultPattern.Matches(html);
                    foreach (System.Text.RegularExpressions.Match resultMatch in resultMatches)
                    {
                        if (allWebsites.Count >= 50) break;
                        
                        var articleHtml = resultMatch.Value;
                        var titleMatch = titlePattern.Match(articleHtml);
                        
                        if (titleMatch.Success)
                        {
                            try
                            {
                                var url = System.Net.WebUtility.HtmlDecode(titleMatch.Groups[1].Value);
                                var title = System.Net.WebUtility.HtmlDecode(titleMatch.Groups[2].Value).Trim();
                                
                                if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(title) || url.StartsWith("#"))
                                    continue;
                                
                                var uri = new Uri(url);
                                var domain = uri.Host;
                                var lowerDomain = domain.ToLowerInvariant();
                                
                                // Skip only specific search engine domains
                                if (lowerDomain == "localhost" || lowerDomain.Contains("127.0.0.1") || 
                                    lowerDomain == "google.com" || lowerDomain.Contains("googleusercontent") ||
                                    lowerDomain == "bing.com" || lowerDomain.Contains("searx") ||
                                    lowerDomain == "wikipedia.org")
                                    continue;
                                
                                bool isBlocked = false;
                                lock (_sync)
                                {
                                    isBlocked = _config.State.BlockedSites.Any(bs => 
                                        domain.Contains(bs, StringComparison.OrdinalIgnoreCase) || 
                                        bs.Contains(domain, StringComparison.OrdinalIgnoreCase));
                                }
                                
                                // Check for duplicates
                                if (!allWebsites.Any(w => 
                                {
                                    var wDomain = w.GetType().GetProperty("domain")?.GetValue(w)?.ToString();
                                    return string.Equals(wDomain, domain, StringComparison.OrdinalIgnoreCase);
                                }))
                                {
                                    allWebsites.Add(new
                                    {
                                        domain = domain,
                                        url = url,
                                        title = title,
                                        blocked = isBlocked
                                    });
                                }
                            }
                            catch
                            {
                                // Skip invalid URLs
                            }
                        }
                    }
                    
                    // Fallback to simpler pattern if no results
                    if (allWebsites.Count == 0)
                    {
                        var simplePattern = new System.Text.RegularExpressions.Regex(
                            @"<a[^>]*class=""[^""]*result[_-]?(?:link|url|title)[^""]*""[^>]*href=""([^""]+)""[^>]*>([^<]+)</a>",
                            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                        
                        var simpleMatches = simplePattern.Matches(html);
                        foreach (System.Text.RegularExpressions.Match m in simpleMatches)
                        {
                            if (allWebsites.Count >= 50) break;
                            
                            try
                            {
                                var url = System.Net.WebUtility.HtmlDecode(m.Groups[1].Value);
                                var title = System.Net.WebUtility.HtmlDecode(m.Groups[2].Value).Trim();
                                
                                if (string.IsNullOrWhiteSpace(title) || url.StartsWith("#"))
                                    continue;
                                
                                var uri = new Uri(url);
                                var domain = uri.Host;
                                var lowerDomain = domain.ToLowerInvariant();
                                
                                if (lowerDomain == "localhost" || lowerDomain.Contains("127.0.0.1") || 
                                    lowerDomain == "google.com" || lowerDomain.Contains("googleusercontent") ||
                                    lowerDomain == "bing.com" || lowerDomain.Contains("searx") ||
                                    lowerDomain == "wikipedia.org")
                                    continue;
                                
                                bool isBlocked = false;
                                lock (_sync)
                                {
                                    isBlocked = _config.State.BlockedSites.Any(bs => 
                                        domain.Contains(bs, StringComparison.OrdinalIgnoreCase) || 
                                        bs.Contains(domain, StringComparison.OrdinalIgnoreCase));
                                }
                                
                                if (!allWebsites.Any(w => 
                                {
                                    var wDomain = w.GetType().GetProperty("domain")?.GetValue(w)?.ToString();
                                    return string.Equals(wDomain, domain, StringComparison.OrdinalIgnoreCase);
                                }))
                                {
                                    allWebsites.Add(new
                                    {
                                        domain = domain,
                                        url = url,
                                        title = title,
                                        blocked = isBlocked
                                    });
                                }
                            }
                            catch
                            {
                                // Skip invalid URLs
                            }
                        }
                    }
                }
            }
            
            // Paginate results
            var total = allWebsites.Count;
            var startIndex = (page - 1) * pageSize;
            var endIndex = Math.Min(startIndex + pageSize, total);
            var websites = allWebsites.Skip(startIndex).Take(pageSize).ToList();
            var hasMore = endIndex < total;
            
            WriteJson(ctx, new 
            { 
                websites = websites, 
                count = websites.Count,
                total = total,
                page = page,
                pageSize = pageSize,
                hasMore = hasMore
            });
        }
        catch (Exception ex)
        {
            ctx.Response.StatusCode = 500;
            WriteText(ctx, $"Search failed: {ex.Message}");
        }
    }

    private Task GetBlockedSitesAsync(HttpListenerContext ctx)
    {
        List<string> blockedSites;
        lock (_sync)
        {
            blockedSites = new List<string>(_config.State.BlockedSites);
        }
        
        WriteJson(ctx, new { blockedSites });
        return Task.CompletedTask;
    }

    private async Task AddBlockedSitesAsync(HttpListenerContext ctx)
    {
        var body = await ReadBodyAsync(ctx).ConfigureAwait(false);
        try
        {
            using var doc = JsonDocument.Parse(body);
            var sites = new List<string>();
            
            if (doc.RootElement.TryGetProperty("sites", out var sitesProp) && sitesProp.ValueKind == JsonValueKind.Array)
            {
                foreach (var site in sitesProp.EnumerateArray())
                {
                    if (site.ValueKind == JsonValueKind.String)
                    {
                        var siteStr = site.GetString()?.Trim();
                        if (!string.IsNullOrWhiteSpace(siteStr))
                        {
                            try
                            {
                                if (siteStr.StartsWith("http://") || siteStr.StartsWith("https://"))
                                {
                                    var uri = new Uri(siteStr);
                                    siteStr = uri.Host;
                                }
                                sites.Add(siteStr.ToLowerInvariant());
                            }
                            catch
                            {
                                sites.Add(siteStr.ToLowerInvariant());
                            }
                        }
                    }
                }
            }
            else if (doc.RootElement.TryGetProperty("site", out var siteProp) && siteProp.ValueKind == JsonValueKind.String)
            {
                var siteStr = siteProp.GetString()?.Trim();
                if (!string.IsNullOrWhiteSpace(siteStr))
                {
                    try
                    {
                        if (siteStr.StartsWith("http://") || siteStr.StartsWith("https://"))
                        {
                            var uri = new Uri(siteStr);
                            siteStr = uri.Host;
                        }
                        sites.Add(siteStr.ToLowerInvariant());
                    }
                    catch
                    {
                        sites.Add(siteStr.ToLowerInvariant());
                    }
                }
            }
            
            if (sites.Count > 0)
            {
                _config.Update(s =>
                {
                    foreach (var site in sites)
                    {
                        if (!s.BlockedSites.Contains(site, StringComparer.OrdinalIgnoreCase))
                        {
                            s.BlockedSites.Add(site);
                        }
                    }
                }, $"blocked {sites.Count} website(s)");
                
                // Reload DNS server if running
                if (_dnsServer.IsRunning)
                {
                    _dnsServer.ReloadBlockedSites();
                }
                
                WriteRawJson(ctx, $"{{\"ok\":true,\"blocked\":{sites.Count}}}");
            }
            else
            {
                ctx.Response.StatusCode = 400;
                WriteText(ctx, "No valid sites provided");
            }
        }
        catch
        {
            ctx.Response.StatusCode = 400;
            WriteText(ctx, "Invalid request");
        }
    }

    private async Task UnblockSiteAsync(HttpListenerContext ctx)
    {
        var body = await ReadBodyAsync(ctx).ConfigureAwait(false);
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("site", out var siteProp) && siteProp.ValueKind == JsonValueKind.String)
            {
                var site = siteProp.GetString()?.Trim().ToLowerInvariant();
                if (!string.IsNullOrWhiteSpace(site))
                {
                    _config.Update(s =>
                    {
                        s.BlockedSites.RemoveAll(bs => bs.Equals(site, StringComparison.OrdinalIgnoreCase));
                    }, $"unblocked {site}");
                    
                    // Reload DNS server if running
                    if (_dnsServer.IsRunning)
                    {
                        _dnsServer.ReloadBlockedSites();
                    }
                    
                    WriteRawJson(ctx, "{\"ok\":true}");
                    return;
                }
            }
            
            ctx.Response.StatusCode = 400;
            WriteText(ctx, "Invalid site");
        }
        catch
        {
            ctx.Response.StatusCode = 400;
            WriteText(ctx, "Invalid request");
        }
    }

    private async Task ProxyRequestAsync(HttpListenerContext ctx)
    {
        var targetUrl = ctx.Request.QueryString["url"];
        if (string.IsNullOrWhiteSpace(targetUrl))
        {
            ctx.Response.StatusCode = 400;
            WriteText(ctx, "Missing url parameter");
            return;
        }

        try
        {
            // Parse the target URL
            if (!Uri.TryCreate(targetUrl, UriKind.Absolute, out var targetUri))
            {
                ctx.Response.StatusCode = 400;
                WriteText(ctx, "Invalid URL");
                return;
            }

            var domain = targetUri.Host.ToLowerInvariant();
            
            // Check if domain is blocked (more aggressive matching)
            bool isBlocked = false;
            lock (_sync)
            {
                foreach (var blockedSite in _config.State.BlockedSites)
                {
                    var blockedLower = blockedSite.ToLowerInvariant().Trim();
                    if (string.IsNullOrWhiteSpace(blockedLower)) continue;
                    
                    // Exact match
                    if (domain == blockedLower) 
                    {
                        isBlocked = true;
                        break;
                    }
                    
                    // Subdomain match (e.g., blocked "example.com" blocks "www.example.com", "mail.example.com")
                    if (domain.EndsWith("." + blockedLower) || domain == blockedLower)
                    {
                        isBlocked = true;
                        break;
                    }
                    
                    // Contains match (e.g., blocked "example" blocks "example.com", "example.org")
                    if (domain.Contains(blockedLower) || blockedLower.Contains(domain))
                    {
                        isBlocked = true;
                        break;
                    }
                }
            }

            if (isBlocked)
            {
                // Return blocked page
                var blockedHtml = $@"<!DOCTYPE html>
<html>
<head>
    <meta charset=""utf-8"">
    <meta name=""viewport"" content=""width=device-width, initial-scale=1.0"">
    <title>Website Blocked</title>
    <style>
        body {{
            font-family: 'Segoe UI', system-ui, sans-serif;
            display: flex;
            align-items: center;
            justify-content: center;
            min-height: 100vh;
            margin: 0;
            background: linear-gradient(135deg, #667eea 0%, #764ba2 100%);
            color: white;
        }}
        .container {{
            text-align: center;
            padding: 2rem;
            background: rgba(255,255,255,0.1);
            border-radius: 1rem;
            backdrop-filter: blur(10px);
            max-width: 500px;
        }}
        h1 {{ font-size: 2.5rem; margin: 0 0 1rem; }}
        p {{ font-size: 1.1rem; opacity: 0.9; line-height: 1.6; }}
        .domain {{ font-weight: bold; font-size: 1.2rem; margin: 1rem 0; }}
    </style>
</head>
<body>
    <div class=""container"">
        <h1>🚫</h1>
        <h1>Website Blocked</h1>
        <p class=""domain"">{System.Net.WebUtility.HtmlEncode(domain)}</p>
        <p>This website has been blocked by your school's network policy. Please use approved educational resources only.</p>
    </div>
</body>
</html>";
                ctx.Response.ContentType = "text/html; charset=utf-8";
                WriteText(ctx, blockedHtml);
                return;
            }

            // Proxy the request
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36");
            
            var response = await client.GetAsync(targetUri).ConfigureAwait(false);
            var contentType = response.Content.Headers.ContentType?.ToString() ?? "text/html";
            var contentBytes = await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
            
            ctx.Response.StatusCode = (int)response.StatusCode;
            ctx.Response.ContentType = contentType;
            
            // Copy headers (except ones we shouldn't)
            foreach (var header in response.Headers)
            {
                if (header.Key.ToLowerInvariant() != "transfer-encoding" && 
                    header.Key.ToLowerInvariant() != "content-encoding")
                {
                    try
                    {
                        ctx.Response.Headers.Add(header.Key, string.Join(", ", header.Value));
                    }
                    catch
                    {
                        // Skip headers that can't be set
                    }
                }
            }
            
            // If HTML content, inject blocking JavaScript
            if (contentType.Contains("text/html"))
            {
                var html = System.Text.Encoding.UTF8.GetString(contentBytes);
                
                // Inject blocking script before </body> or at end of <head>
                var serverOrigin = ctx.Request.Url?.GetLeftPart(UriPartial.Authority) ?? "http://localhost:5055";
                var blockingScript = $@"
<script>
(function() {{
    const serverOrigin = '{serverOrigin}';
    
    function getProxyUrl(url) {{
        return serverOrigin + '/proxy?url=' + encodeURIComponent(url);
    }}
    
    function isExternal(url) {{
        try {{
            const urlObj = new URL(url);
            return urlObj.origin !== serverOrigin;
        }} catch {{
            return url.startsWith('http://') || url.startsWith('https://');
        }}
    }}
    
    // Intercept all link clicks
    document.addEventListener('click', function(e) {{
        let target = e.target;
        while (target && target.tagName !== 'A') {{
            target = target.parentElement;
        }}
        if (target && target.href && isExternal(target.href)) {{
            e.preventDefault();
            e.stopPropagation();
            window.location.href = getProxyUrl(target.href);
            return false;
        }}
    }}, true);
    
    // Intercept form submissions
    document.addEventListener('submit', function(e) {{
        const form = e.target;
        if (form.tagName === 'FORM' && form.action && isExternal(form.action)) {{
            e.preventDefault();
            window.location.href = getProxyUrl(form.action);
            return false;
        }}
    }}, true);
    
    // Intercept window.open
    const originalOpen = window.open;
    window.open = function(url, target, features) {{
        if (url && isExternal(url)) {{
            return originalOpen.call(window, getProxyUrl(url), target, features);
        }}
        return originalOpen.call(window, url, target, features);
    }};
    
    // Intercept location changes
    const originalAssign = window.location.assign;
    const originalReplace = window.location.replace;
    
    Object.defineProperty(window.location, 'assign', {{
        value: function(url) {{
            if (url && isExternal(url)) {{
                return originalAssign.call(window.location, getProxyUrl(url));
            }}
            return originalAssign.call(window.location, url);
        }}
    }});
    
    Object.defineProperty(window.location, 'replace', {{
        value: function(url) {{
            if (url && isExternal(url)) {{
                return originalReplace.call(window.location, getProxyUrl(url));
            }}
            return originalReplace.call(window.location, url);
        }}
    }});
    
    // Rewrite all links in the page
    function rewriteLinks() {{
        const links = document.querySelectorAll('a[href]');
        links.forEach(link => {{
            const href = link.getAttribute('href');
            if (href && isExternal(href)) {{
                link.href = getProxyUrl(href);
            }}
        }});
        
        const forms = document.querySelectorAll('form[action]');
        forms.forEach(form => {{
            const action = form.getAttribute('action');
            if (action && isExternal(action)) {{
                form.action = getProxyUrl(action);
            }}
        }});
    }}
    
    // Run on load and observe DOM changes
    if (document.readyState === 'loading') {{
        document.addEventListener('DOMContentLoaded', rewriteLinks);
    }} else {{
        rewriteLinks();
    }}
    
    const observer = new MutationObserver(rewriteLinks);
    observer.observe(document.body, {{ childList: true, subtree: true }});
}})();
</script>";
                
                // Inject before </body> or at end of document
                if (html.Contains("</body>", StringComparison.OrdinalIgnoreCase))
                {
                    html = html.Replace("</body>", blockingScript + "</body>", StringComparison.OrdinalIgnoreCase);
                }
                else if (html.Contains("</html>", StringComparison.OrdinalIgnoreCase))
                {
                    html = html.Replace("</html>", blockingScript + "</html>", StringComparison.OrdinalIgnoreCase);
                }
                else
                {
                    html += blockingScript;
                }
                
                contentBytes = System.Text.Encoding.UTF8.GetBytes(html);
            }
            
            ctx.Response.OutputStream.Write(contentBytes, 0, contentBytes.Length);
        }
        catch (Exception ex)
        {
            ctx.Response.StatusCode = 500;
            WriteText(ctx, $"Proxy error: {ex.Message}");
        }
    }
}
