using System.Security.Cryptography;
using System.Text;
using TenantManager.Api.Domain;
using TenantManager.Api.Recovery;
using TenantManager.Api.Registry;

namespace TenantManager.Tests.Recovery;

/// <summary>
/// The rule of the comparison (platform recovery, revision 5): the highest generation wins, within it the
/// more closed; the living cluster only closes; nothing is deleted while its objects exist; an opening by
/// name beats a suspension and never a purge.
/// </summary>
public sealed class JudgementTests
{
    private static readonly string[] Levels = ["active", "suspended", "purge", "deleted"];

    private static Voice? Of(string source, string? said) =>
        said is null ? null : new Voice(source, int.Parse(said.Split('/')[1]), (Closedness)Array.IndexOf(Levels, said.Split('/')[0]));

    /// <summary>Voices as <c>level/generation</c>; <c>lost</c> for a cluster that is gone, null for a tenant absent on a living one.</summary>
    private static string Judge(string? row = null, string? file = null, int offboard = 0, string? list = null, string? cluster = null,
        string? closed = null, int opened = 0)
    {
        var verdict = Judgement.Of(new TenantVoices(
            new[]
            {
                Of("registry", row), Of("tenant file", file), offboard == 0 ? null : new Voice("offboard commit", offboard, Closedness.Deleted),
                Of("last known list", list), Of("incident file", closed),
            }.OfType<Voice>().ToList(),
            cluster == "lost",
            cluster is null or "lost" ? null : cluster == "unreadable" ? new ClusterVoice(null, null)
                : new ClusterVoice(Of("cluster", cluster)!.Generation, Of("cluster", cluster)!.Says),
            opened == 0 ? null : new Opening(opened, "Rita")));
        Assert.NotEmpty(verdict.Reasons);
        return $"{verdict.Kind}/{verdict.Generation}";
    }

    /// <summary>Every cell of the design's table: one generation, no cluster to add its voice.</summary>
    [Theory]
    [InlineData("active", "Open", "Suspended", "Held", "Deleted", "Open")]
    [InlineData("suspended", "Suspended", "Suspended", "Held", "Deleted", "Suspended")]
    [InlineData("purge", "Held", "Held", "Held", "Deleted", "Held")] // the row is `deleting`, or held
    [InlineData("deleted", "Deleted", "Deleted", "Deleted", "Deleted", "Deleted")]
    [InlineData(null, "Open", "Suspended", "Held", "Deleted", "Unknown")]
    public void TheTable(string? row, string active, string suspended, string purge, string offboard, string noFile)
    {
        row = row is null ? null : row + "/1";

        Assert.Equal(active + "/1", Judge(row, "active/1", cluster: "lost"));
        Assert.Equal(suspended + "/1", Judge(row, "suspended/1", cluster: "lost"));
        Assert.Equal(purge + "/1", Judge(row, "purge/1", cluster: "lost"));
        Assert.Equal(offboard + "/1", Judge(row, offboard: 1, cluster: "lost"));
        Assert.Equal(noFile + (noFile == "Unknown" ? "/0" : "/1"), Judge(row, cluster: "lost"));
    }

    [Theory] // "No row, no file: as the list says"
    [InlineData("active/1", "Open/1")]
    [InlineData("suspended/1", "Suspended/1")]
    [InlineData("purge/1", "Held/1")]
    [InlineData("deleted/1", "Deleted/1")]
    public void NoRowAndNoFile_IsAsTheListSays(string list, string expected) => Assert.Equal(expected, Judge(list: list, cluster: "lost"));

    [Fact]
    public void F1_ASuspensionThatOnlyTheClusterKnows_IsKept() => Assert.Equal("Suspended/1", Judge("active/1", cluster: "suspended/1"));

    [Fact]
    public void F1_AFinishedPurgeThatOnlyTheClusterShows_ByItsAbsence_IsNotOpened() => Assert.Equal("Suspended/1", Judge("active/1", "active/1"));

    [Fact]
    public void F2_ALaterGenerationBeatsADeletedEarlierOne() => Assert.Equal("Open/2", Judge("deleted/1", "active/2", offboard: 1, cluster: "active/2"));

    [Fact]
    public void F2_AnOffboardCommitSpeaksOnlyForTheGenerationThatItRemoved() => Assert.Equal("Open/2", Judge("active/2", offboard: 1, cluster: "active/2"));

    [Fact]
    public void F2_TwoActiveCopiesOfDifferentGenerations_TheLaterWins() => Assert.Equal("Open/2", Judge("active/1", "active/2", cluster: "active/2"));

    [Fact]
    public void F2_ALaterGenerationThatIsSuspendedAndNotAppliedYet_IsSuspended() =>
        Assert.Equal("Suspended/2", Judge("deleted/1", "suspended/2", offboard: 1, cluster: "active/2"));

    [Fact]
    public void F3_AnOlderGitHostSaysActive_TheLivingRegistryCloses() => Assert.Equal("Suspended/1", Judge("suspended/1", "active/1", cluster: "suspended/1"));

    [Fact]
    public void F4_AHeldRow_IsStillHeldInASecondRun() => Assert.Equal("Held/1", Judge("purge/1", "active/1", cluster: "active/1"));

    [Fact]
    public void F5_AnOpeningByName_BeatsTheOlderListInASecondRun() =>
        Assert.Equal("Open/1", Judge("active/1", "active/1", list: "suspended/1", cluster: "suspended/1", opened: 1));

    [Theory]
    [InlineData("purge/1")]
    [InlineData("deleted/1")]
    public void F7_NothingIsDeletedWhileItsObjectsExist(string row) => Assert.Equal("Held/1", Judge(row, offboard: 1, cluster: "purge/1"));

    [Fact]
    public void F7_ObjectsOfWhichNobodyReadsTheGeneration_CountToo() => Assert.Equal("Held/1", Judge("deleted/1", cluster: "unreadable"));

    [Fact]
    public void F8_NoRow_AnOffboardCommitAndAnOlderList_IsDeleted() => Assert.Equal("Deleted/1", Judge(offboard: 1, list: "active/1"));

    [Fact]
    public void AGenerationThatOnlyTheClusterKnows_IsSuspended_AndOpensByNameOnly()
    {
        Assert.Equal("Suspended/2", Judge("deleted/1", offboard: 1, cluster: "active/2"));
        Assert.Equal("Open/2", Judge("deleted/1", offboard: 1, cluster: "active/2", opened: 2));
        Assert.Equal("Suspended/2", Judge("deleted/1", offboard: 1, cluster: "active/2", opened: 1));
    }

    [Fact]
    public void TheClusterNeverOpens() => Assert.Equal("Suspended/1", Judge("suspended/1", "suspended/1", cluster: "active/1"));

    [Fact]
    public void ANamespaceThatCannotBeRead_ClosesAndDoesNotSpeakForAGeneration()
    {
        Assert.Equal("Suspended/1", Judge("active/1", "active/1", cluster: "unreadable"));
        Assert.Equal("Unknown/0", Judge(cluster: "unreadable"));
    }

    [Fact]
    public void AnOpeningByName_NeverOpensAPurge()
    {
        Assert.Equal("Held/1", Judge("active/1", "purge/1", cluster: "active/1", opened: 1));
        Assert.Equal("Deleted/1", Judge("deleted/1", opened: 1));
    }

    [Theory]
    [InlineData("suspended/1", "Suspended/1")]
    [InlineData("purge/1", "Held/1")]
    public void AClosingByName_IsAVoiceLikeTheOthers(string closed, string expected) =>
        Assert.Equal(expected, Judge("active/1", "active/1", cluster: "active/1", closed: closed));

    [Fact]
    public void AllCopiesAgree_OnALivingCluster_IsOpen() => Assert.Equal("Open/1", Judge("active/1", "active/1", list: "active/1", cluster: "active/1"));

    /// <summary>A row as the registry holds it, with the event that made its suspension.</summary>
    private static RegistryRow Row(string state, int generation, string? suspendedBy = null, bool held = false)
    {
        var tenant = new Tenant("acme", "Acme", "prod", "standard", "pool-a", state, generation, DateTimeOffset.UnixEpoch)
        {
            HeldPurge = held ? new HeldPurge(generation, DateTimeOffset.UnixEpoch, "INC-0") : null,
        };
        return new RegistryRow(tenant, TenantRules.OriginOf(tenant, suspendedBy is null ? [] : [(suspendedBy, "somebody")]), [], 0, []);
    }

    /// <summary>
    /// The model of the design in mode `final` is the reference: 360,360 combinations of voices, two
    /// generations. The rows and the last known list go through the code that reads them, so that an approved
    /// offboarding is one here as it is in the registry: a suspension, and an event. The number and the hash
    /// come from <c>reference/platform-recovery/model/verdicts.mjs</c>, whose own test compares them with these.
    /// </summary>
    [Fact]
    public void EveryCombination_IsJudgedAsTheModelDoes()
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var n = 0;
        static List<Voice?> Said(string source, int levels) =>
            [null, .. from g in new[] { 1, 2 } from l in Enumerable.Range(0, levels) select new Voice(source, g, (Closedness)l)];
        static Voice Listed(RegistryRow row) => Assert.Single(KnownList.Parse(KnownList.Write([row], DateTimeOffset.UnixEpoch).ToJsonString()).Tenants).Voice;
        List<RegistryRow> states =
        [
            .. from g in new[] { 1, 2 }
               from r in new[] { Row(TenantStates.Ready, g), Row(TenantStates.Suspended, g, EventKinds.Suspended), Row(TenantStates.Deleting, g), Row(TenantStates.Deleted, g) }
               select r,
        ];
        List<RegistryRow> approved = [Row(TenantStates.Suspended, 1, EventKinds.OffboardingApproved), Row(TenantStates.Suspended, 2, EventKinds.OffboardingApproved)];
        List<RegistryRow> held = [Row(TenantStates.Suspended, 1, held: true), Row(TenantStates.Suspended, 2, held: true)];
        List<Voice?> rows = [null, .. states.Concat(held).Concat(approved).Select(Comparison.VoiceOf)];
        List<Voice?> lists = [null, .. states.Concat(approved).Select(Listed)];
        var offboards = new[] { null, new Voice("offboard commit", 1, Closedness.Deleted), new Voice("offboard commit", 2, Closedness.Deleted) };
        var closings = new[] { null, new Voice("incident file", 1, Closedness.Suspended), new Voice("incident file", 1, Closedness.Purge),
            new Voice("incident file", 2, Closedness.Suspended), new Voice("incident file", 2, Closedness.Purge) };
        foreach (var lost in new[] { false, true })
        foreach (var row in rows)
        foreach (var file in Said("tenant file", 3))
        foreach (var off in offboards)
        foreach (var list in lists)
        foreach (var cluster in lost ? [null] : Said("cluster", 3))
        foreach (var closed in closings)
        foreach (var opened in new[] { 0, 1, 2 })
        {
            var verdict = Judgement.Of(new TenantVoices(new[] { row, file, off, list, closed }.OfType<Voice>().ToList(), lost,
                cluster is null ? null : new ClusterVoice(cluster.Generation, cluster.Says), opened == 0 ? null : new Opening(opened, "Rita")));
            hash.AppendData(Encoding.ASCII.GetBytes($"{(int)verdict.Kind - 1},{verdict.Generation};"));
            n++;
        }

        Assert.Equal(360360, n);
        Assert.Equal("c6923964444e6d7ad5a305d6207247d89d8a5407a4f87879c002dfa2be501b50", Convert.ToHexStringLower(hash.GetHashAndReset()));
    }
}
