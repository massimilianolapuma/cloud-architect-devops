using System.Security.Cryptography;

namespace TenantProvisioner.Moves;

/// <summary>Where the files of a move are at the source.</summary>
public interface ISourceFiles
{
    /// <summary>
    /// Waits for this hub's list of erasures for the tenant: folder and Job are made together, and a person brings the list
    /// after that. No file is never taken for an empty list.
    /// </summary>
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

    /// <summary>Writes the source's erasures out, in clear, for this hub's list to take up (<see cref="SourceErasures"/>).</summary>
    Task WriteErasuresAsync(SourceErasures erasures, CancellationToken ct);
}

/// <summary>What the run <c>erasures</c> reads. It has no key, so everything here is in clear.</summary>
public interface IErasureFiles
{
    /// <summary>What <c>in</c> wrote, or null if it is not there yet.</summary>
    Task<byte[]?> SourceErasuresAsync(CancellationToken ct);

    /// <summary>This hub's own list, or null if it is not there.</summary>
    Task<byte[]?> OwnErasuresAsync(CancellationToken ct);
}

/// <summary>
/// The files in one folder. How they get from one hub's folder to the other's, and who may see the folder, is not
/// decided here. In clear there are the lists, whose hashes are keyed, and the erasures, which hold personal data.
/// </summary>
public sealed class MoveFolder(string folder, string scratch) : ISourceFiles, IArrivalFiles, IErasureFiles
{
    public const string Lists = "lists";
    public const string Sealed = "sealed";
    public const string Dump = "dump";
    public const string Result = "result";

    /// <summary>At both hubs: this hub's own list of erasures, put there from its store.</summary>
    public const string OwnErasures = "erasures.json";

    /// <summary>At the target: what came from the source, for the hub's list to take up.</summary>
    public const string FromSource = "erasures-of-the-source.json";

    public TimeSpan Pause { get; init; } = TimeSpan.FromSeconds(5);

    private string At(string name) => Path.Combine(folder, name);

    public async Task<byte[]> ErasuresAsync(CancellationToken ct)
    {
        byte[]? list;
        while ((list = await OwnErasuresAsync(ct)) is null)
        {
            await Task.Delay(Pause, ct);
        }
        return list;
    }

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

    public async Task WriteErasuresAsync(SourceErasures erasures, CancellationToken ct)
    {
        await File.WriteAllBytesAsync(At(FromSource + ".new"), erasures.ToBytes(), ct);
        File.Move(At(FromSource + ".new"), At(FromSource), overwrite: true);
    }

    public Task<byte[]?> SourceErasuresAsync(CancellationToken ct) => IfThereAsync(FromSource, ct);

    public Task<byte[]?> OwnErasuresAsync(CancellationToken ct) => IfThereAsync(OwnErasures, ct);

    /// <summary>Not there, or being written at this moment: no answer yet.</summary>
    private async Task<byte[]?> IfThereAsync(string name, CancellationToken ct)
    {
        try
        {
            return File.Exists(At(name)) ? await File.ReadAllBytesAsync(At(name), ct) : null;
        }
        catch (IOException)
        {
            return null;
        }
    }
}
