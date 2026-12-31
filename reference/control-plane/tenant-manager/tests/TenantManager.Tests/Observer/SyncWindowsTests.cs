using System.Text.Json;
using TenantManager.Api.Observer;

namespace TenantManager.Tests.Observer;

/// <summary>
/// Whether a sync window of the AppProject is closed for a tenant's Application, decided as Argo CD
/// v3.6.7 decides it (types.go: Matches, CanSync, active; robfig/cron for the schedule).
/// </summary>
public sealed class SyncWindowsTests
{
    // A Wednesday.
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-23T10:30:30Z");

    private static readonly ApplicationState Acme = new(Now, false, "OutOfSync", [], "Healthy", null, null, [], null)
    {
        Name = "tenant-acme", DestinationName = "pool-a", DestinationNamespace = "tenant-acme",
    };

    private static SyncWindows Windows(params object[] windows) =>
        SyncWindows.Parse(JsonDocument.Parse(JsonSerializer.Serialize(new { spec = new { syncWindows = windows } })).RootElement);

    private static object Window(string kind, string schedule, string duration, bool manualSync = false, string? timeZone = null) =>
        new { kind, schedule, duration, manualSync, timeZone, applications = new[] { "tenant-acme" } };

    [Fact]
    public void NoWindow_NothingIsClosed()
    {
        var project = SyncWindows.Parse(JsonDocument.Parse("""{"spec": {}}""").RootElement);

        Assert.True(project.CanSync(Acme, manual: false, Now));
    }

    [Theory]
    [InlineData("0 10 * * *", "1h", false)] // open since 10:00, until 11:00
    [InlineData("0 10 * * *", "30m", true)] // ended at 10:30:00
    [InlineData("30 10 * * *", "1m", false)] // started 30 seconds ago
    [InlineData("31 10 * * *", "1h", true)] // starts in 30 seconds
    [InlineData("0 22 * * *", "24h", false)]
    [InlineData("0 11 * * *", "23h", true)] // yesterday's ended at 10:00
    [InlineData("* * * * *", "1h30m", false)]
    [InlineData("0 10 * * wed", "1h", false)]
    [InlineData("0 10 * * 1-3", "1h", false)]
    [InlineData("0 10 * * 4,5", "1h", true)]
    [InlineData("*/20 10 * dec ?", "5m", true)] // 10:20 to 10:25
    [InlineData("*/20 10 * dec ?", "15m", false)] // 10:20 to 10:35
    [InlineData("0 10 1 * 3", "1h", false)] // day of month OR day of week, when both are restricted
    [InlineData("0 10 1 * *", "1h", true)]
    [InlineData("0 10 */3 * 3", "1h", false)] // */3 (1, 4, ... 22, 25) is a restriction, not a star
    [InlineData("0 10 31 6 *", "1h", false)] // 31 June never comes: Argo CD then counts the window as active
    public void ADenyWindow_ClosesWhileItIsActive(string schedule, string duration, bool canSync) =>
        Assert.Equal(canSync, Windows(Window("deny", schedule, duration)).CanSync(Acme, manual: false, Now));

    [Theory]
    [InlineData("Europe/Rome", "0 11 * * *", false)] // 11:30 in Rome
    [InlineData("Europe/Rome", "0 10 * * *", true)]
    [InlineData("Nowhere/Else", "0 10 * * *", false)] // an unknown zone is read as UTC
    public void TheScheduleIsInTheWindowsTimeZone(string zone, string schedule, bool canSync) =>
        Assert.Equal(canSync, Windows(Window("deny", schedule, "1h", timeZone: zone)).CanSync(Acme, manual: false, Now));

    [Fact]
    public void AnAllowWindow_ClosesTheTimeOutsideIt()
    {
        Assert.True(Windows(Window("allow", "0 10 * * *", "1h")).CanSync(Acme, manual: false, Now));
        Assert.False(Windows(Window("allow", "0 2 * * *", "1h")).CanSync(Acme, manual: false, Now));
        Assert.True(Windows(Window("allow", "0 2 * * *", "1h"), Window("allow", "0 10 * * *", "1h")).CanSync(Acme, manual: false, Now));
        Assert.False(Windows(Window("deny", "0 10 * * *", "1h"), Window("allow", "0 10 * * *", "1h")).CanSync(Acme, manual: false, Now));
    }

    [Fact]
    public void AManualSync_PassesOnlyWhenEveryClosedWindowAllowsIt()
    {
        Assert.True(Windows(Window("deny", "0 10 * * *", "1h", manualSync: true)).CanSync(Acme, manual: true, Now));
        Assert.False(Windows(Window("deny", "0 10 * * *", "1h", manualSync: true)).CanSync(Acme, manual: false, Now));
        Assert.False(Windows(Window("deny", "0 10 * * *", "1h", manualSync: true), Window("deny", "0 9 * * *", "2h")).CanSync(Acme, manual: true, Now));
        Assert.True(Windows(Window("allow", "0 2 * * *", "1h", manualSync: true)).CanSync(Acme, manual: true, Now));
        Assert.False(Windows(Window("allow", "0 2 * * *", "1h", manualSync: true), Window("allow", "0 3 * * *", "1h")).CanSync(Acme, manual: true, Now));
    }

    [Theory]
    [InlineData("""{"applications": ["tenant-acme"]}""", true)]
    [InlineData("""{"applications": ["tenant-*"]}""", true)]
    [InlineData("""{"applications": ["tenant-acm?"]}""", true)]
    [InlineData("""{"applications": ["tenant-globex"]}""", false)]
    [InlineData("""{"clusters": ["pool-a"]}""", true)]
    [InlineData("""{"namespaces": ["tenant-a*"]}""", true)]
    [InlineData("""{"applications": ["tenant-globex"], "namespaces": ["tenant-acme"]}""", true)]
    [InlineData("""{"applications": ["tenant-globex"], "namespaces": ["tenant-acme"], "andOperator": true}""", false)]
    [InlineData("""{"applications": ["tenant-acme"], "clusters": ["pool-b"], "andOperator": true}""", false)]
    [InlineData("""{"applications": ["tenant-*"], "clusters": ["pool-a"], "andOperator": true}""", true)]
    [InlineData("{}", false)]
    public void AWindowConcernsTheApplicationsItNames(string selector, bool concerned)
    {
        var window = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(selector)!;
        window["kind"] = JsonSerializer.SerializeToElement("deny");
        window["schedule"] = JsonSerializer.SerializeToElement("* * * * *");
        window["duration"] = JsonSerializer.SerializeToElement("1h");

        Assert.Equal(!concerned, Windows(window).CanSync(Acme, manual: false, Now));
    }

    [Theory]
    [InlineData("0 10 * *", "1h")]
    [InlineData("60 10 * * *", "1h")]
    [InlineData("0 10 * * 7", "1h")]
    [InlineData("0 10 * * *", "1 hour")]
    [InlineData("0 10 * * *", "")]
    public void AWindowThatCannotBeRead_IsAnError_NeverAnOpenWindow(string schedule, string duration) =>
        Assert.Throws<FormatException>(() => Windows(Window("deny", schedule, duration)).CanSync(Acme, manual: false, Now));

    [Fact]
    public void APatternWithOtherGlobSyntax_IsAnError() =>
        Assert.Throws<FormatException>(() => Windows(new { kind = "deny", schedule = "* * * * *", duration = "1h", applications = new[] { "tenant-{acme,beta}" } })
            .CanSync(Acme, manual: false, Now));

    /// <summary>
    /// What counts is which windows match each of the two Applications of a tenant, each in its own project. The name of the
    /// platform's Application in the project of the products matches nothing: a release would run in a closed window.
    /// </summary>
    [Theory]
    [InlineData("tenant-acme", "tenant-acme", false)]
    [InlineData("tenant-acme", "tenant-acme--product", true)]
    [InlineData("tenant-acme,tenant-acme--product", "tenant-acme,tenant-acme--product", true)]
    [InlineData("tenant-acme,tenant-acme--product", "tenant-acme", false)]
    [InlineData("tenant-acme--product", "tenant-acme--product", false)]
    [InlineData("tenant-acme*", "tenant-acme*", true)]
    [InlineData("tenant-*", "*", true)]
    [InlineData("*", "", false)]
    [InlineData("tenant-globex", "tenant-globex", true)] // not this tenant's
    public void TheWindowsOfTwoProjects_AreTheSameForATenant_IfTheyMatchBothItsApplications(string inTenants, string inProducts, bool same)
    {
        var (platform, product) = (App("tenant-acme"), App("tenant-acme--product"));

        Assert.Equal(same, Of("1h", inTenants).SameFor(platform, Of("1h", inProducts), product));
        Assert.Equal(same, Of("1h", inProducts).SameFor(product, Of("1h", inTenants), platform));
    }

    [Fact]
    public void AWindowThatDiffersInAnythingElse_IsAnotherWindow_WhateverTheOrder()
    {
        var (platform, product) = (App("tenant-acme"), App("tenant-acme--product"));
        Assert.True(SyncWindows.None.SameFor(platform, SyncWindows.None, product));
        Assert.False(Of("1h", "*").SameFor(platform, Of("2h", "*"), product));
        Assert.False(Of("1h", "*", manualSync: true).SameFor(platform, Of("1h", "*"), product));
        Assert.True(Of("1h", "tenant-acme", "*").SameFor(platform, Of("1h", "*"), product)); // twice the same window is one
    }

    private static ApplicationState App(string name) => new(DateTimeOffset.UtcNow, false, "Synced", [], "Healthy", null, null, [], null) { Name = name, DestinationNamespace = "tenant-acme" };

    private static SyncWindows Of(string duration, string applications, string? more = null, bool manualSync = false) => SyncWindows.Parse(System.Text.Json.JsonSerializer.SerializeToElement(new
    {
        spec = new
        {
            syncWindows = new[] { applications, more }.Where(a => !string.IsNullOrEmpty(a))
                .Select(a => new { kind = "deny", schedule = "0 2 * * *", duration, manualSync, applications = a!.Split(',') }),
        },
    }));
}
