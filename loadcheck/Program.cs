return Loading.Check(args[0]);

/// <summary>The built mod folder through the game's own mod loader.</summary>
static class Loading
{
    static T Empty<T>() => (T)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(T));

    public static int Check(string folder)
    {
        string file = Path.Combine(folder, "GroupPathfinding.mod");
        var header = Meitou.Data.Fcs.FcsReader.ReadFile(file);
        Console.WriteLine($".mod: type {header.FileType}, version {header.Version}, by {header.Author}, {header.Records.Count} records");
        var info = new Meitou.Content.ModInfo("GroupPathfinding", file, default);
        int bad = 0;
        foreach (string version in new[] { "0.47.0", "0.47.1", "0.48.0" })
        {
            Meitou.Content.CodeModVersion.TryParse(version, out var v);
            var host = Meitou.Modding.ModHost.Load(new([info], Empty<Meitou.Data.GameDatabase>(), Empty<Meitou.Simulation.Population.PopulationData>(), () => null, GameVersion: v));
            Console.WriteLine($"game {version}: loaded {host.Mods.Count}, refused {string.Join("; ", host.Refused.Values)} {string.Join("; ", host.Notices)}");
            if (host.Mods.Count != (version == "0.47.1" ? 1 : 0)) bad++;
        }
        return bad;
    }
}

