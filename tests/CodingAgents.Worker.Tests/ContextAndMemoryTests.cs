using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CodingAgents.Worker.Agents;
using Microsoft.Extensions.AI;
using Xunit;

namespace CodingAgents.Worker.Tests;

/// <summary>What reaches the model, and what is remembered between runs.</summary>
public class ContextAndMemoryTests
{
    private sealed class RecordingClient : IChatClient
    {
        public List<ChatMessage> Last = new();
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> m, ChatOptions? o = null, CancellationToken ct = default)
        {
            Last = m.ToList();
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok")));
        }
        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> m, ChatOptions? o = null, CancellationToken ct = default) => throw new NotSupportedException();
        public object? GetService(Type t, object? k = null) => null;
        public void Dispose() { }
    }

    private static int SizeOf(IEnumerable<ChatMessage> messages) => messages.Sum(m => m.Contents.Sum(c => c switch
    {
        TextContent t => t.Text.Length,
        FunctionCallContent f => f.Arguments?.Sum(a => a.Value?.ToString()?.Length ?? 0) ?? 0,
        FunctionResultContent r => r.Result?.ToString()?.Length ?? 0,
        _ => 0,
    }));

    private static List<ChatMessage> ToolLoopHistory(int steps)
    {
        var history = new List<ChatMessage> { new(ChatRole.System, "sys"), new(ChatRole.User, "Build it.") };
        for (int i = 1; i <= steps; i++)
        {
            var id = "c" + i;
            var args = i % 2 == 0
                ? new Dictionary<string, object?> { ["relativePath"] = $"f{i}.cs", ["content"] = new string('x', 20_000) }
                : new Dictionary<string, object?> { ["relativePath"] = $"f{i}.cs" };
            history.Add(new ChatMessage(ChatRole.Assistant, new List<AIContent> { new FunctionCallContent(id, i % 2 == 0 ? "WriteFile" : "ReadFile", args) }));
            history.Add(new ChatMessage(ChatRole.Tool, new List<AIContent> { new FunctionResultContent(id, new string('r', 7_000)) }));
        }
        return history;
    }

    // File contents went to the model and back on every turn (204k chars after 12 steps).
    [Fact]
    public async Task OldFileContents_AreNotResentEveryTurn()
    {
        var model = new RecordingClient();
        var history = ToolLoopHistory(12);
        await new ContextTrimmingChatClient(model, 200_000, 8000).GetResponseAsync(history);

        Assert.True(SizeOf(history) > 200_000);
        Assert.True(SizeOf(model.Last) < 25_000, $"sent {SizeOf(model.Last)} chars");
    }

    // The trimmer used to edit the shared messages in place; the cut ended up in memory files.
    [Fact]
    public async Task Trimming_DoesNotChangeTheOriginalMessages()
    {
        var history = ToolLoopHistory(12);
        await new ContextTrimmingChatClient(new RecordingClient(), 200_000, 8000).GetResponseAsync(history);

        var firstWrite = history.SelectMany(m => m.Contents).OfType<FunctionCallContent>().First(f => f.Name == "WriteFile");
        Assert.Equal(20_000, firstWrite.Arguments!["content"]!.ToString()!.Length);
        Assert.All(history.SelectMany(m => m.Contents).OfType<FunctionResultContent>(), r => Assert.Equal(7_000, r.Result!.ToString()!.Length));
    }

    [Fact]
    public async Task NewestToolResults_AreKeptWhole()
    {
        var model = new RecordingClient();
        await new ContextTrimmingChatClient(model, 200_000, 8000).GetResponseAsync(ToolLoopHistory(6));
        var results = model.Last.SelectMany(m => m.Contents).OfType<FunctionResultContent>().ToList();
        Assert.Equal(7_000, results[^1].Result!.ToString()!.Length);
        Assert.Equal(7_000, results[^2].Result!.ToString()!.Length);
        Assert.Contains("removed to keep the context small", results[0].Result!.ToString());
    }

    // A 566k-char tool result loaded from memory is a JsonElement, which was counted as 64 chars.
    [Fact]
    public async Task NonStringToolResults_AreMeasuredAndCut()
    {
        var huge = JsonDocument.Parse(JsonSerializer.Serialize(new string('j', 300_000))).RootElement;
        var history = new List<ChatMessage>
        {
            new(ChatRole.User, "review"),
            new(ChatRole.Assistant, new List<AIContent> { new FunctionCallContent("c1", "ReadFile", new Dictionary<string, object?> { ["relativePath"] = "x" }) }),
            new(ChatRole.Tool, new List<AIContent> { new FunctionResultContent("c1", huge) }),
        };
        var model = new RecordingClient();
        await new ContextTrimmingChatClient(model, 100_000, 8000).GetResponseAsync(history);
        Assert.True(SizeOf(model.Last) < 20_000, $"sent {SizeOf(model.Last)} chars");
    }

    // The newest user message (the task or an Engineer plan) was cut at 8000 chars.
    [Fact]
    public async Task CurrentTask_IsNotCutAtThePerMessageLimit()
    {
        var plan = new string('p', 30_000);
        var model = new RecordingClient();
        await new ContextTrimmingChatClient(model, 67_200, 8000).GetResponseAsync(new[] { new ChatMessage(ChatRole.User, plan) });
        Assert.Equal(30_000, model.Last.Single().Text.Length);
    }

    // Memory kept tool results and reasoning and grew without limit (789 KB).
    [Fact]
    public void Memory_KeepsOnlyRecentUserAndAssistantText()
    {
        var messages = new List<ChatMessage> { new(ChatRole.User, "Build the site.") };
        messages.Add(new ChatMessage(ChatRole.Assistant, new List<AIContent> { new FunctionCallContent("c1", "ReadFile", new Dictionary<string, object?> { ["relativePath"] = ".memory_X.json" }) }));
        messages.Add(new ChatMessage(ChatRole.Tool, new List<AIContent> { new FunctionResultContent("c1", new string('m', 566_328)) }));
        messages.Add(new ChatMessage(ChatRole.Assistant, new List<AIContent> { new TextReasoningContent(new string('t', 50_000)), new TextContent("Done: wrote index.html.") }));

        var kept = AgentMemoryStore.Cap(messages);

        Assert.Equal(2, kept.Count);
        Assert.Equal("Build the site.", kept[0].Text);
        Assert.Equal("Done: wrote index.html.", kept[1].Text);
        Assert.True(JsonSerializer.Serialize(kept).Length < 2_000);
    }

    [Fact]
    public void Memory_IsCappedInMessagesAndSize()
    {
        var messages = new List<ChatMessage>();
        for (int i = 0; i < 40; i++)
        {
            messages.Add(new ChatMessage(ChatRole.User, $"question {i} " + new string('q', 3000)));
            messages.Add(new ChatMessage(ChatRole.Assistant, $"answer {i} " + new string('a', 3000)));
        }
        var kept = AgentMemoryStore.Cap(messages);
        Assert.True(kept.Count <= 12);
        Assert.True(kept.Sum(m => m.Text.Length) <= 24_000);
        Assert.Equal(ChatRole.User, kept[0].Role);
        Assert.Contains("answer 39", kept[^1].Text);
    }

    // Ollama ran with a 262,144-token context and thinking on because nothing was set.
    [Fact]
    public async Task OllamaRequests_GetContextThinkAndKeepAlive_WithoutOverridingExisting()
    {
        var port = 18934 + Random.Shared.Next(1000);
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();
        var received = Task.Run(async () =>
        {
            var ctx = await listener.GetContextAsync();
            var body = await new StreamReader(ctx.Request.InputStream).ReadToEndAsync();
            ctx.Response.StatusCode = 200; ctx.Response.Close();
            return body;
        });

        using var http = new HttpClient(new OllamaRequestTuningHandler(32000, false, "30m")) { BaseAddress = new Uri($"http://127.0.0.1:{port}/") };
        await http.PostAsync("api/chat", new StringContent("{\"model\":\"m\",\"options\":{\"temperature\":1,\"num_ctx\":4096}}", Encoding.UTF8, "application/json"));

        var json = JsonNode.Parse(await received)!;
        Assert.Equal(4096, json["options"]!["num_ctx"]!.GetValue<int>()); // existing value kept
        Assert.False(json["think"]!.GetValue<bool>());
        Assert.Equal("30m", json["keep_alive"]!.GetValue<string>());
    }
}
