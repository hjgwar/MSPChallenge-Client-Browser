using FluentAssertions;
using MSPChallenge_Client_Browser.Models;
using Xunit;

namespace MSPChallenge.Tests.UnitTests;

public class KpiCategoryDefinitionTests
{
    [Theory]
    [InlineData("Sum", false)]
    [InlineData("Manual", false)]
    [InlineData("Average", true)]
    [InlineData("average", true)]
    [InlineData("1", true)]   // enum serialised as its number
    [InlineData("0", false)]
    [InlineData("2", false)]
    [InlineData("", false)]
    public void IsAverage_FollowsTheCategoryValueType(string valueType, bool expected)
    {
        var definition = new KpiCategoryDefinition("cat", CategoryValueType: valueType);

        definition.IsAverage.Should().Be(expected);
    }

    [Fact]
    public void IsAverage_DefaultsToAdditive()
    {
        new KpiCategoryDefinition("cat").IsAverage.Should().BeFalse();
    }
}
