using StreamProfiling.Core;

namespace StreamProfiling.Tests;

public sealed class LineRecordTests
{
    [Theory]
    [InlineData("0. abcdefghij", 0, "abcdefghij")]
    [InlineData("10000. ZxyWvUtSrQ", 10_000, "ZxyWvUtSrQ")]
    [InlineData("42. hello. world", 42, "hello. world")]
    public void Constructor_parses_valid_lines(string rawLine, int expectedNumber, string expectedWord)
    {
        var record = new LineRecord(rawLine);

        Assert.Equal(expectedNumber, record.Number);
        Assert.Equal(expectedWord, record.Word.ToString());
        Assert.Equal(rawLine, record.RawLine);
    }

    [Theory]
    [InlineData("")]
    [InlineData("1234")]
    [InlineData("1234.WordWithoutSpace")]
    [InlineData("1234. ")]
    [InlineData(". MissingNumber")]
    [InlineData("abc. NotANumber")]
    [InlineData("-5. NegativeNumber")]
    [InlineData(" 5. LeadingSpace")]
    public void Constructor_throws_FormatException_for_invalid_lines(string invalidLine)
    {
        Assert.Throws<FormatException>(() => new LineRecord(invalidLine));
    }

    [Fact]
    public void Constructor_throws_ArgumentNullException_for_null()
    {
        Assert.Throws<ArgumentNullException>(() => new LineRecord(null!));
    }

    [Fact]
    public void CompareTo_orders_by_word_ordinal_then_number()
    {
        var apple2 = new LineRecord("2. Apple");
        var apple10 = new LineRecord("10. Apple");
        var banana1 = new LineRecord("1. Banana");
        var lowerApple1 = new LineRecord("1. apple");

        Assert.True(apple2.CompareTo(apple10) < 0);
        Assert.True(apple10.CompareTo(banana1) < 0);
        Assert.True(banana1.CompareTo(lowerApple1) < 0); // 'B' (66) < 'a' (97) under Ordinal
        Assert.Equal(0, apple2.CompareTo(new LineRecord("2. Apple")));
    }

    [Fact]
    public void Comparison_operators_match_CompareTo()
    {
        var low = new LineRecord("1. Alpha");
        var same = new LineRecord("1. Alpha");
        var high = new LineRecord("2. Alpha");

        Assert.True(low < high);
        Assert.True(low <= high);
        Assert.True(low <= same);
        Assert.True(high > low);
        Assert.True(high >= low);
        Assert.True(low >= same);
        Assert.True(low == same);
        Assert.True(low != high);
    }
}
