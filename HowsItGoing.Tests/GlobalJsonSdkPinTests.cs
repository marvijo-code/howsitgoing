using System.Text.Json;

namespace HowsItGoing.Tests;

public class GlobalJsonSdkPinTests
{
    private static readonly string[] AllowedRollForwardModes =
    [
        "latestFeature",
        "latestPatch",
        "feature",
        "patch",
        "disable"
    ];

    private static JsonDocument LoadGlobalJson()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "global.json");
            if (File.Exists(candidate))
            {
                var json = File.ReadAllText(candidate);
                return JsonDocument.Parse(
                    json,
                    new JsonDocumentOptions
                    {
                        CommentHandling = JsonCommentHandling.Skip,
                        AllowTrailingCommas = true
                    });
            }

            dir = dir.Parent;
        }

        throw new FileNotFoundException(
            $"Could not locate global.json walking upward from {AppContext.BaseDirectory}.");
    }

    [Test]
    public void SdkVersion_IsPinnedToNet90()
    {
        using var doc = LoadGlobalJson();
        doc.RootElement.TryGetProperty("sdk", out var sdk).Should().BeTrue();
        sdk.TryGetProperty("version", out var versionElement).Should().BeTrue();

        var versionString = versionElement.GetString();
        versionString.Should().NotBeNullOrWhiteSpace();
        Version.TryParse(versionString, out var parsed).Should().BeTrue();
        parsed!.Major.Should().Be(9);
        parsed.Minor.Should().Be(0);
    }

    [Test]
    public void SdkRollForward_StaysWithinNet90()
    {
        using var doc = LoadGlobalJson();
        doc.RootElement.TryGetProperty("sdk", out var sdk).Should().BeTrue();
        sdk.TryGetProperty("rollForward", out var rollForwardElement).Should().BeTrue();

        var rollForward = rollForwardElement.GetString();
        rollForward.Should().BeOneOf(AllowedRollForwardModes);
    }

    [Test]
    public void SdkAllowPrereleaseAndUnoSdk_ArePreserved()
    {
        using var doc = LoadGlobalJson();
        doc.RootElement.TryGetProperty("sdk", out var sdk).Should().BeTrue();
        sdk.TryGetProperty("allowPrerelease", out var allowPrerelease).Should().BeTrue();
        allowPrerelease.GetBoolean().Should().BeFalse();

        doc.RootElement.TryGetProperty("msbuild-sdks", out var msbuildSdks).Should().BeTrue();
        msbuildSdks.TryGetProperty("Uno.Sdk", out var unoSdk).Should().BeTrue();
        unoSdk.GetString().Should().Be("6.2.29");
    }
}
