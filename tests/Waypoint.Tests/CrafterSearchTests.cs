using Waypoint;

namespace Waypoint.Tests;

public class CrafterSearchTests
{
    [Theory]
    [InlineData("xyz", "xyz")]
    [InlineData("xyz", "xz")]
    [InlineData("xyz", "XZ")]
    [InlineData("+(40-50) to maximum Life", "maximum life")]
    [InlineData("+(40-50) to maximum Life", "maxmum lfe")]
    [InlineData("Nearby Enemies take increased Elemental Damage", "nearby elemntal")]
    [InlineData("Nearby Enemies take increased Elemental Damage", "")]
    public void Typed_or_with_characters_skipped_matches(string source, string query) =>
        Assert.True(CrafterSearch.Matches(source, query));

    [Theory]
    [InlineData("xyz", "zx")]                      // order matters
    [InlineData("xyz", "xzz")]                     // a letter cannot be used twice
    [InlineData("xyz", "xyzw")]
    [InlineData("a", "ab")]
    [InlineData("a long text with an x at the start and a z far away from it", "xz")]  // not close together
    [InlineData("maximum Life", "life maximum cold")]   // every word must be found
    public void Does_not_match_what_is_not_there(string source, string query) =>
        Assert.False(CrafterSearch.Matches(source, query));

    [Fact]
    public void A_single_letter_is_only_found_as_typed()
    {
        Assert.True(CrafterSearch.Matches("Fire", "f"));
        Assert.False(CrafterSearch.Matches("Fire", "q"));
    }

    [Fact]
    public void Rows_with_the_search_as_typed_rank_before_those_found_with_skipped_characters()
    {
        string[] rows = ["a xyz b", "x z", "xz here"];
        var ordered = rows.OrderBy(r => CrafterSearch.Rank("xz", r)).ToList();
        Assert.Equal(["xz here", "a xyz b", "x z"], ordered);
        Assert.All(rows, r => Assert.Equal(0, CrafterSearch.Rank("", r)));
    }
}
