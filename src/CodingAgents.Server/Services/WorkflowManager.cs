using System;
using System.Collections.Generic;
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
/// Dispatches workflows to the worker. All status changes go through
/// <see cref="WorkflowStatusService"/>, which saves and publishes them.
/// </summary>
public class WorkflowManager
{
    // Time a worker gets to reconnect (network blip, server restart during a deploy) before
    // its in-flight workflows are treated as abandoned.
    public static readonly TimeSpan ReconnectGrace = TimeSpan.FromSeconds(90);

    private readonly IServiceProvider _serviceProvider;
    private readonly IHubContext<ChatHub> _hubContext;
    private readonly WorkerRegistry _workers;
    private readonly WorkflowStatusService _status;

    public WorkflowManager(IServiceProvider serviceProvider, IHubContext<ChatHub> hubContext, WorkerRegistry workers, WorkflowStatusService status)
    {
        _serviceProvider = serviceProvider;
        _hubContext = hubContext;
        _workers = workers;
        _status = status;
    }

    public void StartWorkflow(Guid workflowId)
    {
        _ = Task.Run(() => DispatchWorkflowAsync(workflowId));
    }

    public async Task ProcessQueueAsync()
    {
        using var scope = _serviceProvider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ChatDbContext>();

        var queued = await db.Workflows
            .Where(w => w.Status == WorkflowStatuses.Queued)
            .OrderBy(w => w.CreatedAt)
            .Select(w => w.Id)
            .ToListAsync();

        foreach (var id in queued)
        {
            _ = Task.Run(() => DispatchWorkflowAsync(id));
        }
    }

    /// <summary>
    /// A worker disconnected. Its workflows are re-queued only if no worker has claimed them
    /// back after <see cref="ReconnectGrace"/>. Before, they were re-queued at once, so a
    /// brief disconnect made the same workflow both "Queued" and still running on the worker.
    /// </summary>
    public void RequeueInterruptedWorkflowsAfterGrace(IReadOnlyCollection<Guid> workflowIds)
    {
        if (workflowIds.Count == 0) return;
        _ = Task.Run(async () =>
        {
            await Task.Delay(ReconnectGrace);
            bool anyRequeued = false;
            foreach (var workflowId in workflowIds)
            {
                if (_workers.IsOwnedByConnectedWorker(workflowId)) continue; // reclaimed after reconnect

                bool requeued = await _status.TransitionAsync(workflowId, WorkflowStatuses.Queued,
                    InFlightStatusesInDb(workflowId));
                if (requeued)
                {
                    anyRequeued = true;
                    await LogProgressAsync(workflowId, "Queue",
                        $"The worker running this workflow disconnected and did not come back within {ReconnectGrace.TotalSeconds:0} seconds. It was re-queued and will resume when a worker is available.");
                }
            }
            if (anyRequeued && _workers.IsAnyConnected) await ProcessQueueAsync();
        });
    }

    /// <summary>
    /// After a server (re)start: fails workflows that were in progress but that no worker
    /// claimed within the grace period. Workflows the worker is still running are left alone.
    /// </summary>
    public async Task FailUnclaimedAfterGraceAsync(TimeSpan grace)
    {
        try
        {
            await Task.Delay(grace);
            using var scope = _serviceProvider.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ChatDbContext>();
            var inFlight = await db.Workflows
                .Where(w => w.Status != WorkflowStatuses.Pending && w.Status != WorkflowStatuses.Queued
                         && w.Status != WorkflowStatuses.Completed && w.Status != WorkflowStatuses.Failed
                         && w.Status != WorkflowStatuses.Stalemate && w.Status != WorkflowStatuses.Cancelled)
                .Select(w => w.Id)
                .ToListAsync();

            foreach (var id in inFlight.Where(id => !_workers.IsOwnedByConnectedWorker(id)))
            {
                await _status.SetAsync(id, WorkflowStatuses.Failed);
                await LogProgressAsync(id, "Error",
                    $"This workflow was in progress when the server restarted, and no worker resumed it within {grace.TotalSeconds:0} seconds, so it was marked as failed. Send a follow-up to continue it.");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Startup Reconcile Error] {ex.Message}");
        }
    }

    // Any status that means "a worker is running it". Read fresh so a status written after the
    // disconnect (e.g. the worker finished just before dropping) is respected.
    private string[] InFlightStatusesInDb(Guid workflowId)
    {
        using var scope = _serviceProvider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ChatDbContext>();
        var current = db.Workflows.Where(w => w.Id == workflowId).Select(w => w.Status).FirstOrDefault();
        return current == null || WorkflowStatuses.IsFinished(current) || current == WorkflowStatuses.Queued
            ? Array.Empty<string>()
            : new[] { current };
    }

    private async Task DispatchWorkflowAsync(Guid workflowId)
    {
        // Atomically claim the workflow so it can only be dispatched once, even if both
        // StartWorkflow and ProcessQueueAsync race to pick it up.
        if (!await _status.TransitionAsync(workflowId, WorkflowStatuses.Executing, WorkflowStatuses.Pending, WorkflowStatuses.Queued))
            return;

        try
        {
            var workerConnectionId = _workers.GetWorkerConnectionId();
            if (string.IsNullOrEmpty(workerConnectionId))
            {
                await _status.SetAsync(workflowId, WorkflowStatuses.Queued);
                await LogProgressAsync(workflowId, "Queue", "Local PC Agent Worker is offline. Task queued; it will run automatically when a worker connects.");
                return;
            }

            using var scope = _serviceProvider.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ChatDbContext>();
            // Include any plans already produced so a resumed workflow doesn't redo the
            // analyst and engineer phases from scratch.
            var meta = await db.Workflows
                .Where(w => w.Id == workflowId)
                .Select(w => new { w.OriginalTask, w.WorkspacePath, w.AnalystPlan, w.EngineerPlan })
                .FirstOrDefaultAsync();

            // Record ownership before relaying so a disconnect during/after the send is
            // still attributable to this worker and can be recovered.
            _workers.AssignWorkflow(workflowId, workerConnectionId);

            await LogProgressAsync(workflowId, "System", "Relaying development workflow to local PC worker...");
            await _hubContext.Clients.Client(workerConnectionId).SendAsync("ExecuteWorkflow",
                workflowId,
                meta?.OriginalTask ?? string.Empty,
                meta?.WorkspacePath ?? string.Empty,
                meta?.AnalystPlan ?? string.Empty,
                meta?.EngineerPlan ?? string.Empty);
        }
        catch (Exception ex)
        {
            _workers.ReleaseWorkflow(workflowId);
            await _status.SetAsync(workflowId, WorkflowStatuses.Failed);
            await LogProgressAsync(workflowId, "Error", $"Dispatcher Error: {ex.Message}");
        }
    }

    private async Task LogProgressAsync(Guid workflowId, string stage, string message)
    {
        try
        {
            using var scope = _serviceProvider.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ChatDbContext>();

            var log = new WorkflowLog
            {
                WorkflowId = workflowId,
                Stage = stage,
                Message = message,
                Timestamp = DateTime.UtcNow
            };

            db.WorkflowLogs.Add(log);
            await db.SaveChangesAsync();

            await _hubContext.Clients.Group(workflowId.ToString()).SendAsync("ReceiveWorkflowLog", new WorkflowLogDto
            {
                WorkflowId = workflowId,
                Stage = stage,
                Message = message,
                Timestamp = log.Timestamp
            });
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Error logging workflow progress: {ex.Message}");
        }
    }
}
