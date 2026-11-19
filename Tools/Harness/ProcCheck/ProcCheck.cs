// Offline check of a procedure description (ProcedureScript JSON) against a case's inventory (inventory.json from
// -surgeo-agent-plan-dump), with the sim's own Validate (Assets/Surgeo/Core/Tissue/ProcedureScript.cs, compiled in).
// Built by Tools/Harness/build_proccheck.py; run with the .NET 8 runtime:
//   dotnet ProcCheck.dll validate PROCEDURE.json INVENTORY.json   -> {"playable": bool, "problems": [...]}
//   dotnet ProcCheck.dll verbs                                    -> the verb table
using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using Surgeo.Core.Tissue;

public static class ProcCheck
{
    static readonly JsonSerializerOptions Opt = new JsonSerializerOptions { IncludeFields = true, WriteIndented = true, AllowTrailingCommas = true, ReadCommentHandling = JsonCommentHandling.Skip };

    public static int Main(string[] args)
    {
        try
        {
            if (args.Length >= 1 && args[0] == "verbs")
            {
                var rows = new List<Dictionary<string, string>>();
                foreach (var v in ProcedureScript.Verbs)
                    rows.Add(new Dictionary<string, string> { ["verb"] = v.verb, ["target"] = v.target, ["tool"] = v.tool, ["does"] = v.does });
                Console.WriteLine(JsonSerializer.Serialize(rows, Opt));
                return 0;
            }
            if (args.Length >= 3 && args[0] == "validate")
            {
                var script = JsonSerializer.Deserialize<ProcedureScript>(File.ReadAllText(args[1]), Opt);
                var inv = JsonSerializer.Deserialize<ProcedureInventory>(File.ReadAllText(args[2]), Opt);
                List<string> bad = script == null ? new List<string> { "the procedure did not parse" } : inv == null ? new List<string> { "the inventory did not parse" } : script.Validate(inv);
                int actions = 0;
                if (script?.Steps != null) foreach (var s in script.Steps) actions += s?.Actions?.Length ?? 0;
                Console.WriteLine(JsonSerializer.Serialize(new Dictionary<string, object> { ["playable"] = bad.Count == 0, ["steps"] = script?.Steps?.Length ?? 0, ["actions"] = actions, ["problems"] = bad }, Opt));
                return bad.Count == 0 ? 0 : 1;
            }
            Console.Error.WriteLine("usage: ProcCheck verbs | validate PROCEDURE.json INVENTORY.json");
            return 2;
        }
        catch (Exception e)
        {
            Console.WriteLine(JsonSerializer.Serialize(new Dictionary<string, object> { ["playable"] = false, ["problems"] = new[] { "error: " + e.Message } }, Opt));
            return 1;
        }
    }
}
