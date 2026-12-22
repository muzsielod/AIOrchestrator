using Xunit;
using AIOrchestrator.Infrastructure.Providers;

namespace AIOrchestrator.Core.Tests.Providers;

public sealed class CodexCliSpecialistServiceTests
{
    [Fact]
    public void ChatGptOAuthIsTheOnlyAcceptedLoginForPlanUsage()
    {
        var result = CodexCliSpecialistService.ClassifyLoginStatus(
            0, "Logged in using ChatGPT");

        Assert.Equal(CodexLoginClassification.ChatGPT, result);
    }

    [Fact]
    public void ApiKeyLoginIsDetectedButNotAcceptedAsChatGptPlanUsage()
    {
        var result = CodexCliSpecialistService.ClassifyLoginStatus(
            0, "API key configured - sk-****");

        Assert.Equal(CodexLoginClassification.ApiKey, result);
    }

    [Theory]
    [InlineData("Logged in using access token")]
    [InlineData("Logged in using personal access token")]
    [InlineData("Logged in using workload identity")]
    public void NonChatGptCredentialsAreNotAccepted(string output)
    {
        var result = CodexCliSpecialistService.ClassifyLoginStatus(0, output);

        Assert.Equal(CodexLoginClassification.OtherCredential, result);
    }

    [Fact]
    public void NonZeroExitFailsClosedEvenWhenOutputLooksAuthenticated()
    {
        var result = CodexCliSpecialistService.ClassifyLoginStatus(
            1, "Logged in using ChatGPT");

        Assert.Equal(CodexLoginClassification.NotLoggedIn, result);
    }

    [Theory]
    [InlineData("Not logged in")]
    [InlineData("")]
    [InlineData("An unexpected Codex status response")]
    public void MissingOrUnknownStatusFailsClosed(string output)
    {
        var result = CodexCliSpecialistService.ClassifyLoginStatus(1, output);

        Assert.Equal(CodexLoginClassification.NotLoggedIn, result);
    }
}
