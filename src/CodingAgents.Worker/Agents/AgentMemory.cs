using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.AI;

namespace CodingAgents.Worker.Agents;

/// <summary>
/// Agent memory, stored in the server database through the hub (GetAgentMemory /
/// SaveAgentMemory), keyed by project folder and agent role. Nothing is written to the
/// project folder: memory files there were read by the agents as if they were code, which
/// overflowed the model's context, and they would be committed with the user's project.
/// </summary>
public sealed class AgentMemoryStore
{
    private static readonly JsonSerializerOptions Options = new() { Converters = { new JsonStringEnumConverter() } };

    // Memory is re-sent with every model call of the agent, so it must stay small.
    private const int MaxMemoryChars = 24000;
    private const int MaxMemoryMessages = 12;

    private readonly HubConnection _connection;

    public AgentMemoryStore(HubConnection connection) => _connection = connection;

    /// <summary>Full, lower-case path: the same folder always maps to the same memory.</summary>
    public static string WorkspaceKey(string workspace) =>
        Path.GetFullPath(workspace).TrimEnd('\\', '/').ToLowerInvariant();

    public async Task<List<ChatMessage>> LoadAsync(string workspace, string role, CancellationToken ct)
    {
        var json = await _connection.InvokeAsync<string>("GetAgentMemory", WorkspaceKey(workspace), role, ct);
        var messages = JsonSerializer.Deserialize<List<ChatMessage>>(string.IsNullOrWhiteSpace(json) ? "[]" : json, Options);
        return Cap(messages ?? new List<ChatMessage>());
    }

    public Task SaveAsync(string workspace, string role, IEnumerable<ChatMessage> oldMemory, IEnumerable<ChatMessage> newMessages, CancellationToken ct)
    {
        var combined = new List<ChatMessage>(oldMemory);
        combined.AddRange(newMessages.Where(m => m.Role != ChatRole.System));
        return _connection.InvokeAsync("SaveAgentMemory", WorkspaceKey(workspace), role,
            JsonSerializer.Serialize(Cap(combined), Options), ct);
    }

    /// <summary>
    /// Memory keeps only what was said: user and assistant text. Tool calls, tool results and
    /// model reasoning are dropped. Stored tool results were what blew the context: reviewers
    /// read other agents' memory files (519k and 142k characters) and a search matched a
    /// memory file (274k), and all of that was then re-sent with every later call.
    /// </summary>
    private static List<ChatMessage> TextOnly(IEnumerable<ChatMessage> messages)
    {
        var result = new List<ChatMessage>();
        foreach (var m in messages)
        {
            if (m.Role != ChatRole.User && m.Role != ChatRole.Assistant) continue;
            var text = string.Concat(m.Contents.OfType<TextContent>().Select(t => t.Text));
            if (string.IsNullOrWhiteSpace(text)) continue;
            result.Add(new ChatMessage(m.Role, text) { AuthorName = m.AuthorName });
        }
        return result;
    }

    /// <summary>Keeps only the most recent text messages within the size limits, starting at a user message.</summary>
    internal static List<ChatMessage> Cap(List<ChatMessage> source)
    {
        var messages = TextOnly(source);
        int start = Math.Max(0, messages.Count - MaxMemoryMessages);
        int chars = 0;
        for (int i = messages.Count - 1; i >= start; i--)
        {
            chars += messages[i].Text?.Length ?? 0;
            if (chars > MaxMemoryChars) { start = i + 1; break; }
        }

        // Never start with an assistant turn whose request was dropped.
        while (start < messages.Count && messages[start].Role != ChatRole.User) start++;
        return messages.GetRange(start, messages.Count - start);
    }
}

public static class AgentMemoryManager
{
    /// <summary>
    /// True for the old in-project memory files (.memory_*.json) that earlier versions wrote.
    /// They may still exist in project folders; the agents' file tools must never read them.
    /// </summary>
    public static bool IsMemoryFile(string path)
    {
        var name = Path.GetFileName(path);
        return name.StartsWith(".memory_", StringComparison.OrdinalIgnoreCase)
            && name.EndsWith(".json", StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>Saves the conversation to memory after each model call.</summary>
public class HistoryCaptureChatClient : DelegatingChatClient
{
    private readonly Func<List<ChatMessage>, CancellationToken, Task> _onCaptured;

    public HistoryCaptureChatClient(IChatClient innerClient, Func<List<ChatMessage>, CancellationToken, Task> onCaptured) : base(innerClient)
    {
        _onCaptured = onCaptured;
    }

    public override async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var response = await base.GetResponseAsync(messages, options, cancellationToken);
        var history = messages.ToList();
        history.AddRange(response.Messages);
        await _onCaptured(history, cancellationToken);
        return response;
    }
}

/// <summary>Inserts the saved memory after the system prompt. Loaded once, on the first call.</summary>
public class PrependHistoryChatClient : DelegatingChatClient
{
    private readonly Func<CancellationToken, Task<List<ChatMessage>>> _load;

    public PrependHistoryChatClient(IChatClient innerClient, Func<CancellationToken, Task<List<ChatMessage>>> load) : base(innerClient)
    {
        _load = load;
    }

    public override async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var oldHistory = await _load(cancellationToken);
        var combined = new List<ChatMessage>();
        combined.AddRange(messages.Where(m => m.Role == ChatRole.System));
        combined.AddRange(oldHistory);
        combined.AddRange(messages.Where(m => m.Role != ChatRole.System));
        return await base.GetResponseAsync(combined, options, cancellationToken);
    }
}
