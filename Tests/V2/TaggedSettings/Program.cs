using WinCon;

// This executable contains only the original settings reader, not a server entry point.
var testRoot = Path.GetFullPath(args.Single());
var config = Path.Combine(testRoot, "Config");
var template = Path.Combine(config, "WinCon.example.json");
var live = Path.Combine(config, "WinCon.json");
var original = File.ReadAllText(template);
if (File.Exists(live) || WinConSettings.Load(testRoot).Port != 18765 ||
    !File.ReadAllBytes(template).SequenceEqual(File.ReadAllBytes(live)))
    throw new Exception("Missing configuration was not initialized from the template.");
Console.WriteLine("PASS missing file generated, original template accepted");

void ExpectRejected(string name, string json)
{
    File.WriteAllText(live, json);
    try
    {
        WinConSettings.Load(testRoot);
        throw new Exception($"{name} accepted");
    }
    catch (InvalidDataException)
    {
        if (File.ReadAllText(live) != json)
            throw new Exception($"{name} was overwritten");
        Console.WriteLine($"PASS {name} rejected without rewriting");
    }
}

var opening = original.IndexOf('{') + 1;
ExpectRejected("unknown key", original.Insert(opening, "\"test_only_unknown\":1,"));
ExpectRejected("duplicate key", original.Insert(opening, "\"port\":18765,"));
ExpectRejected("damaged JSON", "{");
File.WriteAllText(live, original);
File.WriteAllText(Path.Combine(config, "WinCon.V2.json"), "{\"schema_version\":1}");
if (WinConSettings.Load(testRoot).Port != 18765)
    throw new Exception("Unexpected port with sidecar present.");
Console.WriteLine("PASS valid V1 settings alongside a separate file");
