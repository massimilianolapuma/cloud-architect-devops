using System.Security.Cryptography;
using System.Text;

namespace TenantProvisioner.Moves;

/// <summary>
/// The entry of a move in OpenBao: the number of the stop and, once the Job at the source has made it, the password
/// that only this stop knows. <paramref name="Version"/> is OpenBao's.
/// </summary>
public sealed record MoveEntry(long Stop, string? Password, int Version)
{
    public override string ToString() => $"MoveEntry {{ Stop = {Stop}, Password = {(Password is null ? "none" : "set")}, Version = {Version} }}";
}

public interface IMoveEntryStore
{
    Task<MoveEntry?> ReadAsync(CancellationToken ct);

    /// <summary>Makes the entry without a password; fails if there is one. The provisioning Job's right.</summary>
    Task CreateAsync(long stop, CancellationToken ct);

    /// <summary>Writes the entry over the version that was read; fails if there is none, so a late Job cannot make one.</summary>
    Task UpdateAsync(MoveEntry entry, CancellationToken ct);

    /// <summary>Deletes every version. The provisioning Job's right.</summary>
    Task DeleteAsync(CancellationToken ct);
}

public interface ITenantLogin
{
    /// <summary>A session as the tenant's role, or null when the server, whose certificate was checked, refuses this
    /// password. Anything else is an error, and says nothing about the password.</summary>
    Task<ILoginSession?> OpenAsync(string password, CancellationToken ct);
}

public interface ILoginSession : IAsyncDisposable
{
    /// <summary>Waits for the one lock of a stop in this database. The end of the session gives it back.</summary>
    Task LockAsync(CancellationToken ct);

    Task SetPasswordAsync(string password, CancellationToken ct);

    /// <summary>Asks the server to end the other sessions of this role, and those of the tenant's releases.</summary>
    Task<long> EndOwnSessionsAsync(CancellationToken ct);

    /// <summary>
    /// The logins of this tenant's releases that may log in, listed or not. Every role with the whole name of one is asked:
    /// one that an administrator opened, or that no tenant file names, writes as well as any other.
    /// </summary>
    Task<IReadOnlyList<string>> OpenLoginsAsync(CancellationToken ct);

    /// <summary>How many other sessions, of any role, are open in this database.</summary>
    Task<long> OtherSessionsAsync(CancellationToken ct);
}

/// <summary>The login of a stopped tenant: the session that holds the lock, and the password for the Job's other sessions.</summary>
public sealed class ClosedLogin(ILoginSession session, string password) : IAsyncDisposable
{
    public ILoginSession Session => session;

    public string Password => password;

    public ValueTask DisposeAsync() => session.DisposeAsync();
}

/// <summary>
/// The one login of a tenant serves the product and the Job, so a stop changes its password. The new one is stored
/// first and set then; every later Job sets the old one back and deletes the stored one. Whoever works on it holds the
/// lock and reads the entry again under it. A Job can be killed anywhere: the password that opens is always the old one
/// or the stored one.
/// </summary>
public sealed class StopPassword(IMoveEntryStore entries, ITenantLogin login, string oldPassword)
{
    private const int Attempts = 5;

    public TimeSpan Pause { get; init; } = TimeSpan.FromSeconds(2);

    internal Func<string> NewPassword { get; init; } = () => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));

    /// <summary>Before the Job of the stop: the entry with the stop's number. An entry of another stop has to be ended first.</summary>
    public async Task BeginAsync(long stop, CancellationToken ct)
    {
        if (await entries.ReadAsync(ct) is not { } entry)
        {
            await entries.CreateAsync(stop, ct);
        }
        else if (entry.Stop != stop)
        {
            throw new MoveRefusedException($"stop {entry.Stop} has not ended: stop {stop} cannot begin");
        }
    }

    /// <summary>The Job of the stop. The login stays closed, and the lock held, until the result is disposed of.</summary>
    public async Task<ClosedLogin> CloseAsync(long stop, CancellationToken ct)
    {
        Own(await entries.ReadAsync(ct));
        var session = await OpenAsync(ct);
        try
        {
            await session.LockAsync(ct);
            var entry = Own(await entries.ReadAsync(ct)); // again: the stop may have ended while this Job waited
            var password = entry.Password;
            if (password is null)
            {
                password = NewPassword();
                await entries.UpdateAsync(entry with { Password = password }, ct);
            }
            if (!await OpensAsync(password, ct))
            {
                await session.SetPasswordAsync(password, ct);
            }
            Check(await OpensAsync(password, ct), "the new password of the stop does not open the database");
            await CheckOldIsRefusedAsync(ct);
            return new ClosedLogin(session, password);
        }
        catch
        {
            await session.DisposeAsync();
            throw;
        }

        MoveEntry Own(MoveEntry? entry) => entry is { } e && e.Stop == stop ? e
            : throw new MoveRefusedException(entry is null ? $"stop {stop} is over, or never began: there is no entry" : $"the entry is of stop {entry.Stop}, not {stop}");
    }

    public async Task CheckOldIsRefusedAsync(CancellationToken ct) =>
        Check(!await OpensAsync(oldPassword, ct), "the old password still opens the database");

    /// <summary>
    /// How every later Job begins, after a call-off, a <c>refused</c> or before a purge. <paramref name="stop"/> is the
    /// last stop that it knows of: a newer one is not this Job's to end.
    /// </summary>
    public async Task ReopenAsync(long stop, CancellationToken ct)
    {
        if (Mine(await entries.ReadAsync(ct)) is not null)
        {
            await using var session = await OpenAsync(ct);
            await session.LockAsync(ct); // a Job of the stop that still runs ends first
            if (Mine(await entries.ReadAsync(ct)) is not null)
            {
                if (!await OpensAsync(oldPassword, ct))
                {
                    await session.SetPasswordAsync(oldPassword, ct);
                }
                Check(await OpensAsync(oldPassword, ct), "the old password does not open the database again");
                await entries.DeleteAsync(ct);
                Check(await entries.ReadAsync(ct) is null, "the entry of the stop is still there");
            }
        }
        Check(await OpensAsync(oldPassword, ct), "the old password does not open the database, and there is no entry with another");

        MoveEntry? Mine(MoveEntry? entry) => entry is null || entry.Stop <= stop ? entry
            : throw new MoveRefusedException($"the entry is of stop {entry.Stop}, newer than {stop}");
    }

    /// <summary>Tries the stored password, then the old one. The entry is read each time: another Job may be changing it.</summary>
    private async Task<ILoginSession> OpenAsync(CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            if ((await entries.ReadAsync(ct))?.Password is { } stored && await login.OpenAsync(stored, ct) is { } session)
            {
                return session;
            }
            if (await login.OpenAsync(oldPassword, ct) is { } old)
            {
                return old;
            }
            Check(attempt < Attempts, "neither the stored password nor the old one opens the database: a person has to let the operator set it again");
            await Task.Delay(Pause, ct);
        }
    }

    private async Task<bool> OpensAsync(string password, CancellationToken ct)
    {
        if (await login.OpenAsync(password, ct) is not { } session)
        {
            return false;
        }
        await session.DisposeAsync();
        return true;
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
        {
            throw new PostconditionException(message);
        }
    }
}

/// <summary>
/// What PostgreSQL stores for a password (RFC 5803). ALTER ROLE takes it in place of the password, which then stands in
/// no statement that the server could log.
/// </summary>
public static class ScramVerifier
{
    public static string Of(string password) => Of(password, RandomNumberGenerator.GetBytes(16));

    internal static string Of(string password, byte[] salt)
    {
        const int Iterations = 4096;
        var salted = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, Iterations, HashAlgorithmName.SHA256, 32);
        var stored = SHA256.HashData(HMACSHA256.HashData(salted, "Client Key"u8));
        var server = HMACSHA256.HashData(salted, "Server Key"u8);
        return $"SCRAM-SHA-256${Iterations}:{Convert.ToBase64String(salt)}${Convert.ToBase64String(stored)}:{Convert.ToBase64String(server)}";
    }
}
