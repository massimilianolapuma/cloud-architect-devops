using System.Diagnostics;
using TenantManager.Api.Moves;

namespace TenantManager.Tests.Moves;

/// <summary>The files of reference/provider-migration, found from the folder of the tests.</summary>
internal static class ProviderMigration
{
    public static string Folder { get; } = Find();

    /// <summary>A store as a hub has it: the real script, the real hook.</summary>
    public static void InitStore(string repository, string hub)
    {
        using var process = Process.Start(new ProcessStartInfo("sh", [Path.Combine(Folder, "store", "init.sh"), repository, hub]) { RedirectStandardError = true })!;
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, error);
    }

    private static string Find()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var folder = Path.Combine(dir.FullName, "reference", "provider-migration");
            if (Directory.Exists(folder))
            {
                return folder;
            }
        }
        throw new InvalidOperationException("reference/provider-migration not found");
    }
}

/// <summary>N2: the record store on a Git repository with its real hook.</summary>
public sealed class RecordStoreTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("tmstore").FullName;
    private readonly string _remote;

    public RecordStoreTests()
    {
        _remote = Path.Combine(_root, "store.git");
        ProviderMigration.InitStore(_remote, "site-a");
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private GitRecordStore Store(string clone = "one", string hub = "site-a", string? remote = null) => new(hub, remote ?? _remote, Path.Combine(_root, clone));

    private static CancellationToken None => CancellationToken.None;

    [Fact]
    public async Task Put_Read_List_ByTwoReaders()
    {
        using var one = Store();
        using var two = Store("two");
        Assert.Empty(await one.ListAsync(None));
        Assert.Null(await one.ReadAsync("acme/2/arrival", None));

        await one.PutAsync("acme/2/arrival", "first\n", None);
        await two.PutAsync("acme-move/2/arrival", "second\n", None);

        Assert.Equal("first\n", await two.ReadAsync("acme/2/arrival", None));
        Assert.Equal(["acme-move/2/arrival", "acme/2/arrival"], await one.ListAsync(None));
        Assert.Null(await one.ReadAsync("acme/2", None)); // a folder is not a record
        Assert.Null(await one.ReadAsync("acme/2/departure", None));
    }

    [Fact]
    public async Task TheSameFileAgain_IsNoError_AnotherIsRefused()
    {
        using var store = Store();
        await store.PutAsync("acme/2/arrival", "first\n", None);
        await store.PutAsync("acme/2/arrival", "first\n", None);

        await Assert.ThrowsAsync<MoveRefusedException>(() => store.PutAsync("acme/2/arrival", "other\n", None));
        Assert.Equal("first\n", await store.ReadAsync("acme/2/arrival", None));
    }

    /// <summary>The look and the write are one: the other answer comes in between, and is seen.</summary>
    [Theory]
    [InlineData("taken", "refused")]
    [InlineData("refused", "taken")]
    public async Task TwoAnswers_AreNeverBothThere_AlsoWhenTheyComeTogether(string mine, string theirs)
    {
        using var store = Store();
        using var other = Store("two");
        store.BeforePushForTests = () => other.PutAsync($"acme/2/{theirs}", "theirs\n", None);

        await Assert.ThrowsAsync<MoveRefusedException>(() => store.PutAsync($"acme/2/{mine}", "mine\n", None));

        Assert.Equal([$"acme/2/{theirs}"], await store.ListAsync(None));
    }

    [Fact]
    public async Task AStoreThatMovedInBetween_StillTakesTheRecord()
    {
        using var store = Store();
        using var other = Store("two");
        var first = true;
        store.BeforePushForTests = async () =>
        {
            if (first)
            {
                first = false;
                await other.PutAsync("globex/2/taken", "theirs\n", None);
            }
        };

        await store.PutAsync("acme/2/taken", "mine\n", None);

        Assert.Equal(["acme/2/taken", "globex/2/taken"], await store.ListAsync(None));
    }

    [Fact]
    public async Task AName_ThatTheHookRefuses_IsAnError_AndNothingIsThere()
    {
        using var store = Store();

        await Assert.ThrowsAsync<RecordStoreException>(() => store.PutAsync("acme/2/other", "x\n", None));

        Assert.Empty(await store.ListAsync(None));
    }

    /// <summary>Gone, empty, or another hub's: none of them is a store without the record.</summary>
    [Fact]
    public async Task AStoreThatCannotBeRead_IsNotAnEmptyOne()
    {
        using var known = Store();
        await known.PutAsync("acme/2/arrival", "first\n", None);
        using var foreign = Store("foreign", "site-b");
        await Assert.ThrowsAsync<RecordStoreException>(() => foreign.ReadAsync("acme/2/arrival", None));

        var empty = Path.Combine(_root, "empty.git");
        using (var git = Process.Start("git", ["init", "--quiet", "--bare", "--initial-branch=main", empty]))
        {
            await git.WaitForExitAsync();
        }
        using var nothing = Store("nothing", remote: empty);
        await Assert.ThrowsAsync<RecordStoreException>(() => nothing.ReadAsync("acme/2/arrival", None));
        await Assert.ThrowsAsync<RecordStoreException>(() => nothing.PutAsync("acme/2/arrival", "x\n", None));

        Directory.Move(_remote, _remote + ".away");
        await Assert.ThrowsAsync<RecordStoreException>(() => known.ReadAsync("acme/2/arrival", None));
        await Assert.ThrowsAsync<RecordStoreException>(() => known.ListAsync(None));
        await Assert.ThrowsAsync<RecordStoreException>(() => known.PutAsync("acme/2/departure", "x\n", None));
        Directory.Move(_remote + ".away", _remote);
        Assert.Equal(["acme/2/arrival"], await known.ListAsync(None)); // the failed write left nothing
    }

    [Fact]
    public async Task ThePasswordOfTheAddress_IsInNoErrorMessage()
    {
        using var store = Store("secret", remote: "https://someone:hidden-word@127.0.0.1:1/store.git");

        var error = await Assert.ThrowsAsync<RecordStoreException>(() => store.ReadAsync("acme/2/arrival", None));

        Assert.DoesNotContain("hidden-word", error.Message);
    }

    private sealed class Heads : IRecordStoreHeads
    {
        public string? Last { get; set; }

        public Task<string?> LastAsync(CancellationToken ct) => Task.FromResult(Last);

        public Task SawAsync(string? before, string now, CancellationToken ct)
        {
            Last = Last == before ? now : Last;
            return Task.CompletedTask;
        }
    }

    /// <summary>A store that came back from an older copy looks whole to a list of names. The head that the registry keeps shows it, to a new process too.</summary>
    [Fact]
    public async Task AStoreThatWentBack_IsNotRead()
    {
        var heads = new Heads();
        using (var store = new GitRecordStore("site-a", _remote, Path.Combine(_root, "one"), heads))
        {
            await store.PutAsync("acme/2/arrival", "one\n", None);
            await store.PutAsync("acme/2/departure", "two\n", None);
            Assert.Equal(await store.HeadAsync(None), heads.Last);
            Assert.Equal(3, (await store.ReadAllAsync(None)).Heads.Count);
        }
        using (var git = System.Diagnostics.Process.Start("git", ["-C", _remote, "update-ref", "refs/heads/main", "refs/heads/main~1"]))
        {
            await git.WaitForExitAsync();
        }

        using var after = new GitRecordStore("site-a", _remote, Path.Combine(_root, "new"), heads);
        var why = await Assert.ThrowsAsync<RecordStoreException>(() => after.ListAsync(None));
        Assert.Contains("came back from an older copy", why.Message);
        Assert.False(why.Unreachable);
        await Assert.ThrowsAsync<RecordStoreException>(() => after.PutAsync("acme/2/taken", "x\n", None));
        Directory.Delete(_remote, recursive: true);
        Assert.True((await Assert.ThrowsAsync<RecordStoreException>(() => after.ListAsync(None))).Unreachable); // no answer is another thing
    }
}
