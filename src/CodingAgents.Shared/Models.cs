using System;
using System.Collections.Generic;

namespace CodingAgents.Shared;

public class ConversationSession
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Title { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    // Rolling summary of the messages that have aged out of the model's context window,
    // so earlier parts of a long conversation are not simply forgotten.
    public string Summary { get; set; } = string.Empty;
    // Everything at or before this timestamp is represented by Summary.
    public DateTime? SummarizedThroughUtc { get; set; }

    public List<PersistedMessage> Messages { get; set; } = new();
}

/// <summary>A durable fact the agent has learned, reusable across sessions.</summary>
public class MemoryFact
{
    public Guid Id { get; set; } = Guid.NewGuid();
    // "global", or a workspace path, so facts can be scoped to a project.
    public string Scope { get; set; } = "global";
    public string Topic { get; set; } = string.Empty;
    public string Content { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>Vector embedding of a single message, used for semantic recall.</summary>
public class MessageEmbedding
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid SessionId { get; set; }
    public Guid MessageId { get; set; }
    public string Role { get; set; } = string.Empty;
    // The embedded text, kept so a hit can be shown without a second lookup.
    public string Content { get; set; } = string.Empty;
    // Comma-separated floats. SQL Server has no portable vector type across versions.
    public string Vector { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

public class MemoryFactDto
{
    public Guid Id { get; set; }
    public string Scope { get; set; } = string.Empty;
    public string Topic { get; set; } = string.Empty;
    public string Content { get; set; } = string.Empty;
}

public class MessageEmbeddingDto
{
    public Guid MessageId { get; set; }
    public string Role { get; set; } = string.Empty;
    public string Content { get; set; } = string.Empty;
    public string Vector { get; set; } = string.Empty;
}

public class PersistedMessage
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid SessionId { get; set; }
    public string Role { get; set; } = string.Empty; // "User", "Assistant", "Tool", "System"
    public string Content { get; set; } = string.Empty;
    public DateTime Timestamp { get; set; } = DateTime.UtcNow;
}

public class TeamWorkflow
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string OriginalTask { get; set; } = string.Empty;
    public string AnalystPlan { get; set; } = string.Empty;
    public string EngineerPlan { get; set; } = string.Empty;
    public string TargetTool { get; set; } = "Antigravity"; // "Antigravity" or "ClaudeCode"
    public string Status { get; set; } = "Pending"; // "Pending", "Queued", "Executing", "Completed", "Failed", "Cancelled"
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? ExecutedAt { get; set; }
    // Optional user-chosen working folder; blank means the worker uses its default per-task
    // folder. Once running, the worker reports back the actual resolved path here.
    public string WorkspacePath { get; set; } = string.Empty;
    public List<WorkflowLog> Logs { get; set; } = new();
}

public class WorkflowLog
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid WorkflowId { get; set; }
    public string Stage { get; set; } = string.Empty; // "Analyst", "Engineer", "Queue", "Executor", "System", "Error"
    public string Message { get; set; } = string.Empty;
    public DateTime Timestamp { get; set; } = DateTime.UtcNow;
}

public class SystemSettings
{
    public int Id { get; set; } // Single row settings
    public string DefaultExecutor { get; set; } = "Antigravity"; // "Antigravity" or "ClaudeCode"
    public bool EnableWhatsApp { get; set; } = true;
    public bool EnableEmail { get; set; } = false;
    
    // Iterative Review Loop Settings
    public int MaxReviewIterations { get; set; } = 3;
    
    // Context Window
    public int MaxContextTokens { get; set; } = 32000;

    // Smart Loop Detection Settings
    public int MaxRepeatedToolCalls { get; set; } = 5;
    public int CommandIdleTimeoutMinutes { get; set; } = 5;
    public int ReflectionTurnInterval { get; set; } = 20;
    public int MaxConsecutiveErrors { get; set; } = 4;

    // Agent Model Routing
    public string AnalystModel { get; set; } = "Ollama:llama3.2:latest";
    public string EngineerModel { get; set; } = "Ollama:llama3.2:latest";
    public string ExecutorModel { get; set; } = "Ollama:llama3.2:latest";
    public string DotNetReviewerModel { get; set; } = "Ollama:llama3.2:latest";
    public string ArchitectReviewerModel { get; set; } = "Ollama:llama3.2:latest";
    public string ChatModel { get; set; } = "Ollama:llama3.2:latest";

    // API Keys and Custom Base URLs (Legacy, moving to ModelConfigurations)
    public string OpenAIApiKey { get; set; } = string.Empty;
    public string OpenAIBaseUrl { get; set; } = string.Empty;
    public string AnthropicApiKey { get; set; } = string.Empty;
    public string AnthropicBaseUrl { get; set; } = string.Empty;
}

// Single-row app access credential. The hash/salt never leave the server.
public class AppCredential
{
    public int Id { get; set; }
    public string PasswordHash { get; set; } = string.Empty;
    public string PasswordSalt { get; set; } = string.Empty;
}

public class ModelConfiguration
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = string.Empty;
    public string Provider { get; set; } = "Ollama"; // "Ollama", "OpenAI", "Anthropic"
    public string ModelName { get; set; } = string.Empty;
    public string BaseUrl { get; set; } = string.Empty;
    public string ApiKey { get; set; } = string.Empty;
}

// DTOs for SignalR communication
public class ChatMessageDto
{
    public Guid SessionId { get; set; }
    public string Role { get; set; } = string.Empty;
    public string Content { get; set; } = string.Empty;
    public DateTime Timestamp { get; set; } = DateTime.UtcNow;
}

public class AgentProgressDto
{
    public Guid SessionId { get; set; }
    public string Type { get; set; } = string.Empty; // "Thought", "ToolCall", "ToolOutput", "CommandOutput", "Status", "Error"
    public string Content { get; set; } = string.Empty;
    public DateTime Timestamp { get; set; } = DateTime.UtcNow;
}

public class WorkflowDto
{
    public Guid Id { get; set; }
    public string OriginalTask { get; set; } = string.Empty;
    public string AnalystPlan { get; set; } = string.Empty;
    public string EngineerPlan { get; set; } = string.Empty;
    public string TargetTool { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; }
    public DateTime? ExecutedAt { get; set; }
    public string WorkspacePath { get; set; } = string.Empty;
    /// <summary>Plain description of where the workflow is now, e.g. "Executor · iteration 1".</summary>
    public string CurrentStep { get; set; } = string.Empty;
}

public class WorkflowLogDto
{
    public Guid WorkflowId { get; set; }
    public string Stage { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
    public DateTime Timestamp { get; set; }
}

/// <summary>
/// The step a workflow follow-up starts from. "Auto" asks the worker to read the follow-up
/// text and pick the step; below <see cref="AutoConfidenceThreshold"/> it asks the user.
/// </summary>
public static class WorkflowStartStage
{
    public const string Auto = "Auto";
    public const string Analyst = "Analyst";
    public const string Engineer = "Engineer";
    public const string Executor = "Executor";
    public const string Review = "Review";

    public static readonly string[] Explicit = { Analyst, Engineer, Executor, Review };

    /// <summary>Minimum detection confidence (0-100) to start without asking the user.</summary>
    public const int AutoConfidenceThreshold = 75;

    /// <summary>Workflow status while the worker waits for the user to pick the step.</summary>
    public const string AwaitingConfirmationStatus = "AwaitingStageConfirmation";

    /// <summary>Prefix of the log line that carries the worker's best guess for the UI.</summary>
    public const string ConfirmationLogPrefix = "🧭 Which step should the follow-up start from?";

    public static bool IsValid(string? stage) =>
        stage == Auto || Array.IndexOf(Explicit, stage) >= 0;
}

/// <summary>
/// An agent's memory for one project folder, stored in the server database (never in the
/// project folder). MessagesJson holds only user/assistant text, capped by the worker.
/// </summary>
public class AgentMemoryEntry
{
    public Guid Id { get; set; } = Guid.NewGuid();
    /// <summary>Normalized (full, lower-case) path of the project folder.</summary>
    public string WorkspaceKey { get; set; } = string.Empty;
    public string Role { get; set; } = string.Empty;
    public string MessagesJson { get; set; } = "[]";
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}


/// <summary>
/// Workflow statuses and the human-readable current step derived from them. The server is
/// the only place that sets a status (WorkflowStatusService); everything else reads it.
/// </summary>
public static class WorkflowStatuses
{
    public const string Pending = "Pending";
    public const string Queued = "Queued";
    public const string Executing = "Executing";
    public const string ChoosingStartStep = "ChoosingStartStep";
    public const string Completed = "Completed";
    public const string Failed = "Failed";
    public const string Stalemate = "Stalemate";
    public const string Cancelling = "Cancelling";
    public const string Cancelled = "Cancelled";
    public const string AwaitingRetryConfirmation = "AwaitingRetryConfirmation";

    /// <summary>Statuses after which the workflow does nothing until the user acts.</summary>
    public static bool IsFinished(string? status) =>
        status is Completed or Failed or Stalemate or Cancelled;

    public static string DescribeStep(string? status, string? analystPlan, string? engineerPlan)
    {
        status ??= "";
        var iteration = System.Text.RegularExpressions.Regex.Match(status, @"Iteration (\d+)");
        string it = iteration.Success ? $" · iteration {iteration.Groups[1].Value}" : "";

        if (status.StartsWith("Applying Fixes")) return "Executor" + it;
        if (status.StartsWith("Reviewing")) return "Reviewers (.NET + Architect)" + it;
        if (status.StartsWith("Validating")) return "Engineer validating review issues" + it;

        return status switch
        {
            Pending => "Waiting to start",
            Queued => "Queued: waits for the worker",
            ChoosingStartStep => "Choosing the step to start from",
            WorkflowStartStage.AwaitingConfirmationStatus => "Waiting for you: pick the step to start from",
            AwaitingRetryConfirmation => "Waiting for you: retry or accept",
            Completed => "Done",
            Failed => "Failed",
            Stalemate => "Stopped: reviewers never agreed",
            Cancelling => "Stopping...",
            Cancelled => "Cancelled",
            Executing when string.IsNullOrWhiteSpace(analystPlan) => "System Analyst",
            Executing when string.IsNullOrWhiteSpace(engineerPlan) => "Software Engineer (planning)",
            Executing => "Running",
            _ => status,
        };
    }
}
