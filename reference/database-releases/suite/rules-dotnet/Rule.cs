using System.Text.Json;
using Dbrel;

// Reads [[a, b], ...] and writes what a rule says of each: tls (host, CA file), login (owner, release), release (owner, login),
// rights (engine, login) on the tables app.item and release.*, which are the names after the first two,
// rights-before the same with no table in app yet, receivers (owner, own release, releases, logins that are there), the last two with commas.
var asked = JsonSerializer.Deserialize<string[][]>(Console.In.ReadToEnd())!;
Console.WriteLine(args[0] switch
{
    "tls" => JsonSerializer.Serialize(asked.Select(q => Tls.Rule(q[0], q[1])).Select(r => new { verify = r.Verify, ca = r.Ca })),
    "login" => JsonSerializer.Serialize(asked.Select(q => { try { return Names.Login(q[0], q[1]); } catch (ArgumentException) { return null; } })),
    "rights" => JsonSerializer.Serialize(asked.Select(q => new { give = Rights.Give(q[0] == "postgres", q[1], ["item"]), take = Rights.Take(q[0] == "postgres", q[1], ["item"], q[2..]) })),
    "rights-before" => JsonSerializer.Serialize(asked.Select(q => new { take = Rights.Take(q[0] == "postgres", q[1], [], q[2..]) })),
    "receivers" => JsonSerializer.Serialize(asked.Select(q => Names.Receivers(q[0], q[1], q[2].Split(',', StringSplitOptions.RemoveEmptyEntries), q[3].Split(',')) is { } r ? new { give = r.Give, lacking = r.Lacking } : null)),
    _ => JsonSerializer.Serialize(asked.Select(q => Names.Release(q[0], q[1]))),
});
