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
        var mesh = Meitou.Data.Ogre.OgreMeshReader.ReadFile(Path.Combine(folder, "group_pathfinding_ghost.mesh"));
        var library = new Meitou.Data.Ogre.OgreMaterialLibrary();
        library.AddScript(File.ReadAllText(Path.Combine(folder, "group_pathfinding_ghost.material")), "ghost");
        var texture = Meitou.Data.Textures.DdsReader.ReadFile(Path.Combine(folder, "group_pathfinding_ghost.dds"));
        var material = library.Find(mesh.SubMeshes[0].MaterialName);
        string? named = material?.Techniques[0].Passes[0].TextureUnits[0].Texture;
        Console.WriteLine($"ghost: {mesh.Bounds} {mesh.SubMeshes[0].VertexData!.VertexCount} vertices, {mesh.SubMeshes[0].Indices!.Indices.Length} indices, material's texture {named}, {library.Diagnostics.Count} complaints, {texture.Format} {texture.Surfaces.Count} mips");
        if (named != "group_pathfinding_ghost.dds" || library.Diagnostics.Count > 0) bad++;
        foreach (string version in new[] { "0.45.0", "0.46.0", "0.47.1", "0.49.1", "0.60.0", "1.0.0" })
        {
            Meitou.Content.CodeModVersion.TryParse(version, out var v);
            var host = Meitou.Modding.ModHost.Load(new([info], Empty<Meitou.Data.GameDatabase>(), Empty<Meitou.Simulation.Population.PopulationData>(), () => null, GameVersion: v));
            Console.WriteLine($"game {version}: loaded {host.Mods.Count}, refused {string.Join("; ", host.Refused.Values)} {string.Join("; ", host.Notices)}");
            if (host.Mods.Count != (version is "0.45.0" ? 0 : 1)) bad++;
        }
        return bad;
    }
}

