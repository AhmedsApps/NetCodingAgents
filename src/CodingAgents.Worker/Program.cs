using System;
using System.IO;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.AI;
using OllamaSharp;
using Microsoft.Agents.AI;
using CodingAgents.Shared;
using CodingAgents.Worker.Tools;
using CodingAgents.Worker.Agents;
using System.Diagnostics;
using OpenAI;
using System.ClientModel;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Globalization;
using System.Collections.Concurrent;

// Only one worker per machine. Several workers connected to the server take the same tasks
// and work over each other. Exit code 3 tells start-worker.ps1 not to keep restarting.
using var singleWorker = new Mutex(true, @"Global\CodingAgentsWorker", out bool isOnlyWorker);
if (!isOnlyWorker)
{
    Console.Error.WriteLine("Another CodingAgents worker is already running on this machine. This one is exiting.");
    return 3;
}

var builder = Host.CreateApplicationBuilder(args);

// Configure as a Windows Service if running as one
builder.Services.AddWindowsService(options =>
{
    options.ServiceName = "CodingAgentsWorker";
});

builder.Services.AddHostedService<Worker>();

var host = builder.Build();
await host.RunAsync();
return 0;

public class Worker : BackgroundService
{
    private readonly ILogger<Worker> _logger;
    private HubConnection? _connection;
    private readonly string _serverUrl;
    private readonly string _workspaceRoot;
    private readonly string _workerKey;
    // Character budget for the message list sent to a model on each call. Roughly 4 chars
    // per token, so the default is about 12k tokens. Configurable via "MaxContextChars".
    private readonly int _maxContextChars;
    // Ollama model used to embed messages for semantic recall. Set to "" to disable recall.
    private readonly string _embeddingModel;
    private readonly string _ollamaUrl;
    // Sent as "think" to Ollama models that support thinking. Off by default: a thinking
    // model otherwise reasons at length before every tool call, and that reasoning was
    // leaking into the plans. Configurable via "OllamaThink".
    private readonly bool _ollamaThink;
    // How long Ollama keeps the model loaded after a call, so the pipeline's agents don't
    // reload it between stages. Configurable via "OllamaKeepAlive".
    private readonly string _ollamaKeepAlive;

    // Cancellation sources for workflows currently running, keyed by workflow id, so a
    // user-requested Stop can cancel the specific in-flight pipeline.
    private readonly ConcurrentDictionary<Guid, CancellationTokenSource> _runningWorkflows = new();
    private readonly ConcurrentDictionary<Guid, TaskCompletionSource<bool>> _retryWaiters = new();

    // Identifies which chat session / workflow the current agent run belongs to, so a soft
    // timeout knows where to send its "keep going?" prompt. AsyncLocal flows down the async
    // call chain and stays isolated between concurrent runs.
    private sealed record RunContext(Guid Id, bool IsWorkflow);
    private static readonly AsyncLocal<RunContext?> _runContext = new();

    // Rate limit monitoring fields (copied from original RateLimitService)
    private readonly string _claudeDir;
    private readonly string _logPath;
    private readonly string _tokensPath;

    public Worker(ILogger<Worker> logger, Microsoft.Extensions.Configuration.IConfiguration configuration)
    {
        _logger = logger;
        // Fallback used only when "ServerUrl" is missing from appsettings.json.
        // REPLACE WITH: your own server URL if you want a different built-in default.
        _serverUrl = configuration["ServerUrl"] ?? "http://localhost:5111/";
        // Shared secret proving to the server that this really is the local agent worker.
        // Must match the server's "WorkerKey" setting.
        _workerKey = configuration["WorkerKey"] ?? "change-me-worker-key";
        _maxContextChars = int.TryParse(configuration["MaxContextChars"], out var mcc) && mcc > 4000 ? mcc : 48000;
        _embeddingModel = configuration["EmbeddingModel"] ?? "nomic-embed-text";
        _ollamaUrl = configuration["OllamaUrl"] ?? "http://localhost:11434/";
        _ollamaThink = bool.TryParse(configuration["OllamaThink"], out var think) && think;
        _ollamaKeepAlive = string.IsNullOrWhiteSpace(configuration["OllamaKeepAlive"]) ? "30m" : configuration["OllamaKeepAlive"]!;

        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        // Root under which each chat session / workflow gets its own isolated working folder.
        // Configurable via the "WorkspaceRoot" setting.
        _workspaceRoot = configuration["WorkspaceRoot"]
            ?? Path.Combine(localAppData, "CodingAgents", "Workspaces");

        _claudeDir = Path.Combine(localAppData, @"Packages\Claude_pzs8sxrjxfjjc\LocalCache\Roaming\Claude");
        _logPath = Path.Combine(_claudeDir, @"logs\main.log");
        _tokensPath = Path.Combine(_claudeDir, "buddy-tokens.json");
    }

    // Tells the server which workflows this worker is still running after a (re)connect, so
    // it doesn't re-queue or fail them while they are in progress here.
    private async Task ReportRunningWorkflowsAsync(CancellationToken ct)
    {
        try
        {
            var ids = _runningWorkflows.Keys.ToList();
            if (ids.Count > 0)
            {
                await _connection!.InvokeAsync("ReportRunningWorkflows", ids, ct);
                _logger.LogInformation("Reported {Count} running workflow(s) to the server.", ids.Count);
            }
        }
        catch (Exception ex) { _logger.LogWarning(ex, "Could not report running workflows to the server."); }
    }

    // Returns (creating if needed) the isolated working folder for a task, so each chat
    // session and each workflow operates in its own folder instead of one shared directory.
    private string GetTaskWorkspace(string kind, Guid id)
    {
        var dir = Path.Combine(_workspaceRoot, $"{kind}-{id}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("CodingAgents Worker starting...");

        // No tool or provider is probed at startup (Ollama, Claude Code, dotnet...): the worker
        // is generic, and each one is checked only when a task is about to use it
        // (e.g. CreateChatClientAsync verifies the model right before an agent runs).
        
        // 1. Initialize SignalR Connection
        var hubUrl = $"{_serverUrl.TrimEnd('/')}/chathub";
        _connection = new HubConnectionBuilder()
            .WithUrl(hubUrl)
            .WithAutomaticReconnect()
            .Build();

        // Register event handlers
        _connection.On<Guid, string>("ExecuteChatAgent", (sessionId, content) =>
        {
            _ = Task.Run(() => RunChatAgentAsync(sessionId, content, stoppingToken), stoppingToken);
        });

        _connection.On<Guid, string, string, string, string>("ExecuteWorkflow",
            (workflowId, originalTask, workspacePath, analystPlan, engineerPlan) =>
        {
            StartWorkflowRun(workflowId, originalTask, workspacePath, analystPlan, engineerPlan, stoppingToken);
        });

        // A follow-up keeps the original task and the saved plans; the pipeline decides which
        // step to start from (chosen in the UI, or "Auto"). It no longer always re-plans.
        _connection.On<Guid, string, string, string, string, string, string>("ExecuteWorkflowFollowUp",
            (workflowId, message, workspacePath, startStage, originalTask, analystPlan, engineerPlan) =>
        {
            StartWorkflowRun(workflowId, originalTask, workspacePath, analystPlan ?? "", engineerPlan ?? "", stoppingToken,
                followUp: message, startStage: WorkflowStartStage.IsValid(startStage) ? startStage : WorkflowStartStage.Auto);
        });

        _connection.On<Guid, string>("OnStageDecision", (workflowId, stage) =>
        {
            if (_stageWaiters.TryGetValue(workflowId, out var tcs) && Array.IndexOf(WorkflowStartStage.Explicit, stage) >= 0)
            {
                tcs.TrySetResult(stage);
            }
        });

        _connection.On<Guid>("CancelWorkflow", (workflowId) =>
        {
            if (_runningWorkflows.TryGetValue(workflowId, out var cts))
            {
                _logger.LogInformation("[Workflow] Cancellation requested for {Id}", workflowId);
                try { cts.Cancel(); } catch { /* already disposed */ }
            }
            return Task.CompletedTask;
        });

        _connection.On<Guid, bool>("OnRetryDecision", (workflowId, retry) =>
        {
            if (_retryWaiters.TryGetValue(workflowId, out var tcs))
            {
                tcs.TrySetResult(retry);
            }
        });

        // A file the user attached in chat: drop it into the session's workspace folder so
        // the agent can read it by name (e.g. ReadFile / AttachImage).
        _connection.On<Guid, string, string>("ReceiveChatFile", async (sessionId, fileName, base64) =>
        {
            try
            {
                var dir = GetTaskWorkspace("session", sessionId);
                var safe = Path.GetFileName(fileName);
                if (string.IsNullOrWhiteSpace(safe)) safe = "upload.bin";
                await File.WriteAllBytesAsync(Path.Combine(dir, safe), Convert.FromBase64String(base64));
                _logger.LogInformation("[ChatFile] Saved uploaded file '{File}' to session workspace.", safe);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed saving uploaded chat file.");
            }
        });

        _connection.On<string, List<string>>("GetInstalledModels", async (baseUrl) =>
        {
            try
            {
                var targetUrl = string.IsNullOrWhiteSpace(baseUrl) ? "http://localhost:11434/" : baseUrl;
                var httpClient = new HttpClient { BaseAddress = new Uri(targetUrl) };
                var ollamaClient = new OllamaApiClient(httpClient);
                var models = await ollamaClient.ListLocalModelsAsync();
                return models.Select(m => m.Name).ToList();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to get local model list");
                return new List<string> { "Error loading models: " + ex.Message };
            }
        });

        _connection.On<string>("GetActiveModel", () =>
        {
            return "Dynamic via ModelConfigurations";
        });

        _connection.On<string>("SetActiveModel", (modelName) =>
        {
            _logger.LogInformation("SetActiveModel is obsolete. Use ModelConfigurations in the UI instead.");
            return Task.CompletedTask;
        });

        _connection.Closed += async (error) =>
        {
            _logger.LogWarning("Connection closed. Error: {Error}. Starting infinite reconnection loop...", error?.Message);
            await StartInfiniteReconnectionLoop(stoppingToken);
        };

        _connection.Reconnected += async (connectionId) =>
        {
            _logger.LogInformation("SignalR automatically reconnected. Registering worker...");
            if (await _connection.InvokeAsync<bool>("RegisterWorker", _workerKey, stoppingToken))
            {
                _logger.LogInformation("Worker re-registered successfully with cloud hub.");
                await ReportRunningWorkflowsAsync(stoppingToken);
            }
            else
            {
                _logger.LogError("Worker registration REJECTED: the WorkerKey does not match the server's. Set the same 'WorkerKey' in both appsettings.json files.");
            }
        };

        // 2. Initial connection attempt
        await StartInfiniteReconnectionLoop(stoppingToken);

        // 3. Wait for work. Nothing is polled in the background: tool-specific checks (such as
        // the Claude Code usage limit) run only when a task is about to use that tool.
        try { await Task.Delay(Timeout.Infinite, stoppingToken); }
        catch (OperationCanceledException) { _logger.LogInformation("Worker stopping."); }
    }

    /// <summary>
    /// Logs what this machine actually provides, so a misconfigured install is obvious at
    /// startup instead of surfacing as a confusing failure mid-run.
    /// </summary>
    private async Task ReportEnvironmentAsync(CancellationToken ct)
    {
        var lines = new List<string>();

        // Ollama reachable, and which models are installed?
        try
        {
            using var http = new HttpClient { BaseAddress = new Uri(_ollamaUrl), Timeout = TimeSpan.FromSeconds(10) };
            var client = new OllamaApiClient(http);
            var models = (await client.ListLocalModelsAsync()).Select(m => m.Name).ToList();
            lines.Add(models.Count > 0
                ? $"OK    Ollama at {_ollamaUrl} - {models.Count} model(s): {string.Join(", ", models.Take(6))}"
                : $"WARN  Ollama at {_ollamaUrl} is running but has NO models. Run 'ollama pull qwen2.5-coder' before using the built-in agent.");

            // Report the context window per model: Ollama sizes this from available VRAM, so
            // it is the usual reason the same model behaves differently on another machine.
            foreach (var m in models.Take(6))
            {
                var ctx = await GetOllamaContextLengthAsync(_ollamaUrl, m);
                if (ctx.HasValue)
                {
                    lines.Add(ctx.Value < 8192
                        ? $"WARN  Model '{m}' reports only {ctx} tokens of context - large plans will be truncated mid-run."
                        : $"OK    Model '{m}' context {ctx} tokens (budget {BudgetForContext(ctx.Value)} chars).");
                }
            }

            // How much the GPU can actually hold matters as much as the model's maximum.
            if (ProbeCommand("nvidia-smi", "--query-gpu=name,memory.total,memory.free --format=csv,noheader", out var gpu)
                && !string.IsNullOrWhiteSpace(gpu))
            {
                lines.Add($"OK    GPU: {gpu.Trim().Replace((char)10, (char)124)}");   // newline -> pipe
            }
            else
            {
                lines.Add("INFO  No NVIDIA GPU detected - Ollama will run on CPU with a smaller context window.");
            }

            if (!string.IsNullOrWhiteSpace(_embeddingModel))
            {
                lines.Add(models.Any(m => m.StartsWith(_embeddingModel, StringComparison.OrdinalIgnoreCase))
                    ? $"OK    Embedding model '{_embeddingModel}' installed - semantic recall enabled."
                    : $"WARN  Embedding model '{_embeddingModel}' not installed. Run 'ollama pull {_embeddingModel}' to enable semantic recall.");
            }
        }
        catch (Exception ex)
        {
            lines.Add($"WARN  Ollama not reachable at {_ollamaUrl} ({ex.Message}). The built-in agent needs it unless you use an OpenAI/Anthropic endpoint.");
        }

        // Claude Code CLI (only needed if selected as the executor)
        var claude = FindClaudeCli();
        lines.Add(claude != null
            ? $"OK    Claude Code CLI found: {claude}"
            : "INFO  Claude Code CLI not found. That's fine unless you select it as the executor.");

        // dotnet SDK, needed for the executor's build verification
        lines.Add(ProbeCommand("dotnet", "--version", out var dotnetVer)
            ? $"OK    .NET SDK {dotnetVer.Trim()}"
            : "WARN  'dotnet' not found on PATH. The executor cannot run build or test commands.");

        // Which shell the tools will use
        lines.Add(ProbeCommand("powershell.exe", "-NoProfile -Command \"$PSVersionTable.PSVersion.ToString()\"", out var psVer)
            ? $"OK    Windows PowerShell {psVer.Trim()}"
            : "WARN  PowerShell not available - ExecuteCommand will fail.");

        _logger.LogInformation("Environment check:\n  {Lines}", string.Join("\n  ", lines));

        // Surface the warnings to the UI too, so they are not buried in a console window.
        foreach (var w in lines.Where(l => l.StartsWith("WARN")))
        {
            _logger.LogWarning("{Warning}", w);
        }
        await Task.CompletedTask;
    }

    private static bool ProbeCommand(string exe, string args, out string output)
    {
        output = string.Empty;
        try
        {
            using var proc = Process.Start(new ProcessStartInfo
            {
                FileName = exe,
                Arguments = args,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            });
            if (proc == null) return false;
            output = proc.StandardOutput.ReadToEnd();
            proc.WaitForExit(10000);
            return proc.ExitCode == 0;
        }
        catch { return false; }
    }

    /// <summary>
    /// A fresh install has no model endpoints, which leaves the executor dropdown with no
    /// built-in option at all. If none exist and Ollama has a model, register one so the
    /// app is usable immediately.
    /// </summary>
    private async Task EnsureModelConfigurationAsync(CancellationToken ct)
    {
        if (_connection == null) return;
        try
        {
            var existing = await _connection.InvokeAsync<List<ModelConfiguration>>("GetModelConfigurations", ct);
            if (existing.Count > 0) return;

            using var http = new HttpClient { BaseAddress = new Uri(_ollamaUrl), Timeout = TimeSpan.FromSeconds(10) };
            var client = new OllamaApiClient(http);
            var models = (await client.ListLocalModelsAsync()).Select(m => m.Name).ToList();
            if (models.Count == 0)
            {
                _logger.LogWarning("No model endpoints configured and Ollama has no models installed. Add one under Settings > Model Configurations.");
                return;
            }

            // Prefer something coding-oriented when available.
            var preferred = models.FirstOrDefault(m => m.Contains("coder", StringComparison.OrdinalIgnoreCase))
                         ?? models.FirstOrDefault(m => m.Contains("qwen", StringComparison.OrdinalIgnoreCase))
                         ?? models.First();

            var config = new ModelConfiguration
            {
                Name = "Local Ollama",
                Provider = "Ollama",
                ModelName = preferred,
                BaseUrl = _ollamaUrl,
                ApiKey = string.Empty
            };
            await _connection.InvokeAsync<ModelConfiguration>("SaveModelConfiguration", config, ct);
            _logger.LogInformation("No model endpoints existed; registered 'Local Ollama' using '{Model}' so the built-in agent is selectable.", preferred);
        }
        catch (Exception ex)
        {
            _logger.LogDebug("Could not auto-create a model configuration: {Message}", ex.Message);
        }
    }

    private async Task StartInfiniteReconnectionLoop(CancellationToken stoppingToken)
    {
        if (_connection == null) return;

        while (!stoppingToken.IsCancellationRequested && _connection.State != HubConnectionState.Connected)
        {
            try
            {
                _logger.LogInformation("Connecting to cloud coordinator at {Url}...", _serverUrl);
                await _connection.StartAsync(stoppingToken);
                _logger.LogInformation("SignalR Connection established successfully! Registering worker...");
                
                if (!await _connection.InvokeAsync<bool>("RegisterWorker", _workerKey, stoppingToken))
                {
                    _logger.LogError("Worker registration REJECTED: the WorkerKey does not match the server's. Set the same 'WorkerKey' in both appsettings.json files. Retrying in 30 seconds...");
                    await _connection.StopAsync(stoppingToken);
                    await Task.Delay(30000, stoppingToken);
                    continue;
                }
                _logger.LogInformation("Worker registered successfully with cloud hub.");
                await ReportRunningWorkflowsAsync(stoppingToken);

                await EnsureModelConfigurationAsync(stoppingToken);

                // Let the server know we are online to process queued tasks
                await _connection.InvokeAsync("ProcessQueue", stoppingToken);
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError("Connection failed: {Message}. Retrying in 10 seconds...", ex.Message);
                await Task.Delay(10000, stoppingToken);
            }
        }
    }

    private async Task RunChatAgentAsync(Guid sessionId, string content, CancellationToken ct)
    {
        if (_connection == null) return;
        _logger.LogInformation("[ChatAgent] Received execution request for Session {Id}", sessionId);
        _runContext.Value = new RunContext(sessionId, false);

        try
        {
            var settings = await _connection.InvokeAsync<SystemSettings>("GetSettings", ct);
            var modelConfigs = await _connection.InvokeAsync<List<ModelConfiguration>>("GetModelConfigurations", ct);
            IChatClient chatClient = await CreateChatClientAsync(settings.ChatModel, modelConfigs, settings);

            var workspaceDir = GetTaskWorkspace("session", sessionId);
            var tools = new WorkspaceTools(workspaceDir);
            tools.OnProgress += async (type, info) =>
            {
                _logger.LogInformation("[ChatAgent] Progress [{Type}]: {Info}", type, info);
                try
                {
                    await _connection.SendAsync("ReportWorkerProgress", sessionId, type, info);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Failed sending progress report.");
                }
            };
            tools.OnImageSaved += async (fileName, fullPath) =>
            {
                try
                {
                    var bytes = await File.ReadAllBytesAsync(fullPath);
                    var base64 = Convert.ToBase64String(bytes);
                    await _connection.SendAsync("ReportWorkerImage", sessionId, fileName, base64);
                    _logger.LogInformation("[ChatAgent] Uploaded image '{File}' ({Bytes} bytes) to server.", fileName, bytes.Length);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Failed uploading image to server.");
                }
            };

            string instructions = ChatAgent.Instructions;

            // The interactive chat agent gets the full tool set, plus screenshot/image
            // attaching and the durable memory tools the pipeline agents do not have.
            var chatTools = FullDevTools(tools);
            chatTools.Add(AIFunctionFactory.Create(tools.TakeScreenshot));
            chatTools.Add(AIFunctionFactory.Create(tools.AttachImage));

            chatTools.Add(AIFunctionFactory.Create(
                async (string topic, string content) =>
                {
                    try
                    {
                        await _connection.SendAsync("SaveMemoryFact", workspaceDir, topic, content);
                        return $"Remembered '{topic}'.";
                    }
                    catch (Exception ex) { return "Could not save that: " + ex.Message; }
                },
                "RememberFact",
                "Store a durable fact about this project (conventions, architecture, decisions, preferences) that should be remembered in future conversations. Saving the same topic again replaces it."));

            chatTools.Add(AIFunctionFactory.Create(
                async () =>
                {
                    try
                    {
                        var facts = await _connection.InvokeAsync<List<MemoryFactDto>>("GetMemoryFacts", workspaceDir);
                        return facts.Count == 0
                            ? "No facts stored yet."
                            : string.Join(Environment.NewLine, facts.Select(f => $"- {f.Topic}: {f.Content}"));
                    }
                    catch (Exception ex) { return "Could not read memory: " + ex.Message; }
                },
                "RecallFacts",
                "List durable facts previously stored about this project."));

            // Seed the agent with what it already knows about this project.
            try
            {
                var facts = await _connection.InvokeAsync<List<MemoryFactDto>>("GetMemoryFacts", workspaceDir, ct);
                if (facts.Count > 0)
                {
                    instructions += "\n\nWhat you already know about this project (from earlier sessions):\n"
                        + string.Join("\n", facts.Take(40).Select(f => $"- {f.Topic}: {f.Content}"));
                }
            }
            catch (Exception ex) { _logger.LogDebug("Could not load memory facts: {Message}", ex.Message); }

            var agent = CreateAgent(chatClient, instructions, ChatAgent.Name, chatTools);

            await _connection.SendAsync("ReportWorkerProgress", sessionId, "Status", "Agent executing local query...");

            // Load prior turns so the agent has conversation memory. The current user
            // message was already persisted by the hub, so it's the last entry.
            string prompt = content;
            try
            {
                var history = await _connection.InvokeAsync<List<PersistedMessage>>("GetMessages", sessionId, ct);
                var convo = history.Where(m => m.Role is "User" or "Assistant").ToList();
                if (convo.Count > 1)
                {
                    // Include only the most recent turns that fit a share of the context
                    // budget. Without this the whole session history is replayed on every
                    // message and eventually overflows the model's window.
                    var prior = convo.Take(convo.Count - 1).ToList();
                    int budget = _maxContextChars / 2;
                    var selected = new List<PersistedMessage>();
                    for (int i = prior.Count - 1; i >= 0; i--)
                    {
                        int len = (prior[i].Content?.Length ?? 0) + prior[i].Role.Length + 4;
                        if (selected.Count > 0 && budget - len < 0) break;
                        budget -= len;
                        selected.Insert(0, prior[i]);
                    }

                    int omitted = prior.Count - selected.Count;
                    var joined = string.Join("\n\n", selected.Select(m => $"{m.Role}: {m.Content}"));

                    // Long-term memory: a rolling summary of what fell out of the window,
                    // plus any older messages semantically related to this request.
                    var sections = new List<string>();

                    var summary = await _connection.InvokeAsync<string>("GetSessionSummary", sessionId, ct);
                    if (!string.IsNullOrWhiteSpace(summary))
                        sections.Add($"Summary of earlier conversation:\n{summary}");

                    var recalled = await RecallRelevantAsync(sessionId, content, 4, ct);
                    if (!string.IsNullOrWhiteSpace(recalled))
                        sections.Add(recalled);

                    sections.Add($"Recent conversation:\n{joined}");
                    sections.Add($"Current user message:\n{content}");
                    prompt = string.Join("\n\n", sections);

                    // Fold anything newly dropped into the rolling summary so it is not lost.
                    if (omitted > 0)
                    {
                        var dropped = prior.Take(omitted).ToList();
                        await UpdateSessionSummaryAsync(sessionId, dropped, summary, chatClient, ct);
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[ChatAgent] Could not load conversation history; proceeding without it.");
            }

            var assistantContent = await RunAgentTextAsync(agent, prompt, ct);
            if (string.IsNullOrEmpty(assistantContent)) assistantContent = "No text response generated by the agent.";

            _logger.LogInformation("[ChatAgent] Execution completed successfully.");
            await _connection.SendAsync("ReportWorkerResponse", sessionId, assistantContent);

            // Index this exchange so it can be recalled semantically in future turns.
            await RememberMessageAsync(sessionId, "User", content, ct);
            await RememberMessageAsync(sessionId, "Assistant", assistantContent, ct);
        }
        catch (OperationCanceledException)
        {
            // Worker shutting down or run cancelled: expected, not a failure.
            _logger.LogInformation("[ChatAgent] Run cancelled for session {Id}.", sessionId);
            try { await _connection.SendAsync("ReportWorkerProgress", sessionId, "Status", "The agent run was cancelled."); } catch {}
        }
        catch (TimeoutException tex)
        {
            _logger.LogWarning("[ChatAgent] {Message}", tex.Message);
            try { await _connection.SendAsync("ReportWorkerProgress", sessionId, "Error", "TIMEOUT: " + tex.Message); } catch {}
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[ChatAgent] Error executing agent");
            try
            {
                await _connection.SendAsync("ReportWorkerProgress", sessionId, "Error", DescribeError(ex));
            }
            catch {}
        }
    }

    /// <summary>
    /// Reads a model's context length from Ollama. Ollama sizes num_ctx from available
    /// VRAM, so the same model can have a very different effective window on another
    /// machine - which is why a prompt that fits here can overflow there.
    /// </summary>
    private async Task<int?> GetOllamaContextLengthAsync(string baseUrl, string model)
        => (await GetOllamaModelInfoAsync(baseUrl, model)).ContextLength;

    /// <summary>Reads a model's maximum context length and whether it supports thinking.</summary>
    private async Task<(int? ContextLength, bool SupportsThinking)> GetOllamaModelInfoAsync(string baseUrl, string model)
    {
        int? contextLength = null;
        bool supportsThinking = false;
        try
        {
            using var http = new HttpClient { BaseAddress = new Uri(baseUrl), Timeout = TimeSpan.FromSeconds(15) };
            using var resp = await http.PostAsJsonAsync("api/show", new { model });
            if (!resp.IsSuccessStatusCode) return (null, false);

            var json = JsonNode.Parse(await resp.Content.ReadAsStringAsync());

            if (json?["capabilities"] is JsonArray caps)
            {
                foreach (var c in caps)
                {
                    if (string.Equals(c?.GetValue<string>(), "thinking", StringComparison.OrdinalIgnoreCase))
                        supportsThinking = true;
                }
            }

            if (json?["model_info"] is JsonObject info)
            {
                foreach (var kv in info)
                {
                    if (kv.Key.EndsWith(".context_length", StringComparison.OrdinalIgnoreCase)
                        && kv.Value is JsonValue v && v.TryGetValue<int>(out var len) && len > 0)
                    {
                        contextLength = len;
                        break;
                    }
                }
            }
        }
        catch { /* fall back to the configured default */ }
        return (contextLength, supportsThinking);
    }

    /// <summary>Character budget that safely fits a context window, leaving room to reply.</summary>
    private static int BudgetForContext(int contextTokens)
    {
        // ~3.5 chars per token, and keep ~40% of the window free for the model's output.
        var chars = (int)(contextTokens * 0.6 * 3.5);
        return Math.Max(6000, chars);
    }

    private async Task<IChatClient> CreateChatClientAsync(string modelSettingName, List<ModelConfiguration> configs, SystemSettings settings)
    {
        var config = configs.FirstOrDefault(c => c.Name.Equals(modelSettingName, StringComparison.OrdinalIgnoreCase));

        string ollamaBaseUrl;
        string targetModel;

        if (config != null)
        {
            if (config.Provider.Equals("OpenAI", StringComparison.OrdinalIgnoreCase))
            {
                return new OpenAIRestChatClient(config.ApiKey ?? "", config.BaseUrl ?? "", config.ModelName);
            }
            if (config.Provider.Equals("Anthropic", StringComparison.OrdinalIgnoreCase))
            {
                return new AnthropicRestChatClient(config.ApiKey ?? "", config.BaseUrl ?? "", config.ModelName);
            }

            // Ollama provider
            ollamaBaseUrl = string.IsNullOrWhiteSpace(config.BaseUrl) ? "http://localhost:11434/" : config.BaseUrl;
            targetModel = config.ModelName;
        }
        else
        {
            // Legacy: a settings value like "Ollama:llama3.2:latest" with no matching
            // ModelConfiguration row. Treat it as an Ollama model name against the default host.
            ollamaBaseUrl = "http://localhost:11434/";
            targetModel = modelSettingName.StartsWith("Ollama:", StringComparison.OrdinalIgnoreCase)
                ? modelSettingName.Substring("Ollama:".Length)
                : modelSettingName;
        }

        if (string.IsNullOrWhiteSpace(targetModel))
        {
            throw new InvalidOperationException(
                $"No Ollama model name is configured for setting '{modelSettingName}'. Configure it in the model settings.");
        }

        // Context actually requested from Ollama: the user's MaxContextTokens setting, never
        // more than the model supports. Without an explicit num_ctx Ollama reserves the
        // model's whole window (262,144 tokens observed), which forces most of the model off
        // the GPU and onto the CPU.
        var (detectedCtx, supportsThinking) = await GetOllamaModelInfoAsync(ollamaBaseUrl, targetModel);
        int numCtx = Math.Max(4096, Math.Min(settings.MaxContextTokens, detectedCtx ?? settings.MaxContextTokens));

        var httpClient = new HttpClient(new OllamaRequestTuningHandler(
                numCtx,
                supportsThinking ? _ollamaThink : null,
                _ollamaKeepAlive))
            { BaseAddress = new Uri(ollamaBaseUrl), Timeout = Timeout.InfiniteTimeSpan };
        var ollamaClient = new OllamaApiClient(httpClient);

        // Verify the configured model is actually installed. Previously the code silently
        // substituted a hardcoded fallback model, which meant the database setting could be
        // ignored at runtime. Now we fail loudly so the configured model stays authoritative.
        List<string> localModelNames;
        try
        {
            var localModels = await ollamaClient.ListLocalModelsAsync();
            localModelNames = localModels.Select(m => m.Name).ToList();
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                $"Could not query Ollama at {ollamaBaseUrl} to verify model '{targetModel}': {ex.Message}", ex);
        }

        if (!localModelNames.Contains(targetModel))
        {
            var available = localModelNames.Count > 0 ? string.Join(", ", localModelNames) : "none";
            throw new InvalidOperationException(
                $"Configured Ollama model '{targetModel}' is not installed at {ollamaBaseUrl}. " +
                $"Install it (e.g. 'ollama pull {targetModel}') or choose an installed model. Available: {available}.");
        }

        ollamaClient.SelectedModel = targetModel;

        // Size the character budget to the num_ctx actually requested, leaving room to reply.
        int budget = BudgetForContext(numCtx);

        _logger.LogInformation(
            "Model '{Model}': max context {Max}, num_ctx {NumCtx}, think {Think}, keep_alive {KeepAlive}, {Budget} character budget per request.",
            targetModel,
            detectedCtx.HasValue ? $"{detectedCtx} tokens" : "unknown",
            numCtx,
            supportsThinking ? _ollamaThink.ToString() : "n/a",
            _ollamaKeepAlive,
            budget);

        return new ContextTrimmingChatClient(ollamaClient, budget);
    }

    // ---- Agent construction helpers -------------------------------------------------

    // Read-only inspection tools (safe for planners and reviewers).
    private static List<AITool> ReadOnlyTools(WorkspaceTools t) => new()
    {
        AIFunctionFactory.Create(t.ListFiles),
        AIFunctionFactory.Create(t.ReadFile),
        AIFunctionFactory.Create(t.SearchInFiles),
        AIFunctionFactory.Create(t.ReadReference),
    };

    // Read tools plus the ability to run build/test/git commands (for reviewers).
    private static List<AITool> InspectionTools(WorkspaceTools t)
    {
        var list = ReadOnlyTools(t);
        list.Add(AIFunctionFactory.Create(t.ExecuteCommand));
        return list;
    }

    // Full developer tool set including file mutation (for the chat + executor agents).
    private static List<AITool> FullDevTools(WorkspaceTools t)
    {
        var list = InspectionTools(t);
        list.Add(AIFunctionFactory.Create(t.WriteFile));
        list.Add(AIFunctionFactory.Create(t.EditFile));
        return list;
    }

    private ChatClientAgent CreateAgent(IChatClient client, string instructions, string name, List<AITool>? tools, SystemSettings? settings = null, Action<string>? onProgress = null, string? workspaceDir = null)
    {
        if (!string.IsNullOrEmpty(workspaceDir) && _connection != null)
        {
            // Memory is stored in the server database (keyed by folder + role), loaded once
            // before the first model call. A memory failure is logged and never stops the agent.
            var store = new CodingAgents.Worker.Agents.AgentMemoryStore(_connection);
            List<ChatMessage>? memory = null;
            async Task<List<ChatMessage>> LoadMemory(CancellationToken token)
            {
                if (memory != null) return memory;
                try { memory = await store.LoadAsync(workspaceDir, name, token); }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning(ex, "[Memory] Could not load memory for {Role}; continuing without it.", name);
                    memory = new List<ChatMessage>();
                }
                return memory;
            }

            client = new CodingAgents.Worker.Agents.PrependHistoryChatClient(client, LoadMemory);
            client = new CodingAgents.Worker.Agents.HistoryCaptureChatClient(client, async (captured, token) =>
            {
                try { await store.SaveAsync(workspaceDir, name, await LoadMemory(token), captured, token); }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning(ex, "[Memory] Could not save memory for {Role}.", name);
                }
            });
        }

        // Ensure ContextTrimmingChatClient is at the top. 
        // Wrapping twice is safe and avoids reflection to access protected properties.
        int maxChars = (settings?.MaxContextTokens ?? 32000) * 4;
        client = new ContextTrimmingChatClient(client, maxChars);

        if (settings != null)
        {
            client = new SmartLoopDetectionChatClient(client, settings.ReflectionTurnInterval, settings.MaxRepeatedToolCalls, settings.MaxConsecutiveErrors, onProgress);
        }

        if (tools is { Count: > 0 })
        {
            // Wrap so weak local models that emit tool calls as raw JSON text still work.
            client = new OllamaToolParsingChatClient(client);
            return new ChatClientAgent(client, instructions: instructions, name: name, tools: tools);
        }
        return new ChatClientAgent(client, instructions: instructions, name: name);
    }

    // Runs an agent with an overall wall-clock cap (linked to the caller's token) so a model
    // stuck repeatedly calling tools can't run forever, and returns its text output.
    /// <summary>
    /// Turns an exception into a clear, actionable message so the user can tell a network
    /// problem from a configuration problem from a model problem, instead of reading a raw
    /// exception string.
    /// </summary>
    private string DescribeError(Exception ex)
    {
        // Walk to the innermost cause; the useful detail is usually at the bottom.
        var root = ex;
        while (root.InnerException != null) root = root.InnerException;

        switch (ex)
        {
            case TimeoutException:
                return "TIMEOUT: " + ex.Message;

            case OperationCanceledException:
                return "CANCELLED: the run was stopped before it finished.";

            // Raised by CreateChatClientAsync for missing or unreachable models.
            case InvalidOperationException:
                return "CONFIGURATION: " + ex.Message;

            case HttpRequestException http:
            {
                var m = http.Message;
                var lower = m.ToLowerInvariant();
                if (m.Contains("401") || m.Contains("403") || lower.Contains("unauthorized"))
                    return "AUTHENTICATION: the AI provider rejected the API key. Check the key and base URL under Settings > Model Configurations.";
                if (m.Contains("429"))
                    return "RATE LIMIT: the AI provider is throttling requests. Wait a moment, or switch to a different model.";
                if (m.Contains("404"))
                    return "NOT FOUND: the AI provider returned 404 - the model name or base URL is likely wrong. Details: " + m;
                if (root is System.Net.Sockets.SocketException)
                    return "NETWORK: could not reach the AI model service. Check that Ollama (or your provider URL) is running and reachable. Details: " + root.Message;
                return "NETWORK: failed talking to the AI provider. Details: " + m;
            }

            case System.Net.Sockets.SocketException:
                return "NETWORK: the connection failed or was dropped. Details: " + ex.Message;

            case IOException:
                return "WORKER FILE ERROR: a file operation failed on the worker machine. Details: " + ex.Message;

            case UnauthorizedAccessException:
                return "WORKER PERMISSION: the worker is not allowed to access that path. Details: " + ex.Message;

            case Microsoft.AspNetCore.SignalR.HubException:
                return "SERVER: the server rejected the request. Details: " + ex.Message;
        }

        if (root is System.Net.Sockets.SocketException)
            return "NETWORK: the connection to the AI service or server was dropped. Details: " + root.Message;

        if (ex is AgentHaltedException) return ex.Message;

        return "UNEXPECTED (" + ex.GetType().Name + "): " + ex.Message;
    }

    // ---- Long-term memory ----------------------------------------------------------

    /// <summary>
    /// Embeds text with Ollama. Returns null when embeddings are disabled or unavailable,
    /// in which case the caller simply skips semantic recall.
    /// </summary>
    private async Task<float[]?> EmbedAsync(string text, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(_embeddingModel) || string.IsNullOrWhiteSpace(text)) return null;
        try
        {
            using var http = new HttpClient { BaseAddress = new Uri(_ollamaUrl), Timeout = TimeSpan.FromSeconds(60) };
            var payload = new { model = _embeddingModel, prompt = text.Length > 8000 ? text.Substring(0, 8000) : text };
            using var resp = await http.PostAsJsonAsync("api/embeddings", payload, ct);
            if (!resp.IsSuccessStatusCode) return null;
            var json = JsonNode.Parse(await resp.Content.ReadAsStringAsync(ct));
            if (json?["embedding"] is not JsonArray arr || arr.Count == 0) return null;
            var vec = new float[arr.Count];
            for (int i = 0; i < arr.Count; i++) vec[i] = (float)(arr[i]?.GetValue<double>() ?? 0);
            return vec;
        }
        catch (Exception ex)
        {
            _logger.LogDebug("Embedding unavailable: {Message}", ex.Message);
            return null;
        }
    }

    private static float[] ParseVector(string s)
    {
        if (string.IsNullOrEmpty(s)) return Array.Empty<float>();
        var parts = s.Split(',', StringSplitOptions.RemoveEmptyEntries);
        var v = new float[parts.Length];
        for (int i = 0; i < parts.Length; i++)
            float.TryParse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out v[i]);
        return v;
    }

    private static string FormatVector(float[] v) =>
        string.Join(",", v.Select(f => f.ToString("R", CultureInfo.InvariantCulture)));

    private static double Cosine(float[] a, float[] b)
    {
        if (a.Length == 0 || a.Length != b.Length) return 0;
        double dot = 0, na = 0, nb = 0;
        for (int i = 0; i < a.Length; i++) { dot += a[i] * b[i]; na += a[i] * a[i]; nb += b[i] * b[i]; }
        return (na == 0 || nb == 0) ? 0 : dot / (Math.Sqrt(na) * Math.Sqrt(nb));
    }

    /// <summary>Finds older messages semantically related to the current one.</summary>
    private async Task<string> RecallRelevantAsync(Guid sessionId, string query, int topK, CancellationToken ct)
    {
        if (_connection == null) return string.Empty;
        var queryVec = await EmbedAsync(query, ct);
        if (queryVec == null) return string.Empty;

        try
        {
            var stored = await _connection.InvokeAsync<List<MessageEmbeddingDto>>("GetMessageEmbeddings", sessionId, ct);
            if (stored.Count == 0) return string.Empty;

            var ranked = stored
                .Select(e => (e, score: Cosine(queryVec, ParseVector(e.Vector))))
                .Where(x => x.score > 0.5)                 // ignore weak matches
                .OrderByDescending(x => x.score)
                .Take(topK)
                .ToList();

            if (ranked.Count == 0) return string.Empty;
            var lines = ranked.Select(x => $"- ({x.e.Role}) {Shorten(x.e.Content, 500)}");
            return "Possibly relevant earlier messages:\n" + string.Join("\n", lines);
        }
        catch (Exception ex)
        {
            _logger.LogDebug("Semantic recall skipped: {Message}", ex.Message);
            return string.Empty;
        }
    }

    private static string Shorten(string text, int max) =>
        string.IsNullOrEmpty(text) || text.Length <= max ? text ?? "" : text.Substring(0, max) + "...";

    /// <summary>Stores the embedding of a message so it can be recalled later.</summary>
    private async Task RememberMessageAsync(Guid sessionId, string role, string content, CancellationToken ct)
    {
        if (_connection == null || string.IsNullOrWhiteSpace(content)) return;
        var vec = await EmbedAsync(content, ct);
        if (vec == null) return;
        try
        {
            await _connection.SendAsync("SaveMessageEmbedding", sessionId, Guid.NewGuid(), role,
                Shorten(content, 4000), FormatVector(vec), ct);
        }
        catch (Exception ex)
        {
            _logger.LogDebug("Could not store embedding: {Message}", ex.Message);
        }
    }

    /// <summary>
    /// Condenses the part of a conversation that has aged out of the context window into a
    /// rolling summary, so older detail is retained instead of simply dropping off.
    /// </summary>
    private async Task UpdateSessionSummaryAsync(Guid sessionId, List<PersistedMessage> dropped,
                                                 string previousSummary, IChatClient client, CancellationToken ct)
    {
        if (_connection == null || dropped.Count == 0) return;
        try
        {
            var transcript = string.Join("\n", dropped.Select(m => $"{m.Role}: {Shorten(m.Content, 1000)}"));
            var instructions = SummarizerAgent.Instructions;
            var agent = CreateAgent(client, instructions, "Summarizer", null);
            var prompt = $"Previous summary:\n{(string.IsNullOrWhiteSpace(previousSummary) ? "(none)" : previousSummary)}\n\nNew messages:\n{transcript}";
            var summary = await RunAgentTextAsync(agent, prompt, ct);
            if (!string.IsNullOrWhiteSpace(summary))
            {
                await _connection.SendAsync("SaveSessionSummary", sessionId, Shorten(summary, 6000),
                    dropped.Last().Timestamp, ct);
                _logger.LogInformation("[Memory] Session summary updated ({Count} messages folded in).", dropped.Count);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug("Summary update skipped: {Message}", ex.Message);
        }
    }

    /// <summary>
    /// True when a command explicitly asks its agent to look at existing files or code.
    /// The Analyst and Engineer are given inspection tools only in that case; by default
    /// they work purely from the text they were handed.
    /// </summary>
    /// <summary>
    /// Removes fenced code blocks from analysis output. The Analyst is told not to write
    /// code, but models frequently do anyway; stripping it deterministically keeps
    /// implementation decisions with the Engineer instead of leaking upstream.
    /// </summary>
    private static string StripCodeBlocks(string text, out int removed)
    {
        removed = 0;
        if (string.IsNullOrEmpty(text) || !text.Contains("```")) return text;

        // A local is required because an out parameter cannot be captured in a lambda.
        int count = 0;
        var cleaned = Regex.Replace(text, @"```[\s\S]*?```", _ =>
        {
            count++;
            return "*(implementation detail removed - the Software Engineer decides how this is built)*";
        });

        // An unterminated final fence would otherwise leave a dangling block.
        int stray = cleaned.IndexOf("```", StringComparison.Ordinal);
        if (stray >= 0)
        {
            count++;
            cleaned = cleaned.Substring(0, stray).TrimEnd();
        }

        removed = count;
        return cleaned;
    }

    private static bool RequestsCodeInspection(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        var t = text.ToLowerInvariant();

        string[] phrases =
        {
            "existing code", "existing codebase", "the codebase", "current code",
            "read the file", "read file", "check the file", "check the code",
            "look at the file", "look at the code", "inspect the", "review the code",
            "review the existing", "in the repository", "in the repo", "the solution",
            "the project files", "already implemented", "refactor", "existing project"
        };
        if (phrases.Any(t.Contains)) return true;

        // An explicit file name / path is also a request to go and look at it.
        return Regex.IsMatch(text, @"\b[\w\-/\.]+\.(cs|razor|json|js|ts|html|css|xml|sql|md|py|java|cshtml)\b",
                             RegexOptions.IgnoreCase);
    }

    // Runs an agent. The execution continues until the agent yields a final text result
    // (meaning it stops calling tools), or is aborted by the smart loop limits.
    // All turns run in one session. Previously each retry called RunAsync without a
    // session, which starts a brand-new conversation: the model was asked why its "previous
    // response" was empty while no longer seeing the task at all.
    private async Task<string> RunAgentTextAsync(ChatClientAgent agent, string prompt, CancellationToken ct, AgentSession? session = null)
    {
        if (string.IsNullOrWhiteSpace(prompt)) prompt = "(No text provided)";
        session ??= await agent.CreateSessionAsync(ct);
        var response = await agent.RunAsync(prompt, session, cancellationToken: ct);
        string text = response.Text ?? "";

        int emptyRetries = 0;
        while (string.IsNullOrWhiteSpace(text) && emptyRetries < 2)
        {
            emptyRetries++;
            response = await agent.RunAsync("Your previous response was empty. Give your answer now as text, or state plainly that you are stuck and why.", session, cancellationToken: ct);
            text = response.Text ?? "";
        }

        return text;
    }

    // Captures a reviewer's structured verdict submitted via the SubmitVerdict tool.
    private sealed class VerdictBox
    {
        public bool? Approved;
        public string Summary = "";
    }

    // Runs a reviewer agent that can inspect the workspace and must submit a structured
    // verdict. Falls back to the legacy [APPROVED] sentinel if the model answers in prose.
    private async Task<(bool approved, string text)> RunReviewerAsync(
        IChatClient client, string instructions, string name,
        WorkspaceTools tools, string prompt, string workspaceDir, CancellationToken ct)
    {
        var verdict = new VerdictBox();

        var reviewTools = InspectionTools(tools);
        reviewTools.Add(AIFunctionFactory.Create(
            (bool approved, string summary) =>
            {
                verdict.Approved = approved;
                verdict.Summary = summary ?? "";
                return "Verdict recorded.";
            },
            "SubmitVerdict",
            "Call this exactly once, after you have inspected the actual changes, to record your final decision. Set approved=true only if the code is acceptable as-is; set approved=false if any changes are required. Put a brief explanation in summary."));

        var agent = CreateAgent(client, instructions, name, reviewTools, null, null, workspaceDir);
        string text = await RunAgentTextAsync(agent, prompt, ct);
        if (!string.IsNullOrWhiteSpace(verdict.Summary))
        {
            text = string.IsNullOrWhiteSpace(text) ? verdict.Summary : $"{verdict.Summary}\n\n{text}";
        }

        // Prefer the structured verdict; only fall back to sentinel parsing (requiring an
        // explicit approval that isn't contradicted by an issues flag) if the tool wasn't called.
        bool approved = verdict.Approved
            ?? (text.Contains("[APPROVED]") && !text.Contains("[ISSUES_FOUND]"));

        return (approved, text);
    }

    /// <summary>
    /// The Executor gets the reviewers' comments word for word next to the Engineer's
    /// instruction. Before, it only got the Engineer's rewrite, which could drop items.
    /// </summary>
    internal static string WithReviewerComments(string engineerInstruction, string reviewerComments) =>
        string.IsNullOrWhiteSpace(reviewerComments)
            ? engineerInstruction
            : $"{engineerInstruction}\n\n" +
              "REVIEWER COMMENTS (verbatim). Every one of these must be resolved in the code; the reviewers will check each:\n" +
              reviewerComments;

    /// <summary>
    /// From the second round on, a reviewer first checks its own previous comments one by one,
    /// and may raise new issues only if they block the task, so the target stops moving.
    /// </summary>
    internal static string WithPreviousComments(string reviewPrompt, string previousComments) =>
        string.IsNullOrWhiteSpace(previousComments)
            ? reviewPrompt
            : $"{reviewPrompt}\n\n" +
              "YOUR COMMENTS FROM THE PREVIOUS ROUND:\n" + previousComments + "\n\n" +
              "First check each of those comments against the current code and state for each: RESOLVED or NOT RESOLVED, with the evidence (file and line, or the build/test output). " +
              "Approve (approved=true) if every comment is resolved and the build and tests pass. " +
              "Raise a NEW issue only if it blocks the task (a build or test failure, a missing requirement, a real bug); do not add style or preference comments in this round.";

    private static bool IsRealPlan(string? plan, string placeholder) =>
        !string.IsNullOrWhiteSpace(plan) && plan != placeholder;

    // Wording that names the step outright. A match is taken as certain (100%), so no model
    // call is spent on it.
    private static readonly (string Stage, Regex Pattern)[] ExplicitStagePatterns =
    {
        (WorkflowStartStage.Analyst,  new Regex(@"\b(start over|from scratch|re-?plan|redo the (plan|analysis)|(start|begin|restart) (from|with|at) (the )?(beginning|analys\w*|analyst))\b", RegexOptions.IgnoreCase)),
        (WorkflowStartStage.Engineer, new Regex(@"\b(start|begin|restart|resume|continue|redo|go back|jump)\b.{0,25}\b(engineer\w*|engineering)\b", RegexOptions.IgnoreCase)),
        (WorkflowStartStage.Executor, new Regex(@"\b(start|begin|restart|resume|continue|redo|go|jump)\b.{0,25}\b(execut\w*|implementation|implementing)\b|\bskip (the )?(plan\w*|analys\w*)\b", RegexOptions.IgnoreCase)),
        (WorkflowStartStage.Review,   new Regex(@"\b(only|just)\b.{0,15}\breview\w*\b|\b(start|begin|restart|resume|go|jump)\b.{0,25}\breview\w*\b", RegexOptions.IgnoreCase)),
    };

    /// <summary>The step named outright in a follow-up ("start from the execution step"), or null.</summary>
    internal static string? MatchExplicitStage(string followUp) =>
        ExplicitStagePatterns.FirstOrDefault(p => p.Pattern.IsMatch(followUp)).Stage;

    // Answers from the UI for a follow-up whose start step needs the user's confirmation.
    private readonly ConcurrentDictionary<Guid, TaskCompletionSource<string>> _stageWaiters = new();

    /// <summary>
    /// Picks the step a follow-up starts from. An explicit pick from the UI is used as-is.
    /// "Auto" uses explicit wording first, then asks the chat model; below the confidence
    /// threshold, or when the guess needs a plan that doesn't exist, the user is asked.
    /// Returns the step and the instruction to pass on (the follow-up text).
    /// </summary>
    private async Task<(string Stage, string Instruction)> ChooseFollowUpStageAsync(
        Guid workflowId, string followUp, string requested, bool hasAnalyst, bool hasEngineer,
        SystemSettings settings, List<ModelConfiguration> configs, CancellationToken ct)
    {
        string stage;
        string instruction = followUp;

        // Acknowledge at once, so the log shows the worker has the follow-up even while a
        // slow model is still classifying it.
        await _connection!.SendAsync("ReportWorkflowLog", workflowId, "System",
            "📨 Worker received the follow-up. Choosing the step to start from...", ct);

        if (Array.IndexOf(WorkflowStartStage.Explicit, requested) >= 0)
        {
            stage = requested;
            await _connection!.SendAsync("ReportWorkflowLog", workflowId, "System", $"🧭 Starting the follow-up from the {stage} step (chosen by you).", ct);
        }
        else
        {
            int confidence;
            string reason;
            var match = ExplicitStagePatterns.FirstOrDefault(p => p.Pattern.IsMatch(followUp));
            if (match.Stage != null)
            {
                (stage, confidence, reason) = (match.Stage, 100, $"the message says \"{match.Pattern.Match(followUp).Value}\"");
            }
            else
            {
                (stage, confidence, reason, instruction) = await DetectFollowUpStageWithModelAsync(followUp, hasAnalyst, hasEngineer, settings, configs, ct);
            }

            if (!PrerequisitesMet(stage, hasAnalyst, hasEngineer))
            {
                reason += $"; but there is no saved plan to start from the {stage} step";
                confidence = 0;
            }

            if (confidence >= WorkflowStartStage.AutoConfidenceThreshold)
            {
                await _connection!.SendAsync("ReportWorkflowLog", workflowId, "System",
                    $"🧭 Starting the follow-up from the {stage} step ({confidence}% sure: {reason}).", ct);
            }
            else
            {
                stage = await AskUserForStageAsync(workflowId, stage, confidence, reason, ct);
                instruction = followUp;
            }
        }

        // A step can only start if the plans before it exist; fall back to the earliest step that can.
        if (!PrerequisitesMet(stage, hasAnalyst, hasEngineer))
        {
            string fallback = hasAnalyst ? WorkflowStartStage.Engineer : WorkflowStartStage.Analyst;
            await _connection!.SendAsync("ReportWorkflowLog", workflowId, "System",
                $"⚠️ Cannot start from the {stage} step: the plan it needs was never saved. Starting from the {fallback} step instead.", ct);
            stage = fallback;
        }

        string reused = stage switch
        {
            WorkflowStartStage.Engineer => "reusing the saved Analyst plan",
            WorkflowStartStage.Executor => "reusing the saved Analyst and Engineer plans",
            WorkflowStartStage.Review => "reusing the saved plans and reviewing the current code first",
            _ => "planning again from the start",
        };
        await _connection!.SendAsync("ReportWorkflowLog", workflowId, "System", $"▶️ Follow-up runs from the {stage} step, {reused}.", ct);
        return (stage, string.IsNullOrWhiteSpace(instruction) ? followUp : instruction);
    }

    internal static bool PrerequisitesMet(string stage, bool hasAnalyst, bool hasEngineer) => stage switch
    {
        WorkflowStartStage.Analyst => true,
        WorkflowStartStage.Engineer => hasAnalyst,
        WorkflowStartStage.Executor or WorkflowStartStage.Review => hasAnalyst && hasEngineer,
        _ => false,
    };

    /// <summary>One short model call that classifies the follow-up. Any failure means 0% (ask the user).</summary>
    private async Task<(string Stage, int Confidence, string Reason, string Instruction)> DetectFollowUpStageWithModelAsync(
        string followUp, bool hasAnalyst, bool hasEngineer, SystemSettings settings, List<ModelConfiguration> configs, CancellationToken ct)
    {
        const string system =
            "You route a user's follow-up message for a software team pipeline: Analyst (writes requirements) -> Engineer (writes the implementation plan) -> Executor (writes code) -> Review (reviewers check the code).\n" +
            "Pick the step the follow-up should START from:\n" +
            "- Analyst: the goal or requirements change, or the user wants to start over.\n" +
            "- Engineer: requirements stay; the technical approach or plan must change.\n" +
            "- Executor: plans stay; the code must be written, continued, fixed or changed.\n" +
            "- Review: nothing should be written; only check the existing code.\n" +
            "Reply with ONLY this JSON, no other text: {\"stage\":\"Analyst|Engineer|Executor|Review\",\"confidence\":0-100,\"reason\":\"short reason\",\"instruction\":\"the follow-up with any wording about which step to start from removed\"}";

        string user = $"Saved plans: Analyst plan {(hasAnalyst ? "exists" : "missing")}, Engineer plan {(hasEngineer ? "exists" : "missing")}.\nFollow-up message:\n{followUp}";

        foreach (var modelSetting in new[] { settings.ChatModel, settings.EngineerModel }.Where(m => !string.IsNullOrWhiteSpace(m)).Distinct())
        {
            try
            {
                var client = await CreateChatClientAsync(modelSetting, configs, settings);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromMinutes(3));
                var response = await client.GetResponseAsync(
                    new List<ChatMessage> { new(ChatRole.System, system), new(ChatRole.User, user) },
                    cancellationToken: timeout.Token);

                var jsonText = Regex.Match(response.Text ?? "", @"\{[\s\S]*\}").Value;
                if (JsonNode.Parse(jsonText) is not JsonObject o) continue;

                string stage = o["stage"]?.GetValue<string>() ?? "";
                if (Array.IndexOf(WorkflowStartStage.Explicit, stage) < 0) continue;
                int confidence = o["confidence"] is JsonValue cv && cv.TryGetValue<int>(out var c) ? Math.Clamp(c, 0, 100) : 0;
                string reason = o["reason"]?.GetValue<string>() ?? "no reason given";
                string instruction = o["instruction"]?.GetValue<string>() ?? followUp;
                return (stage, confidence, reason, instruction);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[Workflow] Follow-up step detection failed with model '{Model}'", modelSetting);
            }
        }
        return (WorkflowStartStage.Analyst, 0, "the model could not classify the message", followUp);
    }

    /// <summary>Shows the best guess in the UI and waits for the user to pick the step.</summary>
    private async Task<string> AskUserForStageAsync(Guid workflowId, string guess, int confidence, string reason, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        _stageWaiters[workflowId] = tcs;
        try
        {
            await _connection!.SendAsync("ReportWorkflowUpdate", workflowId, null, null, WorkflowStartStage.AwaitingConfirmationStatus, null, ct);
            await _connection.SendAsync("ReportWorkflowLog", workflowId, "System",
                $"{WorkflowStartStage.ConfirmationLogPrefix} Best guess: {guess} ({confidence}% sure, below {WorkflowStartStage.AutoConfidenceThreshold}%). Reason: {reason}. Pick the step to continue.", ct);

            using var reg = ct.Register(() => tcs.TrySetCanceled());
            string chosen = await tcs.Task;
            await _connection.SendAsync("ReportWorkflowUpdate", workflowId, null, null, "Executing", null, ct);
            await _connection.SendAsync("ReportWorkflowLog", workflowId, "System", $"🧭 You chose to start from the {chosen} step.", ct);
            return chosen;
        }
        finally
        {
            _stageWaiters.TryRemove(workflowId, out _);
        }
    }

    // Wraps a workflow run in its own cancellation source (linked to shutdown) so a user
    // Stop request can cancel this specific pipeline, and cleans it up when finished.
    private void StartWorkflowRun(Guid workflowId, string task, string workspacePath,
                                 string existingAnalystPlan, string existingEngineerPlan, CancellationToken stoppingToken,
                                 string followUp = "", string startStage = "")
    {
        // Cancel any prior in-flight run for the same workflow so a follow-up or re-dispatch
        // doesn't spawn a duplicate concurrent pipeline.
        if (_runningWorkflows.TryGetValue(workflowId, out var prev))
        {
            try { prev.Cancel(); } catch { /* already disposed */ }
        }

        var cts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        _runningWorkflows[workflowId] = cts;
        _ = Task.Run(async () =>
        {
            try
            {
                await RunWorkflowPipelineAsync(workflowId, task, workspacePath, existingAnalystPlan, existingEngineerPlan, cts.Token, followUp, startStage);
            }
            finally
            {
                if (_runningWorkflows.TryGetValue(workflowId, out var existing) && existing == cts)
                {
                    _runningWorkflows.TryRemove(workflowId, out _);
                }
                cts.Dispose();
            }
        }, stoppingToken);
    }

    private async Task RunWorkflowPipelineAsync(Guid workflowId, string originalTask, string workspacePath,
                                               string existingAnalystPlan, string existingEngineerPlan, CancellationToken ct,
                                               string followUp = "", string startStage = "")
    {
        if (_connection == null) return;
        // Files written after this moment are what this run produced.
        var runStartedUtc = DateTime.UtcNow;
        _logger.LogInformation("[Workflow] Received execution request for Workflow {Id}", workflowId);
        _runContext.Value = new RunContext(workflowId, true);

        // All agents in this workflow share one isolated working folder so the executor's
        // changes are visible to the reviewers. Honor a user-chosen folder if provided,
        // otherwise use the default per-workflow folder.
        string workspaceDir;
        if (string.IsNullOrWhiteSpace(workspacePath))
        {
            workspaceDir = GetTaskWorkspace("workflow", workflowId);
        }
        else
        {
            workspaceDir = Path.GetFullPath(workspacePath);
            Directory.CreateDirectory(workspaceDir);
        }

        // A brand-new project has nothing to inspect. Detect that up front so the team is
        // told to design from scratch instead of being sent to analyse code that isn't there.
        bool isNewProject;
        try
        {
            isNewProject = !Directory.EnumerateFileSystemEntries(workspaceDir)
                .Any(e => !Path.GetFileName(e).StartsWith("."));
        }
        catch { isNewProject = true; }

        // Report the resolved working directory so the UI can show where the team is working.
        await _connection.SendAsync("ReportWorkflowWorkspace", workflowId, workspaceDir);
        if (isNewProject)
        {
            await _connection.SendAsync("ReportWorkflowLog", workflowId, "System",
                "The working folder is empty, so this is treated as a new project: the team will design it from scratch rather than analyse existing code.");
        }
        await _connection.SendAsync("ReportWorkflowLog", workflowId, "System", $"📁 Working directory: {workspaceDir}");

        // Builds a workspace tool set whose progress is streamed to the workflow log
        // under the given stage label.
        WorkspaceTools MakeTools(string stage)
        {
            var t = new WorkspaceTools(workspaceDir);
            t.OnProgress += async (type, info) =>
            {
                try { await _connection!.SendAsync("ReportWorkflowLog", workflowId, stage, $"[{type}] {info}"); }
                catch { /* logging best effort */ }
            };
            return t;
        }

        try
        {
            var settings = await _connection.InvokeAsync<SystemSettings>("GetSettings", ct);
            var modelConfigs = await _connection.InvokeAsync<List<ModelConfiguration>>("GetModelConfigurations", ct);

            // Follow-up: decide which step to start from, then keep the saved plans of the
            // steps before it. The follow-up never replaces the original task; it is added.
            string engineerExtra = "", executorExtra = "";
            bool skipFirstExecution = false;
            if (!string.IsNullOrWhiteSpace(followUp))
            {
                bool hasAnalyst = IsRealPlan(existingAnalystPlan, "No design plan generated.");
                bool hasEngineer = IsRealPlan(existingEngineerPlan, "No optimized prompt generated.");

                var (stage, instruction) = await ChooseFollowUpStageAsync(
                    workflowId, followUp, startStage, hasAnalyst, hasEngineer, settings, modelConfigs, ct);

                originalTask = $"{originalTask}\n\nFollow-up instruction from the user:\n{followUp}";
                switch (stage)
                {
                    case WorkflowStartStage.Analyst:
                        existingAnalystPlan = existingEngineerPlan = "";
                        break;
                    case WorkflowStartStage.Engineer:
                        existingEngineerPlan = "";
                        engineerExtra = instruction;
                        break;
                    case WorkflowStartStage.Executor:
                        executorExtra = instruction;
                        break;
                    case WorkflowStartStage.Review:
                        skipFirstExecution = true;
                        break;
                }
            }

            // 1. Analyst Phase — now able to actually inspect the codebase.
            // A resumed workflow reuses the plan already stored in the database instead of
            // paying for the whole analysis again.
            string analystPlan;
            if (!string.IsNullOrWhiteSpace(existingAnalystPlan) && existingAnalystPlan != "No design plan generated.")
            {
                analystPlan = existingAnalystPlan;
                await _connection.SendAsync("ReportWorkflowLog", workflowId, "Analyst",
                    "Resuming: reusing the System Analyst's existing plan.");
            }
            else
            {
            await _connection.SendAsync("ReportWorkflowLog", workflowId, "Analyst", "System Analyst: Starting request analysis and design planning...");

            // The Analyst works from the user's written requirements only. It is handed
            // inspection tools solely when the user explicitly asked for existing code to
            // be examined, so it cannot go hunting for files by default.
            bool analystMayInspect = RequestsCodeInspection(originalTask);

            var analystInstructions = SystemAnalystAgent.Instructions(analystMayInspect);

            var analystTools = MakeTools("Analyst");
            var analystClient = await CreateChatClientAsync(settings.AnalystModel, modelConfigs, settings);
            // With nothing on disk, inspection tools only invite pointless calls.
            var analystAgent = CreateAgent(analystClient, analystInstructions, "SystemAnalyst",
                analystMayInspect ? ReadOnlyTools(analystTools) : null, null, null, workspaceDir);
            analystPlan = await RunAgentTextAsync(analystAgent, originalTask, ct);
            if (string.IsNullOrEmpty(analystPlan)) analystPlan = "No design plan generated.";

            // Enforce the "no code" rule rather than trusting the model to honour it.
            analystPlan = StripCodeBlocks(analystPlan, out int strippedBlocks);
            if (strippedBlocks > 0)
            {
                await _connection.SendAsync("ReportWorkflowLog", workflowId, "Analyst",
                    $"Removed {strippedBlocks} code block(s) from the analysis - the analyst must produce requirements, not implementation.");
            }

            await _connection.SendAsync("ReportWorkflowUpdate", workflowId, analystPlan, null, "Executing", null);
            await _connection.SendAsync("ReportWorkflowLog", workflowId, "Analyst", $"System Analyst Completed Plan:\n{analystPlan}");
            }

            // 2. Engineer Review Phase — can verify the plan against real code.
            string engineerPlan;
            var engineerClientShared = await CreateChatClientAsync(settings.EngineerModel, modelConfigs, settings);
            if (!string.IsNullOrWhiteSpace(existingEngineerPlan) && existingEngineerPlan != "No optimized prompt generated.")
            {
                engineerPlan = existingEngineerPlan;
                await _connection.SendAsync("ReportWorkflowLog", workflowId, "Engineer",
                    "Resuming: reusing the Software Engineer's existing optimized prompt.");
            }
            else
            {
            await _connection.SendAsync("ReportWorkflowLog", workflowId, "Engineer", "Software Engineer: Reviewing analyst plan and optimizing prompt for best practices...");

            // The Engineer works from the Analyst's technical requirements only - not from
            // the user's original prompt - and inspects code only if the Analyst asked for it.
            bool engineerMayInspect = RequestsCodeInspection(analystPlan);

            var engineerInstructions = SoftwareEngineerAgent.Instructions(engineerMayInspect);

            var engineerAgent = CreateAgent(engineerClientShared, engineerInstructions, "SoftwareEngineer",
                engineerMayInspect ? ReadOnlyTools(MakeTools("Engineer")) : null, null, null, workspaceDir);
            string engineerInput = $"Technical requirements from the System Analyst:\n{analystPlan}";
            if (!string.IsNullOrWhiteSpace(engineerExtra))
                engineerInput += $"\n\nAdditional instruction from the user (takes priority over the requirements above):\n{engineerExtra}";
            engineerPlan = await RunAgentTextAsync(engineerAgent, engineerInput, ct);
            if (string.IsNullOrEmpty(engineerPlan)) engineerPlan = "No optimized prompt generated.";

            await _connection.SendAsync("ReportWorkflowUpdate", workflowId, analystPlan, engineerPlan, "Executing", null);
            await _connection.SendAsync("ReportWorkflowLog", workflowId, "Engineer", $"Software Engineer Completed Optimized Prompt:\n{engineerPlan}");
            }

            // Loop State Initialization
            int iteration = 0;
            bool isApproved = false;
            // Everything the executor produced across all iterations, used to make sure a
            // workflow cannot report success without having built anything.
            var producedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            bool executedThisRun = false;
            // The reviewers' latest unresolved comments, shown when the user must decide.
            string openReviewComments = "";
            // Each reviewer's comments from the previous round. Without them every round was a
            // fresh review, so reviewers could raise different issues each time.
            string previousDnComments = "", previousArchComments = "";
            string currentInstruction = string.IsNullOrWhiteSpace(executorExtra)
                ? engineerPlan
                : $"{engineerPlan}\n\nAdditional instruction from the user (takes priority over the plan above):\n{executorExtra}";

            while (!isApproved)
            {
                if (iteration >= settings.MaxReviewIterations)
                {
                    await _connection.SendAsync("ReportWorkflowUpdate", workflowId, analystPlan, engineerPlan, "AwaitingRetryConfirmation", settings.DefaultExecutor);
                    await _connection.SendAsync("ReportWorkflowLog", workflowId, "System",
                        "Reviewers still have comments after the maximum iterations. Waiting for your decision: retry, or accept the current version as-is." +
                        (string.IsNullOrWhiteSpace(openReviewComments) ? "" : $"\n\nOpen review comments:\n{openReviewComments}"));

                    // RunContinuationsAsynchronously is essential. Without it the remainder of
                    // this pipeline resumes inline on the SignalR dispatch thread when the
                    // answer arrives, blocking the connection's message pump so its own
                    // SendAsync calls never complete - the workflow appears to hang.
                    var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    _retryWaiters[workflowId] = tcs;

                    bool shouldRetry;
                    try
                    {
                        using var reg = ct.Register(() => tcs.TrySetCanceled());
                        shouldRetry = await tcs.Task;
                    }
                    finally
                    {
                        _retryWaiters.TryRemove(workflowId, out _);
                    }

                    if (!shouldRetry)
                    {
                        // Accept the latest version regardless of outstanding review comments.
                        isApproved = true;
                        await _connection.SendAsync("ReportWorkflowLog", workflowId, "System",
                            "User accepted the current version. Remaining review comments were waived.");
                        break;
                    }

                    // Grant a fresh batch of iterations rather than a single extra pass.
                    settings.MaxReviewIterations += 3;
                    await _connection.SendAsync("ReportWorkflowLog", workflowId, "System",
                        $"User chose to retry. Granting 3 more iterations (up to {settings.MaxReviewIterations}).");
                }

                ct.ThrowIfCancellationRequested();
                iteration++;
                await _connection.SendAsync("ReportWorkflowUpdate", workflowId, analystPlan, engineerPlan, $"Applying Fixes (Iteration {iteration})", settings.DefaultExecutor);

                // The Claude Code usage limit is checked only when this step is about to run
                // Claude Code; other executors never touch Claude.
                if (settings.DefaultExecutor == "ClaudeCode" && !skipFirstExecution
                    && GetClaudeLimitResetUtc() is DateTime resetUtc)
                {
                    await _connection.SendAsync("ReportWorkflowUpdate", workflowId, analystPlan, engineerPlan, "Queued", settings.DefaultExecutor);
                    await _connection.SendAsync("ReportWorkflowLog", workflowId, "Queue",
                        $"⚠️ Claude Code usage limit active until about {resetUtc.ToLocalTime():HH:mm}. The task is queued and resumes automatically then.");
                    ResumeQueueAt(resetUtc);
                    return;
                }

                // 3. Executor Runs the Instruction
                IReadOnlyCollection<string> changedFiles = Array.Empty<string>();
                if (skipFirstExecution)
                {
                    // Follow-up asked to review the current code only.
                    skipFirstExecution = false;
                    await _connection.SendAsync("ReportWorkflowLog", workflowId, "Executor",
                        "Skipping execution for this pass: the follow-up asked to review the current code.");
                }
                else
                {
                executedThisRun = true;
                await _connection.SendAsync("ReportWorkflowLog", workflowId, "Executor", $"Starting Execution (Iteration {iteration})...");
                if (settings.DefaultExecutor == "ClaudeCode")
                {
                    await RunClaudeCodeAsync(workflowId, currentInstruction, workspaceDir, ct);
                }
                else if (settings.DefaultExecutor == "ClaudeOllama")
                {
                    var ollamaModel = ResolveOllamaModelName(settings.ExecutorModel, modelConfigs);
                    await RunClaudeCodeAsync(workflowId, currentInstruction, workspaceDir, ct, ollamaModel);
                }
                else
                {
                    var execClient = await CreateChatClientAsync(settings.ExecutorModel, modelConfigs, settings);
                    changedFiles = await RunAntigravityAsync(workflowId, currentInstruction, execClient, workspaceDir, settings, ct);

                    // Nothing on disk after the reminders: reviewing would only spend two more
                    // long model runs on unchanged code, so stop here with the real reason.
                    if (changedFiles.Count == 0)
                    {
                        await _connection.SendAsync("ReportWorkflowUpdate", workflowId, analystPlan, engineerPlan, "Failed", settings.DefaultExecutor);
                        await _connection.SendAsync("ReportWorkflowLog", workflowId, "Error",
                            $"❌ Stopped: the Executor wrote no files in iteration {iteration}, even after 2 reminders. " +
                            "Whatever its messages say, nothing was created on disk. The executor model is not calling the WriteFile/EditFile tools; " +
                            "choose a different Executor model in Settings, or send a follow-up starting from the Executor step to try again.");
                        return;
                    }
                }
                foreach (var f in changedFiles) producedFiles.Add(f);
                await _connection.SendAsync("ReportWorkflowLog", workflowId, "Executor",
                    $"✅ Execution completed for Iteration {iteration}. Files written: {(changedFiles.Count > 0 ? string.Join(", ", changedFiles.Take(20)) : "not reported by this executor")}. Starting Code Review...");
                }

                // 4. Code Review Phase — reviewers can now inspect the real changes.
                await _connection.SendAsync("ReportWorkflowUpdate", workflowId, analystPlan, engineerPlan, $"Reviewing (Iteration {iteration})", settings.DefaultExecutor);

                string changeContext = changedFiles.Count > 0
                    ? (isNewProject
                        ? $"This is a NEW project built from scratch. The executor created these files:\n{string.Join("\n", changedFiles)}"
                        : $"The executor reported changes to these files:\n{string.Join("\n", changedFiles)}")
                    : "The executor may have changed files in the workspace (exact list unavailable).";
                string reviewPrompt =
                    $"{changeContext}\n\n" +
                    "Inspect the ACTUAL current code using ListFiles, ReadFile, and SearchInFiles. " +
                    "You MUST verify it by running the build and the tests via ExecuteCommand (for .NET: 'dotnet build' then 'dotnet test'; use the project's own test command otherwise). " +
                    "A build error or ANY failing test means approved=false: name the failing test and its error message in your summary. Do not approve code you have not built and tested. " +
                    $"Then review the changes for this task:\n{originalTask}\n\n" +
                    "When finished, call SubmitVerdict with your decision.";

                var reviewTools = MakeTools("Engineer");

                string dotNetInstructions = ReviewerAgents.DotNetInstructions;

                var dnClient = await CreateChatClientAsync(settings.DotNetReviewerModel, modelConfigs, settings);
                var (dnApproved, dnText) = await RunReviewerAsync(dnClient, dotNetInstructions, "DotNetReviewer", reviewTools,
                    WithPreviousComments(reviewPrompt, previousDnComments), workspaceDir, ct);
                await _connection.SendAsync("ReportWorkflowLog", workflowId, "Engineer", $"DotNetReviewer ({(dnApproved ? "APPROVED" : "ISSUES")}):\n{dnText}");

                string archInstructions = ReviewerAgents.ArchitectInstructions;

                var archClient = await CreateChatClientAsync(settings.ArchitectReviewerModel, modelConfigs, settings);
                var (archApproved, archText) = await RunReviewerAsync(archClient, archInstructions, "ArchitectureReviewer", reviewTools,
                    WithPreviousComments(reviewPrompt, previousArchComments), workspaceDir, ct);
                previousDnComments = dnApproved ? "" : dnText;
                previousArchComments = archApproved ? "" : archText;
                openReviewComments = string.Join("\n\n", new[]
                {
                    dnApproved ? null : $".NET reviewer:\n{dnText}",
                    archApproved ? null : $"Architect reviewer:\n{archText}",
                }.Where(t => t != null));
                await _connection.SendAsync("ReportWorkflowLog", workflowId, "Engineer", $"ArchitectureReviewer ({(archApproved ? "APPROVED" : "ISSUES")}):\n{archText}");

                if (dnApproved && archApproved)
                {
                    isApproved = true;
                    await _connection.SendAsync("ReportWorkflowLog", workflowId, "System", "🎉 Both reviewers approved the code! Workflow consensus reached.");
                    break;
                }

                // 5. Validation Phase
                await _connection.SendAsync("ReportWorkflowUpdate", workflowId, analystPlan, engineerPlan, $"Validating (Iteration {iteration})", settings.DefaultExecutor);
                await _connection.SendAsync("ReportWorkflowLog", workflowId, "Engineer", "Software Engineer is validating the reported issues...");

                string validationInstructions = SoftwareEngineerAgent.ValidationInstructions;

                var validationAgent = CreateAgent(engineerClientShared, validationInstructions, "SoftwareEngineer", ReadOnlyTools(MakeTools("Engineer")), settings, null, workspaceDir);
                string validationText = await RunAgentTextAsync(validationAgent, $"Issues reported by reviewers:\n.NET Reviewer:\n{dnText}\n\nArchitect:\n{archText}", ct);

                await _connection.SendAsync("ReportWorkflowLog", workflowId, "Engineer", $"Validation Result:\n{validationText}");

                if (validationText.Contains("[REFUSED]"))
                {
                    // 6. Refusal Assessment
                    await _connection.SendAsync("ReportWorkflowLog", workflowId, "System", "Engineer refused the issues. Asking Reviewers to assess the refusal...");
                    string refusalAssessment = $"The Software Engineer refused your issues for this reason:\n{validationText}\nDo you accept this refusal and drop the issue? Output [ACCEPTED_REFUSAL] or [REJECTED_REFUSAL].";

                    var dnRefusalAgent = CreateAgent(dnClient, dotNetInstructions, "DotNetReviewer", ReadOnlyTools(reviewTools), settings, null, workspaceDir);
                    string dnRefusalText = await RunAgentTextAsync(dnRefusalAgent, refusalAssessment, ct);
                    await _connection.SendAsync("ReportWorkflowLog", workflowId, "Engineer", $"DotNetReviewer on Refusal: {dnRefusalText}");

                    var archRefusalAgent = CreateAgent(archClient, archInstructions, "ArchitectureReviewer", ReadOnlyTools(reviewTools), settings, null, workspaceDir);
                    string archRefusalText = await RunAgentTextAsync(archRefusalAgent, refusalAssessment, ct);
                    await _connection.SendAsync("ReportWorkflowLog", workflowId, "Engineer", $"ArchitectureReviewer on Refusal: {archRefusalText}");

                    // Both reviewers must agree to drop their objection - one accepting is
                    // not consensus. And accepting a refusal only withdraws the objection;
                    // whether the work is actually finished is verified separately below.
                    if (dnRefusalText.Contains("[ACCEPTED_REFUSAL]") && archRefusalText.Contains("[ACCEPTED_REFUSAL]"))
                    {
                        isApproved = true;
                        await _connection.SendAsync("ReportWorkflowLog", workflowId, "System", "Both reviewers withdrew their objections.");
                        break;
                    }
                    else
                    {
                        await _connection.SendAsync("ReportWorkflowLog", workflowId, "System", "Reviewers rejected the refusal. Forcing the Engineer to generate fix instructions...");
                        var forcedAgent = CreateAgent(engineerClientShared, SoftwareEngineerAgent.ForcedFixInstructions, SoftwareEngineerAgent.Name, null, settings, null, workspaceDir);
                        string forcedText = await RunAgentTextAsync(forcedAgent, $"Issues:\n{dnText}\n{archText}", ct);
                        currentInstruction = WithReviewerComments(string.IsNullOrEmpty(forcedText) ? "Fix the issues." : forcedText, openReviewComments);
                    }
                }
                else
                {
                    // VALID issues: the Engineer's instruction, plus the reviewers' own words so
                    // nothing they asked for is lost in the Engineer's rewrite.
                    currentInstruction = WithReviewerComments(validationText, openReviewComments);
                }
            }

            // A workflow that built nothing has not succeeded, whatever the reviewers
            // concluded. Check the workspace itself, because the Claude Code executor
            // writes files without reporting them back to us.
            // Only files written during this run count, and the agents' own .memory_*.json
            // files never do. Before, those memory files alone made every run look productive.
            int filesOnDisk = CountWorkspaceFiles(workspaceDir, runStartedUtc);
            // A review-only follow-up that was approved without the Executor running changed
            // nothing on purpose; that is not a failure.
            bool reviewOnly = isApproved && !executedThisRun;
            bool producedAnything = producedFiles.Count > 0 || filesOnDisk > 0 || reviewOnly;

            if (!isApproved)
            {
                await _connection.SendAsync("ReportWorkflowUpdate", workflowId, analystPlan, engineerPlan, "Stalemate", settings.DefaultExecutor);
                await _connection.SendAsync("ReportWorkflowLog", workflowId, "System", $"⚠️ Workflow reached maximum iterations ({settings.MaxReviewIterations}) without consensus.");
            }
            else if (!producedAnything)
            {
                await _connection.SendAsync("ReportWorkflowUpdate", workflowId, analystPlan, engineerPlan, "Failed", settings.DefaultExecutor);
                await _connection.SendAsync("ReportWorkflowLog", workflowId, "Error",
                    "The review loop finished, but no file was written during this run (checked on disk), so the task was not carried out. " +
                    "Agent messages that say files were created are not evidence; the folder is.");
            }
            else
            {
                await _connection.SendAsync("ReportWorkflowUpdate", workflowId, analystPlan, engineerPlan, "Completed", settings.DefaultExecutor);
                await _connection.SendAsync("ReportWorkflowLog", workflowId, "System",
                    $"✅ Workflow finished successfully. {(producedFiles.Count > 0 ? $"Files produced: {string.Join(", ", producedFiles.Take(20))}" : reviewOnly ? "Review-only follow-up: the current code was approved without changes." : $"{filesOnDisk} file(s) written during this run.")}");
            }
        }
        catch (OperationCanceledException)
        {
            _logger.LogInformation("[Workflow] {Id} cancelled.", workflowId);
            try
            {
                await _connection.SendAsync("ReportWorkflowUpdate", workflowId, null, null, "Cancelled", null);
                await _connection.SendAsync("ReportWorkflowLog", workflowId, "System", "🛑 Workflow cancelled by user.");
            }
            catch {}
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[Workflow] Error running workflow pipeline");
            try
            {
                await _connection.SendAsync("ReportWorkflowUpdate", workflowId, null, null, "Failed", null);
                await _connection.SendAsync("ReportWorkflowLog", workflowId, "Error", DescribeError(ex));
            }
            catch {}
        }
    }

    /// <summary>
    /// Recovers files from a model that described its work in markdown instead of calling
    /// WriteFile. Weak models very often answer with "### index.html" followed by a fenced
    /// block; without this the run produces nothing at all.
    /// </summary>
    /// <returns>The files it managed to write.</returns>
    private static List<string> MaterializeFilesFromText(string text, string workspaceDir)
    {
        var written = new List<string>();
        if (string.IsNullOrWhiteSpace(text)) return written;

        // ```lang optional-name\n ...body... ```
        var blocks = Regex.Matches(text, @"```([^\n]*)\n(.*?)```", RegexOptions.Singleline);
        var lines = text.Split('\n');

        foreach (Match block in blocks)
        {
            var info = block.Groups[1].Value.Trim();
            var body = block.Groups[2].Value;
            if (string.IsNullOrWhiteSpace(body)) continue;

            // 1) filename on the fence itself: ```html index.html  /  ```html:index.html
            string? name = FindFileName(info);

            // 2) otherwise look at the few lines just above the fence
            if (name == null)
            {
                int fenceLine = text.Substring(0, block.Index).Count(c => c == '\n');
                for (int k = fenceLine - 1; k >= 0 && k >= fenceLine - 4; k--)
                {
                    name = FindFileName(lines[k]);
                    if (name != null) break;
                }
            }

            if (name == null) continue;

            try
            {
                var full = Path.GetFullPath(Path.Combine(workspaceDir, name));
                var dir = Path.GetDirectoryName(full);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.WriteAllText(full, body.TrimEnd());
                written.Add(name);
            }
            catch { /* skip anything that isn't a usable path */ }
        }

        return written;
    }

    /// <summary>Pulls a plausible file name out of a heading, label or fence info string.</summary>
    private static string? FindFileName(string line)
    {
        if (string.IsNullOrWhiteSpace(line)) return null;

        var m = Regex.Match(line,
            @"(?<![\w./\-])([\w.\-]+(?:[/\][\w.\-]+)*\.(?:html?|css|js|ts|jsx|tsx|json|xml|md|cs|py|java|sql|txt|yml|yaml|svg))(?![\w])",
            RegexOptions.IgnoreCase);
        if (!m.Success) return null;

        var candidate = m.Groups[1].Value.Replace((char)92, '/').Trim();   // backslash -> forward slash

        // Reject absolute paths and directory traversal.
        if (candidate.StartsWith("/") || candidate.Contains("..") || Regex.IsMatch(candidate, @"^[A-Za-z]:"))
            return null;

        return candidate;
    }

    /// <summary>Counts real files in the workspace, ignoring build and VCS noise.</summary>
    // Counts files written since the run started, ignoring build output and any dot-file or
    // dot-folder (which includes the agents' own .memory_*.json files).
    internal static int CountWorkspaceFiles(string workspaceDir, DateTime sinceUtc)
    {
        try
        {
            return Directory.EnumerateFiles(workspaceDir, "*", SearchOption.AllDirectories)
                .Count(f =>
                {
                    var rel = Path.GetRelativePath(workspaceDir, f);
                    var segments = rel.Split('/', (char)92);
                    if (segments.Any(x => x is "bin" or "obj" or "node_modules" || x.StartsWith("."))) return false;
                    return File.GetLastWriteTimeUtc(f) >= sinceUtc;
                });
        }
        catch { return 0; }
    }

    /// <summary>Resolves an executor setting (a ModelConfiguration name) to an Ollama model id.</summary>
    private static string ResolveOllamaModelName(string executorModel, List<ModelConfiguration> configs)
    {
        var config = configs.FirstOrDefault(c => c.Name.Equals(executorModel, StringComparison.OrdinalIgnoreCase));
        var name = config?.ModelName;
        if (!string.IsNullOrWhiteSpace(name)) return name;

        return executorModel.StartsWith("Ollama:", StringComparison.OrdinalIgnoreCase)
            ? executorModel.Substring("Ollama:".Length)
            : executorModel;
    }

    /// <summary>
    /// Locates the Claude Code CLI without pinning a version. Checks the versioned install
    /// folder (newest first), then PATH. Returns null when it isn't installed.
    /// </summary>
    private static string? FindClaudeCli()
    {
        try
        {
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var roots = new[]
            {
                Path.Combine(localAppData, @"Packages\Claude_pzs8sxrjxfjjc\LocalCache\Roaming\Claude\claude-code"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Claude", "claude-code")
            };

            foreach (var root in roots)
            {
                if (!Directory.Exists(root)) continue;
                // Version folders sort newest-last by name; prefer the most recent install.
                var candidate = Directory.GetDirectories(root)
                    .OrderByDescending(d => d, StringComparer.OrdinalIgnoreCase)
                    .Select(d => Path.Combine(d, "claude.exe"))
                    .FirstOrDefault(File.Exists);
                if (candidate != null) return candidate;
            }

            // Fall back to whatever is on PATH (covers npm installs and non-Store setups).
            var pathVar = Environment.GetEnvironmentVariable("PATH") ?? "";
            foreach (var dir in pathVar.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                foreach (var name in new[] { "claude.exe", "claude.cmd", "claude" })
                {
                    try
                    {
                        var full = Path.Combine(dir.Trim(), name);
                        if (File.Exists(full)) return full;
                    }
                    catch { /* malformed PATH entry */ }
                }
            }
        }
        catch { /* discovery is best-effort */ }
        return null;
    }

    /// <param name="ollamaModel">
    /// When set, Claude Code is driven by this local Ollama model through
    /// "ollama launch claude" instead of Anthropic's API - no API key or quota is used.
    /// The model must support tool calling, or Ollama rejects the request.
    /// </param>
    private async Task RunClaudeCodeAsync(Guid workflowId, string prompt, string workspaceDir,
                                          CancellationToken ct, string? ollamaModel = null)
    {
        ProcessStartInfo processInfo;

        if (!string.IsNullOrWhiteSpace(ollamaModel))
        {
            await _connection!.SendAsync("ReportWorkflowLog", workflowId, "Executor",
                $"Running Claude Code against the local Ollama model '{ollamaModel}' (no Anthropic API used).", ct);

            processInfo = new ProcessStartInfo
            {
                FileName = "ollama",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = workspaceDir
            };
            // ArgumentList avoids quoting problems with multi-line prompts.
            foreach (var a in new[] { "launch", "claude", "--yes", "--model", ollamaModel, "--", "-p", prompt })
            {
                processInfo.ArgumentList.Add(a);
            }
        }
        else
        {
            string claudeExePath = FindClaudeCli()
                ?? throw new FileNotFoundException(
                    "Claude CLI was not found. Install Claude Code, or put 'claude' on your PATH, " +
                    "or choose the built-in agent as the executor instead.");

            processInfo = new ProcessStartInfo
            {
                FileName = claudeExePath,
                Arguments = $"-y \"{prompt.Replace("\"", "\\\"")}\"",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = workspaceDir
            };
        }

        using var process = Process.Start(processInfo);
        if (process == null) throw new Exception("Failed to start Claude CLI process.");

        // Drain stderr concurrently while we stream stdout, otherwise a full
        // stderr pipe buffer can block the child and deadlock both sides.
        var errorTask = process.StandardError.ReadToEndAsync();

        string? line;
        while ((line = await process.StandardOutput.ReadLineAsync(ct)) != null)
        {
            await _connection!.SendAsync("ReportWorkflowLog", workflowId, "Executor", line);
        }

        string error = await errorTask;
        await process.WaitForExitAsync(ct);

        if (process.ExitCode != 0 && !string.IsNullOrEmpty(error))
        {
            if (error.Contains("does not support tools", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"The Ollama model '{ollamaModel}' does not support tool calling, which Claude Code requires. " +
                    "Pick a tool-capable model (for example a qwen2.5-coder or llama3.1 build) as the executor model.");
            }
            throw new Exception($"Claude CLI process exited with code {process.ExitCode}. Error: {error}");
        }
    }

    // Runs the local Ollama/Antigravity executor agent and returns the set of files it changed.
    private async Task<IReadOnlyCollection<string>> RunAntigravityAsync(Guid workflowId, string prompt, IChatClient chatClient, string workspaceDir, SystemSettings settings, CancellationToken ct)
    {
        var tools = new WorkspaceTools(workspaceDir, settings.CommandIdleTimeoutMinutes);
        tools.OnProgress += async (type, info) =>
        {
            try { await _connection!.SendAsync("ReportWorkflowLog", workflowId, "Executor", $"[{type}] {info}"); }
            catch { /* logging best effort */ }
        };

        var instructions = ExecutorAgent.Instructions;

        var agent = CreateAgent(chatClient, instructions, "WorkspaceAgent", FullDevTools(tools), settings);
        var session = await agent.CreateSessionAsync(ct);
        // Files can also be written through ExecuteCommand (PowerShell, scripts, generators),
        // which the file tools never see. The disk is the evidence: anything modified since
        // this run started counts. Before, such changes were missed and the run was stopped.
        var runStartedUtc = DateTime.UtcNow;
        List<string> ChangedOnDisk() =>
            ExistingFiles(tools.ChangedFiles, workspaceDir)
                .Union(FilesModifiedSince(workspaceDir, runStartedUtc), StringComparer.OrdinalIgnoreCase)
                .ToList();

        string outputText = await RunAgentTextAsync(agent, prompt, ct, session);
        await _connection!.SendAsync("ReportWorkflowLog", workflowId, "Executor", string.IsNullOrEmpty(outputText) ? "No text output generated." : outputText);

        var changed = ChangedOnDisk();

        // Some models describe the files in markdown instead of calling WriteFile. Rather
        // than produce nothing, salvage those blocks and write them to disk.
        if (changed.Count == 0)
        {
            var salvaged = MaterializeFilesFromText(outputText, workspaceDir);
            if (salvaged.Count > 0)
            {
                changed.AddRange(ExistingFiles(salvaged, workspaceDir));
                await _connection.SendAsync("ReportWorkflowLog", workflowId, "Executor",
                    $"The model did not call WriteFile, but its answer contained {salvaged.Count} file(s), which have been written: {string.Join(", ", salvaged)}", ct);
            }
        }

        // The model's words are not evidence: only files that exist on disk count. A model
        // that says "I created the files" without a successful WriteFile/EditFile call is
        // told so, in the same conversation, and asked to actually do it.
        const int maxReminders = 2;
        for (int attempt = 1; changed.Count == 0 && attempt <= maxReminders; attempt++)
        {
            await _connection.SendAsync("ReportWorkflowLog", workflowId, "Error",
                $"⚠️ The Executor finished, but no file was written: no WriteFile or EditFile call succeeded. Reminding it to use the tools (attempt {attempt}/{maxReminders}).", ct);

            outputText = await RunAgentTextAsync(agent,
                "No file was written. You have not called WriteFile or EditFile successfully, so nothing exists on disk, " +
                "whatever your previous message said. Do the work now by calling WriteFile (new files) or EditFile (changes) " +
                "for every file the plan requires. Do not describe files in text; only tool calls create files.",
                ct, session);
            await _connection.SendAsync("ReportWorkflowLog", workflowId, "Executor", string.IsNullOrEmpty(outputText) ? "No text output generated." : outputText);
            changed = ChangedOnDisk();
        }

        return changed;
    }

    /// <summary>Workspace files modified since the given time (no build output or dot-files).</summary>
    internal static List<string> FilesModifiedSince(string workspaceDir, DateTime sinceUtc)
    {
        try
        {
            return Directory.EnumerateFiles(workspaceDir, "*", SearchOption.AllDirectories)
                .Where(f =>
                {
                    var rel = Path.GetRelativePath(workspaceDir, f);
                    var segments = rel.Split('/', (char)92);
                    return !segments.Any(x => x is "bin" or "obj" or "node_modules" || x.StartsWith("."))
                        && File.GetLastWriteTimeUtc(f) >= sinceUtc;
                })
                .Select(f => Path.GetRelativePath(workspaceDir, f))
                .ToList();
        }
        catch { return new List<string>(); }
    }

    /// <summary>Returns only the reported paths that really exist on disk.</summary>
    internal static List<string> ExistingFiles(IEnumerable<string> reported, string workspaceDir)
    {
        var result = new List<string>();
        foreach (var f in reported)
        {
            try
            {
                if (File.Exists(Path.GetFullPath(Path.Combine(workspaceDir, f)))) result.Add(f);
            }
            catch { /* invalid path: not a real file */ }
        }
        return result;
    }

    /// <summary>
    /// Reads the Claude desktop app log for a usage-limit entry from the last 5 hours and
    /// returns when it resets, or null if Claude Code is not limited. Called only right before
    /// the ClaudeCode executor would run.
    /// </summary>
    private DateTime? GetClaudeLimitResetUtc()
    {
        if (!File.Exists(_logPath)) return null;

        try
        {
            using var fs = new FileStream(_logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(fs);
            string? lastLimitLine = null;
            string? line;

            while ((line = reader.ReadLine()) != null)
            {
                if (line.Contains("session limit") && line.Contains("[CCD CycleHealth]"))
                {
                    lastLimitLine = line;
                }
            }

            if (lastLimitLine != null)
            {
                string utcTimeStr = lastLimitLine.Substring(0, 19);
                // The log timestamp is UTC; parse it as such and compare in UTC so the
                // 5-hour window isn't skewed by the local timezone offset.
                if (DateTime.TryParse(utcTimeStr, CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out DateTime utcTime))
                {
                    TimeSpan elapsed = DateTime.UtcNow - utcTime;
                    if (elapsed.TotalHours is >= 0 and <= 5)
                    {
                        return utcTime.AddHours(5);
                    }
                }
            }
        }
        catch {}
        return null;
    }

    // One pending resume at most: a single wait for the known reset time, not a polling loop.
    private int _resumeScheduled;

    private void ResumeQueueAt(DateTime resetUtc)
    {
        if (Interlocked.Exchange(ref _resumeScheduled, 1) == 1) return;
        _ = Task.Run(async () =>
        {
            try
            {
                var wait = resetUtc - DateTime.UtcNow + TimeSpan.FromMinutes(1);
                if (wait > TimeSpan.Zero) await Task.Delay(wait);
                if (_connection?.State == HubConnectionState.Connected)
                    await _connection.InvokeAsync("ProcessQueue");
            }
            catch (Exception ex) { _logger.LogWarning(ex, "Could not resume the queue after the Claude Code limit."); }
            finally { Interlocked.Exchange(ref _resumeScheduled, 0); }
        });
    }

}

/// <summary>
/// Keeps the message list sent to a model inside a character budget so long agent runs do
/// not overflow the context window. Oversized individual messages (large file reads, build
/// logs) are truncated first; if the conversation is still too big, the middle is dropped
/// while the system prompt, the original task and the most recent exchanges are kept.
/// </summary>
/// <remarks>
/// Truncation mutates the message contents in place, so a shrunk history stays shrunk for
/// the rest of the run instead of being re-trimmed on every call.
/// </remarks>
public sealed class ContextTrimmingChatClient : DelegatingChatClient
{
    private readonly int _maxTotalChars;
    private readonly int _maxMessageChars;
    private readonly int _keepRecent;

    public ContextTrimmingChatClient(IChatClient innerClient, int maxTotalChars = 48000,
                                     int maxMessageChars = 8000, int keepRecent = 8)
        : base(innerClient)
    {
        _maxTotalChars = maxTotalChars;
        _maxMessageChars = maxMessageChars;
        _keepRecent = keepRecent;
    }

    public override Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        => base.GetResponseAsync(Trim(messages), options, cancellationToken);

    public override IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        => base.GetStreamingResponseAsync(Trim(messages), options, cancellationToken);

    private static int Size(ChatMessage m)
    {
        int n = 0;
        foreach (var c in m.Contents)
        {
            switch (c)
            {
                case TextContent t: n += t.Text?.Length ?? 0; break;
                case FunctionCallContent f: n += 64 + (f.Name?.Length ?? 0); break;
                // Results can be non-strings (e.g. JsonElement); they were counted as 64 chars.
                case FunctionResultContent r: n += r.Result?.ToString()?.Length ?? 0; break;
                default: n += 32; break;
            }
        }
        return n;
    }

    // Only free text and tool output are shortened. Function-call arguments are never
    // touched, because cutting them would corrupt their JSON.
    // Works on a copy made by Trim: replaced content objects are new instances, so the
    // caller's messages (agent session, saved memory) are never altered.
    private static void TruncateMessage(ChatMessage m, int max)
    {
        for (int i = 0; i < m.Contents.Count; i++)
        {
            if (m.Contents[i] is TextContent t && t.Text is { } s && s.Length > max)
            {
                m.Contents[i] = new TextContent(s.Substring(0, max) +
                    $"\n... [{s.Length - max} characters trimmed to fit the context window] ...");
            }
            else if (m.Contents[i] is FunctionResultContent r && r.Result?.ToString() is { } rs && rs.Length > max)
            {
                m.Contents[i] = new FunctionResultContent(r.CallId, rs.Substring(0, max) +
                    $"\n... [{rs.Length - max} characters trimmed to fit the context window] ...");
            }
        }
    }

    // How many of the newest tool results are sent in full; older ones become short notes.
    private const int KeepRecentToolResults = 2;
    private const int CompactThresholdChars = 800;

    /// <summary>
    /// Stops file contents travelling to the model again and again. The agent framework re-sends
    /// the whole conversation on every tool-loop step, so without this each WriteFile call's
    /// full file text and every old ReadFile/command result went back to the model each turn.
    /// Files stay on disk: the path is the reference, and the model can read any part again.
    /// Works on the copies made by Trim only.
    /// </summary>
    private static void CompactHistory(List<ChatMessage> messages)
    {
        var callNames = new Dictionary<string, string>();
        foreach (var m in messages)
            foreach (var c in m.Contents.OfType<FunctionCallContent>())
                callNames[c.CallId] = c.Name;

        // 1. Content already written by WriteFile/EditFile: keep the path, drop the text.
        foreach (var m in messages)
        {
            for (int i = 0; i < m.Contents.Count; i++)
            {
                if (m.Contents[i] is not FunctionCallContent call || call.Arguments is null) continue;
                if (call.Name is not ("WriteFile" or "EditFile")) continue;

                var args = new Dictionary<string, object?>(call.Arguments);
                bool changed = false;
                foreach (var key in args.Keys.ToList())
                {
                    var text = args[key]?.ToString();
                    if (key != "relativePath" && text is { Length: > CompactThresholdChars })
                    {
                        args[key] = $"[{text.Length:N0} characters, already applied to the file; use ReadFile to see the current content]";
                        changed = true;
                    }
                }
                if (changed) m.Contents[i] = new FunctionCallContent(call.CallId, call.Name, args);
            }
        }

        // 2. Old tool results: only the newest few are sent in full.
        var results = new List<(ChatMessage Msg, int Index)>();
        foreach (var m in messages)
            for (int i = 0; i < m.Contents.Count; i++)
                if (m.Contents[i] is FunctionResultContent) results.Add((m, i));

        for (int r = 0; r < results.Count - KeepRecentToolResults; r++)
        {
            var (msg, idx) = results[r];
            var res = (FunctionResultContent)msg.Contents[idx];
            var text = res.Result?.ToString() ?? "";
            if (text.Length <= CompactThresholdChars) continue;
            callNames.TryGetValue(res.CallId, out var tool);
            msg.Contents[idx] = new FunctionResultContent(res.CallId,
                $"[Earlier {tool ?? "tool"} result ({text.Length:N0} characters) removed to keep the context small. Call the tool again if you need it.]");
        }
    }

    // Shallow copy with its own content list, so trimming and orphan removal below cannot
    // change the original message objects. Previously the cut was written into the shared
    // messages, and from there into the agents' saved memory files.
    private static ChatMessage CopyMessage(ChatMessage m) =>
        new(m.Role, new List<AIContent>(m.Contents))
        {
            AuthorName = m.AuthorName,
            MessageId = m.MessageId,
            AdditionalProperties = m.AdditionalProperties,
        };

    private List<ChatMessage> Trim(IEnumerable<ChatMessage> source)
    {
        var messages = source.Select(CopyMessage).ToList();
        CompactHistory(messages);

        // The newest user message is the current task or plan (an Engineer plan is often
        // 30-60k characters). Cutting it at the per-message cap (8000) dropped most of the
        // plan before the Executor saw it, so it gets most of the total budget instead.
        int lastUser = messages.FindLastIndex(m => m.Role == ChatRole.User);
        for (int i = 0; i < messages.Count; i++)
        {
            TruncateMessage(messages[i], i == lastUser ? Math.Max(_maxMessageChars, _maxTotalChars * 3 / 4) : _maxMessageChars);
        }
        if (messages.Sum(Size) <= _maxTotalChars) return messages;

        var systems = messages.Where(m => m.Role == ChatRole.System).ToList();
        var rest = messages.Where(m => m.Role != ChatRole.System).ToList();

        int keep = Math.Min(_keepRecent, rest.Count);
        var tail = rest.Skip(rest.Count - keep).ToList();

        // Preserve the original task, which is usually the first user message.
        var head = new List<ChatMessage>();
        var firstUser = rest.FirstOrDefault(m => m.Role == ChatRole.User);
        if (firstUser != null && !tail.Contains(firstUser)) head.Add(firstUser);

        int dropped = rest.Count - tail.Count - head.Count;

        var result = new List<ChatMessage>();
        result.AddRange(systems);
        result.AddRange(head);
        if (dropped > 0)
        {
            result.Add(new ChatMessage(ChatRole.User,
                $"[Context trimmed: {dropped} earlier messages were omitted to stay within the model's limit. " +
                "The original task and the most recent exchanges are preserved.]"));
        }
        result.AddRange(tail);

        // A tool result whose originating call was dropped is invalid to most providers,
        // so remove any orphans (and messages left empty as a result).
        var callIds = new HashSet<string>(
            result.SelectMany(m => m.Contents).OfType<FunctionCallContent>().Select(f => f.CallId));
        foreach (var m in result)
        {
            for (int i = m.Contents.Count - 1; i >= 0; i--)
            {
                if (m.Contents[i] is FunctionResultContent fr && !callIds.Contains(fr.CallId))
                    m.Contents.RemoveAt(i);
            }
        }
        result.RemoveAll(m => m.Contents.Count == 0);

        // Ollama drops older messages if the payload exceeds num_ctx. If it drops all User
        // messages, Llama 3.1 tool templates crash with "No user query found".
        // To guarantee a User message survives server-side truncation, inject one at the very end
        // if the last message is a Tool result.
        if (result.Count > 0 && result.Last().Role == ChatRole.Tool)
        {
            result.Add(new ChatMessage(ChatRole.User, "Please proceed based on the tool results."));
        }
        else if (!result.Any(m => m.Role == ChatRole.User))
        {
            result.Add(new ChatMessage(ChatRole.User, "(Continuing execution)"));
        }

        return result;
    }
}

public class OllamaToolParsingChatClient : DelegatingChatClient
{
    public OllamaToolParsingChatClient(IChatClient innerClient) : base(innerClient)
    {
    }

    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var response = await base.GetResponseAsync(messages, options, cancellationToken);

        // Only attempt to reinterpret raw JSON as a tool call when tools were actually
        // offered on this request. Otherwise a model legitimately returning JSON (that
        // happens to have a "name" property) would be hijacked into a bogus tool call.
        var toolNames = new HashSet<string>(
            (options?.Tools ?? Enumerable.Empty<AITool>()).OfType<AIFunction>().Select(f => f.Name),
            StringComparer.OrdinalIgnoreCase);
        if (toolNames.Count == 0) return response;

        if (response.Messages.Count == 0) return response;

        var message = response.Messages[0];
        if (message.Contents.Any(c => c is FunctionCallContent)) return response;   // already fine

        var text = message.Text;
        if (string.IsNullOrWhiteSpace(text)) return response;

        // Weak models emit tool calls as prose-embedded JSON, often inside a ```json fence
        // and sometimes several at once. Scan the whole message rather than requiring the
        // entire response to be a single JSON object.
        var calls = ExtractToolCalls(text, toolNames);
        if (calls.Count > 0)
        {
            message.Contents.Clear();
            foreach (var c in calls) message.Contents.Add(c);
        }

        return response;
    }

    /// <summary>
    /// Finds JSON tool calls anywhere in a model's text - inside code fences, after a
    /// preamble, or several in sequence - and converts them to real function calls.
    /// </summary>
    private static List<FunctionCallContent> ExtractToolCalls(string text, HashSet<string> toolNames)
    {
        var found = new List<FunctionCallContent>();

        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] != '{') continue;

            // Walk to the matching brace, ignoring braces inside strings.
            int depth = 0; bool inString = false, escaped = false; int end = -1;
            for (int j = i; j < text.Length; j++)
            {
                char ch = text[j];
                if (escaped) { escaped = false; continue; }
                if (ch == (char)92) { escaped = true; continue; }   // backslash
                if (ch == '"') { inString = !inString; continue; }
                if (inString) continue;
                if (ch == '{') depth++;
                else if (ch == '}') { depth--; if (depth == 0) { end = j; break; } }
            }
            if (end < 0) break;

            var candidate = text.Substring(i, end - i + 1);
            try
            {
                var root = JsonDocument.Parse(candidate).RootElement;

                // Accept {"name":...,"arguments":{...}} and the {"tool"/"function":...} variants.
                string? name = null;
                foreach (var key in new[] { "name", "tool", "function", "tool_name" })
                {
                    if (root.TryGetProperty(key, out var p) && p.ValueKind == JsonValueKind.String)
                    {
                        var v = p.GetString();
                        if (!string.IsNullOrEmpty(v) && toolNames.Contains(v)) { name = v; break; }
                    }
                }

                if (name != null)
                {
                    JsonElement argsEl = default;
                    foreach (var key in new[] { "arguments", "parameters", "args", "input" })
                    {
                        if (root.TryGetProperty(key, out argsEl) && argsEl.ValueKind == JsonValueKind.Object) break;
                        argsEl = default;
                    }

                    var args = new Dictionary<string, object?>();
                    if (argsEl.ValueKind == JsonValueKind.Object)
                    {
                        foreach (var prop in argsEl.EnumerateObject())
                        {
                            args[prop.Name] = prop.Value.ValueKind switch
                            {
                                JsonValueKind.String => prop.Value.GetString(),
                                JsonValueKind.Number => prop.Value.GetDouble(),
                                JsonValueKind.True => true,
                                JsonValueKind.False => false,
                                _ => prop.Value.GetRawText()
                            };
                        }
                    }

                    found.Add(new FunctionCallContent(Guid.NewGuid().ToString(), name, args));
                    i = end;   // continue scanning after this object
                }
            }
            catch { /* not valid JSON - keep scanning */ }
        }

        return found;
    }
}

public class AnthropicRestChatClient : IChatClient
{
    private readonly HttpClient _httpClient;
    private readonly string _model;

    public AnthropicRestChatClient(string apiKey, string baseUrl, string model)
    {
        _model = model;
        _httpClient = new HttpClient();
        _httpClient.BaseAddress = new Uri(string.IsNullOrWhiteSpace(baseUrl) ? "https://api.anthropic.com/" : baseUrl);
        _httpClient.DefaultRequestHeaders.Add("x-api-key", apiKey);
        _httpClient.DefaultRequestHeaders.Add("anthropic-version", "2023-06-01");
    }

    public ChatClientMetadata Metadata => new("Anthropic");

    public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var messageList = messages.ToList();

        var systemMsg = string.Concat(messageList
            .Where(m => m.Role == ChatRole.System)
            .SelectMany(m => m.Contents.OfType<TextContent>())
            .Select(t => t.Text));

        var payload = new JsonObject
        {
            ["model"] = _model,
            ["max_tokens"] = options?.MaxOutputTokens ?? 4096,
            ["messages"] = BuildMessages(messageList)
        };
        if (!string.IsNullOrEmpty(systemMsg)) payload["system"] = systemMsg;
        if (options?.Temperature is float temperature) payload["temperature"] = temperature;

        var tools = BuildTools(options);
        if (tools != null) payload["tools"] = tools;

        using var httpResponse = await _httpClient.PostAsJsonAsync("v1/messages", payload, cancellationToken);
        var contentStr = await httpResponse.Content.ReadAsStringAsync(cancellationToken);
        if (!httpResponse.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"Anthropic request failed ({(int)httpResponse.StatusCode}): {contentStr}");
        }

        var json = JsonNode.Parse(contentStr)!;
        var contents = new List<AIContent>();

        if (json["content"] is JsonArray blocks)
        {
            foreach (var block in blocks)
            {
                var type = block?["type"]?.GetValue<string>();
                if (type == "text")
                {
                    var text = block?["text"]?.GetValue<string>();
                    if (!string.IsNullOrEmpty(text)) contents.Add(new TextContent(text));
                }
                else if (type == "tool_use")
                {
                    var id = block?["id"]?.GetValue<string>() ?? Guid.NewGuid().ToString();
                    var name = block?["name"]?.GetValue<string>() ?? "";
                    contents.Add(new FunctionCallContent(id, name, RestChatHelpers.NodeToArguments(block?["input"])));
                }
            }
        }

        var responseMessage = new ChatMessage(ChatRole.Assistant, contents);
        var response = new ChatResponse(responseMessage);
        response.FinishReason = json["stop_reason"]?.GetValue<string>() switch
        {
            "tool_use" => ChatFinishReason.ToolCalls,
            "max_tokens" => ChatFinishReason.Length,
            _ => ChatFinishReason.Stop
        };
        return response;
    }

    private static JsonArray BuildMessages(IEnumerable<ChatMessage> messages)
    {
        var arr = new JsonArray();
        foreach (var m in messages.Where(m => m.Role != ChatRole.System))
        {
            // Tool results are carried on ChatRole.Tool messages; Anthropic expects those
            // as tool_result blocks inside a "user" turn.
            var role = m.Role == ChatRole.Assistant ? "assistant" : "user";
            var blocks = new JsonArray();

            foreach (var content in m.Contents)
            {
                switch (content)
                {
                    case TextContent tc when !string.IsNullOrEmpty(tc.Text):
                        blocks.Add(new JsonObject { ["type"] = "text", ["text"] = tc.Text });
                        break;
                    case FunctionCallContent fc:
                        blocks.Add(new JsonObject
                        {
                            ["type"] = "tool_use",
                            ["id"] = fc.CallId,
                            ["name"] = fc.Name,
                            ["input"] = JsonSerializer.SerializeToNode(fc.Arguments ?? new Dictionary<string, object?>())
                        });
                        break;
                    case FunctionResultContent fr:
                        blocks.Add(new JsonObject
                        {
                            ["type"] = "tool_result",
                            ["tool_use_id"] = fr.CallId,
                            ["content"] = RestChatHelpers.ResultToString(fr.Result)
                        });
                        break;
                }
            }

            if (blocks.Count == 0) continue;
            arr.Add(new JsonObject { ["role"] = role, ["content"] = blocks });
        }
        return arr;
    }

    private static JsonArray? BuildTools(ChatOptions? options)
    {
        if (options?.Tools == null) return null;
        var arr = new JsonArray();
        foreach (var tool in options.Tools.OfType<AIFunction>())
        {
            arr.Add(new JsonObject
            {
                ["name"] = tool.Name,
                ["description"] = tool.Description,
                ["input_schema"] = JsonNode.Parse(tool.JsonSchema.GetRawText())
            });
        }
        return arr.Count > 0 ? arr : null;
    }

    public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    public object? GetService(Type serviceType, object? serviceKey = null) => null;
    public void Dispose() => _httpClient.Dispose();
}

public class OpenAIRestChatClient : IChatClient
{
    private readonly HttpClient _httpClient;
    private readonly string _model;

    public OpenAIRestChatClient(string apiKey, string baseUrl, string model)
    {
        _model = model;
        _httpClient = new HttpClient();

        string endpoint = string.IsNullOrWhiteSpace(baseUrl) ? "https://api.openai.com/v1/" : baseUrl;
        if (!endpoint.EndsWith("/")) endpoint += "/";
        _httpClient.BaseAddress = new Uri(endpoint);

        _httpClient.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", apiKey);
    }

    public ChatClientMetadata Metadata => new("OpenAI");

    public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var payload = new JsonObject
        {
            ["model"] = _model,
            ["messages"] = BuildMessages(messages)
        };
        if (options?.MaxOutputTokens is int maxTokens) payload["max_tokens"] = maxTokens;
        if (options?.Temperature is float temperature) payload["temperature"] = temperature;

        var tools = BuildTools(options);
        if (tools != null)
        {
            payload["tools"] = tools;
            payload["tool_choice"] = "auto";
        }

        using var httpResponse = await _httpClient.PostAsJsonAsync("chat/completions", payload, cancellationToken);
        var contentStr = await httpResponse.Content.ReadAsStringAsync(cancellationToken);
        if (!httpResponse.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"OpenAI request failed ({(int)httpResponse.StatusCode}): {contentStr}");
        }

        var json = JsonNode.Parse(contentStr)!;
        var choice = json["choices"]?[0];
        var message = choice?["message"];
        var contents = new List<AIContent>();

        var text = message?["content"]?.GetValue<string>();
        if (!string.IsNullOrEmpty(text)) contents.Add(new TextContent(text));

        if (message?["tool_calls"] is JsonArray toolCalls)
        {
            foreach (var tc in toolCalls)
            {
                var id = tc?["id"]?.GetValue<string>() ?? Guid.NewGuid().ToString();
                var fn = tc?["function"];
                var name = fn?["name"]?.GetValue<string>() ?? "";
                var argsJson = fn?["arguments"]?.GetValue<string>() ?? "{}";
                contents.Add(new FunctionCallContent(id, name, RestChatHelpers.JsonStringToArguments(argsJson)));
            }
        }

        var responseMessage = new ChatMessage(ChatRole.Assistant, contents);
        var response = new ChatResponse(responseMessage);
        response.FinishReason = choice?["finish_reason"]?.GetValue<string>() switch
        {
            "tool_calls" => ChatFinishReason.ToolCalls,
            "length" => ChatFinishReason.Length,
            _ => ChatFinishReason.Stop
        };
        return response;
    }

    private static JsonArray BuildMessages(IEnumerable<ChatMessage> messages)
    {
        var arr = new JsonArray();
        foreach (var m in messages)
        {
            // Tool results become one dedicated {role:"tool"} message per result.
            var functionResults = m.Contents.OfType<FunctionResultContent>().ToList();
            if (functionResults.Count > 0)
            {
                foreach (var fr in functionResults)
                {
                    arr.Add(new JsonObject
                    {
                        ["role"] = "tool",
                        ["tool_call_id"] = fr.CallId,
                        ["content"] = RestChatHelpers.ResultToString(fr.Result)
                    });
                }
                continue;
            }

            var role = m.Role == ChatRole.System ? "system"
                     : m.Role == ChatRole.User ? "user"
                     : m.Role == ChatRole.Tool ? "tool"
                     : "assistant";

            var text = string.Concat(m.Contents.OfType<TextContent>().Select(t => t.Text));
            var obj = new JsonObject { ["role"] = role };

            var functionCalls = m.Contents.OfType<FunctionCallContent>().ToList();
            if (functionCalls.Count > 0)
            {
                obj["content"] = string.IsNullOrEmpty(text) ? null : text;
                var tcArr = new JsonArray();
                foreach (var fc in functionCalls)
                {
                    tcArr.Add(new JsonObject
                    {
                        ["id"] = fc.CallId,
                        ["type"] = "function",
                        ["function"] = new JsonObject
                        {
                            ["name"] = fc.Name,
                            ["arguments"] = JsonSerializer.Serialize(fc.Arguments ?? new Dictionary<string, object?>())
                        }
                    });
                }
                obj["tool_calls"] = tcArr;
            }
            else
            {
                obj["content"] = text;
            }

            arr.Add(obj);
        }
        return arr;
    }

    private static JsonArray? BuildTools(ChatOptions? options)
    {
        if (options?.Tools == null) return null;
        var arr = new JsonArray();
        foreach (var tool in options.Tools.OfType<AIFunction>())
        {
            arr.Add(new JsonObject
            {
                ["type"] = "function",
                ["function"] = new JsonObject
                {
                    ["name"] = tool.Name,
                    ["description"] = tool.Description,
                    ["parameters"] = JsonNode.Parse(tool.JsonSchema.GetRawText())
                }
            });
        }
        return arr.Count > 0 ? arr : null;
    }

    public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    public object? GetService(Type serviceType, object? serviceKey = null) => null;
    public void Dispose() => _httpClient.Dispose();
}

internal static class RestChatHelpers
{
    public static string ResultToString(object? result) => result switch
    {
        null => "",
        string s => s,
        _ => JsonSerializer.Serialize(result)
    };

    public static Dictionary<string, object?> JsonStringToArguments(string argsJson)
    {
        try
        {
            return NodeToArguments(JsonNode.Parse(argsJson));
        }
        catch
        {
            return new Dictionary<string, object?>();
        }
    }

    public static Dictionary<string, object?> NodeToArguments(JsonNode? node)
    {
        var dict = new Dictionary<string, object?>();
        if (node is JsonObject obj)
        {
            foreach (var kv in obj)
            {
                dict[kv.Key] = ConvertNode(kv.Value);
            }
        }
        return dict;
    }

    private static object? ConvertNode(JsonNode? node)
    {
        if (node is JsonValue value)
        {
            if (value.TryGetValue<bool>(out var b)) return b;
            if (value.TryGetValue<long>(out var l)) return l;
            if (value.TryGetValue<double>(out var d)) return d;
            if (value.TryGetValue<string>(out var s)) return s;
        }
        // Nested objects/arrays are passed through as their JSON text; the function
        // invoker re-binds them against the tool's parameter schema.
        return node?.ToJsonString();
    }
}

public class SmartLoopDetectionChatClient : DelegatingChatClient
{
    private readonly int _reflectionInterval;
    private readonly int _maxRepeats;
    private readonly int _maxConsecutiveErrors;
    private readonly Action<string>? _onProgress;

    private int _turnCount = 0;
    private int _consecutiveErrors = 0;

    private string _lastToolCallName = "";
    private string _lastToolCallArgs = "";
    private int _repeatCount = 0;

    public SmartLoopDetectionChatClient(IChatClient innerClient, int reflectionInterval, int maxRepeats, int maxConsecutiveErrors, Action<string>? onProgress = null) 
        : base(innerClient)
    {
        _reflectionInterval = reflectionInterval;
        _maxRepeats = maxRepeats;
        _maxConsecutiveErrors = maxConsecutiveErrors;
        _onProgress = onProgress;
    }

    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        _turnCount++;
        
        if (_turnCount > 0 && _turnCount % _reflectionInterval == 0)
        {
            var interceptMsg = $"SYSTEM NOTIFICATION: You have made {_reflectionInterval} tool calls without completing the task. Please report if this is intentional progress or if you are stuck in an error loop. If stuck, try to fix the issue before proceeding.";
            _onProgress?.Invoke(interceptMsg);
            if (messages is IList<ChatMessage> history)
            {
                history.Add(new ChatMessage(ChatRole.User, interceptMsg));
            }
        }

        var msgList = messages.ToList();
        var lastMsg = msgList.LastOrDefault();
        if (lastMsg != null && lastMsg.Role == ChatRole.Tool)
        {
            if (lastMsg.Text != null && (lastMsg.Text.StartsWith("Error:") || lastMsg.Text.Contains("Error writing file:") || lastMsg.Text.Contains("Exception:")))
            {
                _consecutiveErrors++;
                if (_consecutiveErrors >= _maxConsecutiveErrors)
                {
                    throw new AgentHaltedException($"HALTED: The agent encountered {_maxConsecutiveErrors} errors in a row and was forcibly stopped.");
                }
            }
            else
            {
                _consecutiveErrors = 0;
            }
        }

        var response = await base.GetResponseAsync(messages, options, cancellationToken);
        
        var responseMsg = response.Messages.FirstOrDefault();
        if (responseMsg != null && responseMsg.Role == ChatRole.Assistant && responseMsg.Contents != null)
        {
            var toolCall = responseMsg.Contents.OfType<FunctionCallContent>().FirstOrDefault();
            if (toolCall != null)
            {
                string argsJson = JsonSerializer.Serialize(toolCall.Arguments);
                if (toolCall.Name == _lastToolCallName && argsJson == _lastToolCallArgs)
                {
                    _repeatCount++;
                    if (_repeatCount >= _maxRepeats)
                    {
                        throw new AgentHaltedException($"HALTED: The agent called {toolCall.Name} with the exact same arguments {_maxRepeats} times in a row and was forcibly stopped.");
                    }
                }
                else
                {
                    _lastToolCallName = toolCall.Name;
                    _lastToolCallArgs = argsJson;
                    _repeatCount = 1;
                }
            }
        }

        return response;
    }
}

/// <summary>
/// Raised when a safety guard stops an agent (repeated identical tool calls, too many errors
/// in a row). Deliberately not an OperationCanceledException: that one was reported to the
/// user as "Workflow cancelled by user", hiding the real reason.
/// </summary>
public sealed class AgentHaltedException : Exception
{
    public AgentHaltedException(string message) : base(message) { }
}
