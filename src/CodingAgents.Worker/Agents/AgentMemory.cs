using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.AI;

namespace CodingAgents.Worker.Agents;

public static class AgentMemoryManager
{
    private static readonly JsonSerializerOptions Options = new JsonSerializerOptions
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public static List<ChatMessage> Load(string workspace, string role)
    {
        string path = Path.Combine(workspace, $".memory_{role}.json");
        if (!File.Exists(path)) return new List<ChatMessage>();
        try
        {
            var json = File.ReadAllText(path);
            return JsonSerializer.Deserialize<List<ChatMessage>>(json, Options) ?? new List<ChatMessage>();
        }
        catch
        {
            return new List<ChatMessage>();
        }
    }

    public static void Overwrite(string workspace, string role, IEnumerable<ChatMessage> oldMemory, IEnumerable<ChatMessage> newMessages)
    {
        string path = Path.Combine(workspace, $".memory_{role}.json");
        var combined = new List<ChatMessage>(oldMemory);
        combined.AddRange(newMessages.Where(m => m.Role != ChatRole.System));
        File.WriteAllText(path, JsonSerializer.Serialize(combined, Options));
    }
}

public class HistoryCaptureChatClient : DelegatingChatClient
{
    private readonly System.Action<List<ChatMessage>> _onCaptured;

    public HistoryCaptureChatClient(IChatClient innerClient, System.Action<List<ChatMessage>> onCaptured) : base(innerClient)
    {
        _onCaptured = onCaptured;
    }

    public override async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var response = await base.GetResponseAsync(messages, options, cancellationToken);
        var history = messages.ToList();
        history.Add(response.Messages[0]);
        _onCaptured(history);
        return response;
    }
}

public class PrependHistoryChatClient : DelegatingChatClient
{
    private readonly List<ChatMessage> _oldHistory;

    public PrependHistoryChatClient(IChatClient innerClient, List<ChatMessage> oldHistory) : base(innerClient)
    {
        _oldHistory = oldHistory;
    }

    public override Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var combined = new List<ChatMessage>();
        // 1. Keep the System prompt(s) at the top
        combined.AddRange(messages.Where(m => m.Role == ChatRole.System));
        // 2. Insert the historical memory
        combined.AddRange(_oldHistory);
        // 3. Add the current turn's actual context
        combined.AddRange(messages.Where(m => m.Role != ChatRole.System));

        return base.GetResponseAsync(combined, options, cancellationToken);
    }
}
