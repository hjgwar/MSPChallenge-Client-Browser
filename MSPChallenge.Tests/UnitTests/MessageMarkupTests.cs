using FluentAssertions;
using MSPChallenge_Client_Browser.Utils;
using Xunit;

namespace MSPChallenge.Tests.UnitTests;

public class MessageMarkupTests
{
    [Fact]
    public void Parse_ColorTag_SplitsTextAndIgnoresAlpha()
    {
        var message = $"Approved the plan for {MessageMarkup.Colorize("Green", "#007A03")}.";

        message.Should().Contain("<color=#007A03FF>Green</color>");
        MessageMarkup.Parse(message).Should().Equal(
            new MessageSegment("Approved the plan for "),
            new MessageSegment("Green", "#007A03"),
            new MessageSegment("."));
        MessageMarkup.Parse("<color=#007A0300>x</color>").Should().Equal(new MessageSegment("x", "#007A03"));
    }

    [Fact]
    public void Parse_PaleColor_IsDarkened()
    {
        MessageMarkup.Parse("<color=#FFFF00>Yellow</color>").Single().Color.Should().Be("#878700");
    }

    [Theory]
    [InlineData("<b>bold</b> <script>alert(1)</script>")]
    [InlineData("<color=red>named</color>")]
    [InlineData("<color=#007A03;background:url(x)>style</color>")]
    [InlineData("<color=#007A03>unclosed")]
    public void Parse_OtherMarkup_StaysPlainText(string message)
    {
        MessageMarkup.Parse(message).Should().Equal(new MessageSegment(message));
    }
}
