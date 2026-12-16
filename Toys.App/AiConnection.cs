using System.Net.Http;
using Toys.Core;

namespace Toys.App;

/// <summary>
/// The AI provider, key, and model chosen in the main window, shared with other windows for this session.
/// The key stays in memory only and is never written to disk.
/// </summary>
public sealed class AiConnection
{
    /// <summary>Local models can be slow, so Ollama gets its own client with a long timeout.</summary>
    public static readonly TimeSpan LocalTimeout = TimeSpan.FromMinutes(5);
    private readonly LocalScanModel _local;
    private readonly CloudScanModel _cloud;
    private string _key = "";

    public AiConnection(HttpClient client)
    {
        _cloud = new CloudScanModel(client);
        _local = new LocalScanModel(new HttpClient(new HttpClientHandler { UseProxy = false }) { Timeout = LocalTimeout });
    }

    public CloudProvider? Provider { get; private set; }
    public AssistantModel? Model { get; private set; }
    public bool IsReady => Model is not null && (Provider is null || _key.Length > 0);
    public string ProviderName => Provider switch { CloudProvider.OpenAI => "OpenAI", CloudProvider.Anthropic => "Anthropic", CloudProvider.OpenRouter => "OpenRouter", _ => "Ollama on this PC" };
    public string Summary => IsReady ? $"{ProviderName} · {Model!.Id}" : "No AI model selected";
    public bool SendsOffThisPc => Provider is not null;

    public event EventHandler? Changed;

    public void Update(CloudProvider? provider, string key, AssistantModel? model)
    {
        Provider = provider;
        _key = provider is null ? "" : key;
        Model = model;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public Task<string> AskAsync(string instructions, string prompt, int maxTokens, CancellationToken cancellation)
    {
        if (!IsReady) throw new InvalidOperationException("Choose an AI provider and model in the main window first.");
        return Provider is CloudProvider cloud
            ? _cloud.AskAsync(cloud, _key, Model!, instructions, prompt, maxTokens, cancellation)
            : _local.AskAsync(Model!.Id, instructions, prompt, Math.Min(maxTokens, maxTokens > 1000 ? 1200 : 600), cancellation);
    }
}
