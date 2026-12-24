using System.Diagnostics;
using TenantManager.Api.GitOps;

namespace TenantManager.Tests.GitOps;

/// <summary>
/// One GnuPG home with a signing key generated for the test class, kept in a
/// temporary directory and removed at the end. The key has no passphrase and
/// never leaves the directory.
/// </summary>
public sealed class SigningKeyFixture : IDisposable
{
    public SigningKeyFixture()
    {
        // A short path: gpg-agent's socket lives in the home and Unix socket
        // paths are limited to about 100 characters.
        GnupgHome = Directory.CreateTempSubdirectory("tmgpg").FullName;
        // CreateTempSubdirectory makes the directory readable by its owner only (0700), as GnuPG requires.
        Fingerprint = GenerateKey("tenant-manager <tenant-manager@cad.local>");
        OtherFingerprint = GenerateKey("someone else <someone@cad.local>");
    }

    public string GnupgHome { get; }

    /// <summary>The service's key.</summary>
    public string Fingerprint { get; }

    /// <summary>A second key in the same keyring, not the service's.</summary>
    public string OtherFingerprint { get; }

    public void Dispose()
    {
        Run("gpgconf", "--kill", "gpg-agent");
        try
        {
            Directory.Delete(GnupgHome, recursive: true);
        }
        catch (IOException)
        {
            // The agent may still hold a socket for a moment; the directory is temporary.
        }
    }

    /// <summary>One more key in the same home: a person who signs.</summary>
    public string GenerateKey(string uid)
    {
        Run("gpg", "--batch", "--pinentry-mode", "loopback", "--passphrase", "",
            "--quick-gen-key", uid, "ed25519", "sign", "never");
        var listing = Run("gpg", "--batch", "--with-colons", "--list-secret-keys", uid);
        return listing.Split('\n').First(l => l.StartsWith("fpr:", StringComparison.Ordinal)).Split(':')[9];
    }

    private string Run(string file, params string[] args)
    {
        var psi = new ProcessStartInfo(file) { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args)
        {
            psi.ArgumentList.Add(a);
        }
        psi.Environment["GNUPGHOME"] = GnupgHome;
        using var p = Process.Start(psi)!;
        var stdout = p.StandardOutput.ReadToEnd();
        var stderr = p.StandardError.ReadToEnd();
        p.WaitForExit();
        if (p.ExitCode != 0 && file != "gpgconf")
        {
            throw new InvalidOperationException($"{file} failed: {stderr}");
        }
        return stdout;
    }

    /// <summary>A detached signature of a file, as a person makes it; returns its path.</summary>
    public string Sign(string file, string key)
    {
        var signature = $"{file}.{key[^8..]}.asc";
        File.Delete(signature);
        Run("gpg", "--batch", "--quiet", "--armor", "--local-user", key, "--output", signature, "--detach-sign", file);
        return signature;
    }
}

/// <summary>
/// A bare remote made with <c>git init --bare</c>, a working directory for the
/// writer, and a second clone that plays another writer or a person.
/// </summary>
public sealed class GitTestRepo : IDisposable
{
    private readonly SigningKeyFixture _keys;

    public GitTestRepo(SigningKeyFixture keys)
    {
        _keys = keys;
        Root = Directory.CreateTempSubdirectory("tmgit").FullName;
        Remote = Path.Combine(Root, "tenants.git");
        Git(Root, "init", "--bare", "--initial-branch=main", Remote);
    }

    public string Root { get; }

    public string Remote { get; }

    public GitOpsOptions Options(string workDirName = "writer") => new()
    {
        Remote = Remote,
        Branch = "main",
        WorkDir = Path.Combine(Root, workDirName),
        SigningKey = _keys.Fingerprint,
        GnupgHome = _keys.GnupgHome,
    };

    public void Dispose()
    {
        try
        {
            Directory.Delete(Root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    /// <summary>Runs git with the same isolated environment as the writer.</summary>
    public string Git(string dir, params string[] args)
    {
        var result = GitCli.RunAsync(dir, args, _keys.GnupgHome, CancellationToken.None).GetAwaiter().GetResult();
        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException($"git {string.Join(' ', args)} failed: {result.StdErr}");
        }
        return result.StdOut.Trim();
    }

    /// <summary>Commits a file from another clone, signed with the given key or unsigned, and pushes it.</summary>
    public void PushFromOtherClone(string path, string content, string? signingKey, string name = "other")
    {
        var dir = Path.Combine(Root, name);
        if (!Directory.Exists(dir))
        {
            Git(Root, "clone", "--quiet", Remote, dir);
        }
        else
        {
            Git(dir, "pull", "--quiet", "--ff-only", "origin", "main");
        }
        var full = Path.Combine(dir, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
        Git(dir, "add", path);
        var commit = new List<string> { "-c", "user.name=Person", "-c", "user.email=person@cad.local", "commit", "--quiet", "-m", $"edit {path}" };
        if (signingKey is not null)
        {
            commit.Add($"-S{signingKey}");
        }
        Git(dir, [.. commit]);
        Git(dir, "push", "--quiet", "origin", "HEAD:refs/heads/main");
    }

    /// <summary>Removes the file of a tenant in a commit of its own, signed with the given key.</summary>
    public void Remove(string id, string message, string signingKey)
    {
        var dir = Path.Combine(Root, $"remove-{Guid.NewGuid():N}");
        Git(Root, "clone", "--quiet", Remote, dir);
        Git(dir, "rm", "--quiet", $"tenants/{id}.yaml");
        Git(dir, "-c", "user.name=T", "-c", "user.email=t@cad.local", "commit", "--quiet", $"-S{signingKey}", "-m", message);
        Git(dir, "push", "--quiet", "origin", "HEAD:refs/heads/main");
    }

    /// <summary>
    /// Works in a clone of its own and pushes what is left on its main. The second argument runs git there;
    /// a commit or a merge gets the author and the signature by itself.
    /// </summary>
    public void InClone(string author, string signingKey, Action<string, Action<string[]>> work)
    {
        var dir = Path.Combine(Root, $"clone-{Guid.NewGuid():N}");
        Git(Root, "clone", "--quiet", Remote, dir);
        work(dir, args => Git(dir, args[0] is "commit" or "merge"
            ? ["-c", $"user.name={author}", "-c", "user.email=a@cad.local", args[0], "--quiet", $"-S{signingKey}", .. args.Skip(1)]
            : args));
        Git(dir, "push", "--quiet", "origin", "HEAD:refs/heads/main");
    }

    /// <summary>The file goes on main, a side branch from before still has it, and the side branch is merged.</summary>
    public void MergeAcrossARemoval(string id, string message, string signingKey)
    {
        var dir = Path.Combine(Root, "merge");
        string[] As(params string[] args) => ["-c", "user.name=T", "-c", "user.email=t@cad.local", .. args];
        Git(Root, "clone", "--quiet", Remote, dir);
        Git(dir, "checkout", "--quiet", "-b", "side");
        File.WriteAllText(Path.Combine(dir, "tenants", "side.txt"), "side\n");
        Git(dir, "add", "tenants/side.txt");
        Git(dir, As("commit", "--quiet", $"-S{signingKey}", "-m", "side"));
        Git(dir, "checkout", "--quiet", "main");
        Git(dir, "rm", "--quiet", $"tenants/{id}.yaml");
        Git(dir, As("commit", "--quiet", $"-S{signingKey}", "-m", message));
        Git(dir, As("merge", "--quiet", "--no-ff", $"-S{signingKey}", "-m", "merge side", "side"));
        Git(dir, "push", "--quiet", "origin", "HEAD:refs/heads/main");
    }

    /// <summary>Commits on the remote's main branch, oldest first, as "sha subject".</summary>
    public string[] Log()
    {
        var hasMain = GitCli.RunAsync(Remote, ["rev-parse", "--verify", "-q", "refs/heads/main"], _keys.GnupgHome, CancellationToken.None)
            .GetAwaiter().GetResult().ExitCode == 0;
        return hasMain
            ? Git(Remote, "log", "--reverse", "--format=%H %s", "main").Split('\n', StringSplitOptions.RemoveEmptyEntries)
            : [];
    }

    public string? FileAtHead(string path)
    {
        var result = GitCli.RunAsync(Remote, ["show", $"main:{path}"], _keys.GnupgHome, CancellationToken.None).GetAwaiter().GetResult();
        return result.ExitCode == 0 ? result.StdOut : null;
    }
}
