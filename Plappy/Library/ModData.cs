using System.Text.Json;

namespace Plappy.Library;

internal enum GroupKind
{
    Single,
    Multi,
    Combining,
}

/// <summary>One option of a mod (or its default files): game path to the file inside the mod's folder.</summary>
/// <param name="Id">Penumbra's own id for it, which a rename keeps; empty for one without.</param>
internal sealed record ModOption(string Name, int Priority, IReadOnlyDictionary<string, string> Files, string Id = "");

/// <summary>An option group. For a combining group <see cref="Containers"/> are its 2^n combinations, indexed by the picked options' bits.</summary>
/// <param name="Parent">The id of the option it is shown under in Penumbra, or empty.</param>
/// <param name="Title">What Penumbra shows in place of its name, or empty.</param>
internal sealed record ModGroup(string Name, GroupKind Kind, int Priority, ulong Default, IReadOnlyList<ModOption> Options, IReadOnlyList<ModOption> Containers, string Parent = "", string Title = "", string Id = "")
{
    /// <summary>Its name as the user reads it. Settings go by <see cref="Name"/>.</summary>
    public string Shown() => Title.Length > 0 ? Title : Name;

    /// <summary>What holds its files: its options, or a combining group's combinations.</summary>
    public IReadOnlyList<ModOption> Holders() => Kind == GroupKind.Combining ? Containers : Options;

    /// <summary>The options the mod's author picked by default.</summary>
    public List<string> DefaultPicks() => Kind == GroupKind.Single
        ? Options.Count == 0 ? [] : [Options[(int)Math.Min(Default, (ulong)Options.Count - 1)].Name]
        : [.. Options.Where((_, i) => i < 64 && (Default >> i & 1) != 0).Select(option => option.Name)];

    /// <summary>The files the picked options give, the strongest first.</summary>
    public IEnumerable<ModOption> Active(IReadOnlyCollection<string> picks)
    {
        if (Kind == GroupKind.Combining)
        {
            var bits = 0;
            for (var i = 0; i < Options.Count && i < 30; i++)
                if (picks.Contains(Options[i].Name))
                    bits |= 1 << i;
            return bits < Containers.Count ? [Containers[bits]] : [];
        }
        var picked = Options.Where(option => picks.Contains(option.Name));
        return Kind == GroupKind.Single ? picked.Take(1) : picked.OrderByDescending(option => option.Priority);
    }
}

/// <summary>One animation of a pack: the id of the option that turns it on, the pack's name, and the group it is in.</summary>
internal sealed record PackEntry(string Id, string Pack, string Category);

/// <summary>
/// The files of a Penumbra mod, read from its meta.json (file version 4: everything in one file). Nothing is written. No game access: the
/// offline tests compile this file.
/// </summary>
/// <param name="Entry">Set when this is only one animation of a pack: see <see cref="Entries"/>.</param>
internal sealed record ModData(string Folder, string Name, string Author, ModOption Default, IReadOnlyList<ModGroup> Groups, PackEntry? Entry = null)
{
    // Fewer than this are rather parts of one animation.
    private const int PackSize = 4;

    private static readonly JsonDocumentOptions Lenient = new() { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip };

    /// <summary>The mod in <paramref name="directory"/>; null for one in a layout older than Penumbra 1.7's.</summary>
    public static ModData? Load(string directory)
    {
        using var stream = File.OpenRead(Path.Combine(directory, "meta.json"));
        using var document = JsonDocument.Parse(stream, Lenient);
        return Read(Path.GetFileName(Path.TrimEndingDirectorySeparator(directory)), document.RootElement);
    }

    public static ModData? Read(string folder, JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object || Number(root, "FileVersion") != 4)
            return null;
        var groups = new List<ModGroup>();
        if (root.TryGetProperty("Groups", out var list) && list.ValueKind == JsonValueKind.Array)
            foreach (var node in list.EnumerateArray())
                if (Group(node) is { } group)
                    groups.Add(group);
        var files = root.TryGetProperty("DefaultData", out var data) ? Files(data) : new Dictionary<string, string>();
        return new ModData(folder, Text(root, "Name") is { Length: > 0 } name ? name : folder, Text(root, "Author"), new ModOption("Default", 0, files), groups);
    }

    /// <summary>
    /// The animations of a pack, each as if it were a mod of its own; empty for any other mod. An entry has its options, the groups under them
    /// in Penumbra, and the groups without animations that are for all of them, such as one for the sounds. The names of the groups stay, so
    /// the collection's settings fit.
    /// </summary>
    public List<ModData> Entries()
    {
        if (Entry != null)
            return [];
        var under = Groups.Where(group => group.Parent.Length > 0).ToLookup(group => group.Parent, StringComparer.OrdinalIgnoreCase);
        var top = Groups.Where(group => group.Parent.Length == 0).Select(group => (Group: group, Options: group.Options.Select(option => (Option: option, Under: Under(option))).ToList())).ToList();
        var animated = top.Where(row => HasAnimation(row.Group) || row.Options.Exists(option => option.Under.Exists(HasAnimation))).ToList();
        var parts = animated.SelectMany(row => Listed(row.Group, [.. row.Options.Where(option => Animates(option.Option) || option.Under.Exists(HasAnimation)).Select(option => option.Option)])).ToList();
        // At least one group has to list several: an option each in many groups are rather parts of one.
        if (Titles(parts.Select(part => part.Name)) < PackSize || !parts.GroupBy(part => part.Group).Any(list => Titles(list.Select(part => part.Name)) > 1))
            parts = ByGroup([.. animated.Select(row => row.Group)]);
        if (parts.Count < PackSize)
            return [];
        // Two of the same name and no id are still two.
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        parts = [.. parts.Select(part => part with { Id = Enumerable.Range(1, parts.Count).Select(i => i == 1 ? part.Id : $"{part.Id} ({i})").First(ids.Add) })];
        var shared = top.Except(animated).SelectMany(row => row.Options.SelectMany(option => option.Under).Prepend(row.Group)).ToHashSet();
        // What is always on is a part of each, but for the animations in it: those are the pack's own.
        var always = Default with { Files = Default.Files.Where(file => AnimPaths.Parse(file.Key) == null).ToDictionary(file => file.Key, file => file.Value) };
        return [.. parts.Select(part =>
        {
            var own = part.Options.SelectMany(Under).Concat(shared).ToHashSet();
            return this with
            {
                Name = part.Name,
                Default = always,
                Groups = [.. Groups.Where(group => group == part.Group || own.Contains(group)).Select(group => group == part.Group && part.Options.Count < group.Options.Count ? group with { Options = part.Options, Default = 0 } : group)],
                Entry = new PackEntry(part.Id, Name, part.Group.Shown()),
            };
        })];

        // Groups can be under options of groups that are under one themselves.
        List<ModGroup> Under(ModOption option)
        {
            var found = new List<ModGroup>();
            var open = new Queue<ModOption>([option]);
            while (open.TryDequeue(out var next))
                foreach (var group in next.Id.Length == 0 ? [] : under[next.Id].Where(group => !found.Contains(group)).ToList())
                {
                    found.Add(group);
                    foreach (var each in group.Options)
                        open.Enqueue(each);
                }
            return found;
        }
    }

    private sealed record Part(string Id, string Name, ModGroup Group, List<ModOption> Options);

    /// <summary>
    /// The animations a group lists, or none when its options are versions of one. A list has a title for each ("Lap Dog", "Glomp"), versions
    /// have what differs between them ("F Miqo'te", "Fast"). Where only one can be on at a time, titles can still be versions ("Smile",
    /// "Smirk") unless they are on different emotes too. Two options for the sides of the same title are one animation.
    /// </summary>
    private static List<Part> Listed(ModGroup group, List<ModOption> options)
    {
        if (group.Kind == GroupKind.Combining || options.Count == 0)
            return [];
        var titled = options.Select(option => (Option: option, Title: RoleGuess.Title(option.Name), Side: RoleGuess.Side(option.Name))).ToList();
        var titles = titled.GroupBy(row => row.Title).Where(row => row.Key.Length > 0).ToList();
        var parts = titled.GroupBy(row => row.Title.Length > 0 && titles.Find(same => same.Key == row.Title)!.Select(same => same.Side).ToList() is { Count: > 1 } sides && !sides.Contains(null) && sides.Distinct().Count() == sides.Count
            ? row.Title : $"{row.Title}|{titled.IndexOf(row)}").Select(row => row.ToList()).ToList();
        if (titles.Count == 0 || titles.Count * 4 < parts.Count * 3 ||
            group.Kind == GroupKind.Single && options.Select(option => string.Join('|', Emotes(option))).Distinct().Count() < 3)
            return [];
        return [.. parts.Select(row => new Part(IdOf(row[0].Option.Id, $"{group.Name}/{row[0].Option.Name}"), row.Count > 1 ? RoleGuess.WithoutSide(row[0].Option.Name) : row[0].Option.Name, group, [.. row.Select(each => each.Option)]))];
    }

    private static int Titles(IEnumerable<string> names) => names.Select(RoleGuess.Title).Where(title => title.Length > 0).Distinct().Count();

    /// <summary>
    /// A pack with a group for each animation, its versions the options: none when any group is a role's, or is named after what it changes.
    /// When each has emotes of its own, those tell them apart as in any mod.
    /// </summary>
    private static List<Part> ByGroup(List<ModGroup> groups) =>
        groups.SelectMany(group => group.Options.SelectMany(Emotes).Distinct()).GroupBy(emote => emote).All(emote => emote.Count() == 1) ||
        groups.Exists(group => group.Kind == GroupKind.Combining || RoleGuess.Side(group.Name) != null || RoleGuess.NamesRole(group.Name)) || Titles(groups.Select(group => group.Name)) < groups.Count
            ? [] : [.. groups.Select(group => new Part(IdOf(group.Id, group.Name), group.Shown(), group, [.. group.Options]))];

    // One that Penumbra hasn't given an id goes by its name. A | is what parts an animation's id.
    private static string IdOf(string id, string name) => id.Length > 0 ? id : name.Replace('|', '/');

    /// <summary>The mod without the animations of its <see cref="Entries"/>, for those that are in none.</summary>
    public ModData Without(List<ModData> entries)
    {
        var options = entries.SelectMany(entry => entry.Groups).Where(HasAnimation).SelectMany(group => group.Options).ToHashSet();
        return this with { Groups = [.. Groups.Select(group => group.Options.Any(options.Contains) ? group with { Options = [.. group.Options.Where(option => !options.Contains(option))], Default = 0 } : group)] };
    }

    /// <summary>Whether it has files for an emote.</summary>
    public bool Has(string key) => Groups.SelectMany(group => group.Holders()).Prepend(Default).Any(option => Emotes(option).Contains(key));

    private static List<string> Emotes(ModOption option) =>
        [.. option.Files.Keys.Select(AnimPaths.Parse).OfType<PapPath>().Select(pap => AnimPaths.Family(pap.Key)).Distinct().Order(StringComparer.Ordinal)];

    private static bool Animates(ModOption option) => option.Files.Keys.Any(path => AnimPaths.Parse(path) != null);

    private static bool HasAnimation(ModGroup group) => group.Holders().Any(Animates);

    private static ModGroup? Group(JsonElement node)
    {
        GroupKind? kind = Text(node, "Type") switch
        {
            "Single" or "" => GroupKind.Single,
            "Multi" => GroupKind.Multi,
            "Combining" => GroupKind.Combining,
            _ => null,
        };
        if (kind is not { } known)
            return null;
        var settings = node.TryGetProperty("DefaultSettings", out var picks) && picks.ValueKind == JsonValueKind.Number && picks.TryGetUInt64(out var value) ? value : 0;
        return new ModGroup(Text(node, "Name"), known, Number(node, "Priority"), settings, Options(node, "Options"),
            known == GroupKind.Combining ? Options(node, "Containers") : [], Text(node, "ParentSetting"), Text(node, "DisplayName"), Text(node, "Id"));
    }

    private static List<ModOption> Options(JsonElement node, string property)
    {
        var options = new List<ModOption>();
        if (node.TryGetProperty(property, out var list) && list.ValueKind == JsonValueKind.Array)
            foreach (var option in list.EnumerateArray())
                options.Add(new ModOption(Text(option, "Name"), Number(option, "Priority"), Files(option), Text(option, "Id")));
        return options;
    }

    private static Dictionary<string, string> Files(JsonElement node)
    {
        var files = new Dictionary<string, string>(StringComparer.Ordinal);
        if (node.ValueKind == JsonValueKind.Object && node.TryGetProperty("Files", out var list) && list.ValueKind == JsonValueKind.Object)
            foreach (var file in list.EnumerateObject())
                if (file.Value.ValueKind == JsonValueKind.String && file.Value.GetString() is { Length: > 0 } local)
                    files[AnimPaths.Normalize(file.Name)] = local;
        return files;
    }

    private static string Text(JsonElement node, string property) =>
        node.ValueKind == JsonValueKind.Object && node.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()! : string.Empty;

    private static int Number(JsonElement node, string property) =>
        node.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) ? number : 0;
}
