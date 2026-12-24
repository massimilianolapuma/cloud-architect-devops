using System.Text.Json;
using Dbrel;

// Reads [[a, b], ...] and writes what a rule says of each: tls (host, CA file), login (owner, release), release (owner, login).
var asked = JsonSerializer.Deserialize<string[][]>(Console.In.ReadToEnd())!;
Console.WriteLine(args[0] switch
{
    "tls" => JsonSerializer.Serialize(asked.Select(q => Tls.Rule(q[0], q[1])).Select(r => new { verify = r.Verify, ca = r.Ca })),
    "login" => JsonSerializer.Serialize(asked.Select(q => { try { return Names.Login(q[0], q[1]); } catch (ArgumentException) { return null; } })),
    _ => JsonSerializer.Serialize(asked.Select(q => Names.Release(q[0], q[1]))),
});
