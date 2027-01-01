using System.Text.Json;
using System.Text.Json.Serialization;

namespace Waypoint;

/// <summary>A mod on a crafted item: a Mods.dat Id, its list (implicit, explicit …) and one value per stat.</summary>
sealed class CraftedMod
{
    public string Id { get; set; } = "";
    public string Section { get; set; } = "explicit";
    public List<int> Values { get; set; } = [];
    /// <summary>With the item reflected: this is the negative one of Reflecting Mist's two copies of the mod.</summary>
    public bool Negative { get; set; }
}

/// <summary>A gem the gem crafter composed: its level and variant, and the support imbued on it (its id), when one is.</summary>
sealed class CraftedGem
{
    public int Level { get; set; } = 1;
    public int Variant { get; set; }
    public string? Imbued { get; set; }
}

/// <summary>An item the crafter composed: what /item_give takes (the server's Agents/docs/dev/item-crafter.md), with a
/// label and when it was saved.</summary>
sealed class CraftedItem
{
    public string Key { get; set; } = Guid.NewGuid().ToString("N");
    public string Label { get; set; } = "";
    public string Base { get; set; } = "";
    /// <summary>A unique's name as the Gateway's catalog calls it; null for normal, magic and rare items.</summary>
    public string? Unique { get; set; }
    /// <summary>The Unique crafter's corruption mode (none, vaal or volatile); saved with the item.</summary>
    public string? UniqueMode { get; set; }
    /// <summary>Whether a unique is marked Foulborn.</summary>
    public bool Foulborn { get; set; }
    public string Rarity { get; set; } = "rare";
    public int ItemLevel { get; set; } = 84;
    public int Quality { get; set; }
    /// <summary>The quality type chosen (a catalyst or chisel's id, as the catalog names it); null for the ordinary quality.</summary>
    public string? QualityType { get; set; }
    public bool Identified { get; set; } = true;
    public List<string> States { get; set; } = [];
    /// <summary>Reflecting Mist's multiplier in percent (130-160) when the item is the half the Mist keeps; null when it is not
    /// reflected.</summary>
    public int? Reflect { get; set; }
    /// <summary>A rare's two Words.dat keys (prefix, suffix); null for a random name.</summary>
    public List<uint>? Name { get; set; }
    /// <summary>As /sockets takes them ("RRG B"); "" for none, null for what the base gets by default.</summary>
    public string? Sockets { get; set; }
    public List<CraftedMod> Mods { get; set; } = [];
    /// <summary>The level, variant and imbued support of a gem the gem crafter made; null for every other item.</summary>
    public CraftedGem? Gem { get; set; }
    public DateTime Saved { get; set; }

    /// <summary>Makes the item not reflected, and drops the Negative marks: they mean something only on a reflected item.</summary>
    public void StopReflecting()
    {
        Reflect = null;
        foreach (var m in Mods) m.Negative = false;
    }

    /// <summary>The multiplier a newly reflected item starts with.</summary>
    public const int ReflectDefault = 150;

    /// <summary>Ticks or unticks Reflected: unticking drops the marks too.</summary>
    public void SetReflected(bool on)
    {
        if (on) Reflect ??= ReflectDefault;
        else StopReflecting();
    }

    /// <summary>The multiplier as typed, brought into the Mist's range; text that is no number changes nothing. Only a
    /// reflected item has one.</summary>
    public void TypeReflect(string? text)
    {
        if (Reflect is not null && int.TryParse(text, out int percent)) Reflect = Math.Clamp(percent, CraftedItems.ReflectMin, CraftedItems.ReflectMax);
    }

    bool MarkSent(CrafterCatalog? catalog, CraftedMod m) =>
        m.Negative && (catalog is null ? Reflect is not null && m.Section == "explicit"
            : catalog.EffectiveReflect(this) is not null && catalog.Mods.GetValueOrDefault(m.Id) is { } mod && CrafterCatalog.ReflectScales(mod, m));

    public CraftedItem Copy() => JsonSerializer.Deserialize<CraftedItem>(JsonSerializer.Serialize(this, CraftedItems.Json), CraftedItems.Json)!;

    static readonly JsonSerializerOptions SpecJson = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    /// <summary>The /item_give argument: one line of JSON. With the catalogue, a reflection this Gateway cannot make is left out
    /// (<see cref="CrafterCatalog.EffectiveReflect"/>) and a Negative mark only goes on a mod the Mist scales.</summary>
    public string Spec(CrafterCatalog? catalog = null) => Gem is { } gem ? JsonSerializer.Serialize(new
    {
        @base = Base,
        quality = Quality > 0 ? Quality : (int?)null,
        states = States.Count > 0 ? States : null,
        gem = new { level = gem.Level, variant = gem.Variant, imbued = string.IsNullOrWhiteSpace(gem.Imbued) ? null : gem.Imbued },
    }, SpecJson) : JsonSerializer.Serialize(new
    {
        @base = Base,
        unique = string.IsNullOrEmpty(Unique) ? null : Unique,
        foulborn = Foulborn ? (bool?)true : null,
        rarity = Rarity,
        itemLevel = ItemLevel,
        quality = Quality > 0 ? Quality : (int?)null,
        qualityType = Quality > 0 ? QualityType : null,
        identified = Identified ? (bool?)null : false,
        states = States.Count > 0 ? States : null,
        name = Rarity == "rare" && Name is [_, _] ? Name : null,
        sockets = Sockets,
        reflect = catalog is null ? Reflect : catalog.EffectiveReflect(this),
        mods = Mods.Select(m => new { id = m.Id, section = m.Section, values = m.Values, negative = MarkSent(catalog, m) ? (bool?)true : null }),
    }, SpecJson);
}

/// <summary>The crafter's saved items, in %LOCALAPPDATA%\Waypoint\crafted-items.json beside the settings: Waypoint's own
/// file, never in the checkout.</summary>
static class CraftedItems
{
    internal static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    /// <summary>The multiplier range of Reflecting Mist, in percent.</summary>
    public const int ReflectMin = 130, ReflectMax = 160;

    public const string DefaultFile = "crafted-items.json";
    public const string UniqueFile = "unique-crafted-items.json";
    public const string GemFile = "gem-crafted-items.json";

    static string File(string fileName) => Path.Combine(Settings.Home, fileName);

    /// <summary>The saved items of a file, with <paramref name="problem"/> saying what went wrong with it (worded for the player; a
    /// window tells them in a dialog when it opens), or null when it read fine. See <see cref="LoadFrom"/>.</summary>
    public static List<CraftedItem> Load(string fileName, out string? problem) => LoadFrom(File(fileName), out problem);

    /// <summary>The items of a file; none when it is missing. A file that cannot be read is not dropped silently: a text file that
    /// is not a list of items (a JSON <c>null</c> is not one either) is copied beside it (to <c>.bad</c>, or <c>.bad2</c> and on when
    /// one is there: an earlier copy is never overwritten, and a copy with the same content is not made again) before the next save
    /// replaces it, and <paramref name="problem"/> says what happened, also when the copy or the reading itself failed.</summary>
    internal static List<CraftedItem> LoadFrom(string file, out string? problem)
    {
        problem = null;
        // The file is read once: the copy kept of an unreadable file holds the bytes that were found unreadable, not a valid save another
        // window wrote between two reads.
        byte[] bytes = [];
        try
        {
            if (!System.IO.File.Exists(file)) return [];
            bytes = System.IO.File.ReadAllBytes(file);
            // Decoded as File.ReadAllText does: a byte order mark (Notepad, Windows PowerShell 5.1) picks the encoding, else UTF-8.
            using var reader = new StreamReader(new MemoryStream(bytes), System.Text.Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            return Sanitized(JsonSerializer.Deserialize<List<CraftedItem>>(reader.ReadToEnd(), Json) ?? throw new JsonException("null"));
        }
        catch (JsonException)
        {
            try
            {
                string kept = KeepCopy(file, bytes);
                problem = L.Text("The saved list could not be read, so it starts empty. The unreadable file is kept as {0}.", kept);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                problem = L.Text("The saved list could not be read and a copy of the file could not be kept: the next save replaces it.");
            }
            return [];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            problem = L.Text("The saved list could not be read ({0}): the next save replaces it.", e.Message);
            return [];
        }
    }

    /// <summary>Copies the file to the first free <c>.bad</c>, <c>.bad2</c> … name, or returns the one that already holds the same
    /// bytes (opening the crafter again without saving makes no more copies). The copy is created exclusively, so two windows opening
    /// at once never write into one name.</summary>
    static string KeepCopy(string file, byte[] bytes)
    {
        for (int n = 1; ; n++)
        {
            string kept = n == 1 ? file + ".bad" : file + ".bad" + n;
            // A folder of that name is taken too: the next name.
            if (System.IO.Directory.Exists(kept)) continue;
            if (!System.IO.File.Exists(kept))
            {
                try
                {
                    using var copy = new FileStream(kept, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
                    copy.Write(bytes);
                    return kept;
                }
                catch (IOException) when (System.IO.File.Exists(kept) || System.IO.Directory.Exists(kept))
                {
                    // Another window took the name just now: look at it below (a folder that appeared in between is not a copy).
                    if (System.IO.Directory.Exists(kept)) continue;
                }
            }
            if (HoldsBytes(kept, bytes)) return kept;
        }
    }

    /// <summary>Whether a kept copy holds these bytes. A copy another window has just created may still be filling, so one that is
    /// shorter is looked at again for a moment before it counts as different.</summary>
    static bool HoldsBytes(string kept, byte[] bytes)
    {
        for (int attempt = 0; attempt < 10; attempt++)
        {
            try
            {
                // Shared with a writer: the other window may still have it open.
                using var stream = new FileStream(kept, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                // A longer file is not these bytes: it is not read, so an unrelated big file of that name costs nothing.
                if (stream.Length > bytes.Length) return false;
                var held = new byte[stream.Length];
                stream.ReadExactly(held);
                if (held.AsSpan().SequenceEqual(bytes)) return true;
                if (held.Length >= bytes.Length) return false;
            }
            catch (IOException) { /* in use just now: look again */ }
            catch (UnauthorizedAccessException) { return false; }
            Thread.Sleep(20);
        }
        return false;
    }

    /// <summary>A hand-edited file may hold nulls: those entries go, and an item's null lists and texts become empty.</summary>
    internal static List<CraftedItem> Sanitized(List<CraftedItem>? items)
    {
        var kept = (items ?? []).OfType<CraftedItem>().ToList();
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in kept)
        {
            item.States = [.. (item.States ?? []).OfType<string>()];
            item.Label ??= "";
            item.Base ??= "";
            // A hand-edited multiplier the Mist never rolls would be refused by the server.
            if (item.Reflect is { } reflect) item.Reflect = Math.Clamp(reflect, ReflectMin, ReflectMax);
            // A hand-edited entry without a key, or with another's, would collide with it when saved or deleted.
            if (string.IsNullOrWhiteSpace(item.Key) || !keys.Add(item.Key)) keys.Add(item.Key = Guid.NewGuid().ToString("N"));
            item.Mods = [.. (item.Mods ?? []).OfType<CraftedMod>()];
            // The Mist scales only explicit modifiers: a mark on any other is cleared (the catalogue clears one on an explicit
            // mod with nothing to scale).
            foreach (var m in item.Mods) if (item.Reflect is null || m.Section != "explicit") m.Negative = false;
        }
        return kept;
    }

    public static void Save(IEnumerable<CraftedItem> items, string fileName = DefaultFile)
    {
        string file = File(fileName);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        string temp = file + ".tmp";
        System.IO.File.WriteAllText(temp, JsonSerializer.Serialize(items.ToList(), Json));
        System.IO.File.Move(temp, file, overwrite: true);
    }
}
