using AIOrchestrator.Application.Execution;
using Xunit;

namespace AIOrchestrator.Core.Tests.Application;

public sealed class ChatTaskProtocolTests
{
    [Fact]
    public void ParsesStructuredAssistantMessage()
    {
        var response = ChatTaskProtocol.ParseResponse("""{"type":"message","text":"Hello from the local model."}""");

        Assert.True(response.IsStructured);
        Assert.Equal("Hello from the local model.", response.Text);
        Assert.Null(response.WaitSuggestion);
    }

    [Fact]
    public void ParsesBoundedWaitSuggestionWithoutSchedulingIt()
    {
        var response = ChatTaskProtocol.ParseResponse(
            """{"type":"wait","delaySeconds":120,"explanation":"The local dependency may recover shortly."}""");

        Assert.True(response.IsStructured);
        Assert.Empty(response.Text);
        Assert.Equal(TimeSpan.FromSeconds(120), response.WaitSuggestion?.SuggestedDelay);
        Assert.Equal("The local dependency may recover shortly.", response.WaitSuggestion?.Explanation);
    }

    [Theory]
    [InlineData(4)]
    [InlineData(604801)]
    public void RejectsWaitSuggestionsOutsideAllowedDelay(int delaySeconds)
    {
        var response = ChatTaskProtocol.ParseResponse(
            $$"""{"type":"wait","delaySeconds":{{delaySeconds}},"explanation":"wait"}""");

        Assert.False(response.IsStructured);
        Assert.Null(response.WaitSuggestion);
        Assert.Contains("wait", response.Text);
    }

    [Fact]
    public void RejectsUnknownFieldsAndNeverInfersWaitFromMalformedOutput()
    {
        const string output = """{"type":"wait","delaySeconds":120,"explanation":"wait","taskId":"attacker-controlled"}""";
        var response = ChatTaskProtocol.ParseResponse(output);

        Assert.False(response.IsStructured);
        Assert.Null(response.WaitSuggestion);
        Assert.Equal(output, response.Text);
    }

    [Fact]
    public void TreatsPlainTextAndInvalidJsonAsOrdinaryAssistantText()
    {
        const string output = "I might need to wait before continuing.";
        var response = ChatTaskProtocol.ParseResponse(output);

        Assert.False(response.IsStructured);
        Assert.Null(response.WaitSuggestion);
        Assert.Equal(output, response.Text);
    }

    [Fact]
    public void RejectsEmptyStructuredMessage()
    {
        var response = ChatTaskProtocol.ParseResponse("""{"type":"message","text":" "}""");

        Assert.False(response.IsStructured);
        Assert.Null(response.WaitSuggestion);
    }
}
