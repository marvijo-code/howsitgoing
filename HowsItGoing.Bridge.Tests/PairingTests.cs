using System.Net;
using FluentAssertions;
using HowsItGoing.Bridge.Security;
using HowsItGoing.Bridge.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NUnit.Framework;

namespace HowsItGoing.Bridge.Tests;

/// <summary>
/// An 8-character code is small enough that its safety comes entirely from the surrounding rules:
/// no window means no redeem, one success burns it, and a few wrong guesses burn it. These tests
/// pin those rules.
/// </summary>
[TestFixture]
public sealed class PairingTests
{
    private string _appDataOverride = string.Empty;
    private PairingService _pairing = null!;
    private PairedDeviceStore _devices = null!;

    [SetUp]
    public void SetUp()
    {
        // Point the store at a temp root so tests never touch the developer's real paired devices.
        _appDataOverride = Path.Combine(Path.GetTempPath(), "hig-pair-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_appDataOverride);

        _devices = new PairedDeviceStore(_appDataOverride);
        _pairing = new PairingService(_devices, NullLogger<PairingService>.Instance);
    }

    [TearDown]
    public void TearDown()
    {
        try
        {
            if (Directory.Exists(_appDataOverride))
            {
                Directory.Delete(_appDataOverride, recursive: true);
            }
        }
        catch (IOException)
        {
            // Leftover temp state must not fail the run.
        }
    }

    [Test]
    public async Task Redeem_is_rejected_when_no_pairing_window_is_open()
    {
        _pairing.IsPairingActive.Should().BeFalse();

        var result = await _pairing.TryRedeemAsync("ABCD2345", "attacker", CancellationToken.None);

        result.Should().BeNull();
    }

    [Test]
    public void Generated_code_avoids_visually_ambiguous_characters()
    {
        var code = _pairing.StartPairing().Code;

        code.Should().HaveLength(8);
        code.Should().MatchRegex("^[A-HJ-NP-Z2-9]+$", "0/O/1/I are misread when copied by eye");
    }

    [Test]
    public async Task A_code_can_only_be_redeemed_once()
    {
        var code = _pairing.StartPairing().Code;

        var first = await _pairing.TryRedeemAsync(code, "Phone", CancellationToken.None);
        var second = await _pairing.TryRedeemAsync(code, "Impostor", CancellationToken.None);

        first.Should().NotBeNull();
        second.Should().BeNull();
        _pairing.IsPairingActive.Should().BeFalse();
    }

    [Test]
    public async Task Wrong_codes_burn_the_window_so_the_short_code_cannot_be_brute_forced()
    {
        var code = _pairing.StartPairing().Code;

        for (var attempt = 0; attempt < 5; attempt++)
        {
            (await _pairing.TryRedeemAsync("ZZZZZZZZ", "guesser", CancellationToken.None)).Should().BeNull();
        }

        _pairing.IsPairingActive.Should().BeFalse();

        // Even the real code no longer works: the window is gone.
        (await _pairing.TryRedeemAsync(code, "Phone", CancellationToken.None)).Should().BeNull();
    }

    [Test]
    public async Task Redeeming_issues_a_long_token_that_authenticates_and_can_be_revoked()
    {
        var code = _pairing.StartPairing().Code;
        var paired = await _pairing.TryRedeemAsync(code, "Marvin's Pixel", CancellationToken.None);

        paired.Should().NotBeNull();
        // 32 random bytes, base64: far beyond guessing, unlike the pairing code itself.
        paired!.AccessToken.Length.Should().BeGreaterThanOrEqualTo(40);
        paired.DeviceName.Should().Be("Marvin's Pixel");

        (await _devices.TryAuthenticateAsync(paired.AccessToken, CancellationToken.None)).Should().NotBeNull();
        (await _devices.TryAuthenticateAsync("not-the-token", CancellationToken.None)).Should().BeNull();

        (await _devices.RevokeAsync(paired.DeviceId, CancellationToken.None)).Should().BeTrue();
        (await _devices.TryAuthenticateAsync(paired.AccessToken, CancellationToken.None)).Should().BeNull();
    }

    [Test]
    public async Task Only_a_hash_of_the_token_is_persisted()
    {
        var code = _pairing.StartPairing().Code;
        var paired = await _pairing.TryRedeemAsync(code, "Phone", CancellationToken.None);

        var storeFile = Path.Combine(_appDataOverride, "HowsItGoing", "paired-devices.json");
        File.Exists(storeFile).Should().BeTrue();

        var contents = await File.ReadAllTextAsync(storeFile);
        contents.Should().NotContain(paired!.AccessToken, "a leaked store file must not be usable as a credential");
        contents.Should().Contain(PairedDeviceStore.HashToken(paired.AccessToken));
    }

    [Test]
    public async Task Codes_are_matched_case_insensitively_so_typing_is_forgiving()
    {
        var code = _pairing.StartPairing().Code;

        var paired = await _pairing.TryRedeemAsync(code.ToLowerInvariant(), "Phone", CancellationToken.None);

        paired.Should().NotBeNull();
    }

    [Test]
    public void Cancelling_closes_the_window()
    {
        _pairing.StartPairing();
        _pairing.IsPairingActive.Should().BeTrue();

        _pairing.CancelPairing();

        _pairing.IsPairingActive.Should().BeFalse();
    }

    [Test]
    public async Task Only_api_pair_is_anonymous_and_other_pair_routes_require_auth()
    {
        var options = new BridgeOptions { AccessToken = "static-secret" };

        var pairContext = CreateContext("/api/pair", IPAddress.Parse("192.168.1.50"));
        var pairReachedNext = await InvokeMiddlewareAsync(options, pairContext);
        pairReachedNext.Should().BeTrue();

        string[] protectedPaths =
        [
            "/api/pair/",
            "/api/pair/start",
            "/api/pair/cancel",
            "/api/pair/status",
            "/api/pair/devices",
            "/api/pair/devices/abc",
            "/api/sessions"
        ];

        foreach (var path in protectedPaths)
        {
            var remoteContext = CreateContext(path, IPAddress.Parse("192.168.1.50"));
            (await InvokeMiddlewareAsync(options, remoteContext)).Should().BeFalse($"{path} must reject anonymous remote callers");
            remoteContext.Response.StatusCode.Should().Be(StatusCodes.Status401Unauthorized);

            var loopbackContext = CreateContext(path, IPAddress.Loopback);
            (await InvokeMiddlewareAsync(options, loopbackContext)).Should().BeFalse($"{path} must reject unauthenticated loopback callers when Bridge:AccessToken is set");
            loopbackContext.Response.StatusCode.Should().Be(StatusCodes.Status401Unauthorized);
        }
    }

    [Test]
    public async Task Paired_device_token_authenticates_remote_requests_until_revoked()
    {
        var options = new BridgeOptions();
        var code = _pairing.StartPairing().Code;
        var paired = await _pairing.TryRedeemAsync(code, "Phone", CancellationToken.None);
        paired.Should().NotBeNull();

        var authorizedContext = CreateContext("/api/pair/devices", IPAddress.Parse("192.168.1.50"), paired!.AccessToken);
        (await InvokeMiddlewareAsync(options, authorizedContext)).Should().BeTrue();
        authorizedContext.Items.Should().ContainKey("PairedDevice");

        (await _devices.RevokeAsync(paired.DeviceId, CancellationToken.None)).Should().BeTrue();

        var revokedContext = CreateContext("/api/pair/devices", IPAddress.Parse("192.168.1.50"), paired.AccessToken);
        (await InvokeMiddlewareAsync(options, revokedContext)).Should().BeFalse();
        revokedContext.Response.StatusCode.Should().Be(StatusCodes.Status401Unauthorized);
    }

    private static DefaultHttpContext CreateContext(string path, IPAddress remoteIp, string? bearerToken = null)
    {
        var context = new DefaultHttpContext
        {
            Connection = { RemoteIpAddress = remoteIp },
            Response = { Body = new MemoryStream() }
        };
        context.Request.Path = path;
        if (bearerToken is not null)
        {
            context.Request.Headers.Authorization = $"Bearer {bearerToken}";
        }

        return context;
    }

    private async Task<bool> InvokeMiddlewareAsync(BridgeOptions options, HttpContext context)
    {
        var reachedNext = false;
        var middleware = new BridgeAccessMiddleware(
            _ =>
            {
                reachedNext = true;
                return Task.CompletedTask;
            },
            new StaticOptionsMonitor<BridgeOptions>(options),
            NullLogger<BridgeAccessMiddleware>.Instance);

        await middleware.InvokeAsync(context, _devices);
        return reachedNext;
    }

    private sealed class StaticOptionsMonitor<T>(T currentValue) : IOptionsMonitor<T>
    {
        public T CurrentValue => currentValue;
        public T Get(string? name) => currentValue;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }
}
