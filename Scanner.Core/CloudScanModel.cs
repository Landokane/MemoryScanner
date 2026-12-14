using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MemoryScanner.Core;

public enum CloudProvider { OpenAI, Anthropic }

public sealed class CloudScanModel(HttpClient client)
{
    public async Task<IReadOnlyList<AssistantModel>> ListAsync(CloudProvider provider, string key,
        CancellationToken cancellation = default)
    {
        var found = new List<AssistantModel>();
        string? cursor = null;
        for (var page = 0; page < 10; page++)
        {
            var url = provider == CloudProvider.OpenAI ? "https://api.openai.com/v1/models"
                : "https://api.anthropic.com/v1/models?limit=100" +
                    (cursor is null ? "" : "&after_id=" + Uri.EscapeDataString(cursor));
            using var request = Request(provider, HttpMethod.Get, url, key);
            using var response = await SendAsync(request, cancellation);
            var models = await response.Content.ReadFromJsonAsync<ModelPage>(cancellation);
            if (models?.Data is not null)
            {
                foreach (var model in models.Data)
                {
                    if (model.Id is not string id || !IsTextModel(provider, id)) continue;
                    found.Add(new(id, string.IsNullOrWhiteSpace(model.DisplayName) ? id : model.DisplayName + " · " + id));
                }
            }
            if (provider == CloudProvider.OpenAI || models is not { HasMore: true, LastId.Length: > 0 } ||
                models.LastId == cursor) break;
            cursor = models.LastId;
        }
        return found.DistinctBy(model => model.Id, StringComparer.Ordinal)
            .OrderBy(model => model.Label, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public async Task<string> ExplainAsync(CloudProvider provider, string key, AssistantModel model, ScanResult? result,
        CancellationToken cancellation = default, IReadOnlyList<int>? guidedCounts = null,
        CoachingFocus focus = CoachingFocus.Results, CoachingTopic topic = CoachingTopic.Workflow, string? question = null)
    {
        var input = ScanAdvice.ModelPrompt(result, guidedCounts, focus, topic, question);
        return await AskAsync(provider, key, model, ScanAdvice.InstructionsFor(focus), input, focus == CoachingFocus.Question ? 800 : 512, cancellation);
    }

    /// <summary>Sends one system instruction and one user prompt, and returns the model's text reply.</summary>
    public async Task<string> AskAsync(CloudProvider provider, string key, AssistantModel model, string instructions, string input,
        int maxTokens, CancellationToken cancellation = default)
    {
        if (!IsTextModel(provider, model.Id)) throw new ArgumentException("Select a supported text model.");
        var url = provider == CloudProvider.OpenAI ? "https://api.openai.com/v1/responses"
            : "https://api.anthropic.com/v1/messages";
        using var request = Request(provider, HttpMethod.Post, url, key);
        request.Content = provider == CloudProvider.OpenAI
            ? JsonContent.Create(new { model = model.Id, instructions, input, store = false, max_output_tokens = maxTokens })
            : JsonContent.Create(new { model = model.Id, system = instructions, max_tokens = maxTokens,
                messages = new[] { new { role = "user", content = input } } });
        using var response = await SendAsync(request, cancellation);
        using var json = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(cancellation),
            cancellationToken: cancellation);
        var output = provider == CloudProvider.OpenAI
            ? Elements(json.RootElement, "output").SelectMany(item => Elements(item, "content"))
                .Where(item => Text(item, "type") == "output_text").Select(item => Text(item, "text"))
            : Elements(json.RootElement, "content").Where(item => Text(item, "type") == "text").Select(item => Text(item, "text"));
        var answer = string.Join("\n", output.Where(text => !string.IsNullOrWhiteSpace(text))).Trim();
        if (answer.Length == 0) throw new InvalidOperationException("The selected model returned no explanation. Try another text model.");
        return answer;
    }

    private static HttpRequestMessage Request(CloudProvider provider, HttpMethod method, string url, string key)
    {
        key = key.Trim();
        if (key.Length is < 1 or > 512 || key.Any(character => character is < '!' or > '~'))
            throw new ArgumentException("Enter your provider's API key.");
        var request = new HttpRequestMessage(method, url);
        if (provider == CloudProvider.OpenAI)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        else
        {
            request.Headers.Add("x-api-key", key);
            request.Headers.Add("anthropic-version", "2023-06-01");
        }
        return request;
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellation)
    {
        var response = await client.SendAsync(request, cancellation);
        if (response.IsSuccessStatusCode) return response;
        var status = response.StatusCode;
        response.Dispose();
        throw new InvalidOperationException(status switch
        {
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => "The API rejected this key or model permission. Check your API project and key.",
            HttpStatusCode.TooManyRequests => "The API reported a rate or usage limit. Check the provider's usage and billing settings.",
            HttpStatusCode.NotFound => "The API could not find this model. Refresh the list and select another.",
            _ => $"The provider returned HTTP {(int)status}. Check API billing or try a different text model."
        });
    }

    private static bool IsTextModel(CloudProvider provider, string id)
    {
        if (provider == CloudProvider.Anthropic) return id.StartsWith("claude-", StringComparison.Ordinal);
        return (id.StartsWith("gpt-", StringComparison.Ordinal) || id.Length > 1 && id[0] == 'o' && char.IsAsciiDigit(id[1])) &&
            !ExcludedOpenAIModels.Any(part => id.Contains(part, StringComparison.OrdinalIgnoreCase));
    }

    private static readonly string[] ExcludedOpenAIModels =
        ["image", "audio", "realtime", "transcribe", "tts", "search", "embedding", "moderation", "instruct", "deep-research", "codex", "computer-use"];

    private static JsonElement[] Elements(JsonElement parent, string name) =>
        parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out var items) && items.ValueKind == JsonValueKind.Array
            ? items.EnumerateArray().ToArray() : [];

    private static string? Text(JsonElement parent, string name) =>
        parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out var item) && item.ValueKind == JsonValueKind.String
            ? item.GetString() : null;

    private sealed record ModelPage(
        [property: JsonPropertyName("data")] ModelEntry[]? Data,
        [property: JsonPropertyName("has_more")] bool HasMore,
        [property: JsonPropertyName("last_id")] string? LastId);
    private sealed record ModelEntry(
        [property: JsonPropertyName("id")] string? Id,
        [property: JsonPropertyName("display_name")] string? DisplayName);
}
