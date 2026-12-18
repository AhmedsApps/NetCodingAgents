using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using CodingAgents.Shared;
using CodingAgents.Server.Data;
using CodingAgents.Server.Hubs;

namespace CodingAgents.Server.Services;

/// <summary>
/// The ONLY place that changes a workflow's status. Every change is saved to the database and
/// then sent to every client as one "ReceiveWorkflowState" event carrying the whole workflow
/// (including its current step), so the task list and the open task can never disagree.
/// Before this, status was written in 10 places across 3 files and most of them never told
/// the clients, or told only the list.
/// </summary>
public class WorkflowStatusService
{
    public const string StateEvent = "ReceiveWorkflowState";

    private readonly IServiceScopeFactory _scopes;
    private readonly IHubContext<ChatHub> _hub;

    public WorkflowStatusService(IServiceScopeFactory scopes, IHubContext<ChatHub> hub)
    {
        _scopes = scopes;
        _hub = hub;
    }

    /// <summary>Sets the status (and any plans given), saves, and publishes. Returns the workflow, or null if it doesn't exist.</summary>
    public async Task<TeamWorkflow?> SetAsync(Guid workflowId, string status,
        string? analystPlan = null, string? engineerPlan = null, string? targetTool = null)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ChatDbContext>();
        var wf = await db.Workflows.FindAsync(workflowId);
        if (wf == null) return null;

        wf.Status = status;
        if (analystPlan != null) wf.AnalystPlan = analystPlan;
        if (engineerPlan != null) wf.EngineerPlan = engineerPlan;
        if (targetTool != null) wf.TargetTool = targetTool;
        if (status != WorkflowStatuses.Pending && status != WorkflowStatuses.Queued && wf.ExecutedAt == null)
            wf.ExecutedAt = DateTime.UtcNow;
        await db.SaveChangesAsync();

        await PublishAsync(wf);
        return wf;
    }

    /// <summary>
    /// Atomically moves a workflow to <paramref name="status"/> only if its current status is
    /// one of <paramref name="from"/> (so two dispatchers can't both claim it). Publishes on success.
    /// </summary>
    public async Task<bool> TransitionAsync(Guid workflowId, string status, params string[] from)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ChatDbContext>();
        int changed = await db.Workflows
            .Where(w => w.Id == workflowId && from.Contains(w.Status))
            .ExecuteUpdateAsync(s => s.SetProperty(w => w.Status, status));
        if (changed == 0) return false;

        var wf = await db.Workflows.AsNoTracking().FirstOrDefaultAsync(w => w.Id == workflowId);
        if (wf != null) await PublishAsync(wf);
        return true;
    }

    /// <summary>Sends the current state of a workflow to every client (e.g. after it was created).</summary>
    public Task PublishAsync(TeamWorkflow wf) => _hub.Clients.All.SendAsync(StateEvent, ToDto(wf));

    public static WorkflowDto ToDto(TeamWorkflow w) => new()
    {
        Id = w.Id,
        OriginalTask = w.OriginalTask,
        AnalystPlan = w.AnalystPlan,
        EngineerPlan = w.EngineerPlan,
        TargetTool = w.TargetTool,
        Status = w.Status,
        CreatedAt = w.CreatedAt,
        ExecutedAt = w.ExecutedAt,
        WorkspacePath = w.WorkspacePath,
        CurrentStep = WorkflowStatuses.DescribeStep(w.Status, w.AnalystPlan, w.EngineerPlan),
    };
}
