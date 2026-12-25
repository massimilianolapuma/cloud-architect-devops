using System.Security.Cryptography;

namespace TenantProvisioner.Moves;

/// <summary>Where the files of a move are at the source.</summary>
public interface ISourceFiles
{
    /// <summary>This hub's list of erasures for the tenant. If there is none, that is an error, not an empty list.</summary>
    Task<byte[]> ErasuresAsync(CancellationToken ct);

    /// <summary>Takes away the result of an earlier run, so that none stands beside files that are being made.</summary>
    void Begin();

    Stream CreateSealed();

    Stream CreateDump();

    /// <summary>The lists, and last of all the result: until it is there, nothing is whole.</summary>
    Task FinishAsync(string lists, string result, CancellationToken ct);
}

/// <summary>Where they are at the target. What it gives is not checked, except where it says so.</summary>
public interface IArrivalFiles
{
    /// <summary>Waits for the result, which is carried last and put in its place whole, by a rename.</summary>
    Task<string> ResultAsync(CancellationToken ct);

    Task<string> ListsAsync(CancellationToken ct);

    Stream OpenSealed();

    /// <summary>
    /// Copies the sealed dump to a place that only this Job has, and compares the hash of what it copied with
    /// <paramref name="signedSha256"/>. Only the copy is used after that.
    /// </summary>
    Task<Stream> OpenDumpAsync(string signedSha256, CancellationToken ct);

    /// <summary>Hands the source's erasures over and waits until this hub's list, given back, has every line of them.</summary>
    Task HandErasuresAsync(byte[] erasures, CancellationToken ct);
}

/// <summary>
/// The files in one folder. How they get from one hub's folder to the other's, and who may see the folder, is not
/// decided here. In clear there are the lists, whose hashes are keyed, and the erasures, which hold personal data.
/// </summary>
public sealed class MoveFolder(string folder, string scratch) : ISourceFiles, IArrivalFiles
{
    public const string Lists = "lists";
    public const string Sealed = "sealed";
    public const string Dump = "dump";
    public const string Result = "result";

    /// <summary>At both hubs: this hub's own list of erasures, put there from its store.</summary>
    public const string OwnErasures = "erasures.json";

    /// <summary>At the target: what came from the source, for the hub's list to take up.</summary>
    public const string SourceErasures = "erasures-of-the-source.json";

    public TimeSpan Pause { get; init; } = TimeSpan.FromSeconds(5);

    private string At(string name) => Path.Combine(folder, name);

    public async Task<byte[]> ErasuresAsync(CancellationToken ct) => File.Exists(At(OwnErasures))
        ? await File.ReadAllBytesAsync(At(OwnErasures), ct)
        : throw new MoveRefusedException($"{OwnErasures} is missing: the list of erasures of this hub has to travel, also without a line");

    public void Begin() => File.Delete(At(Result));

    public Stream CreateSealed() => File.Create(At(Sealed));

    public Stream CreateDump() => File.Create(At(Dump));

    public async Task FinishAsync(string lists, string result, CancellationToken ct)
    {
        await File.WriteAllTextAsync(At(Lists), lists, ct);
        await File.WriteAllTextAsync(At(Result + ".new"), result, ct);
        File.Move(At(Result + ".new"), At(Result), overwrite: true);
    }

    public bool HasResult => File.Exists(At(Result));

    public async Task<string> ResultAsync(CancellationToken ct)
    {
        while (!File.Exists(At(Result)))
        {
            await Task.Delay(Pause, ct);
        }
        return await File.ReadAllTextAsync(At(Result), ct);
    }

    public Task<string> ListsAsync(CancellationToken ct) => File.ReadAllTextAsync(At(Lists), ct);

    public Stream OpenSealed() => File.OpenRead(At(Sealed));

    public async Task<Stream> OpenDumpAsync(string signedSha256, CancellationToken ct)
    {
        // Gone when it is closed, also if the Job is killed.
        var own = new FileStream(Path.Combine(scratch, $"dump-{Guid.NewGuid():N}"), new FileStreamOptions
        {
            Mode = FileMode.CreateNew, Access = FileAccess.ReadWrite, Share = FileShare.None, Options = FileOptions.DeleteOnClose | FileOptions.Asynchronous,
        });
        try
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using var given = File.OpenRead(At(Dump));
            var buffer = new byte[128 * 1024];
            int read;
            while ((read = await given.ReadAsync(buffer, ct)) > 0)
            {
                hash.AppendData(buffer, 0, read);
                await own.WriteAsync(buffer.AsMemory(0, read), ct);
            }
            if (Convert.ToHexStringLower(hash.GetHashAndReset()) != signedSha256)
            {
                throw new MoveRefusedException("the sealed dump is not the one in the source's result");
            }
            own.Position = 0;
            return own;
        }
        catch
        {
            await own.DisposeAsync();
            throw;
        }
    }

    public async Task HandErasuresAsync(byte[] erasures, CancellationToken ct)
    {
        if (Erasures.Count(erasures) == 0)
        {
            return;
        }
        await File.WriteAllBytesAsync(At(SourceErasures), erasures, ct);
        while (!await CoveredAsync())
        {
            await Task.Delay(Pause, ct);
        }

        // Half a file, or one that is being written, is not yet an answer.
        async Task<bool> CoveredAsync()
        {
            try
            {
                return Erasures.Covers(await File.ReadAllBytesAsync(At(OwnErasures), ct), erasures);
            }
            catch (Exception e) when (e is MoveRefusedException or IOException)
            {
                return false;
            }
        }
    }
}
