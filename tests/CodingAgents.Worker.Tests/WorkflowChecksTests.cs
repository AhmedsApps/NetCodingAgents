using CodingAgents.Shared;
using CodingAgents.Worker.Tools;
using Xunit;
using AgentWorker = global::Worker; // the worker class is in the global namespace

namespace CodingAgents.Worker.Tests;

/// <summary>
/// The checks that decide whether work was done and where a follow-up starts. False
/// positives (claiming files were written) and false negatives (stopping a run that did
/// write files) both happened.
/// </summary>
public class WorkflowChecksTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("cat-checks-").FullName;
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    // False negative (Project-5): the Executor changed index.html through PowerShell; the
    // check only counted WriteFile/EditFile and stopped the run as "wrote no files".
    [Fact]
    public void FileWrittenByShellCommand_CountsAsWritten()
    {
        var start = DateTime.UtcNow.AddSeconds(-1);
        var tools = new WorkspaceTools(_dir, 1);
        tools.ExecuteCommand("Set-Content -Path page.html -Value '<p>hi</p>' -Encoding UTF8");

        Assert.Empty(tools.ChangedFiles); // the file tools cannot see it...
        Assert.Contains("page.html", AgentWorker.FilesModifiedSince(_dir, start)); // ...the disk check does
    }

    // False positive (PRoject-4): the agents' own memory files made an empty run look done.
    [Fact]
    public void AgentMemoryAndBuildOutput_DoNotCountAsWritten()
    {
        var start = DateTime.UtcNow.AddSeconds(-1);
        File.WriteAllText(Path.Combine(_dir, ".memory_SystemAnalyst.json"), "[]");
        Directory.CreateDirectory(Path.Combine(_dir, "bin"));
        File.WriteAllText(Path.Combine(_dir, "bin", "app.dll"), "x");
        Directory.CreateDirectory(Path.Combine(_dir, "obj"));
        File.WriteAllText(Path.Combine(_dir, "obj", "cache"), "x");

        Assert.Empty(AgentWorker.FilesModifiedSince(_dir, start));
        Assert.Equal(0, AgentWorker.CountWorkspaceFiles(_dir, start));
    }

    [Fact]
    public void FilesFromBeforeTheRun_DoNotCountAsWritten()
    {
        var old = Path.Combine(_dir, "old.cs");
        File.WriteAllText(old, "class Old {}");
        File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddHours(-1));

        Assert.Empty(AgentWorker.FilesModifiedSince(_dir, DateTime.UtcNow.AddSeconds(-1)));
    }

    [Fact]
    public void ReportedFilesThatDoNotExist_AreNotCounted()
    {
        File.WriteAllText(Path.Combine(_dir, "real.cs"), "x");
        Assert.Equal(new[] { "real.cs" }, AgentWorker.ExistingFiles(new[] { "real.cs", "imagined.cs" }, _dir));
    }

    // Follow-up start step: explicit wording is certain; anything else goes to the model.
    [Theory]
    [InlineData("start from the execution step, the plan is fine", WorkflowStartStage.Executor)]
    [InlineData("Start from the execution step", WorkflowStartStage.Executor)]
    [InlineData("continue the implementation, you stopped halfway", WorkflowStartStage.Executor)]
    [InlineData("skip the planning and write the code", WorkflowStartStage.Executor)]
    [InlineData("just review the current code", WorkflowStartStage.Review)]
    [InlineData("redo the engineering plan using Blazor instead", WorkflowStartStage.Engineer)]
    [InlineData("start over, I want a mobile app instead", WorkflowStartStage.Analyst)]
    public void ExplicitStageWording_IsRecognised(string message, string expected) =>
        Assert.Equal(expected, AgentWorker.MatchExplicitStage(message));

    [Theory]
    [InlineData("the header color is wrong, make it blue")]
    [InlineData("add a contact form")]
    [InlineData("Check the project and fix whatever is broken")]
    public void MessagesWithoutStageWording_AreNotGuessed(string message) =>
        Assert.Null(AgentWorker.MatchExplicitStage(message));

    [Theory]
    [InlineData(WorkflowStartStage.Analyst, false, false, true)]
    [InlineData(WorkflowStartStage.Engineer, false, false, false)]
    [InlineData(WorkflowStartStage.Engineer, true, false, true)]
    [InlineData(WorkflowStartStage.Executor, true, false, false)]
    [InlineData(WorkflowStartStage.Executor, true, true, true)]
    [InlineData(WorkflowStartStage.Review, true, true, true)]
    public void StartStep_NeedsItsSavedPlans(string stage, bool hasAnalyst, bool hasEngineer, bool ok) =>
        Assert.Equal(ok, AgentWorker.PrerequisitesMet(stage, hasAnalyst, hasEngineer));

    // The status bar text: every status the pipeline uses maps to a readable step.
    [Theory]
    [InlineData("Applying Fixes (Iteration 2)", "", "", "Executor · iteration 2")]
    [InlineData("Reviewing (Iteration 1)", "", "", "Reviewers (.NET + Architect) · iteration 1")]
    [InlineData("Validating (Iteration 3)", "", "", "Engineer validating review issues · iteration 3")]
    [InlineData("Executing", "", "", "System Analyst")]
    [InlineData("Executing", "plan", "", "Software Engineer (planning)")]
    [InlineData("AwaitingRetryConfirmation", "plan", "plan", "Waiting for you: retry or accept")]
    [InlineData("AwaitingStageConfirmation", "plan", "plan", "Waiting for you: pick the step to start from")]
    [InlineData("Failed", "plan", "plan", "Failed")]
    public void CurrentStep_IsDescribed(string status, string analyst, string engineer, string expected) =>
        Assert.Equal(expected, WorkflowStatuses.DescribeStep(status, analyst, engineer));

    [Theory]
    [InlineData("Completed", true)]
    [InlineData("Failed", true)]
    [InlineData("Stalemate", true)]
    [InlineData("Cancelled", true)] // was missing: startup turned Cancelled into Failed
    [InlineData("Executing", false)]
    [InlineData("Queued", false)]
    public void FinishedStatuses(string status, bool finished) =>
        Assert.Equal(finished, WorkflowStatuses.IsFinished(status));
}
