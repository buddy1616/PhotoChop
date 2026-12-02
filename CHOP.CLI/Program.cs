using Chop.Core;
using Chop.Rendering;

if (args is ["benchmark-move"])
{
    Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(
        Enumerable.Range(1, 3).Select(run => new { Run = run, Scenarios = MoveGestureBenchmark.Run(1536, 1024) }),
        new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
    return 0;
}

if (args.Length is 1 or 2 && args[0] == "benchmark-render")
{
    string option = args.Length == 2 ? args[1] : "";
    switch (option)
    {
        case "": RenderBenchmark.Run(false); return 0;
        case "--phase4": RenderBenchmark.Run(true); return 0;
        case "--quick": RenderBenchmark.RunProfile(RenderBenchmarkProfile.Quick); return 0;
        case "--targeted": RenderBenchmark.RunProfile(RenderBenchmarkProfile.Targeted); return 0;
        case "--full": RenderBenchmark.RunProfile(RenderBenchmarkProfile.Full); return 0;
    }
}

if (args.Length < 2 || args[0] != "run")
{
    Console.Error.WriteLine("Usage: chop run script.json [name=JSON ...] or chop benchmark-move or chop benchmark-render [--quick|--targeted|--full|--phase4]");
    return 2;
}

try
{
    var parameters = new Dictionary<string, string>();
    foreach (string assignment in args.Skip(2))
    {
        var parts = assignment.Split('=', 2);
        if (parts.Length != 2 || parts[0].Length == 0)
            throw new ArgumentException("Parameters use name=JSON.");
        parameters.Add(parts[0], parts[1]);
    }
    using var script = File.OpenRead(args[1]);
    var engine = new CommandEngine(new SkiaRenderer());
    engine.Executed += entry =>
    {
        if (!entry.Success || entry.Command.Name != "document.importPsd") return;
        foreach (var warning in engine.LastImportWarnings) Console.Error.WriteLine(warning);
    };
    Scripts.Run(engine, script, parameters);
    return 0;
}
catch (Exception error)
{
    Console.Error.WriteLine(error.Message);
    return 1;
}
