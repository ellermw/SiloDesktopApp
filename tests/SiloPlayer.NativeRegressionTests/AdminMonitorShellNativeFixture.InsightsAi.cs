using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;
using SiloPlayer.Helpers;
using SiloPlayer.Views.Admin;

/// <summary>
/// Insights › AI usage (official cdf344f9, PR #5823) over a synthetic read: the tab with data (eight models of which six carry tokens, so the chart
/// has an "Other" band; a local model, a model of a removed provider and two speech models), both chart splits and directions, the tracking
/// banner, the empty window, a failed read, and a server that has no AI usage route, at 1440 and 560 wide. No live server, account or user data.
/// </summary>
internal static partial class AdminMonitorShellNativeFixture
{
    private static async Task InsightsAiAsync(Window window, Server server, AuthService auth, NavigationService navigation)
    {
        var data = server.Insights;
        server.SessionCount = 3;
        server.RestartRequired = false;
        auth.SetCurrentUser(new SiloPlayer.Core.Models.Auth.UserInfo { Id = "1", Username = "synthetic-admin", Role = "admin" });
        var frame = new Frame { Background = (Brush)Application.Current.Resources["AppBackgroundBrush"] };
        window.Content = frame;
        navigation.Frame = frame;
        AdminRouteRequest Request(params (string, string)[] query) =>
            new(AdminRoute.Insights, query.Length == 0 ? null : query.ToDictionary(pair => pair.Item1, pair => pair.Item2, StringComparer.Ordinal));
        frame.Navigate(typeof(AdminShellPage), Request(("tab", "ai")));
        var shell = (AdminShellPage)frame.Content;
        var inner = (Frame)Field(shell, "_frame")!;
        var insights = (AdminInsightsPage)inner.Content;

        T? Find<T>(DependencyObject root, string id) where T : DependencyObject =>
            Descendants(root).OfType<T>().FirstOrDefault(element => AutomationProperties.GetAutomationId(element) == id);
        Button? Named(DependencyObject root, string name) => Descendants(root).OfType<Button>().FirstOrDefault(button => AutomationProperties.GetName(button) == name);
        async Task Wait(Func<bool> condition, int milliseconds = 8000) => await Until(() => { try { return condition(); } catch (Exception) { return false; } }, milliseconds);
        bool Try(Func<bool> condition) { try { return condition(); } catch (ArgumentException) { return false; } }
        bool Has(DependencyObject root, string text) => Try(() => Descendants(root).OfType<TextBlock>().Any(label => label.Text == text));
        bool HasStarting(DependencyObject root, string text) => Try(() => Descendants(root).OfType<TextBlock>().Any(label => label.Text.StartsWith(text, StringComparison.Ordinal)));
        bool HasContaining(DependencyObject root, string text) => Try(() => Descendants(root).OfType<TextBlock>().Any(label => label.Text.Contains(text, StringComparison.Ordinal)));
        Grid? Card(string title) => Descendants(insights).OfType<Grid>().FirstOrDefault(grid => grid.GetType().Name == "AdminInsightsCard" && AutomationProperties.GetName(grid) == title);
        bool Pressed(Button? button) => button != null && AutomationProperties.GetItemStatus(button) == "pressed";
        bool HasFilter(string filter) => Find<FrameworkElement>(insights, "AdminInsightsFilter_" + filter) != null;
        int ReadsOf(string needle) { lock (data.Calls) return data.Calls.Count(call => call.Contains(needle, StringComparison.Ordinal)); }
        string LastRead(string needle) { lock (data.Calls) return data.Calls.LastOrDefault(call => call.Contains(needle, StringComparison.Ordinal)) ?? ""; }
        async Task Resize(int width)
        {
            var scale = frame.XamlRoot?.RasterizationScale ?? 1;
            window.AppWindow.ResizeClient(new Windows.Graphics.SizeInt32((int)Math.Round(width * scale), (int)Math.Round(900 * scale)));
            await Task.Delay(350);
        }
        async Task Open(AdminRouteRequest request)
        {
            var previous = insights;
            shell.Navigate(request);
            await Wait(() => inner.Content is AdminInsightsPage page && !ReferenceEquals(page, previous));
            insights = (AdminInsightsPage)inner.Content;
        }
        async Task Click(Func<Button?> find)
        {
            await Wait(() => find() is { IsLoaded: true, IsEnabled: true });
            var button = find();
            Check(button is { IsLoaded: true }, "a control to press was ready");
            if (button != null) Invoke(button);
        }
        async Task CaptureTab(string name, int width)
        {
            var scroll = (ScrollViewer)Field(insights, "_scroll")!;
            scroll.ChangeView(null, 0, null, true);
            await Task.Delay(150);
            await CaptureAsync(frame, $"insights-{name}-{width}.png");
            var step = Math.Max(200, scroll.ViewportHeight - 120);
            var shot = 1;
            for (var offset = step; shot < 14; offset += step)
            {
                scroll.ChangeView(null, Math.Min(offset, scroll.ScrollableHeight), null, true);
                await Task.Delay(250);
                await CaptureAsync(frame, $"insights-{name}-{width}-s{shot++}.png");
                if (offset >= scroll.ScrollableHeight) break;
            }
            scroll.ChangeView(null, 0, null, true);
            await Task.Delay(150);
            await CaptureAsync((FrameworkElement)Field(insights, "_body")!, $"insights-{name}-{width}-full.png");
        }
        async Task AiLoaded() => await Wait(() => Card("Tokens per day") != null && Card("By model") != null && Card("By feature") != null);

        foreach (var width in new[] { 1440, 560 })
        {
            await Resize(width);

            // ── With data ────────────────────────────────────
            data.Empty = false; data.Fail = false; data.AiAbsent = false; data.AiTrackingLate = false;
            await Open(Request(("tab", "ai")));
            await AiLoaded();
            Check(AutomationProperties.GetName(Find<Button>(insights, "AdminInsightsTab_ai")!) == "AI usage" &&
                AdminInsightsTabs.Shown(problems: false).Select(tab => tab.Wire()).SequenceEqual(["activity", "playback", "titles", "library", "people", "devices", "bandwidth", "ai"]), $"{width}: AI usage is the eighth tab, after Bandwidth");
            Check(!HasFilter("allLibraries") && !HasFilter("allAccounts") && !HasFilter("timezone") && Find<Button>(insights, "AdminInsightsRange_30d") != null,
                $"{width}: AI usage shows the range only");
            Check(new[] { "Total tokens", "Requests", "Audio transcribed", "Most used model" }.All(label => Has(insights, label)), $"{width}: AI usage shows its four KPI cards");
            Check(HasContaining(insights, " in · ") && HasContaining(insights, " per day on average") && Has(insights, "Speech models count audio, not tokens") && HasContaining(insights, " of tokens · "),
                $"{width}: the KPI cards carry the official subtexts");
            Check(!HasStarting(insights, "AI usage is counted from"), $"{width}: no tracking banner when the window starts after the first counted day");
            var chart = Card("Tokens per day")!;
            Check(Has(chart, "Input and output tokens across every AI provider") && new[] { "Total", "Input", "Output", "By model", "By feature" }.All(name => Named(chart, name) != null) &&
                Pressed(Named(chart, "Total")) && Pressed(Named(chart, "By model")), $"{width}: the chart offers Total, Input, Output and, in Total, By model and By feature (Total and By model first)");
            Check(new[] { "gpt-5-mini", "claude-sonnet-4-5", "gemini-2.5-flash", "llama3.1:8b", "Other" }.All(label => Has(chart, label)),
                $"{width}: the By model view names the four busiest models and groups the rest as Other");
            var models = Card("By model")!;
            Check(new[] { "Model", "Requests", "Input", "Cached", "Output", "Total", "Share" }.All(label => Has(models, label)), $"{width}: the model table shows the seven column headings");
            Check(Has(models, "OpenAI") && Has(models, "Home Ollama") && Has(models, "Removed provider") && Descendants(models).OfType<TextBlock>().Count(label => label.Text == "Local") == 2,
                $"{width}: providers are badged, a removed provider says so and the two local models carry Local");
            Check(Descendants(models).OfType<TextBlock>().Count(label => label.Text.EndsWith(" of audio", StringComparison.Ordinal)) == 2 && Has(models, "—"),
                $"{width}: a speech model shows its audio across the token columns and a dash for its share");
            Check(Has(models, "Cached input is part of input. Reasoning tokens are part of output."), $"{width}: the model table carries the footnote");
            var features = Card("By feature")!;
            Check(new[] { "Feature", "Models", "Requests", "Usage", "Share", "Subtitle Translation", "Metadata Translation", "Subtitle Transcription", "Recommendations & Search", "Other" }.All(label => Has(features, label)),
                $"{width}: the feature table lists every feature with its heading");
            Check(HasContaining(features, " tokens") && HasContaining(features, " of audio"), $"{width}: a feature shows tokens, or audio for transcription");
            var modelTable = Descendants(models).OfType<Grid>().First(grid => grid.GetType().Name == "AdminInsightsTable");
            var featureTable = Descendants(features).OfType<Grid>().First(grid => grid.GetType().Name == "AdminInsightsTable");
            Check(Descendants(modelTable).OfType<ScrollViewer>().Any() && Descendants(featureTable).OfType<ScrollViewer>().Any(), $"{width}: the tables scroll inside their own area");
            if (width >= 1024)
            {
                Check(Descendants(modelTable).OfType<ScrollViewer>().All(scroll => scroll.ScrollableWidth < 1) && Descendants(featureTable).OfType<ScrollViewer>().All(scroll => scroll.ScrollableWidth < 1),
                    "1440: neither table needs sideways scrolling, so no column is cut at the right edge");
            }
            Check(!Descendants(modelTable).OfType<TextBlock>().Any(label => label.IsTextTrimmed) && !Descendants(featureTable).OfType<TextBlock>().Any(label => label.IsTextTrimmed),
                $"{width}: nothing in the tables is trimmed short of its text");
            await Task.Delay(300);
            await CaptureTab("ai", width);

            // ── Chart toggles ────────────────────────────────
            await Click(() => Named(Card("Tokens per day")!, "By feature"));
            await Wait(() => Has(Card("Tokens per day")!, "Subtitle Translation"));
            Check(Pressed(Named(Card("Tokens per day")!, "By feature")) && new[] { "Subtitle Translation", "Metadata Translation", "Recommendations & Search" }.All(label => Has(Card("Tokens per day")!, label)),
                $"{width}: By feature bands the chart by feature");
            await CaptureAsync(Card("Tokens per day")!, $"insights-ai-by-feature-{width}.png");
            await Click(() => Named(Card("Tokens per day")!, "Input"));
            await Wait(() => Named(Card("Tokens per day")!, "By model") == null);
            Check(Pressed(Named(Card("Tokens per day")!, "Input")) && Named(Card("Tokens per day")!, "By feature") == null && !Has(Card("Tokens per day")!, "gpt-5-mini"),
                $"{width}: Input draws one line and drops the By model and By feature choice");
            await CaptureAsync(Card("Tokens per day")!, $"insights-ai-input-{width}.png");
            await Click(() => Named(Card("Tokens per day")!, "Output"));
            await Wait(() => Pressed(Named(Card("Tokens per day")!, "Output")));
            await CaptureAsync(Card("Tokens per day")!, $"insights-ai-output-{width}.png");
            await Click(() => Named(Card("Tokens per day")!, "Total"));
            await Wait(() => Named(Card("Tokens per day")!, "By model") != null);
            Check(Pressed(Named(Card("Tokens per day")!, "Total")) && Named(Card("Tokens per day")!, "By model") != null, $"{width}: Total brings the split choice back");

            // ── Tracking banner ──────────────────────────────
            data.AiTrackingLate = true;
            await Open(Request(("tab", "ai")));
            await AiLoaded();
            await Wait(() => HasStarting(insights, "AI usage is counted from"));
            Check(HasStarting(insights, "AI usage is counted from") && HasContaining(insights, ". Earlier requests were not recorded."), $"{width}: the banner says when AI usage counting started");
            await CaptureAsync(frame, $"insights-ai-tracking-{width}.png");

            // ── Empty ────────────────────────────────────────
            data.Empty = true;
            await Open(Request(("tab", "ai")));
            await Wait(() => Has(insights, "No AI usage in this period."));
            Check(Has(insights, "No AI usage in this period.") && HasStarting(insights, "AI usage is counted from") && Card("Tokens per day") == null && Card("By model") == null,
                $"{width}: an empty window says so and keeps the tracking banner");
            await CaptureAsync(frame, $"insights-ai-empty-{width}.png");
            data.Empty = false;
            data.AiTrackingLate = false;
            await Open(Request(("tab", "ai"), ("range", "all")));
            await AiLoaded();
            Check(HasStarting(insights, "AI usage is counted from") && Card("Tokens per day") != null, $"{width}: a window that starts before the first counted day shows the banner with the data");

            // ── A failed read ────────────────────────────────
            data.Fail = true;
            await Open(Request(("tab", "ai"), ("range", "7d")));
            await Wait(() => Find<Border>(insights, "AdminInsightsSectionError") != null);
            Check(Find<Border>(insights, "AdminInsightsSectionError") != null && Card("Tokens per day") == null, $"{width}: a failed AI usage read shows the load error");
            await CaptureAsync(frame, $"insights-ai-error-{width}.png");
            data.Fail = false;
            await Click(() => Named(Find<Border>(insights, "AdminInsightsSectionError")!, "Retry"));
            await AiLoaded();
            Check(Card("Tokens per day") != null && LastRead("/ai").Contains("range=7d", StringComparison.Ordinal), $"{width}: Retry reads AI usage again");

            // ── A server without the route ───────────────────
            data.AiAbsent = true;
            await Open(Request(("tab", "ai")));
            await Wait(() => Find<Border>(insights, "AdminInsightsSectionError") != null);
            var reads = ReadsOf("/admin/insights/ai");
            await Task.Delay(1500);
            Check(Has(insights, "This server does not provide Insights for this view.") && Card("Tokens per day") == null && ReadsOf("/admin/insights/ai") == reads,
                $"{width}: a server without the AI usage route shows the not-provided state and does not read again by itself");
            await CaptureAsync(frame, $"insights-ai-unsupported-{width}.png");
            await Open(Request(("tab", "bandwidth")));
            await Wait(() => Card("Bandwidth over time") != null);
            Check(Card("Bandwidth over time") != null, $"{width}: the other tabs of that older server still read");
            data.AiAbsent = false;
        }

        Check(frame.Navigate(typeof(Page)), "Insights can be left through the outer frame after using AI usage");
        await Wait(() => !insights.IsLoaded);
        await Resize(1440);
        data.Empty = data.Fail = data.AiAbsent = data.AiTrackingLate = false;
        navigation.Frame = null;
        server.RestartRequired = true;
        server.SessionCount = 3;
    }

    /// <summary>A synthetic AI usage read (official cdf344f9 schema): eight models, five features, UTC days with quiet days left out.</summary>
    private static class InsightsAiData
    {
        private sealed record ModelSpec(string Key, string ProviderName, string ProviderType, string Model, long Input, long Output, double Cached, long Requests, double AudioHours, string Feature);

        private static readonly ModelSpec[] Models =
        [
            new("openai-1/gpt-5-mini", "OpenAI", "openai", "gpt-5-mini", 260_000, 190_000, 0.35, 30, 0, "subtitle_translation"),
            new("anthropic-1/claude-sonnet-4-5", "Anthropic", "anthropic", "claude-sonnet-4-5", 180_000, 120_000, 0.40, 22, 0, "subtitle_translation"),
            new("gemini-1/gemini-2.5-flash", "Google Gemini", "gemini", "gemini-2.5-flash", 120_000, 70_000, 0.10, 18, 0, "metadata_translation"),
            new("ollama-1/llama3.1:8b", "Home Ollama", "ollama", "llama3.1:8b", 60_000, 40_000, 0, 9, 0, "other"),
            new("openai-1/text-embedding-3-small", "OpenAI", "openai", "text-embedding-3-small", 90_000, 0, 0, 40, 0, "embeddings"),
            new("removed-9/mistral-small", "", "", "mistral-small", 25_000, 15_000, 0, 4, 0, "metadata_translation"),
            new("groq-1/whisper-large-v3-turbo", "Groq", "groq", "whisper-large-v3-turbo", 0, 0, 0, 3, 1.5, "transcription"),
            new("whisper-1/small.en", "Local Whisper", "whisper", "small.en", 0, 0, 0, 2, 0.75, "transcription"),
        ];

        private static readonly string[] Features = ["subtitle_translation", "metadata_translation", "transcription", "embeddings", "other"];

        private static string Iso(DateTimeOffset value) => value.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

        private static string Param(string query, string name) =>
            Regex.Match(query, "[?&]" + name + "=([^&]*)") is { Success: true } match ? Uri.UnescapeDataString(match.Groups[1].Value) : "";

        private static int WindowDays(string query) => Param(query, "range") switch { "7d" => 7, "90d" => 90, "1y" => 365, "all" => 760, _ => 30 };

        public static string Ai(DateTimeOffset now, string query, InsightsTabsState state)
        {
            var days = WindowDays(query);
            var today = new DateTimeOffset(now.UtcDateTime.Date, TimeSpan.Zero);
            var start = today.AddDays(-(days - 1));
            // The counting day: long before a preset window, or in the middle of the window when the case asks for a late start.
            var since = state.AiTrackingLate ? today.AddDays(-(days / 2)) : today.AddDays(-100);
            var first = since > start ? since : start;

            var points = new JsonArray();
            var perModel = Models.ToDictionary(model => model.Key, _ => (Requests: 0L, Input: 0L, Cached: 0L, Output: 0L, Audio: 0d));
            var perFeature = Features.ToDictionary(feature => feature, _ => new HashSet<string>(StringComparer.Ordinal));
            var featureTotals = Features.ToDictionary(feature => feature, _ => (Requests: 0L, Input: 0L, Cached: 0L, Output: 0L, Audio: 0d));
            long inputSum = 0, outputSum = 0, cachedSum = 0, requestSum = 0;
            double audioSum = 0;
            if (!state.Empty)
                for (var day = first; day <= today; day = day.AddDays(1))
                {
                    var index = (int)(day - start).TotalDays;
                    // Quiet days carry no point at all.
                    if (index % 7 == 3) continue;
                    var factor = 0.55 + index * 37 % 11 / 10d;
                    var byModel = new JsonObject();
                    var byFeature = new JsonObject();
                    long dayInput = 0, dayOutput = 0;
                    foreach (var model in Models)
                    {
                        var input = (long)(model.Input * factor * (1 + index % 3 * 0.15));
                        var output = (long)(model.Output * factor * (1 + index % 4 * 0.1));
                        var requests = Math.Max(1, (long)(model.Requests * factor / 4));
                        var audio = model.AudioHours * 3600 * factor / 4;
                        var cached = (long)(input * model.Cached);
                        var stat = perModel[model.Key];
                        perModel[model.Key] = (stat.Requests + requests, stat.Input + input, stat.Cached + cached, stat.Output + output, stat.Audio + audio);
                        var feature = featureTotals[model.Feature];
                        featureTotals[model.Feature] = (feature.Requests + requests, feature.Input + input, feature.Cached + cached, feature.Output + output, feature.Audio + audio);
                        perFeature[model.Feature].Add(model.Model);
                        requestSum += requests; cachedSum += cached; audioSum += audio;
                        if (input + output == 0) continue;
                        byModel[model.Key] = input + output;
                        byFeature[model.Feature] = (byFeature[model.Feature]?.GetValue<long>() ?? 0) + input + output;
                        dayInput += input; dayOutput += output;
                    }
                    inputSum += dayInput; outputSum += dayOutput;
                    points.Add(new JsonObject
                    {
                        ["date"] = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), ["input_tokens"] = dayInput, ["output_tokens"] = dayOutput,
                        ["tokens_by_model"] = byModel, ["tokens_by_feature"] = byFeature,
                    });
                }

            JsonObject Usage(JsonObject target, (long Requests, long Input, long Cached, long Output, double Audio) stat)
            {
                target["requests"] = stat.Requests; target["input_tokens"] = stat.Input; target["cached_input_tokens"] = stat.Cached;
                target["output_tokens"] = stat.Output; target["total_tokens"] = stat.Input + stat.Output; target["audio_seconds"] = Math.Round(stat.Audio);
                return target;
            }
            var models = new JsonArray();
            var features = new JsonArray();
            if (!state.Empty)
            {
                foreach (var model in Models.OrderByDescending(model => perModel[model.Key].Input + perModel[model.Key].Output).ThenByDescending(model => perModel[model.Key].Audio))
                {
                    var item = Usage(new JsonObject(), perModel[model.Key]);
                    item["key"] = model.Key; item["provider_id"] = model.Key.Split('/')[0]; item["provider_name"] = model.ProviderName; item["provider_type"] = model.ProviderType; item["model"] = model.Model;
                    models.Add(item);
                }
                foreach (var feature in Features.OrderByDescending(feature => featureTotals[feature].Input + featureTotals[feature].Output).ThenByDescending(feature => featureTotals[feature].Audio))
                {
                    if (!perFeature[feature].Any()) continue;
                    var item = Usage(new JsonObject(), featureTotals[feature]);
                    item["feature"] = feature;
                    item["models"] = new JsonArray(Models.Where(model => model.Feature == feature).OrderByDescending(model => perModel[model.Key].Input + perModel[model.Key].Output)
                        .Select(model => (JsonNode)JsonValue.Create(model.Model)!).ToArray());
                    features.Add(item);
                }
            }
            var summary = Usage(new JsonObject(), (requestSum, inputSum, cachedSum, outputSum, audioSum));
            return new JsonObject
            {
                ["from"] = Iso(start), ["to"] = Iso(now), ["tracking_since"] = since.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                ["summary"] = summary, ["models"] = models, ["features"] = features, ["points"] = points,
            }.ToJsonString();
        }
    }
}
