using FluentAssertions;
using MSPChallenge_Client_Browser.Models;
using Xunit;

namespace MSPChallenge.Tests.UnitTests;

public class KpiValueDefinitionTests
{
    private static KpiValueDefinition ValueFor(int dependentCountry) =>
        new("value", ValueDependentCountry: dependentCountry);

    [Theory]
    [InlineData(7, 7, true)]    // a Dutch port for the Netherlands
    [InlineData(7, 6, false)]   // ...is not part of Germany's view
    [InlineData(7, 0, true)]    // "all countries" shows every country's values
    [InlineData(7, -1, true)]   // (tabs without a country selector pass -1)
    [InlineData(0, 6, true)]    // global values (ShippingIntensity, ShippingRisk) show for everyone
    [InlineData(0, 0, true)]
    [InlineData(-1, 6, true)]   // per-country-sliced values (Ecology, Other) show for everyone
    [InlineData(-1, 0, true)]
    public void AppliesToCountry_FollowsTheUnityRule(int dependentCountry, int viewingCountry, bool expected)
    {
        ValueFor(dependentCountry).AppliesToCountry(viewingCountry).Should().Be(expected);
    }
}
