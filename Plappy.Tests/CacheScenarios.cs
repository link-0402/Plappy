using Plappy.Library;
using static Plappy.Tests.Support;

namespace Plappy.Tests;

internal static class CacheScenarios
{
    public static void Kept() => InFolder((root, file) =>
    {
        var hug = Put(root, "Hug", "Bench Hug", $"{Pap("emote/s_pose01_loop", "a.pap")}, {Pap("emote/s_pose02_loop", "b.pap")}, \"{AnimPaths.Skeleton("c0101")}\": \"s.sklb\"");
        Put(root, "Hat", "Hat", "\"chara/equipment/e0001/model/c0101e0001_met.mdl\": \"hat.mdl\"");
        File.WriteAllText(Path.Combine(hug, "a.pap"), "one");

        var cache = ScanCache.Load(file, root);
        Check(cache.Refresh(Skipped), "new mods are a change");
        Same("Hug", string.Join('|', cache.Animated().Keys), "only the mod with animations");
        var reads = 0;
        string Hash(byte[] bytes) => $"{++reads}:{bytes.Length}";
        Same("1:3", cache.Motion("Hug/a.pap", Hash), "a motion");
        cache.Motion("Hug/a.pap", Hash);
        Same(null, cache.Motion("Hug/gone.pap", Hash), "a missing file");
        Same(null, cache.Motion("Hug/b.pap", Hash), "a file written later");
        Same(1, reads, "read once");
        cache.SetPlaces(new Dictionary<string, string> { ["Hug"] = "2P/Bench Hug" });
        var found = Found(cache);
        cache.Save(file);

        var again = ScanCache.Load(file, root);
        Same(found, Found(again), "the same animations from the saved file");
        Check(!again.Refresh(Skipped), "nothing changed");
        Same("1:3", again.Motion("hug/A.pap", Hash), "the motion is kept, whatever the case");
        Same(1, reads, "not read again");
        Same("2P/Bench Hug", again.Places["HUG"], "its place");
        Check(!again.SetPlaces(new Dictionary<string, string> { ["Hug"] = "2P/Bench Hug" }), "the same places");
        Same(Path.Combine(root, "Hug", "s.sklb"), again.Skeletons()[AnimPaths.Skeleton("c0101")].Single(), "its skeleton");
    });

    public static void Changes() => InFolder((root, file) =>
    {
        var hug = Put(root, "Hug", "Bench Hug", Pap("emote/s_pose01_loop", "a.pap"));
        Put(root, "Kiss", "Kiss", Pap("emote/kiss", "k.pap"));
        File.WriteAllText(Path.Combine(hug, "a.pap"), "one");
        var cache = ScanCache.Load(file, root);
        cache.Refresh(Skipped);
        cache.Motion(Path.Combine("Hug", "a.pap"), bytes => $"{bytes.Length}");

        File.WriteAllText(Path.Combine(hug, "a.pap"), "three");
        Check(cache.Refresh(Skipped), "a replaced file is a change");
        Same("5", cache.Motion(Path.Combine("Hug", "a.pap"), bytes => $"{bytes.Length}"), "read again");
        // A name of another length: two writes can get one write time, and the length then is all that tells them apart.
        Put(root, "Hug", "Armchair Hug", Pap("emote/s_pose01_loop", "a.pap"));
        Directory.Delete(Path.Combine(root, "Kiss"), true);
        Check(cache.Refresh(Skipped), "an edited and a deleted mod");
        Same("Armchair Hug",string.Join('|', cache.Animated().Values.Select(mod => mod.Name)), "what is left");

        var broken = Put(root, "Broken", "Broken", "");
        File.WriteAllText(Path.Combine(broken, "meta.json"), "{");
        var skipped = 0;
        cache.Refresh((_, _) => skipped++);
        cache.Refresh((_, _) => skipped++);
        Same(2, skipped, "a mod that can't be read is tried again");
    });

    public static void Unusable() => InFolder((root, file) =>
    {
        Put(root, "Hug", "Bench Hug", Pap("emote/s_pose01_loop", "a.pap"));
        var cache = ScanCache.Load(file, root);
        cache.Refresh(Skipped);
        cache.Save(file);
        Same(1, ScanCache.Load(file, root.ToUpperInvariant()).Mods.Count, "the same folder");
        Same(0, ScanCache.Load(file, root + "2").Mods.Count, "another mod folder");
        File.WriteAllText(file, File.ReadAllText(file).Replace("\"Version\":2", "\"Version\":0"));
        Same(0, ScanCache.Load(file, root).Mods.Count, "another version");
        File.WriteAllText(file, "not json");
        Same(0, ScanCache.Load(file, root).Mods.Count, "a damaged file");
    });

    private static string Found(ScanCache cache) => string.Join(';', cache.Animated().Values.SelectMany(mod => RoleGuess.Find(mod))
        .Select(animation => $"{animation.Id}={string.Join(',', animation.Roles.Select(role => role.Key))}"));

    private static void Skipped(string mod, Exception e) => Check(false, $"skipped {mod}: {e.Message}");

    private static string Put(string root, string folder, string name, string files)
    {
        var path = Directory.CreateDirectory(Path.Combine(root, folder)).FullName;
        File.WriteAllText(Path.Combine(path, "meta.json"), $$"""{ "FileVersion": 4, "Name": "{{name}}", "DefaultData": { "Files": { {{files}} } }, "Groups": [] }""");
        return path;
    }

    private static void InFolder(Action<string, string> test)
    {
        var folder = Directory.CreateTempSubdirectory("plappy-cache").FullName;
        try { test(Directory.CreateDirectory(Path.Combine(folder, "mods")).FullName, Path.Combine(folder, "scan-cache.json")); }
        finally { Directory.Delete(folder, true); }
    }
}
