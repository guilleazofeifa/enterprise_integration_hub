using System.Text.RegularExpressions;
using Xunit;

namespace Hub.Services.IntegrationTests;

/// <summary>Documentation that points at files that moved, or lists decisions that do not exist, is worse than none.</summary>
public partial class DocumentationTests
{
    private static readonly string Root = FindRoot();

    private static string FindRoot([System.Runtime.CompilerServices.CallerFilePath] string sourceFile = "")
    {
        foreach (var start in new[] { AppContext.BaseDirectory, Path.GetDirectoryName(sourceFile)! })
        {
            var dir = new DirectoryInfo(start);
            while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "EnterpriseIntegrationHub.slnx")))
            {
                dir = dir.Parent;
            }

            if (dir is not null)
            {
                return dir.FullName;
            }
        }

        throw new InvalidOperationException("Repository root not found.");
    }

    public static TheoryData<string> Documents => new() { "README.md", "docs/architecture.md", "docs/architecture-review.md", "docs/performance.md" };

    [Theory]
    [MemberData(nameof(Documents))]
    public void EveryRelativeLinkPointsAtSomethingThatExists(string document)
    {
        var path = Path.Combine(Root, document);
        var links = MarkdownLink().Matches(File.ReadAllText(path)).Select(m => m.Groups[1].Value)
            .Where(l => !l.StartsWith("http", StringComparison.Ordinal) && !l.StartsWith('#'))
            .Select(l => l.Split('#')[0])
            .ToList();

        Assert.All(links, link =>
        {
            var target = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(path)!, link));
            Assert.True(File.Exists(target) || Directory.Exists(target), $"{document} links to {link}, which does not exist.");
        });
    }

    [Fact]
    public void TheArchitectureDocListsEveryDecisionRecordAndOnlyThose()
    {
        var files = Directory.EnumerateFiles(Path.Combine(Root, "docs", "adr"), "ADR-*.md").Select(f => Path.GetFileName(f)[4..7]).Order().ToList();
        var listed = AdrRow().Matches(File.ReadAllText(Path.Combine(Root, "docs", "architecture.md"))).Select(m => m.Groups[1].Value).Order().ToList();

        Assert.Equal(files, listed);
    }

    [Fact]
    public void ThePerformanceScriptsTheGuideNamesExist()
    {
        var guide = File.ReadAllText(Path.Combine(Root, "docs", "performance.md"));

        foreach (var script in new[] { "orders-api.js", "erp-mock.js", "profiles.js" })
        {
            Assert.Contains(script, guide, StringComparison.Ordinal);
            Assert.True(File.Exists(Path.Combine(Root, "tests", "performance", script)), script);
        }
    }

    [GeneratedRegex(@"\]\(([^)\s]+)\)")]
    private static partial Regex MarkdownLink();

    [GeneratedRegex(@"^\| (\d{3}) \|", RegexOptions.Multiline)]
    private static partial Regex AdrRow();
}
