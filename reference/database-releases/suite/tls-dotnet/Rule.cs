using System.Text.Json;
using Dbrel;

// Reads [[host, CA file], ...] and writes what the rule says of each.
var asked = JsonSerializer.Deserialize<string[][]>(Console.In.ReadToEnd())!;
Console.WriteLine(JsonSerializer.Serialize(asked.Select(q => Tls.Rule(q[0], q[1])).Select(r => new { verify = r.Verify, ca = r.Ca })));
