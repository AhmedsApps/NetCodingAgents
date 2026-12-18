using CodingAgents.Worker.Tools;
using Xunit;

namespace CodingAgents.Worker.Tests;

/// <summary>
/// The Executor's file tools. Each test is a failure that really happened; the paired
/// "does not" tests guard against the fix becoming a false positive.
/// </summary>
public class FileToolsTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("cat-tools-").FullName;
    private readonly WorkspaceTools _tools;

    public FileToolsTests() => _tools = new WorkspaceTools(_dir, 1);

    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private string PathOf(string name) => Path.Combine(_dir, name);

    // Project-5: the file had LF lines + one CRLF; the model's edit failed to match and it
    // fell back to PowerShell.
    [Fact]
    public void EditFile_LfTextOnCrlfFile_Succeeds_AndKeepsCrlf()
    {
        File.WriteAllText(PathOf("a.html"), "<ul>\r\n  <li>One</li>\r\n  <li>Two</li>\r\n</ul>\r\n");
        var result = _tools.EditFile("a.html", "  <li>One</li>\n  <li>Two</li>", "  <li>One</li>\n  <li>Three</li>");

        Assert.StartsWith("Success", result);
        var text = File.ReadAllText(PathOf("a.html"));
        Assert.Contains("Three", text);
        Assert.DoesNotMatch("(?<!\r)\n", text); // still CRLF everywhere
    }

    [Fact]
    public void EditFile_CrlfTextOnLfFile_Succeeds()
    {
        File.WriteAllText(PathOf("b.txt"), "alpha\nbeta\ngamma\n");
        Assert.StartsWith("Success", _tools.EditFile("b.txt", "alpha\r\nbeta", "alpha\r\nBETA"));
        Assert.Equal("alpha\nBETA\ngamma\n", File.ReadAllText(PathOf("b.txt")));
    }

    [Fact]
    public void EditFile_MixedLineEndingsFile_LfTextMatches()
    {
        // Exactly the Project-5 shape: LF content plus a single trailing CRLF.
        File.WriteAllText(PathOf("c.html"), "<div>\n  <p>150+</p>\n</div>\r\n");
        Assert.StartsWith("Success", _tools.EditFile("c.html", "<div>\n  <p>150+</p>", "<div>\n  <p>[COUNT]</p>"));
        Assert.Contains("[COUNT]", File.ReadAllText(PathOf("c.html")));
    }

    [Fact]
    public void EditFile_TextCopiedWithReadFileLineNumbers_Succeeds_WithoutWritingTheNumbers()
    {
        File.WriteAllText(PathOf("d.cs"), "class A\n{\n    int x = 1;\n}\n");
        Assert.StartsWith("Success", _tools.EditFile("d.cs", "3:     int x = 1;", "3:     int x = 2;"));
        var text = File.ReadAllText(PathOf("d.cs"));
        Assert.Contains("    int x = 2;", text);
        Assert.DoesNotContain("3:", text);
    }

    [Fact]
    public void EditFile_TextThatIsNotInTheFile_Fails_AndLeavesFileUnchanged()
    {
        const string original = "one\ntwo\n";
        File.WriteAllText(PathOf("e.txt"), original);
        Assert.StartsWith("Error", _tools.EditFile("e.txt", "three", "four"));
        Assert.Equal(original, File.ReadAllText(PathOf("e.txt")));
        Assert.Empty(_tools.ChangedFiles);
    }

    // Whole files were sent to the model: a 224 KB file went back and forth every turn.
    [Fact]
    public void ReadFile_LargeFile_ReturnsOneRange_WithContinuationHint()
    {
        File.WriteAllLines(PathOf("big.cs"), Enumerable.Range(1, 3000).Select(i => $"// line {i} " + new string('a', 60)));
        var result = _tools.ReadFile("big.cs");

        Assert.Contains("lines 1-200 of 3000", result);
        Assert.Contains("startLine: 201", result);
        Assert.True(result.Length < 20_000, $"returned {result.Length} chars");
    }

    [Fact]
    public void ReadFile_Range_ReturnsRequestedLines()
    {
        File.WriteAllLines(PathOf("r.txt"), Enumerable.Range(1, 50).Select(i => $"row {i}"));
        var result = _tools.ReadFile("r.txt", startLine: 10, maxLines: 3);
        Assert.Contains("10: row 10", result);
        Assert.Contains("12: row 12", result);
        Assert.DoesNotContain("13: row 13", result);
    }

    [Fact]
    public void LargeCommandOutput_IsAReference_ReadableInParts()
    {
        var result = _tools.ExecuteCommand("1..4000 | ForEach-Object { \"build line $_ ok\" }");
        Assert.Contains("reference R1", result);
        Assert.True(result.Length < 4_000, $"returned {result.Length} chars");
        Assert.Contains("build line 1 ok", _tools.ReadReference("R1", 1, 5));
    }

    [Fact]
    public void SmallCommandOutput_IsReturnedWhole()
    {
        var result = _tools.ExecuteCommand("Write-Output 'hello'");
        Assert.Contains("hello", result);
        Assert.DoesNotContain("reference R", result);
    }

    // Reviewers read the agents' memory files (519k chars) and overflowed the context.
    [Fact]
    public void OldAgentMemoryFiles_AreHiddenFromFileTools()
    {
        File.WriteAllText(PathOf(".memory_DotNetReviewer.json"), "[{\"secret\":\"SiteGenerator\"}]");
        File.WriteAllText(PathOf("real.cs"), "class SiteGenerator {}");

        Assert.StartsWith("Error", _tools.ReadFile(".memory_DotNetReviewer.json"));
        Assert.DoesNotContain(".memory_", _tools.ListFiles());
        var search = _tools.SearchInFiles("SiteGenerator");
        Assert.Contains("real.cs", search);
        Assert.DoesNotContain(".memory_", search);
    }

    [Fact]
    public void SearchInFiles_CutsVeryLongLines()
    {
        File.WriteAllText(PathOf("min.js"), "var x='needle';" + new string('z', 100_000));
        var result = _tools.SearchInFiles("needle");
        Assert.True(result.Length < 1_000, $"returned {result.Length} chars");
    }
}
