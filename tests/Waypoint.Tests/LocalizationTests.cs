using System.Reflection;

namespace Waypoint.Tests;

public class LocalizationTests
{
    [Fact]
    public void TextEnglishBypassesCache()
    {
        // English is the default test language; never call SetLanguage (it mutates global CurrentUICulture).
        var field = typeof(L).GetField("_textCache", BindingFlags.Static | BindingFlags.NonPublic)!;
        var cache = (System.Collections.IDictionary)field.GetValue(null)!;
        cache.Clear();
        Assert.Equal("Custom Unknown Label", L.Text("Custom Unknown Label"));
        Assert.Empty(cache);
    }

    [Fact]
    public void TextCacheIsBounded()
    {
        // Directly populate the cache under its real key shape without changing the global language.
        var field = typeof(L).GetField("_textCache", BindingFlags.Static | BindingFlags.NonPublic)!;
        var cache = (System.Collections.IDictionary)field.GetValue(null)!;
        cache.Clear();
        for (int i = 0; i < 8300; i++) cache[(L.Current.Language, $"Waypoint cache probe {i}")] = null;
        Assert.Equal(8300, cache.Count);
        Assert.Equal("Waypoint cache probe 0", L.Text("Waypoint cache probe 0"));
        cache.Clear();
    }

    [Fact]
    public void SourcesAreCaseInsensitive()
    {
        var buildShown = typeof(L).GetMethod("BuildShown", BindingFlags.Static | BindingFlags.NonPublic)!;
        var shown = (System.Collections.Generic.Dictionary<string, string[]>)buildShown.Invoke(null, ["ru"])!;
        Assert.True(shown.Comparer.Equals("Показать", "показать"));
        Assert.Contains("Show", shown["Показать"]);
        Assert.Contains("Show", shown["показать"]);
    }

    [Fact]
    public void TextPathTranslatesEachSegment()
    {
        Assert.Equal("Show › Hide", L.TextPath("Show › Hide"));
    }

    [Fact]
    public void LocalizedDocNamesEndsWithEnglishDefault()
    {
        Assert.Equal(["README.md"], L.LocalizedDocNames("README").ToArray());
    }

    [Fact]
    public void RussianCatalogHasNoReplacementCharacter()
    {
        var resources = new System.Resources.ResourceManager("Launcher.Core.Resources.Strings", typeof(L).Assembly);
        var set = resources.GetResourceSet(System.Globalization.CultureInfo.GetCultureInfo("ru"), true, false)!;
        int count = 0;
        foreach (System.Collections.DictionaryEntry entry in set)
            if (entry.Value is string value)
            {
                Assert.False(value.Contains('\ufffd'), $"key {entry.Key} has U+FFFD");
                count++;
            }
        Assert.True(count > 9000, $"Russian catalog has only {count} entries");
    }
}
