using System.Net;
using System.Net.Sockets;
using System.Text;
using Npgsql;
using TenantProvisioner.Moves;

namespace TenantProvisioner.Tests;

/// <summary>What a failure says to people who may not read a tenant's data.</summary>
public class FailuresTests
{
    private const string Value = "Anna 9001";

    private static async Task<string> SayAsync(Func<Task> fail) => Failures.Describe((await Record.ExceptionAsync(fail))!);

    [Fact]
    public void AnErrorOfPostgreSql_IsItsCode_AndNothingElse()
    {
        // A tenant's RAISE can set the names too.
        var e = new PostgresException($"invalid input syntax for type integer: \"{Value}\"", "ERROR", "ERROR", "22P02",
            detail: Value, hint: Value, where: Value, schemaName: Value, tableName: Value, columnName: Value, dataTypeName: Value, constraintName: Value);

        Assert.Equal("PostgreSQL refused: SQLSTATE 22P02", Failures.Describe(e));
        Assert.Equal("PostgreSQL refused: SQLSTATE unknown", Failures.Describe(new PostgresException("", "", "", Value)));
        Assert.Equal("NpgsqlException, because of SQLSTATE 22P02", Failures.Describe(new NpgsqlException(Value, e)));
        Assert.Equal("NpgsqlException, because of SocketException ConnectionRefused", Failures.Describe(new NpgsqlException(Value, new SocketException((int)SocketError.ConnectionRefused))));
    }

    [Fact]
    public async Task WhatThisProgramWrote_IsSaid_AndWhatALibraryWroteIsNot()
    {
        Assert.Equal("MoveRefusedException: the source's result cannot be read", await SayAsync(() => Task.FromResult(SourceResult.Parse(Value))));
        Assert.StartsWith("ArgumentException: invalid tenant id", await SayAsync(() => Task.FromResult(MoveNames.Key("A b"))), StringComparison.Ordinal);
        Assert.Equal("FormatException", await SayAsync(() => Task.FromResult(int.Parse(Value, System.Globalization.CultureInfo.InvariantCulture))));
        Assert.DoesNotContain("Anna", await SayAsync(() => Task.FromResult(System.Text.Json.JsonSerializer.Deserialize<int>($"\"{Value}\""))), StringComparison.Ordinal);
        Assert.Contains("/no/such/file", await SayAsync(() => File.ReadAllTextAsync("/no/such/file")), StringComparison.Ordinal);
    }

    /// <summary>A name in quotes may hold a line feed: it must not write a line of its own into a log.</summary>
    [Fact]
    public async Task AText_IsOneLine_AndNotEndless()
    {
        var said = await SayAsync(() => throw NotLoaded("public.\"a\nfake line\""));
        Assert.DoesNotContain('\n', said);

        Assert.InRange((await SayAsync(() => throw NotLoaded(new string('x', 100_000)))).Length, 1, 1100);

        // Through code of the program itself, so that the text counts as its own.
        static Exception NotLoaded(string table) => Record.Exception(() => new TenantLists(new ListHeader("acme", 1, 1), "17.12",
            [new TableLine(table, 1, new string('a', 64), "missing")], [], [], new KeyedCount(0, new string('a', 64)), new KeyedCount(0, new string('a', 64)), new string('a', 64)))!;
    }

    private sealed class Answer(HttpStatusCode status, string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
    }

    [Fact]
    public async Task AnErrorOfOpenBao_IsPathAndStatus_WithoutItsText()
    {
        var bao = new OpenBaoClient(new HttpClient(new Answer(HttpStatusCode.BadRequest, $$"""{"errors":["cannot decode {{Value}}"]}""")) { BaseAddress = new Uri("http://openbao.invalid/") });

        Assert.Equal("HttpRequestException: OpenBao transit/decrypt/tenant-acme: 400", await SayAsync(() => bao.PostAsync("transit/decrypt/tenant-acme", new { }, CancellationToken.None)));
    }

    /// <summary>The Job's podFailurePolicy lets no further try begin on 12. Every other failure is tried again.</summary>
    [Fact]
    public void OnlyThePodsThatAreLeft_HaveAnExitCodeOfTheirOwn()
    {
        Assert.Equal(12, Failures.ExitCode(new PodsLeftException("acme", 1)));
        Assert.All(new Exception[] { new PostconditionException("tenant acme still has 1 Pod(s)"), new MoveRefusedException("no"), new OperationCanceledException(), new AggregateException(new PodsLeftException("acme", 1)) },
            e => Assert.Equal(1, Failures.ExitCode(e)));
    }

    [Fact]
    public void AFailedJob_SaysWhy_AndNoResult() =>
        Assert.Equal("""{"refused":"PostgreSQL refused: SQLSTATE 22P02"}""", JobSays.Refusing(new PostgresException(Value, "", "", "22P02")).ToText());
}
