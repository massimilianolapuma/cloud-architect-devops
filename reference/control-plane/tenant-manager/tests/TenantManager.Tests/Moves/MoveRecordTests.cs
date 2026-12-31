using System.Text;
using TenantManager.Api.Domain;
using TenantManager.Api.Moves;
using TenantManager.Tests.GitOps;

namespace TenantManager.Tests.Moves;

/// <summary>N1: the text of the records, their signature, and the keys that count.</summary>
public sealed class MoveRecordTests(SigningKeyFixture keys) : IClassFixture<SigningKeyFixture>
{
    private static readonly Lazy<string> Lock = new(() => "");

    private MoveOptions Hub(string hub) => new()
    {
        Hub = hub,
        OnboardsFirst = Records.A,
        SigningKey = hub == Records.A ? keys.Fingerprint : keys.OtherFingerprint,
        GnupgHome = keys.GnupgHome,
        Peers = [new MovePeer { Name = hub == Records.A ? Records.B : Records.A, Fingerprint = hub == Records.A ? keys.OtherFingerprint : keys.Fingerprint }],
        EmergencyKey = Emergency(keys),
    };

    private static readonly Dictionary<string, string> Emergencies = [];

    private static string Emergency(SigningKeyFixture keys)
    {
        lock (Lock)
        {
            return Emergencies.TryGetValue(keys.GnupgHome, out var key) ? key : Emergencies[keys.GnupgHome] = keys.GenerateKey("emergency <emergency@cad.local>");
        }
    }

    private MoveBook Book(string hub) => new(Hub(hub), new GnupgSeal(Hub(hub).SigningKey, keys.GnupgHome));

    private Task<string> SignAsync(string text, string key) => new GnupgSeal(key, keys.GnupgHome).SignAsync(text, CancellationToken.None);

    [Fact]
    public void EachKind_WrittenAndReadBack()
    {
        foreach (var record in Records.All())
        {
            Assert.Equal(record, MoveRecord.Parse(record.Render()));
        }
        Assert.Equal("acme/2/departure", Records.Departure().Name);
        Assert.Equal("acme/2/copied-3", Records.Copied(3).Name);
        Assert.Equal("acme/2/copied-rehearsal-3", Records.CopiedInRehearsal(3).Name);
    }

    [Fact]
    public void TheText_IsTheDocumentedOne() => Assert.Equal($"""
        tenant-move-record 1
        kind: departure
        source: site-a
        target: site-b
        environment: prod
        tenant: acme
        generation: 2
        closed: suspended
        left: 1
        tier: standard
        class: customer
        ring: standard
        build: {Records.Build}
        lists: {Records.ListsOf()}
        result: {MoveText.Digest(Records.Line())}

        """, Records.Departure(closed: ClosedMarks.Suspended).Render());

    /// <summary>Every line of every kind: without it, twice, empty, in another place. None of these is read as anything.</summary>
    [Fact]
    public void ALineMissing_Twice_Empty_OrMoved_IsRefused()
    {
        foreach (var record in Records.All())
        {
            var lines = record.Render().TrimEnd('\n').Split('\n');
            for (var i = 0; i < lines.Length; i++)
            {
                Refused(lines.Where((_, n) => n != i));
                Refused(lines.Take(i + 1).Append(lines[i]).Concat(lines.Skip(i + 1)));
                if (i > 0)
                {
                    Refused(lines.Select((l, n) => n == i ? l[..(l.IndexOf(':') + 1)] : l));
                    Refused(lines.Select((l, n) => n == i ? l[..(l.IndexOf(':') + 1)] + " " : l));
                    Refused(lines.Where((_, n) => n != i).Prepend(lines[i]));
                }
            }
            Refused(lines.Append("more: 1"));
            Assert.Throws<MoveRefusedException>(() => MoveRecord.Parse(record.Render() + "\n"));
            Assert.Throws<MoveRefusedException>(() => MoveRecord.Parse(record.Render().TrimEnd('\n')));
            Assert.Throws<MoveRefusedException>(() => MoveRecord.Parse(record.Render().Replace("\n", "\r\n")));
        }

        static void Refused(IEnumerable<string> lines) => Assert.Throws<MoveRefusedException>(() => MoveRecord.Parse(string.Join('\n', lines) + "\n"));
    }

    [Theory]
    [InlineData("kind: departure", "kind: arrival")] // the fields of another kind
    [InlineData("kind: departure", "kind: gone")]
    [InlineData("tenant-move-record 1", "tenant-move-record 2")]
    [InlineData("source: site-a", "source: Site-A")]
    [InlineData("source: site-a", "source: site-b")] // a hub does not move a tenant to itself
    [InlineData("environment: prod", "environment: production")]
    [InlineData("tenant: acme", "tenant: acme--move")]
    [InlineData("generation: 2", "generation: 02")]
    [InlineData("generation: 2", "generation: 0")]
    [InlineData("generation: 2", "generation: 1")] // not above the one that was left
    [InlineData("generation: 2", "generation: 99999999999")]
    [InlineData("closed: no", "closed: none")]
    [InlineData("left: 1", "left: 0")]
    [InlineData("left: 1", "left: +1")]
    [InlineData("build: sha256:1", "build: sha256:")]
    [InlineData("lists: sha256:", "lists: sha256:A")]
    [InlineData("tier: standard", "tier: large")]
    [InlineData("class: customer", "class: friend")]
    [InlineData("ring: standard", "ring: premium")]
    public void AValueThatIsNotOne_IsRefused(string from, string to)
    {
        var text = Records.Departure().Render();
        Assert.Contains(from, text);

        Assert.Throws<MoveRefusedException>(() => MoveRecord.Parse(text.Replace(from, to)));
    }

    [Theory]
    [InlineData("stop 1", "stop 0")]
    [InlineData("stop 1", "stop")]
    [InlineData("stop 1", "stop 1 2")]
    [InlineData("stop 1", "1")]
    [InlineData("stop 1", "rehearsal")]
    [InlineData("stop 1", "Rehearsal 1")]
    public void ACopied_SaysOfWhichStopOrRehearsal(string from, string to)
    {
        var text = Records.Copied().Render();
        Assert.Contains($"made-in: {from}\n", text);

        Assert.Throws<MoveRefusedException>(() => MoveRecord.Parse(text.Replace($"made-in: {from}\n", $"made-in: {to}\n")));
    }

    [Fact]
    public void TheLineOfTheJob_IsRead_OnlyWhole()
    {
        var line = Records.Line(stop: 4);
        var read = ResultLine.Read(line)!;
        Assert.Equal(("acme", 1, 4, Records.ListsOf(), MoveText.Digest(line)), (read.Tenant, read.Generation, read.Stop, read.Lists, read.Hash));
        Assert.Null(ResultLine.Read(Records.Line(stop: null))!.Stop);
        Assert.NotNull(ResultLine.Read(line + " erasures-sha256=" + new string('0', 64)));
        foreach (var bad in new[]
        {
            null, "", line + "\n", line + " ", line.Replace("move-result/1", "move-result/2"), line.Replace("stop:4", "stop:04"), line.Replace("stop:4", "stop:0"), line.Replace("generation=1", "generation=x"),
            line[..line.IndexOf(" dump-", StringComparison.Ordinal)], // a dump that nothing signed would cover
            line.Replace("sealed-", "lists-"), line.Replace(" dump-", " other-"), line + " more-sha256=" + new string('0', 64), line.Replace(" dump-", " erasures-"),
        })
        {
            Assert.Null(ResultLine.Read(bad));
        }
    }

    [Fact]
    public void AKeyThatIsNotOne_OrTooShort_IsRefused()
    {
        foreach (var key in new[] { "AAAA", "not base64", Records.NewKey(2048), Records.Key + "AAAA" })
        {
            Assert.Throws<MoveRefusedException>(() => MoveRecord.Parse((Records.Arrival() with { Key = key }).Render()));
        }
    }

    [Fact]
    public void AnEmergencyRefusal_NamesTwoPeople_AndKeepsTheTenantClosed()
    {
        var good = Records.Emergency();
        Assert.Throws<MoveRefusedException>(() => MoveRecord.Parse((good with { ShutOut = good.ShutOut! with { Second = "Rita" } }).Render()));
        Assert.Throws<MoveRefusedException>(() => MoveRecord.Parse((good with { ShutOut = good.ShutOut! with { Second = "rita" } }).Render()));
        Assert.Throws<MoveRefusedException>(() => MoveRecord.Parse((good with { Closed = ClosedMarks.None }).Render()));
        Assert.Throws<MoveRefusedException>(() => MoveRecord.Parse((good with { Kind = RecordKinds.Taken }).Render()));
    }

    [Fact]
    public async Task EachKind_SignedByTheHubThatMaySayIt_IsReadAtTheOther()
    {
        foreach (var record in Records.All())
        {
            var signer = record.ShutOut is not null ? Emergency(keys) : record.Signer == Records.A ? keys.Fingerprint : keys.OtherFingerprint;
            var file = await SignAsync(record.Render(), signer);

            Assert.Equal(record, (await Book(Records.A).OpenAsync(file, CancellationToken.None)).Record);
            Assert.Equal(record, (await Book(Records.B).OpenAsync(file, CancellationToken.None)).Record);
        }
    }

    /// <summary>The hour is GnuPG's own, inside the signature: the text of a record has none.</summary>
    [Fact]
    public async Task ARecord_SaysWhenItWasSigned()
    {
        var before = DateTimeOffset.UtcNow.AddSeconds(-2);
        var file = await SignAsync(Records.Arrival().Render(), keys.OtherFingerprint);

        Assert.InRange((await Book(Records.A).OpenAsync(file, CancellationToken.None)).SignedAt, before, DateTimeOffset.UtcNow.AddSeconds(2));
    }

    /// <summary>Another key: the other hub's, the emergency key, or one that nobody knows. A signature that is good says nothing of who may.</summary>
    [Fact]
    public async Task EachKind_SignedWithAnotherKey_IsRefused()
    {
        var stranger = keys.GenerateKey($"stranger <{Guid.NewGuid():N}@cad.local>");
        foreach (var record in Records.All())
        {
            var right = record.ShutOut is not null ? Emergency(keys) : record.Signer == Records.A ? keys.Fingerprint : keys.OtherFingerprint;
            foreach (var key in new[] { keys.Fingerprint, keys.OtherFingerprint, Emergency(keys), stranger }.Where(k => k != right))
            {
                var file = await SignAsync(record.Render(), key);
                await Assert.ThrowsAsync<MoveRefusedException>(() => Book(Records.A).OpenAsync(file, CancellationToken.None));
            }
        }
    }

    [Fact]
    public async Task EachField_Changed_BreaksTheSignature()
    {
        foreach (var record in Records.All())
        {
            var signer = record.ShutOut is not null ? Emergency(keys) : record.Signer == Records.A ? keys.Fingerprint : keys.OtherFingerprint;
            var file = await SignAsync(record.Render(), signer);
            MoveRecord[] others =
            [
                record with { Tenant = "acme-move" }, record with { Generation = 3 }, record with { Env = "test" },
                record with { Closed = record.Closed == ClosedMarks.Offboarding ? ClosedMarks.Suspended : ClosedMarks.Offboarding },
                .. record.Build is null ? [] : new[] { record with { Build = Records.OtherBuild } },
                .. record.Lists is null ? [] : new[] { record with { Lists = Records.OtherHash } },
                .. record.Left is null ? [] : new[] { record with { Left = 1, Generation = 5 } },
                .. record.MadeIn is null ? [] : new[] { record with { MadeIn = MadeIn.Stop(9) }, record with { Result = Records.OtherHash } },
                .. record.Departure is null ? [] : new[] { record with { Departure = Records.OtherHash } },
                .. record.ShutOut is null ? [] : new[] { record with { ShutOut = record.ShutOut with { First = "Ada" } } },
            ];
            foreach (var other in others)
            {
                var changed = other.Render() + file[record.Render().Length..];
                await Assert.ThrowsAsync<MoveRefusedException>(() => Book(Records.A).OpenAsync(changed, CancellationToken.None));
            }
        }
    }

    [Fact]
    public async Task ARecordBetweenOtherHubs_IsRefused()
    {
        foreach (var record in new[] { Records.Taken(source: Records.C), Records.Refused(source: Records.C), Records.Departure(target: Records.C) })
        {
            var file = await SignAsync(record.Render(), record.Signer == Records.A ? keys.Fingerprint : keys.OtherFingerprint);
            await Assert.ThrowsAsync<MoveRefusedException>(() => Book(Records.B).OpenAsync(file, CancellationToken.None));
            await Assert.ThrowsAsync<MoveRefusedException>(() => Book(Records.A).OpenAsync(file, CancellationToken.None));
        }
    }

    [Fact]
    public async Task ASignatureThatIsMissing_Double_OrFollowedByText_IsRefused()
    {
        var text = Records.Departure().Render();
        var file = await SignAsync(text, keys.Fingerprint);
        var block = file[text.Length..];

        foreach (var bad in new[] { text, block, file + block, file + "x\n", "x\n" + file, file.TrimEnd('\n'), text + "\n" + block, "" })
        {
            await Assert.ThrowsAsync<MoveRefusedException>(() => Book(Records.B).OpenAsync(bad, CancellationToken.None));
        }
    }

    [Fact]
    public async Task ASignatureOfOtherText_WithTheRightKey_IsRefused()
    {
        var other = await SignAsync(Records.Departure(generation: 3).Render(), keys.Fingerprint);
        var bad = Records.Departure().Render() + other[Records.Departure(generation: 3).Render().Length..];

        await Assert.ThrowsAsync<MoveRefusedException>(() => Book(Records.B).OpenAsync(bad, CancellationToken.None));
    }

    [Fact]
    public async Task AListOfIds_IsWrittenAndReadBack_AndIsNotARecord()
    {
        var list = new IdList(1, Records.A, Records.B, ["acme", "globex"]);
        Assert.Equal(list.Render(), IdList.Parse(list.Render()).Render());
        Assert.Equal("_ids/1", list.Name);
        Assert.Empty(IdList.Parse(new IdList(1, Records.A, Records.B, []).Render()).Ids);

        var file = await SignAsync(list.Render(), keys.Fingerprint);
        Assert.Equal(["acme", "globex"], (await Book(Records.B).OpenListAsync(file, CancellationToken.None)).List.Ids);
        await Assert.ThrowsAsync<MoveRefusedException>(() => Book(Records.B).OpenAsync(file, CancellationToken.None));
        var foreign = await SignAsync(list.Render(), keys.OtherFingerprint);
        await Assert.ThrowsAsync<MoveRefusedException>(() => Book(Records.B).OpenListAsync(foreign, CancellationToken.None));

        foreach (var bad in new[]
        {
            list.Render().Replace("ids: 2\n", ""), list.Render().Replace("ids: 2\n", "ids: 3\n"), list.Render().Replace("id: acme\n", ""), // a list cut short
            list.Render().Replace("id: acme\nid: globex", "id: globex\nid: acme"), list.Render().Replace("globex", "acme"), list.Render().Replace("number: 1", "number: 0"),
            list.Render().Replace("globex", "glo--bex"), list.Render() + "\n", list.Render().Replace("source: site-a", "source: site-b"),
        })
        {
            Assert.Throws<MoveRefusedException>(() => IdList.Parse(bad));
        }
    }

    [Fact]
    public void Settings_ThatCannotTellTheHubsApart_AreRefused()
    {
        Hub(Records.A).Validate();
        Bad(o => o.Hub = "Site A");
        Bad(o => o.Peers = []);
        Bad(o => o.Peers[0].Name = Records.A);
        Bad(o => o.Peers[0].Fingerprint = o.SigningKey);
        Bad(o => o.Peers[0].Fingerprint = "ABC");
        // Two hubs at a time: a second one waits until two people say that everything with the first is closed.
        Bad(o => o.Peers = [o.Peers[0], new MovePeer { Name = Records.C, Fingerprint = new string('D', 40) }]);
        Good(o => o.Former = [new FormerPeer { Name = Records.C, Fingerprint = new string('D', 40), ClosedBy = ["Rita", "Omar"] }]);
        Bad(o => o.Former = [new FormerPeer { Name = Records.C, Fingerprint = new string('D', 40), ClosedBy = ["Rita"] }]);
        Bad(o => o.Former = [new FormerPeer { Name = Records.C, Fingerprint = new string('D', 40), ClosedBy = ["Rita", "rita "] }]);
        Bad(o => o.Former = [new FormerPeer { Name = Records.C, Fingerprint = o.Peers[0].Fingerprint.ToLowerInvariant(), ClosedBy = ["Rita", "Omar"] }]);
        Bad(o => o.EmergencyKey = "");
        Bad(o => o.EmergencyKey = o.SigningKey);
        Bad(o => o.EmergencyKey = o.Peers[0].Fingerprint);
        Bad(o => o.OnboardsFirst = "");
        Bad(o => o.OnboardsFirst = Records.C);

        void Good(Action<MoveOptions> change)
        {
            var options = Hub(Records.A);
            change(options);
            options.Validate();
        }

        void Bad(Action<MoveOptions> change)
        {
            var options = Hub(Records.A);
            change(options);
            Assert.Throws<InvalidOperationException>(options.Validate);
        }
    }

    [Fact]
    public void TheDigest_IsOfTheText() =>
        Assert.Equal("sha256:" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.ASCII.GetBytes(Records.Departure().Render()))), Records.Departure().Digest);
}
