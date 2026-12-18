using Xunit;
using AgentWorker = global::Worker;

namespace CodingAgents.Worker.Tests;

/// <summary>The fix loop: what the Executor and the reviewers are told each round.</summary>
public class ReviewLoopTests
{
    private const string Comments = ".NET reviewer:\nTest TitleTest fails: expected '—' but got '&#x2014;'.\n\nArchitect reviewer:\nFooter year is hard-coded to 2025.";

    // The Executor only got the Engineer's rewrite, which could drop reviewer items.
    [Fact]
    public void Executor_GetsReviewerCommentsVerbatim_WithTheEngineerInstruction()
    {
        var instruction = AgentWorker.WithReviewerComments("Fix the title encoding.", Comments);
        Assert.StartsWith("Fix the title encoding.", instruction);
        Assert.Contains("Test TitleTest fails: expected '—' but got '&#x2014;'.", instruction);
        Assert.Contains("Footer year is hard-coded to 2025.", instruction);
        Assert.Contains("must be resolved", instruction);
    }

    [Fact]
    public void Executor_WithoutComments_GetsTheInstructionUnchanged() =>
        Assert.Equal("Fix X.", AgentWorker.WithReviewerComments("Fix X.", ""));

    // Each round was a fresh review, so the reviewers' targets kept moving.
    [Fact]
    public void Reviewer_LaterRound_ChecksItsPreviousCommentsFirst()
    {
        var prompt = AgentWorker.WithPreviousComments("Review the code.", Comments);
        Assert.StartsWith("Review the code.", prompt);
        Assert.Contains("YOUR COMMENTS FROM THE PREVIOUS ROUND", prompt);
        Assert.Contains("Footer year is hard-coded to 2025.", prompt);
        Assert.Contains("RESOLVED or NOT RESOLVED", prompt);
        Assert.Contains("NEW issue only if it blocks the task", prompt);
    }

    [Fact]
    public void Reviewer_FirstRound_GetsThePlainPrompt() =>
        Assert.Equal("Review the code.", AgentWorker.WithPreviousComments("Review the code.", ""));
}
