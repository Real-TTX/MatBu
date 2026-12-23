using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace MatBu.Services.Desktop;

/// <summary>What a computer says about itself when it asks to be connected.</summary>
public sealed record DesktopComputer(string Name, string Platform, string SystemVersion, string AppVersion);

public enum PairingState { Pending, Approved, Denied, Expired }

/// <summary>A computer that waits for somebody to confirm it in the browser.</summary>
public sealed class PairingRequest(string deviceCode, string userCode, DesktopComputer computer, DateTimeOffset expires)
{
    public string DeviceCode => deviceCode;
    public string UserCode => userCode;
    public DesktopComputer Computer => computer;
    public DateTimeOffset Expires => expires;
    internal PairingState State { get; set; }
    internal string Token { get; set; } = "";
    internal string AccountName { get; set; } = "";
}

/// <summary>
/// Connects computers without a password being typed there: the computer gets a short code, the person confirms it in the browser where they are signed in, and the
/// computer fetches its token once. In memory only; after a restart the computer simply asks for a new code.
/// </summary>
public sealed class DesktopPairing(TimeProvider? time = null)
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);
    public const int PollSeconds = 3;
    internal const int MaximumWaiting = 500;
    // Without letters and digits that look alike.
    private const string Alphabet = "ABCDEFGHJKMNPQRSTUVWXYZ23456789";
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly ConcurrentDictionary<string, PairingRequest> _requests = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();

    /// <returns>Null when too many wait already.</returns>
    public PairingRequest? Start(DesktopComputer computer)
    {
        var now = _time.GetUtcNow();
        foreach (var old in _requests.Values.Where(item => item.Expires <= now)) _requests.TryRemove(old.DeviceCode, out _);
        if (_requests.Count >= MaximumWaiting) return null;
        var letters = RandomNumberGenerator.GetString(Alphabet, 8);
        var request = new PairingRequest(NewSecret(), $"{letters[..4]}-{letters[4..]}", computer, now + Lifetime);
        _requests[request.DeviceCode] = request;
        return request;
    }

    /// <summary>The computer behind the code a person has typed or followed, as long as nobody has decided.</summary>
    public PairingRequest? Find(string? userCode)
    {
        var wanted = Normalize(userCode);
        return wanted.Length == 0 ? null : _requests.Values.FirstOrDefault(item => Normalize(item.UserCode) == wanted && item.State == PairingState.Pending && item.Expires > _time.GetUtcNow());
    }

    /// <summary>Only the first decision counts. <paramref name="connect"/> makes the computer known and returns its token.</summary>
    public bool Approve(string? userCode, string accountName, Func<DesktopComputer, string> connect)
    {
        lock (_gate)
        {
            if (Find(userCode) is not { } request) return false;
            (request.Token, request.AccountName) = (connect(request.Computer), accountName);
            request.State = PairingState.Approved;
            return true;
        }
    }

    public bool Deny(string? userCode)
    {
        lock (_gate)
        {
            if (Find(userCode) is not { } request) return false;
            request.State = PairingState.Denied;
            return true;
        }
    }

    /// <summary>What the computer hears; the token is given out once.</summary>
    public (PairingState State, string Token, string AccountName) Poll(string? deviceCode)
    {
        lock (_gate)
        {
            if (string.IsNullOrEmpty(deviceCode) || !_requests.TryGetValue(deviceCode, out var request) || request.Expires <= _time.GetUtcNow()) return (PairingState.Expired, "", "");
            if (request.State != PairingState.Pending) _requests.TryRemove(deviceCode, out _);
            return (request.State, request.Token, request.AccountName);
        }
    }

    public static string NewSecret() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));

    private static string Normalize(string? code) => new([.. (code ?? "").ToUpperInvariant().Where(char.IsLetterOrDigit)]);
}
