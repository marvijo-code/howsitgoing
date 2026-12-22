using FluentAssertions;
using HowsItGoing.Contracts;

namespace HowsItGoing.Tests;

public class AppSettingsTests
{
    [Test]
    public void AppSettings_defaults_to_gpt_5_4_high()
    {
        var settings = new AppSettings();

        settings.AgentModel.Should().Be(CodexLaunchDefaults.DefaultModel);
        settings.AgentReasoningEffort.Should().Be(CodexLaunchDefaults.DefaultReasoningEffort);
    }

    [Test]
    public void CodexLaunchDefaults_create_request_trims_and_applies_defaults()
    {
        var request = CodexLaunchDefaults.CreateRequest(
            @" C:\dev\howsitgoing ",
            " Reply with exactly: ok \n",
            model: " ",
            reasoningEffort: null);

        request.RepoPath.Should().Be(@"C:\dev\howsitgoing");
        request.Prompt.Should().Be("Reply with exactly: ok");
        request.Model.Should().Be(CodexLaunchDefaults.DefaultModel);
        request.ReasoningEffort.Should().Be(CodexLaunchDefaults.DefaultReasoningEffort);
    }

    [Test]
    public void Updating_or_clearing_bridge_access_token_preserves_other_settings()
    {
        var lastSeen = new DateTimeOffset(2026, 12, 20, 10, 0, 0, TimeSpan.Zero);
        var original = new AppSettings
        {
            BridgeBaseUrl = "http://192.168.1.50:5217",
            BridgeAccessToken = "initial-token",
            MonitoringEnabled = false,
            AgentRepoPath = "/home/user/repo",
            AgentModel = "custom-model",
            AgentProvider = AgentProviders.OpenCode,
            AgentReasoningEffort = "medium",
            LastSeenNotificationAt = lastSeen,
            IssueRepositories = "owner/repo",
            ThemePreference = "Light",
            NotificationSoundUri = "content://media/tone/7",
            NotificationVibration = false,
            NotificationImportance = "High",
            NotificationPollSeconds = 60,
            NotificationKinds = "GitHubPush,AgentRunFailed",
            NotificationQuietStartHour = 22,
            NotificationQuietEndHour = 7
        };

        var paired = original with { BridgeAccessToken = "paired-device-token" };
        var unpaired = paired with { BridgeAccessToken = string.Empty };

        paired.BridgeAccessToken.Should().Be("paired-device-token");
        paired.Should().Be(original with { BridgeAccessToken = "paired-device-token" });
        paired.BridgeBaseUrl.Should().Be("http://192.168.1.50:5217");
        paired.MonitoringEnabled.Should().BeFalse();
        paired.LastSeenNotificationAt.Should().Be(lastSeen);
        paired.NotificationSoundUri.Should().Be("content://media/tone/7");
        paired.NotificationVibration.Should().BeFalse();
        paired.NotificationImportance.Should().Be("High");
        paired.NotificationPollSeconds.Should().Be(60);
        paired.NotificationKinds.Should().Be("GitHubPush,AgentRunFailed");
        paired.NotificationQuietStartHour.Should().Be(22);
        paired.NotificationQuietEndHour.Should().Be(7);

        unpaired.BridgeAccessToken.Should().BeEmpty();
        unpaired.BridgeBaseUrl.Should().Be("http://192.168.1.50:5217");
        unpaired.MonitoringEnabled.Should().BeFalse();
        unpaired.LastSeenNotificationAt.Should().Be(lastSeen);
        unpaired.NotificationSoundUri.Should().Be("content://media/tone/7");
        unpaired.NotificationVibration.Should().BeFalse();
        unpaired.NotificationImportance.Should().Be("High");
        unpaired.NotificationPollSeconds.Should().Be(60);
        unpaired.NotificationKinds.Should().Be("GitHubPush,AgentRunFailed");
        unpaired.NotificationQuietStartHour.Should().Be(22);
        unpaired.NotificationQuietEndHour.Should().Be(7);
    }
}
