using AIOrchestrator.Application.Execution;
using Xunit;

namespace AIOrchestrator.Core.Tests.Application;

public sealed class ImplementationProposalParserTests
{
    private const string ValidJson = """
        {
          "schemaVersion": 1,
          "summary": "Update feature",
          "edits": [
            {
              "path": "src/Feature.cs",
              "operation": "replace",
              "expectedSha256": "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef",
              "content": "new content"
            },
            {
              "path": "docs/notes.md",
              "operation": "create",
              "expectedSha256": null,
              "content": "notes"
            }
          ]
        }
        """;

    [Fact]
    public void ParsesValidCreateAndReplaceEdits()
    {
        var proposal = ImplementationProposalParser.Parse(ValidJson);

        Assert.Equal(1, proposal.SchemaVersion);
        Assert.Equal("Update feature", proposal.Summary);
        Assert.Equal(2, proposal.Edits.Count);
        Assert.Equal("replace", proposal.Edits[0].Operation);
        Assert.Equal(64, proposal.Edits[0].ExpectedSha256!.Length);
        Assert.Equal("create", proposal.Edits[1].Operation);
        Assert.Null(proposal.Edits[1].ExpectedSha256);
    }

    [Theory]
    [InlineData("../outside.cs")]
    [InlineData("/rooted.cs")]
    [InlineData("C:/outside.cs")]
    [InlineData("src/../outside.cs")]
    [InlineData(".git/config")]
    [InlineData("secrets/token.txt")]
    [InlineData(".env")]
    [InlineData("appsettings.Development.json")]
    [InlineData("certs/private.pem")]
    public void RejectsUnsafePaths(string path)
    {
        var json = ValidJson.Replace("src/Feature.cs", path, StringComparison.Ordinal);

        Assert.Throws<ImplementationProposalFormatException>(() =>
            ImplementationProposalParser.Parse(json));
    }

    [Fact]
    public void RejectsDuplicateJsonProperties()
    {
        const string json = """
            {
              "schemaVersion": 1,
              "schemaVersion": 1,
              "summary": "Bad duplicate",
              "edits": [
                {
                  "path": "src/Feature.cs",
                  "operation": "replace",
                  "expectedSha256": "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef",
                  "content": "new content"
                }
              ]
            }
            """;

        Assert.Throws<ImplementationProposalFormatException>(() =>
            ImplementationProposalParser.Parse(json));
    }

    [Fact]
    public void RejectsUnknownPropertiesAndAcceptsOnlyOneJsonCodeFence()
    {
        var unknown = ValidJson.Replace(
            "\"schemaVersion\": 1,",
            "\"schemaVersion\": 1, \"applyNow\": true,",
            StringComparison.Ordinal);

        Assert.Throws<ImplementationProposalFormatException>(() =>
            ImplementationProposalParser.Parse(unknown));

        var fenced = ImplementationProposalParser.Parse("```json\n" + ValidJson + "\n```");
        Assert.Equal(2, fenced.Edits.Count);

        Assert.Throws<ImplementationProposalFormatException>(() =>
            ImplementationProposalParser.Parse("Here is the proposal:\n```json\n" + ValidJson + "\n```"));
    }

    [Fact]
    public void AllowsOmittedHashOnlyForCreateEdits()
    {
        var createWithoutHash = ValidJson.Replace(
            "\"expectedSha256\": null,\n",
            string.Empty,
            StringComparison.Ordinal);
        Assert.DoesNotContain("\"expectedSha256\": null", createWithoutHash);

        var proposal = ImplementationProposalParser.Parse(createWithoutHash);
        Assert.Null(proposal.Edits[1].ExpectedSha256);

        var replaceWithoutHash = ValidJson.Replace(
            "\"expectedSha256\": \"0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef\",\n",
            string.Empty,
            StringComparison.Ordinal);
        Assert.DoesNotContain("\"expectedSha256\": \"", replaceWithoutHash);

        Assert.Throws<ImplementationProposalFormatException>(() =>
            ImplementationProposalParser.Parse(replaceWithoutHash));
    }

    [Fact]
    public void RequiresExactHashForReplacementAndNullForCreation()
    {
        var missingHash = ValidJson.Replace(
            "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef",
            "bad-hash",
            StringComparison.Ordinal);
        var createWithHash = ValidJson.Replace(
            "\"expectedSha256\": null",
            "\"expectedSha256\": \"0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef\"",
            StringComparison.Ordinal);

        Assert.Throws<ImplementationProposalFormatException>(() =>
            ImplementationProposalParser.Parse(missingHash));
        Assert.Throws<ImplementationProposalFormatException>(() =>
            ImplementationProposalParser.Parse(createWithHash));
    }

    [Fact]
    public void RejectsDuplicatePathsAndTooManyEdits()
    {
        var duplicate = ValidJson.Replace("docs/notes.md", "src/Feature.cs", StringComparison.Ordinal);
        Assert.Throws<ImplementationProposalFormatException>(() =>
            ImplementationProposalParser.Parse(duplicate));

        var tooMany = ValidJson.Replace(
            "\"edits\": [",
            "\"edits\": [" + string.Join(",", Enumerable.Repeat(
                """
                {
                  "path": "src/Extra.cs",
                  "operation": "create",
                  "expectedSha256": null,
                  "content": "x"
                }
                """, 4)) + ",",
            StringComparison.Ordinal);
        Assert.Throws<ImplementationProposalFormatException>(() =>
            ImplementationProposalParser.Parse(tooMany));
    }

    [Theory]
    [InlineData("CON.txt")]
    [InlineData("src/NUL.cs")]
    [InlineData("folder/bad?.cs")]
    public void RejectsWindowsReservedOrInvalidPathSegments(string path)
    {
        var json = ValidJson.Replace("src/Feature.cs", path, StringComparison.Ordinal);

        Assert.Throws<ImplementationProposalFormatException>(() =>
            ImplementationProposalParser.Parse(json));
    }

    [Fact]
    public void RejectsAggregateContentAboveSixtyThousandCharacters()
    {
        var extraEdits = string.Join(",",
            Enumerable.Range(0, 16).Select(index =>
                EditJson($"src/Extra{index}.cs", new string('x', 4_000))));
        var content = ValidJson.Replace(
            "\"edits\": [",
            "\"edits\": [" + extraEdits + ",",
            StringComparison.Ordinal);

        Assert.Throws<ImplementationProposalFormatException>(() =>
            ImplementationProposalParser.Parse(content));
    }

    private static string EditJson(string path, string content) =>
        System.Text.Json.JsonSerializer.Serialize(new
        {
            path,
            operation = "create",
            expectedSha256 = (string?)null,
            content
        });

    [Fact]
    public void RejectsOversizedContentAndUnknownSchemaVersion()
    {
        var oversized = ValidJson.Replace("new content", new string('x', 4_001), StringComparison.Ordinal);
        var wrongVersion = ValidJson.Replace("\"schemaVersion\": 1", "\"schemaVersion\": 2", StringComparison.Ordinal);

        Assert.Throws<ImplementationProposalFormatException>(() =>
            ImplementationProposalParser.Parse(oversized));
        Assert.Throws<ImplementationProposalFormatException>(() =>
            ImplementationProposalParser.Parse(wrongVersion));
    }
}
