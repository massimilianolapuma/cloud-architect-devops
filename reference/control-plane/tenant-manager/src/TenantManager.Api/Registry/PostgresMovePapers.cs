using Npgsql;
using TenantManager.Api.Moves;

namespace TenantManager.Api.Registry;

public sealed class PostgresMovePapers(NpgsqlDataSource dataSource) : IMovePapers
{
    public async Task KeepAsync(string name, string file, CancellationToken ct)
    {
        await using var command = dataSource.CreateCommand("INSERT INTO move_papers (name, file) VALUES (@name, @file) ON CONFLICT (name) DO NOTHING");
        command.Parameters.Add(PostgresTenantRegistry.Text("name", name));
        command.Parameters.Add(PostgresTenantRegistry.Text("file", file));
        await command.ExecuteNonQueryAsync(ct);
    }

    public async Task<IReadOnlyDictionary<string, string>> AllAsync(CancellationToken ct)
    {
        await using var command = dataSource.CreateCommand("SELECT name, file FROM move_papers");
        await using var reader = await command.ExecuteReaderAsync(ct);
        var all = new Dictionary<string, string>(StringComparer.Ordinal);
        while (await reader.ReadAsync(ct))
        {
            all[reader.GetString(0)] = reader.GetString(1);
        }
        return all;
    }
}
