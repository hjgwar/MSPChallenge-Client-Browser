using FluentAssertions;
using MSPChallenge_Client_Browser.Models;
using MSPChallenge_Client_Browser.Utils;
using Xunit;

namespace MSPChallenge.Tests.UnitTests;

public class KpiColorTests
{
    [Theory]
    [InlineData("0x0000ff", "#0000ff")]       // what the server sends for every shipping port
    [InlineData("0X00FF00", "#00FF00")]
    [InlineData("#4575B4FF", "#4575B4FF")]    // 8 digits (with alpha) stay as they are
    [InlineData("FF7272", "#FF7272")]
    [InlineData("  #00ff00  ", "#00ff00")]
    [InlineData("blue", null)]
    [InlineData("#12345", null)]
    [InlineData("0xZZZZZZ", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void NormalizeHexColor_ProducesCssColoursOrNull(string? input, string? expected)
    {
        ConversionUtils.NormalizeHexColor(input).Should().Be(expected);
    }

    private static KpiCategoryState Category(params (string Name, string Color)[] values) =>
        new(new KpiCategoryDefinition("cat", ValueDefinitions:
            values.Select(v => new KpiValueDefinition(v.Name, ValueColor: v.Color)).ToList()), "SEL");

    [Fact]
    public void UsesPalette_WhenSeveralValuesShareOneColour()
    {
        Category(("a", "#0000ff"), ("b", "#0000ff"), ("c", "#0000FF")).UsesPalette.Should().BeTrue();
    }

    [Fact]
    public void UsesPalette_IsFalseForDistinctColoursAndSingleValues()
    {
        Category(("a", "#ff0000"), ("b", "#00ff00")).UsesPalette.Should().BeFalse();
        Category(("a", "#0000ff")).UsesPalette.Should().BeFalse();
    }

    [Fact]
    public void Resolve_HandsOutPaletteColoursInOrder_AndCyclesWhenItRunsOut()
    {
        var names = Enumerable.Range(0, KpiPalette.Colors.Count + 2).Select(i => ($"port{i}", "#0000ff")).ToArray();
        var category = Category(names);

        var colors = KpiPalette.Resolve(category, category.Values);

        colors["port0"].Should().Be(KpiPalette.Colors[0]);
        colors["port1"].Should().Be(KpiPalette.Colors[1]);
        colors[$"port{KpiPalette.Colors.Count}"].Should().Be(KpiPalette.Colors[0]);
        colors.Values.Should().NotContain("#0000ff");
    }

    [Fact]
    public void Resolve_NumbersOnlyTheShownValues_SoTheirColoursAreAllDistinct()
    {
        var category = Category(("a", "#0000ff"), ("b", "#0000ff"), ("c", "#0000ff"), ("d", "#0000ff"));

        var colors = KpiPalette.Resolve(category, category.Values.Where(v => v.Definition.ValueName is "b" or "d"));

        colors.Keys.Should().BeEquivalentTo(["b", "d"]);
        colors["b"].Should().Be(KpiPalette.Colors[0]);
        colors["d"].Should().Be(KpiPalette.Colors[1]);
    }

    [Fact]
    public void Resolve_KeepsDefinedColoursWhenTheyAreDistinct()
    {
        var category = Category(("a", "#ff0000"), ("b", "#00ff00"));

        var colors = KpiPalette.Resolve(category, category.Values);

        colors["a"].Should().Be("#ff0000");
        colors["b"].Should().Be("#00ff00");
    }

    [Fact]
    public void Palette_HasNoDuplicatesAndOnlyValidColours()
    {
        KpiPalette.Colors.Should().OnlyHaveUniqueItems();
        KpiPalette.Colors.Should().OnlyContain(c => ConversionUtils.NormalizeHexColor(c) == c);
    }
}
