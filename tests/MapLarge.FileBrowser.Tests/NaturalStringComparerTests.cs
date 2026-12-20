using MapLarge.FileBrowser.Services;

namespace MapLarge.FileBrowser.Tests;

public sealed class NaturalStringComparerTests
{
    [Fact]
    public void Numbers_sort_by_value_and_letters_ignore_case()
    {
        string[] names = ["file10.txt", "File2.txt", "file1.txt", "file02b.txt", "a", "file", "B"];

        var sorted = names.Order(NaturalStringComparer.Instance).ToArray();

        Assert.Equal(new[] { "a", "B", "file", "file1.txt", "File2.txt", "file02b.txt", "file10.txt" }, sorted);
    }

    [Fact]
    public void Very_long_digit_runs_do_not_overflow()
    {
        var small = "v" + new string('9', 40);
        var large = "v1" + new string('0', 40);
        Assert.True(NaturalStringComparer.Instance.Compare(small, large) < 0);
    }

    [Theory]
    [InlineData("a", "a", 0)]
    [InlineData("a", "b", -1)]
    [InlineData("a2", "a10", -1)]
    [InlineData("a10", "a2", 1)]
    [InlineData("abc", "ab", 1)]
    public void Compare_returns_the_expected_sign(string x, string y, int expectedSign)
    {
        Assert.Equal(expectedSign, Math.Sign(NaturalStringComparer.Instance.Compare(x, y)));
    }
}
