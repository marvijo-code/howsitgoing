using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HowsItGoing.Contracts;

namespace HowsItGoing.Bridge.Security;

/// <summary>
/// Persists the devices that have completed pairing.
///
/// Only a SHA-256 hash of each device token is stored, so the file cannot be used to authenticate
/// if it leaks. The plaintext token exists exactly once, in the pairing response.
/// </summary>
public sealed class PairedDeviceStore
{
    internal static readonly TimeSpan DefaultLastSeenPersistInterval = TimeSpan.FromMinutes(1);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly string _storePath;
    private readonly TimeSpan _lastSeenPersistInterval;
    private readonly TimeProvider _timeProvider;
    private PersistentDeviceState? _state;

    public PairedDeviceStore()
        : this(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData))
    {
    }

    /// <param name="localAppDataPath">
    /// Root to store under. Injectable so tests never write to the real app data directory -
    /// <see cref="Environment.SpecialFolder.LocalApplicationData"/> resolves through the shell,
    /// not the LOCALAPPDATA variable, so it cannot be redirected with an environment override.
    /// </param>
    public PairedDeviceStore(string localAppDataPath)
        : this(localAppDataPath, DefaultLastSeenPersistInterval, TimeProvider.System)
    {
    }

    internal PairedDeviceStore(
        string localAppDataPath,
        TimeSpan lastSeenPersistInterval,
        TimeProvider? timeProvider = null)
    {
        var baseDirectory = Path.Combine(localAppDataPath, "HowsItGoing");
        Directory.CreateDirectory(baseDirectory);
        _storePath = Path.Combine(baseDirectory, "paired-devices.json");
        _lastSeenPersistInterval = lastSeenPersistInterval;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    internal static string HashToken(string token) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    public async Task<PairingRedeemResponse> AddAsync(string deviceName, CancellationToken cancellationToken)
    {
        // 32 bytes: this is the long-lived credential, unlike the 8-character pairing code.
        var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var device = new PairedDevice
        {
            DeviceId = Guid.NewGuid().ToString("N"),
            DeviceName = deviceName,
            TokenHash = HashToken(token),
            PairedAt = _timeProvider.GetUtcNow()
        };

        await _gate.WaitAsync(cancellationToken);
        try
        {
            var state = await LoadUnsafeAsync(cancellationToken);
            state.Devices.Add(device);
            await SaveUnsafeAsync();
        }
        finally
        {
            _gate.Release();
        }

        return new PairingRedeemResponse(token, device.DeviceId, device.DeviceName, device.PairedAt);
    }

    /// <summary>
    /// Returns the matching device, comparing in fixed time so a wrong token cannot be narrowed
    /// down by timing. Also stamps LastSeenAt when the persist interval has elapsed.
    /// </summary>
    public async Task<PairedDeviceDto?> TryAuthenticateAsync(string presentedToken, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(presentedToken))
        {
            return null;
        }

        var presentedHash = Encoding.UTF8.GetBytes(HashToken(presentedToken));

        await _gate.WaitAsync(cancellationToken);
        try
        {
            var state = await LoadUnsafeAsync(cancellationToken);
            foreach (var device in state.Devices)
            {
                var storedHash = Encoding.UTF8.GetBytes(device.TokenHash);
                if (!CryptographicOperations.FixedTimeEquals(presentedHash, storedHash))
                {
                    continue;
                }

                var now = _timeProvider.GetUtcNow();
                if (device.LastSeenAt is null || now - device.LastSeenAt.Value >= _lastSeenPersistInterval)
                {
                    device.LastSeenAt = now;
                    await SaveUnsafeAsync();
                }

                return new PairedDeviceDto(device.DeviceId, device.DeviceName, device.PairedAt, device.LastSeenAt);
            }

            return null;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<PairedDeviceDto>> ListAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var state = await LoadUnsafeAsync(cancellationToken);
            return state.Devices
                .Select(device => new PairedDeviceDto(device.DeviceId, device.DeviceName, device.PairedAt, device.LastSeenAt))
                .ToArray();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<bool> RevokeAsync(string deviceId, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var state = await LoadUnsafeAsync(cancellationToken);
            var removed = state.Devices.RemoveAll(device =>
                string.Equals(device.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase)) > 0;
            if (removed)
            {
                await SaveUnsafeAsync();
            }

            return removed;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<PersistentDeviceState> LoadUnsafeAsync(CancellationToken cancellationToken)
    {
        if (_state is not null)
        {
            return _state;
        }

        if (!File.Exists(_storePath))
        {
            _state = new PersistentDeviceState();
            return _state;
        }

        try
        {
            await using var stream = File.OpenRead(_storePath);
            _state = await JsonSerializer.DeserializeAsync<PersistentDeviceState>(stream, cancellationToken: cancellationToken)
                ?? new PersistentDeviceState();
        }
        catch (JsonException)
        {
            _state = new PersistentDeviceState();
        }

        return _state;
    }

    private async Task SaveUnsafeAsync()
    {
        // Write and flush to a sibling temp file ignoring request cancellation so a client
        // disconnect cannot truncate paired-devices.json and wipe all paired devices.
        var tempPath = $"{_storePath}.{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var stream = new FileStream(
                tempPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 4096,
                useAsync: true))
            {
                await JsonSerializer.SerializeAsync(stream, _state, cancellationToken: CancellationToken.None);
                await stream.FlushAsync(CancellationToken.None);
            }

            File.Move(tempPath, _storePath, overwrite: true);
        }
        catch
        {
            try
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
            catch (IOException)
            {
                // Best-effort cleanup of temp file.
            }

            throw;
        }
    }

    internal sealed class PersistentDeviceState
    {
        public List<PairedDevice> Devices { get; set; } = [];
    }

    internal sealed class PairedDevice
    {
        public string DeviceId { get; set; } = string.Empty;

        public string DeviceName { get; set; } = string.Empty;

        public string TokenHash { get; set; } = string.Empty;

        public DateTimeOffset PairedAt { get; set; }

        public DateTimeOffset? LastSeenAt { get; set; }
    }
}
