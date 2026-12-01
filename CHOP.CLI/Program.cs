using Chop.Core;
using Chop.Rendering;

if (args is ["benchmark-render"] or ["benchmark-render", "--phase4"])
{
    RenderBenchmark.Run(args.Length == 2);
    return 0;
}

if (args.Length < 2 || args[0] != "run")
{
    Console.Error.WriteLine("Usage: chop run script.json [name=JSON ...] or chop benchmark-render [--phase4]");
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
