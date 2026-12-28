using System.Text.Json;

namespace Plappy.Library;

/// <summary>A file as it was when it was read: a write or another size means reading it again.</summary>
internal sealed record FileStamp(long Written, long Length)
{
    public static FileStamp? Of(string file)
    {
        var info = new FileInfo(file);
        return info.Exists ? new FileStamp(info.LastWriteTimeUtc.Ticks, info.Length) : null;
    }
}

/// <summary>One mod folder as read: <see cref="Mod"/> only when it has animations, and its files for skeletons by game path.</summary>
internal sealed record CachedMod(FileStamp Meta, ModData? Mod, Dictionary<string, List<string>>? Skeletons);

/// <summary>What one animation file moves; null for a file that isn't an animation.</summary>
internal sealed record CachedMotion(FileStamp File, string? Motion);

/// <summary>
/// What a scan read from the mods, kept on disk so the next one reads only what changed. It keeps what goes into finding animations, not what
/// was found, so a new <see cref="RoleGuess"/> applies to it as it is. No game access: the offline tests compile this file. Not thread-safe.
/// </summary>
internal sealed class ScanCache
{
    // Up when what is kept is read another way: how ModData parses, what tells a motion, which skeletons there are.
    private const int Current = 2;

    private bool dirty;

    public int Version { get; set; } = Current;

    /// <summary>Penumbra's mod folder.</summary>
    public string Root { get; set; } = string.Empty;

    /// <summary>By folder name.</summary>
    public Dictionary<string, CachedMod> Mods { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>By path from <see cref="Root"/>, only of the files that were asked about.</summary>
    public Dictionary<string, CachedMotion> Motions { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Where the mods with animations are in Penumbra's mod list, by folder.</summary>
    public Dictionary<string, string> Places { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The cache for this mod folder; an empty one when there is none that can be used.</summary>
    public static ScanCache Load(string file, string root)
    {
        try
        {
            if (File.Exists(file))
            {
                using var stream = File.OpenRead(file);
                if (JsonSerializer.Deserialize<ScanCache>(stream) is { Version: Current } kept && string.Equals(kept.Root, root, StringComparison.OrdinalIgnoreCase))
                {
                    kept.Mods = new(kept.Mods, StringComparer.OrdinalIgnoreCase);
                    kept.Motions = new(kept.Motions, StringComparer.OrdinalIgnoreCase);
                    kept.Places = new(kept.Places, StringComparer.OrdinalIgnoreCase);
                    return kept;
                }
            }
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException or ArgumentException) { }
        return new ScanCache { Root = root };
    }

    /// <summary>Writes it if anything changed, beside the old one first, so a crash never leaves half a file.</summary>
    public void Save(string file)
    {
        if (!dirty)
            return;
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var temporary = file + ".tmp";
        using (var stream = File.Create(temporary))
            JsonSerializer.Serialize(stream, this);
        File.Move(temporary, file, true);
        dirty = false;
    }

    /// <summary>
    /// Reads the mods that are new or whose meta.json changed, and forgets those gone and the motions of files that changed. Whether anything
    /// differs. A mod that can't be read now is left out, and tried again next time.
    /// </summary>
    public bool Refresh(Action<string, Exception> skipped, CancellationToken cancel = default)
    {
        var now = new Dictionary<string, CachedMod>(StringComparer.OrdinalIgnoreCase);
        var changed = false;
        foreach (var folder in Directory.EnumerateDirectories(Root))
        {
            cancel.ThrowIfCancellationRequested();
            var name = Path.GetFileName(folder);
            try
            {
                if (FileStamp.Of(Path.Combine(folder, "meta.json")) is not { } stamp)
                    continue;
                if (Mods.TryGetValue(name, out var kept) && kept.Meta == stamp)
                    now[name] = kept;
                else
                {
                    now[name] = Read(stamp, ModData.Load(folder));
                    changed = true;
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or ArgumentException)
            {
                skipped(name, e);
            }
        }
        changed |= Mods.Keys.Any(mod => !now.ContainsKey(mod));
        Mods = now;
        foreach (var (file, motion) in Motions.ToList())
        {
            cancel.ThrowIfCancellationRequested();
            if (FileStamp.Of(Path.Combine(Root, file)) == motion.File)
                continue;
            Motions.Remove(file);
            changed = true;
        }
        dirty |= changed;
        return changed;
    }

    /// <summary>The mods with animations, by folder.</summary>
    public Dictionary<string, ModData> Animated() =>
        Mods.Values.Select(entry => entry.Mod).OfType<ModData>().ToDictionary(mod => mod.Folder, StringComparer.OrdinalIgnoreCase);

    /// <summary>The files the mods have for each race's skeleton, by its game path.</summary>
    public Dictionary<string, HashSet<string>> Skeletons()
    {
        var all = Race.All.ToDictionary(race => AnimPaths.Skeleton(race.Code), _ => new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        foreach (var (folder, entry) in Mods)
            foreach (var (path, files) in entry.Skeletons ?? [])
                if (all.TryGetValue(path, out var known))
                    known.UnionWith(files.Select(file => Path.Combine(Root, folder, file)));
        return all;
    }

    /// <summary>What an animation file moves, read once; null when it can't be read or isn't one.</summary>
    /// <param name="file">The path from <see cref="Root"/>.</param>
    public string? Motion(string file, Func<byte[], string> of)
    {
        if (Motions.TryGetValue(file, out var kept))
            return kept.Motion;
        try
        {
            var full = Path.Combine(Root, file);
            // Before the read: a file replaced meanwhile is read again next time.
            if (FileStamp.Of(full) is not { } stamp)
                return null;
            string? motion;
            try { motion = of(File.ReadAllBytes(full)); }
            catch (Exception e) when (e is InvalidDataException or ArgumentException) { motion = null; }
            Motions[file] = new CachedMotion(stamp, motion);
            dirty = true;
            return motion;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Takes where the mods are now; whether that differs.</summary>
    public bool SetPlaces(Dictionary<string, string> places)
    {
        if (places.Count == Places.Count && places.All(place => Places.GetValueOrDefault(place.Key) == place.Value))
            return false;
        Places = places;
        dirty = true;
        return true;
    }

    private static CachedMod Read(FileStamp stamp, ModData? mod)
    {
        if (mod == null)
            return new CachedMod(stamp, null, null);
        var options = mod.Groups.SelectMany(group => group.Options.Concat(group.Containers)).Append(mod.Default).ToList();
        var skeletons = new Dictionary<string, List<string>>();
        foreach (var race in Race.All)
        {
            var path = AnimPaths.Skeleton(race.Code);
            var files = options.Select(option => option.Files.GetValueOrDefault(path)).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (files.Count > 0)
                skeletons[path] = files;
        }
        var animated = options.Any(option => option.Files.Keys.Any(path => AnimPaths.Parse(path) != null));
        return new CachedMod(stamp, animated ? mod : null, skeletons.Count > 0 ? skeletons : null);
    }
}
