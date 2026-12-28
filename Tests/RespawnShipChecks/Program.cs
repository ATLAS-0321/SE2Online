using System;
using System.IO;
using System.Linq;
using Y51_SE2Online.Sync;

// Usage: dotnet run --project Tests/RespawnShipChecks -- <repo>/Y51_SE2Online/Content/Ships
static void Check(bool ok, string what) { if (!ok) throw new Exception("FAIL: " + what); Console.WriteLine("PASS: " + what); }

string content = args[0], temp = Directory.CreateTempSubdirectory().FullName;
try
{
    foreach (var b in RespawnShips.DefaultBlueprints())
    {
        string grid = Path.Combine(temp, b.Path, "grid.json.vrb");
        Directory.CreateDirectory(Path.GetDirectoryName(grid)!);
        File.WriteAllText(grid, "older ship");
        Check(DefaultShipFiles.Unpack(temp, b.Path), b.Path + " is built in");
        foreach (string file in new[] { ".container-info", "grid.json.vrb", "snapshot.vrb" })
            Check(File.ReadAllBytes(Path.Combine(temp, b.Path, file)).SequenceEqual(File.ReadAllBytes(Path.Combine(content, b.Path, file))), $"{b.Path}/{file} equals Content/Ships");
    }
    const string old = "Ion ship with a survival kit, reactor, refinery, assembler, O2/H2 generator and gravity generator";
    var saved = new RespawnBlueprint { Name = "Banana Boat", Path = "SE1 Banana Boat", Offer = new() { "space" }, Detail = old };
    Check(RespawnShips.Ship(saved)!.Detail.StartsWith("Hydrogen ship"), "saved settings show the new card text");
    saved.Path = "My Boat";
    Check(RespawnShips.Ship(saved)!.Detail == old, "a host's own ship keeps its text");
}
finally { Directory.Delete(temp, true); }
