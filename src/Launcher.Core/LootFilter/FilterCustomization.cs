using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Launcher.Core.LootFilter;

/// <summary>
/// What the player changed on one rule. <see cref="Visibility"/> is Show, Hide or Disable. <see cref="Lines"/> sets a keyword
/// (SetFontSize, SetTextColor, PlayAlertSound, MinimapIcon, PlayEffect, ItemLevel …) to a value, or removes it with null.
/// <see cref="Items"/> is the rule's whole tier list when the player moved items in or out of it.
/// </summary>
public sealed class RuleChange
{
    public string? Visibility { get; set; }
    public Dictionary<string, string?> Lines { get; set; } = [];
    public List<string>? Items { get; set; }

    [JsonIgnore] public bool IsEmpty => Visibility is null && Lines.Count == 0 && Items is null;
}

/// <summary>A rule written by the player, as text, and the key of the base rule it goes before: the top with null, the end
/// when the base has no such rule.</summary>
public sealed class OwnRule
{
    public string Text { get; set; } = "";
    public string? Before { get; set; }
}

/// <summary>
/// A player's filter: NeverSink's filter at one strictness and the changes made to it, keyed by FilterBlade's rule names.
/// Only changes are kept, so the same customization applies to the base filter at any strictness.
/// </summary>
public sealed class FilterCustomization
{
    public string Name { get; set; } = "My filter";
    public string Strictness { get; set; } = "1-REGULAR";
    public Dictionary<string, RuleChange> Rules { get; set; } = [];

    /// <summary>The player's own rules: typed in, or brought along by an imported filter.</summary>
    public List<OwnRule> OwnRules { get; set; } = [];

    /// <summary>Every beam only when the item drops. A beam that stays also keeps a quiet looping sound near the item
    /// until it is picked up (the client's ItemFilterEffect loop); a temporary one has neither.</summary>
    public bool TemporaryBeams { get; set; }

    static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public string ToJson() => JsonSerializer.Serialize(this, Json);

    public static FilterCustomization FromJson(string json) => JsonSerializer.Deserialize<FilterCustomization>(json, Json) ?? new();

    /// <summary>A copy to save, apply or preview while this one is edited on.</summary>
    public FilterCustomization Copy() => new()
    {
        Name = Name, Strictness = Strictness, TemporaryBeams = TemporaryBeams,
        Rules = Rules.ToDictionary(r => r.Key, r => new RuleChange { Visibility = r.Value.Visibility, Lines = new(r.Value.Lines), Items = r.Value.Items is { } items ? [.. items] : null }),
        OwnRules = [.. OwnRules.Select(o => new OwnRule { Text = o.Text, Before = o.Before })],
    };

    public RuleChange For(string id) => Rules.TryGetValue(id, out var change) ? change : Rules[id] = new RuleChange();

    /// <summary>
    /// Applies the changes to <paramref name="filter"/> (in place) through the rules of the option file. A change to a rule the
    /// filter does not have is skipped and named in the result. A tier list emptied by the player disables its rule: a rule
    /// without its BaseType condition would match every item.
    /// </summary>
    public List<string> ApplyTo(FilterDocument filter, IEnumerable<OptionRule> rules)
    {
        var skipped = new List<string>();
        var byId = rules.GroupBy(r => r.Id).ToDictionary(g => g.Key, g => g.First());
        var blocks = filter.ByKey();
        foreach (var (id, change) in Rules)
        {
            if (change.IsEmpty) continue;
            if (!byId.TryGetValue(id, out var rule) || !blocks.TryGetValue(rule.Key, out var block)) { skipped.Add(id); continue; }
            // A tier with nothing in it is off and has no list line: on without one, it would match everything.
            bool empty = rule.TierList is not null && block.Disabled && block.Find(rule.TierStat) is null;
            foreach (var (keyword, value) in change.Lines) block.Set(keyword, value);
            if (change.Items is { } items)
            {
                string op = rule.TierFlags.Contains('O') ? "==" : FilterSyntax.List(block.Find(rule.TierStat)?.Value ?? "").Operator;
                block.Set(rule.TierStat, items.Count > 0 ? FilterSyntax.Quote(op, items) : null);
            }
            if (change.Visibility is "Show" or "Hide" or "Minimal") (block.Action, block.Disabled) = (change.Visibility, false);
            else if (change.Visibility == "Disable") block.Disabled = true;
            else if (empty) block.Disabled = false;
            if (change.Items is { Count: 0 } || empty && block.Find(rule.TierStat) is null) block.Disabled = true;
        }
        foreach (var own in OwnRules.Where(o => o.Before is not null).Concat(OwnRules.Where(o => o.Before is null).Reverse()))
        {
            int at = own.Before is null ? 0 : filter.Parts.FindIndex(p => p is FilterBlock b && string.Equals(b.Key, own.Before, StringComparison.OrdinalIgnoreCase));
            filter.Parts.InsertRange(at < 0 ? filter.Parts.Count : at, FilterDocument.Parse(own.Text.TrimEnd() + "\n\n").Parts);
        }
        if (TemporaryBeams)
            foreach (var block in filter.Blocks)
                if (block.Find("PlayEffect") is { } beam && !beam.Value.Contains("Temp", StringComparison.OrdinalIgnoreCase))
                    block.Set("PlayEffect", beam.Value.Trim() + " Temp");
        return skipped;
    }
}

/// <summary>The player's filters, each a file of its own in Waypoint's data, opened again by its id.</summary>
public sealed partial class FilterLibrary(string folder)
{
    readonly Lock _files = new();
    // Each file's name for its filter, good while the file is as it was: a save needs the others' names, not their rules.
    readonly Dictionary<string, (DateTime Written, long Length, string Name)> _names = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The saved filters' ids and names, by name, reading only the files that changed. One that cannot be read is left
    /// where it is.</summary>
    public List<KeyValuePair<string, string>> Names()
    {
        using var _ = _files.EnterScope();
        var all = new List<KeyValuePair<string, string>>();
        foreach (var file in new DirectoryInfo(folder) is { Exists: true } directory ? directory.EnumerateFiles("*.json") : [])
            try
            {
                if (!_names.TryGetValue(file.FullName, out var known) || known.Written != file.LastWriteTimeUtc || known.Length != file.Length)
                    _names[file.FullName] = known = (file.LastWriteTimeUtc, file.Length, FilterCustomization.FromJson(File.ReadAllText(file.FullName)).Name);
                all.Add(KeyValuePair.Create(Path.GetFileNameWithoutExtension(file.Name), known.Name));
            }
            catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException) { }
        return [.. all.OrderBy(e => e.Value, StringComparer.CurrentCultureIgnoreCase)];
    }

    /// <summary>One filter, null when it is gone or cannot be read.</summary>
    public FilterCustomization? Read(string id)
    {
        using var _ = _files.EnterScope();
        try { return File.Exists(FileOf(id)) ? FilterCustomization.FromJson(File.ReadAllText(FileOf(id))) : null; }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>Saves a filter under its id, a new one without. A name gets a number when another filter has its game file,
    /// or, when it is new to this filter, when <paramref name="written"/> says the file is there.</summary>
    public string Save(string? id, FilterCustomization filter, Func<string, bool>? written = null)
    {
        using var _ = _files.EnterScope();
        id ??= Guid.NewGuid().ToString("N")[..12];
        var all = Names();
        var taken = all.Where(e => e.Key != id).Select(e => FilterEditor.OutputName(e.Value)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        string? own = all.FirstOrDefault(e => e.Key == id).Value is { } before ? FilterEditor.OutputName(before) : null;
        bool Taken(string file) => taken.Contains(file) || !file.Equals(own, StringComparison.OrdinalIgnoreCase) && written?.Invoke(file) == true;
        string name = filter.Name;
        for (int n = 2; Taken(FilterEditor.OutputName(filter.Name)); n++) filter.Name = $"{name} {n}";
        string file = FileOf(id), temp = file + ".tmp";
        Directory.CreateDirectory(folder);
        File.WriteAllText(temp, filter.ToJson());
        File.Move(temp, file, overwrite: true);
        var saved = new FileInfo(file);
        _names[saved.FullName] = (saved.LastWriteTimeUtc, saved.Length, filter.Name);
        return id;
    }

    public void Delete(string id)
    {
        using var _ = _files.EnterScope();
        File.Delete(FileOf(id));
    }

    string FileOf(string id) => IdShape().IsMatch(id) ? Path.Combine(folder, id + ".json") : throw new ArgumentException("Not a filter id.");

    [GeneratedRegex("^[0-9a-f]{12}$")] private static partial Regex IdShape();
}
