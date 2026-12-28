using System.Diagnostics;
using System.Security.Cryptography;
using Dalamud.Plugin.Services;
using Plappy.Library;

namespace Plappy.Game;

/// <summary>
/// The animation mods in Penumbra's folder, read off the framework thread, and their PAPs by content, which is how a partner's copy of a file
/// is found: the same mod may have another folder, name or options there. Only reads.
/// </summary>
internal sealed class ModLibrary(string cacheFile, Configuration config, PenumbraLink penumbra, IFramework framework, IPluginLog log) : IDisposable
{
    private sealed record Result(Dictionary<string, ModData> Mods, Dictionary<string, string> Places, Dictionary<string, HashSet<string>> Skeletons,
        Dictionary<string, ModData> Entries, List<PairAnimation> Found, Dictionary<string, ModWords> Words);

    // A burst of changes (an import, a mass delete) is one scan.
    private const int Settle = 1500;
    // Penumbra looks through all its mods for each one it is asked about: this many a frame.
    private const int Batch = 100;

    private readonly CancellationTokenSource stop = new();
    private Dictionary<string, ModData> mods = new(StringComparer.OrdinalIgnoreCase);
    // The animations of packs, by AnimRole.From, and what is in none of them by the folder.
    private Dictionary<string, ModData> entries = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, HashSet<string>> skeletons = [];
    private volatile Dictionary<long, List<string>>? sizes;
    private Dictionary<string, string> places = new(StringComparer.OrdinalIgnoreCase);
    private Task? scan, index, check;
    private long wanted;
    private int generation;
    // The scan's own: one runs at a time.
    private ScanCache? cache;

    public bool Scanning => scan is { IsCompleted: false };

    /// <summary>Why the last scan found nothing, or null.</summary>
    public string? Problem { get; private set; }

    public string? Root { get; private set; }

    /// <summary>A scan's animations, and what the search knows of their mods by folder, on the framework thread.</summary>
    public event Action<List<PairAnimation>, Dictionary<string, ModWords>>? Scanned;

    /// <summary>The mod folder changed (any thread): scan once it has settled.</summary>
    public void Changed() => Interlocked.Exchange(ref wanted, Environment.TickCount64 + Settle);

    /// <summary>The first look, at once: there is no burst to wait out.</summary>
    public void Start() => Interlocked.Exchange(ref wanted, Environment.TickCount64);

    /// <summary>Scans again when a mod was moved in Penumbra's mod list, which the guesses and the search go by: Penumbra doesn't tell.</summary>
    public void Recheck()
    {
        var (known, before) = (mods, places);
        if (!penumbra.Ready || Scanning || check is { IsCompleted: false } || known.Count == 0)
            return;
        check = Task.Run(async () =>
        {
            var now = await Places(known.Keys).ConfigureAwait(false);
            if (penumbra.Ready && ReferenceEquals(known, mods) && known.Keys.Any(mod => now.GetValueOrDefault(mod) != before.GetValueOrDefault(mod)))
                Changed();
        }, stop.Token);
    }

    public ModData? Mod(string folder) => mods.GetValueOrDefault(folder);

    /// <summary>What a role's files come from: its mod, or only its animation of a pack. One that is in none of a pack's animations isn't given theirs.</summary>
    public ModData? Mod(AnimRole role) => entries.GetValueOrDefault(role.From()) is { } entry && (role.Entry != null || entry.Has(role.Key)) ? entry
        : role.Entry == null ? Mod(role.Mod) : null;

    /// <summary>The folders of Penumbra's mod list that have animations somewhere inside, each before what is in it.</summary>
    public IReadOnlyList<string> Folders { get; private set; } = [];

    /// <summary>
    /// Whether what isn't here is gone. Not before the first scan is through, after one that failed, nor while another is due: the last one may
    /// have come upon a mod that was just being replaced.
    /// </summary>
    public bool Settled => Root != null && Problem == null && !Scanning && Interlocked.Read(ref wanted) == 0;

    /// <summary>The files any mod has for a race's skeleton (its game path), whether the mod is on or not.</summary>
    public IReadOnlyCollection<string> Skeletons(string path) => skeletons.GetValueOrDefault(path) ?? [];

    public void Tick()
    {
        var at = Interlocked.Read(ref wanted);
        if (at == 0 || Environment.TickCount64 < at || Scanning)
            return;
        Interlocked.Exchange(ref wanted, 0);
        Root = penumbra.Root;
        if (Root is not { } root || !Directory.Exists(root))
        {
            Problem = "Penumbra isn't running.";
            return;
        }
        Problem = null;
        var (mine, folders, chosen) = (++generation, config.PartnerFolders, new Dictionary<string, int>(config.FolderPeople));
        scan = Task.Run(async () =>
        {
            try { await Scan(root, folders, chosen, mine).ConfigureAwait(false); }
            catch (Exception e) when (!stop.IsCancellationRequested)
            {
                log.Error(e, "Could not look through the mods.");
                Problem = "Your mods couldn't be looked through. The Dalamud log (/xllog) says why.";
            }
        }, stop.Token);
    }

    /// <summary>Gets <see cref="Find"/> ready off the framework thread: the first look at every file's size takes seconds in a big library.</summary>
    public void Index()
    {
        var (root, known) = (Root, mods);
        if (sizes != null || index is { IsCompleted: false } || root == null || known.Count == 0)
            return;
        index = Task.Run(() =>
        {
            var found = Sizes(root, known);
            if (ReferenceEquals(known, mods))
                sizes = found;
        }, stop.Token);
    }

    /// <summary>
    /// The copy in this library of a file someone else named by its SHA1 and size, with the mod's sounds and effects for it; null without one.
    /// Runs off the framework thread.
    /// </summary>
    public Task<(string File, IReadOnlyDictionary<string, string> Extra)?> Find(string hash, long size)
    {
        Index();
        var (root, known, indexing) = (Root, mods, index);
        return Task.Run<(string, IReadOnlyDictionary<string, string>)?>(async () =>
        {
            if (root == null)
                return null;
            if (indexing != null)
                await indexing.ConfigureAwait(false);
            var bySize = sizes;
            if (bySize == null)
            {
                bySize = Sizes(root, known);
                // Not kept when the mods were scanned again meanwhile.
                if (ReferenceEquals(known, mods))
                    sizes = bySize;
            }
            foreach (var file in bySize.GetValueOrDefault(size) ?? [])
            {
                if (Hash(file) != hash)
                    continue;
                var folder = Path.GetRelativePath(root, file).Split('\\', '/')[0];
                return (file, known.TryGetValue(folder, out var mod) ? OptionPick.Extras(mod, Path.Combine(root, folder), file) : new Dictionary<string, string>());
            }
            return null;
        }, stop.Token);
    }

    /// <summary>What the mods in <paramref name="on"/> change about looks: every mod, not only those with animations. Runs off the framework thread.</summary>
    public Task<Dictionary<string, string>> Wardrobe(IReadOnlyDictionary<string, (int Priority, Dictionary<string, List<string>> Options)> on)
    {
        var root = Root;
        return Task.Run(() => root == null ? [] : Library.Wardrobe.Files(on.Select(pair =>
        {
            stop.Token.ThrowIfCancellationRequested();
            var folder = Path.Combine(root, pair.Key);
            try { return ModData.Load(folder) is { } mod ? new WornMod(mod, folder, pair.Value.Priority, pair.Value.Options) : null; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidOperationException)
            {
                log.Debug($"Skipped {pair.Key}: {e.Message}");
                return null;
            }
        }).OfType<WornMod>()), stop.Token);
    }

    /// <summary>A file's SHA1 as the sync plugins name theirs; null when it can't be read.</summary>
    public static string? Hash(string file)
    {
        try
        {
            using var stream = File.OpenRead(file);
            return Convert.ToHexString(SHA1.HashData(stream));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Where these mods are in Penumbra's mod list, by folder on disk. The lookups end on the framework thread, and so does this:
    /// only a tick's delay puts the next batch in another frame, and the caller has to leave that thread itself.
    /// </summary>
    private async Task<Dictionary<string, string>> Places(IEnumerable<string> folders)
    {
        var places = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var some in folders.Chunk(Batch))
            foreach (var (folder, place) in await framework.RunOnTick(() => penumbra.Places(some), delayTicks: 1, cancellationToken: stop.Token).WaitAsync(stop.Token).ConfigureAwait(false))
                places[folder] = place;
        return places;
    }

    /// <summary>
    /// What was read before is shown first, so the library is there at once after a restart; then the mods that changed are read again, and it is
    /// shown anew when that made a difference.
    /// </summary>
    private async Task Scan(string root, string folders, Dictionary<string, int> chosen, int mine)
    {
        var clock = Stopwatch.StartNew();
        var loaded = !string.Equals(cache?.Root, root, StringComparison.OrdinalIgnoreCase);
        if (loaded)
            cache = ScanCache.Load(cacheFile, root);
        var kept = cache!;
        var shown = loaded && kept.Mods.Count > 0;
        if (shown)
            await Publish(Build(kept, kept.Animated(), folders, chosen), mine).ConfigureAwait(false);
        // Off the framework thread, which publishing may have left this on.
        var (changed, read) = await Task.Run(() =>
        {
            var differs = kept.Refresh((mod, e) => log.Debug($"Skipped {mod}: {e.Message}"), stop.Token);
            return (differs, kept.Animated());
        }, stop.Token).ConfigureAwait(false);
        var places = await Places(read.Keys).ConfigureAwait(false);
        // Off the framework thread again: what is new is read from its files.
        var built = await Task.Run(() =>
        {
            var moved = kept.SetPlaces(places);
            var result = !shown || changed || moved ? Build(kept, read, folders, chosen) : null;
            try { kept.Save(cacheFile); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { log.Warning(e, "Could not save what was read from the mods."); }
            return result;
        }, stop.Token).ConfigureAwait(false);
        if (built != null)
            await Publish(built, mine).ConfigureAwait(false);
        log.Information($"Looked through the mods in {clock.Elapsed.TotalSeconds:0.0} s.");
    }

    private Result Build(ScanCache kept, Dictionary<string, ModData> read, string folders, Dictionary<string, int> chosen)
    {
        var found = new List<PairAnimation>();
        var words = new Dictionary<string, ModWords>(StringComparer.OrdinalIgnoreCase);
        var entries = new Dictionary<string, ModData>(StringComparer.OrdinalIgnoreCase);
        foreach (var mod in read.Values)
        {
            stop.Token.ThrowIfCancellationRequested();
            var place = kept.Places.GetValueOrDefault(mod.Folder);
            words[mod.Folder] = ModWords.Of(mod, place);
            var split = mod.Entries();
            if (split.Count > 0)
                entries[mod.Folder] = mod.Without(split);
            foreach (var entry in split)
            {
                var from = AnimRole.From(mod.Folder, entry.Entry!.Id);
                (entries[from], words[from]) = (entry, ModWords.Of(entry, place));
            }
            try { found.AddRange(RoleGuess.Find(mod, PeopleHint.Of(place, folders, chosen), file => kept.Motion(Path.Combine(mod.Folder, file), Havok.Motion))); }
            catch (Exception e) { log.Warning(e, $"Skipped {mod.Folder}."); }
        }
        RoleGuess.Match(found);
        return new Result(read, kept.Places, kept.Skeletons(), entries, found, words);
    }

    private Task Publish(Result result, int mine) => framework.RunOnFrameworkThread(() =>
    {
        if (mine != generation || stop.IsCancellationRequested)
            return;
        (mods, entries) = (result.Mods, result.Entries);
        places = result.Places;
        Folders = [.. result.Places.Values.SelectMany(Above).Distinct().OrderBy(path => path.Replace('/', '\u0001'), StringComparer.OrdinalIgnoreCase)];
        skeletons = result.Skeletons;
        sizes = null;
        log.Information($"Found {result.Found.Count} animations in {result.Mods.Count} mods.");
        Scanned?.Invoke(result.Found, result.Words);
    }).WaitAsync(stop.Token);

    private static IEnumerable<string> Above(string place)
    {
        for (var at = place.IndexOf('/'); at > 0; at = place.IndexOf('/', at + 1))
            yield return place[..at];
    }

    private static Dictionary<long, List<string>> Sizes(string root, Dictionary<string, ModData> mods)
    {
        var sizes = new Dictionary<long, List<string>>();
        foreach (var mod in mods.Values)
            foreach (var file in mod.Groups.SelectMany(group => group.Kind == GroupKind.Combining ? group.Containers : group.Options).Append(mod.Default)
                         .SelectMany(option => option.Files.Where(entry => AnimPaths.Parse(entry.Key) != null).Select(entry => entry.Value)).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var info = new FileInfo(Path.Combine(root, mod.Folder, file));
                if (!info.Exists)
                    continue;
                if (!sizes.TryGetValue(info.Length, out var list))
                    sizes[info.Length] = list = [];
                list.Add(info.FullName);
            }
        return sizes;
    }

    public void Dispose() => stop.Cancel();
}
