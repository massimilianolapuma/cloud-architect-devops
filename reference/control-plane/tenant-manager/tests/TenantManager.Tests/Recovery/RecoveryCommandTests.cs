using Microsoft.Extensions.Configuration;
using TenantManager.Api.Recovery;

namespace TenantManager.Tests.Recovery;

/// <summary>The command of steps 11 and 12: <c>recovery compare</c> and <c>recovery apply</c>. Its last line begins with OK, or it failed.</summary>
public sealed class RecoveryCommandTests : IClassFixture<SignersFixture>, IDisposable
{
    private readonly SignersFixture _people;
    private readonly RecoveryScenario _s;
    private readonly Dictionary<string, string?> _settings;

    public RecoveryCommandTests(SignersFixture people)
    {
        _people = people;
        _s = new RecoveryScenario(people);
        _s.Tenant("acme", "ready/1", "active/1", list: "ready/1", cluster: "suspended/1");
        var git = _s.Repo.Options("recovery");
        _settings = new()
        {
            ["Recovery:Enabled"] = "true", ["Recovery:Contact"] = "the on-call",
            ["Recovery:Signers:0:Name"] = "Rita", ["Recovery:Signers:0:Fingerprint"] = people.Rita,
            ["Recovery:Signers:1:Name"] = "Sara", ["Recovery:Signers:1:Fingerprint"] = people.Sara,
            ["GitOps:Remote"] = git.Remote, ["GitOps:WorkDir"] = git.WorkDir, ["GitOps:SigningKey"] = git.SigningKey, ["GitOps:GnupgHome"] = git.GnupgHome,
        };
    }

    public void Dispose() => _s.Dispose();

    private string List => Path.Combine(_s.Repo.Root, "list.txt");

    private string[] Sources()
    {
        var inputs = _s.Inputs();
        return ["--incident-file", inputs.IncidentFile, "--known-list", inputs.KnownListFile!, "--cluster", $"pool-a={inputs.Clusters["pool-a"]}", "--registry-at", "unknown", "--openbao-at", "unknown", "--move-records", "none:Bruno"];
    }

    private async Task<(int Code, string Out)> Run(params string[] args)
    {
        var output = new StringWriter();
        var code = await RecoveryCommand.RunAsync(args, new ConfigurationBuilder().AddInMemoryCollection(_settings).Build(), output, _ => _s.Registry, CancellationToken.None);
        return (code, output.ToString());
    }

    private static string Last(string output) => output.TrimEnd().Split('\n')[^1];

    [Fact]
    public async Task CompareAndApply_EndWithOk()
    {
        var compared = await Run(["recovery", "compare", .. Sources(), "--out", List]);

        Assert.Equal(0, compared.Code);
        Assert.StartsWith("OK ", Last(compared.Out));
        Assert.Contains("acme  generation 1  SUSPENDED", await File.ReadAllTextAsync(List));

        var applied = await Run(["recovery", "apply", .. Sources(), "--list", List,
            "--signature", _people.Keys.Sign(List, _people.Rita), "--signature", _people.Keys.Sign(List, _people.Sara)]);

        Assert.Equal(0, applied.Code);
        Assert.Equal("OK 1 rows and 1 files written, 0 differences; signed by Rita and Sara", Last(applied.Out));
        Assert.Equal("suspended/1 | suspended/1", _s.Now("acme"));
    }

    /// <summary>The names of the keys come as a file, as the living clusters do; without the option the list says that nobody read them.</summary>
    [Fact]
    public async Task TheNamesOfTheKeys_ComeWithAnOption()
    {
        var keys = Path.Combine(_s.Repo.Root, "keys.json");
        await File.WriteAllTextAsync(keys, """{"kind":"TransitKeyNames","keys":["tenant-acme","tenant-initech","tenant-ghost"]}""");

        Assert.Equal(0, (await Run(["recovery", "compare", .. Sources(), "--transit-keys", keys, "--out", List])).Code);
        Assert.Contains("nobody  tenant-ghost", await File.ReadAllTextAsync(List));

        await File.WriteAllTextAsync(keys, """{"errors":["permission denied"]}""");
        Assert.Equal(1, (await Run(["recovery", "compare", .. Sources(), "--transit-keys", keys, "--out", List + "2"])).Code);
        Assert.False(File.Exists(List + "2"));
        Assert.Equal(2, (await Run(["recovery", "compare", .. Sources(), "--transit-keys", keys, "--transit-keys", keys, "--out", List + "3"])).Code);
    }

    /// <summary>One name, or two; the form of the call is no refusal, what is missing is.</summary>
    [Theory]
    [InlineData("store:Bea", 1)]
    [InlineData("store:Bea and Cleo", 1)]
    [InlineData("store:Bea, Cleo", 1)]
    [InlineData("store:", 2)]
    [InlineData("store:Bea and Cleo and Dan", 2)]
    public async Task WhoSaysThatAStoreIsWhole_IsOneNameOrTwo(string said, int code)
    {
        var sources = Sources();
        sources[^1] = said;
        var asked = await Run(["recovery", "compare", .. sources, "--out", List]);
        Assert.Equal(code, asked.Code);
        Assert.Equal(code == 1, asked.Out.Contains("no record store is configured"));
    }

    [Fact]
    public async Task ARefusal_ExitsWith1_AndDoesNotSayOk()
    {
        await Run(["recovery", "compare", .. Sources(), "--out", List]);

        var refused = await Run(["recovery", "apply", .. Sources(), "--list", List, "--signature", _people.Keys.Sign(List, _people.Rita)]);

        Assert.Equal(1, refused.Code);
        Assert.StartsWith("REFUSED ", Last(refused.Out));
        Assert.Contains("two different people", refused.Out);
        Assert.Equal("ready/1 | active/1", _s.Now("acme"));
    }

    /// <summary>A list that people may have signed is never replaced under its name.</summary>
    [Fact]
    public async Task AnExistingList_IsNotOverwritten()
    {
        await File.WriteAllTextAsync(List, "signed");

        Assert.Equal(1, (await Run(["recovery", "compare", .. Sources(), "--out", List])).Code);
        Assert.Equal("signed", await File.ReadAllTextAsync(List));
    }

    /// <summary>A list that cannot be written says so at its end, so nobody carries it round for signatures.</summary>
    [Fact]
    public async Task AListWithSomethingToDecide_IsMade_AndEndsWithoutOk()
    {
        _s.Tenant("globex", "ready/2", "active/2", cluster: "active/2");
        _s.Order("globex", 1, "suspend");

        var compared = await Run(["recovery", "compare", .. Sources(), "--out", List]);

        Assert.Equal(1, compared.Code);
        Assert.Contains("globex", Last(compared.Out));
        Assert.DoesNotContain("OK ", Last(compared.Out));
        Assert.True(File.Exists(List));
    }

    [Fact]
    public async Task OutsideTheRecoveryMode_TheCommandRefuses()
    {
        _settings["Recovery:Enabled"] = "false";

        var refused = await Run(["recovery", "compare", .. Sources(), "--out", List]);

        Assert.Equal(1, refused.Code);
        Assert.Contains("Recovery:Enabled", refused.Out);
    }

    public static TheoryData<string> Unclear =>
    [
        "recovery",
        "recovery write",
        "recovery compare",
        "recovery compare --incident-file i --registry-at living --openbao-at living --move-records none:Bruno --known-list none --out o", // no cluster read or declared lost
        "recovery compare --incident-file i --registry-at living --openbao-at living --move-records none:Bruno --known-list none --cluster pool-a --out o",
        "recovery compare --incident-file i --cluster pool-a=lost --out o", // nothing said of the list
        "recovery compare --incident-file i --registry-at living --openbao-at living --move-records none:Bruno --known-list none --cluster a=lost --cluster a=f --out o",
        "recovery compare --incident-file i --registry-at living --openbao-at living --move-records none:Bruno --known-list none --cluster a=lost --out o --force",
        "recovery compare --incident-file i --registry-at living --openbao-at living --move-records none:Bruno --known-list none --cluster a=lost --out",
        "recovery compare --incident-file i --known-list none --cluster a=lost --move-records store --out o", // nothing said of the two moments
        "recovery compare --incident-file i --registry-at living --openbao-at living --known-list none --cluster a=lost --out o", // nothing said of the moves
        "recovery compare --incident-file i --registry-at living --openbao-at living --known-list none --cluster a=lost --move-records none --out o", // and nobody named
        "recovery compare --incident-file i --registry-at living --openbao-at living --known-list none --cluster a=lost --move-records none: --out o",
        "recovery compare --incident-file i --known-list none --cluster a=lost --registry-at living --out o",
        "recovery apply --incident-file i --registry-at living --openbao-at living --move-records none:Bruno --known-list none --cluster a=lost",
    ];

    [Theory]
    [MemberData(nameof(Unclear))]
    public async Task WhatIsNotSaid_IsNotGuessed(string args)
    {
        var (code, output) = await Run(args.Split(' '));

        Assert.Equal(2, code);
        Assert.Contains("usage:", output);
    }
}
