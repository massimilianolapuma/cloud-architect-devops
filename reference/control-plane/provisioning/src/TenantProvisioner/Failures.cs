using System.Net.Sockets;
using Npgsql;

namespace TenantProvisioner;

/// <summary>
/// What a failure may say in a log, on the console or in a termination message. A server quotes values in its errors
/// ("invalid input syntax for type integer: ..."), a tenant's code writes errors of its own, and those texts are read by
/// people who may not read the tenant's data. So a text is repeated only if this program wrote it. Everything else is
/// told by its kind and its code. How a person finds the cause: README, "When a Job fails".
/// </summary>
public static class Failures
{
    private const int MostCharacters = 1000;

    public static string Describe(Exception e)
    {
        var text = e switch
        {
            // Also not the names that a PostgresException carries: a tenant's RAISE can set them to anything.
            PostgresException p => $"PostgreSQL refused: SQLSTATE {(IsCode(p.SqlState) ? p.SqlState : "unknown")}",
            // Written here, or by the system about a file: a path and a reason.
            _ when e.Source == typeof(Failures).Assembly.GetName().Name || e is IOException or UnauthorizedAccessException => $"{e.GetType().Name}: {e.Message}",
            HttpRequestException h => $"HttpRequestException: {h.HttpRequestError}{(h.StatusCode is { } s ? $" {(int)s}" : "")}",
            OperationCanceledException => "the time limit of this mode was reached, or the Job was stopped",
            _ => string.Join(", because of ", Causes(e)),
        };
        // A name can hold a line feed, and would write a line of its own into the log.
        text = string.Concat(text.Select(c => char.IsControl(c) ? '?' : c));
        return text.Length <= MostCharacters ? text : text[..MostCharacters] + " ...";
    }

    /// <summary>12 if only the tenant's Pods stood in the way: the chart's podFailurePolicy lets no further try begin on it.</summary>
    public static int ExitCode(Exception e) => e is PodsLeftException ? 12 : 1;

    private static bool IsCode(string? code) => code?.Length == 5 && code.All(c => char.IsAsciiDigit(c) || char.IsAsciiLetterUpper(c));

    /// <summary>The kinds only, from the outside in: "NpgsqlException, because of AuthenticationException".</summary>
    private static IEnumerable<string> Causes(Exception? e)
    {
        for (; e is not null; e = e.InnerException)
        {
            yield return e is SocketException s ? $"SocketException {s.SocketErrorCode}" : e is PostgresException p ? $"SQLSTATE {(IsCode(p.SqlState) ? p.SqlState : "unknown")}" : e.GetType().Name;
        }
    }
}
