using System;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace CodingAgents.Worker.Agents;

/// <summary>
/// Adds the Ollama request settings the app otherwise never sends, on every /api/chat call:
/// <list type="bullet">
/// <item><c>options.num_ctx</c>: without it Ollama reserves the model's full context window
/// (262,144 tokens was observed), whose KV cache pushes most of the model off the GPU.</item>
/// <item><c>think</c>: only sent when the model reports the "thinking" capability, because
/// Ollama rejects it for models that do not support thinking.</item>
/// <item><c>keep_alive</c>: keeps the model loaded between agents so it is not reloaded.</item>
/// </list>
/// Values already present in the request are left untouched.
/// </summary>
public sealed class OllamaRequestTuningHandler : DelegatingHandler
{
    private readonly int? _numCtx;
    private readonly bool? _think;
    private readonly string? _keepAlive;

    public OllamaRequestTuningHandler(int? numCtx, bool? think, string? keepAlive)
        : base(new HttpClientHandler())
    {
        _numCtx = numCtx;
        _think = think;
        _keepAlive = keepAlive;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.Method == HttpMethod.Post
            && request.RequestUri is { } uri
            && uri.AbsolutePath.EndsWith("/api/chat", StringComparison.OrdinalIgnoreCase)
            && request.Content is { } content)
        {
            var body = await content.ReadAsStringAsync(cancellationToken);
            if (JsonNode.Parse(body) is JsonObject json)
            {
                if (_numCtx is { } ctx)
                {
                    var options = json["options"] as JsonObject;
                    if (options == null) { options = new JsonObject(); json["options"] = options; }
                    if (options["num_ctx"] == null) options["num_ctx"] = ctx;
                }
                if (_think is { } think && json["think"] == null) json["think"] = think;
                if (!string.IsNullOrEmpty(_keepAlive) && json["keep_alive"] == null) json["keep_alive"] = _keepAlive;

                request.Content = new StringContent(json.ToJsonString(), Encoding.UTF8, "application/json");
            }
        }
        return await base.SendAsync(request, cancellationToken);
    }
}
