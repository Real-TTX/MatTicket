using MatTicket.Core.Forms;
using MatTicket.Core.Security;
using MatTicket.Core.Text;

namespace MatTicket.Tests.Core;

/// <summary>What the review of December 2026 found, so it stays fixed.</summary>
public sealed class ReviewTests
{
    [Theory]
    [InlineData("1.500", 1500)]
    [InlineData("1.500,50", 1500.5)]
    [InlineData("1500,5", 1500.5)]
    [InlineData("1500.5", 1500.5)]
    [InlineData("1,500.50", 1500.5)]
    [InlineData("-3", -3)]
    public void Numbers_are_read_as_people_type_them(string text, double expected)
    {
        Assert.True(Numbers.TryParse(text, out var n));
        Assert.Equal((decimal)expected, n);
    }

    [Theory]
    [InlineData("1.500.50")]
    [InlineData("zwei")]
    [InlineData("")]
    public void What_is_no_number_is_refused(string text) => Assert.False(Numbers.TryParse(text, out _));

    [Fact]
    public void Choices_with_the_same_value_are_numbered_and_not_dropped()
        => Assert.Equal(3, FormEngine.UniqueOptions([new() { Label = "C#" }, new() { Label = "C++" }, new() { Label = "C" }]).Select(o => o.Value).Distinct().Count());

    [Fact]
    public void An_empty_secret_has_no_valid_code()
        => Assert.Null(Totp.Verify("", "123456", DateTimeOffset.UtcNow, 0));

    [Fact]
    public void Parts_of_a_name_are_masked_but_not_parts_of_words()
        => Assert.Equal("Hallo Herr [Name], das Mustermuseum. Gruß [Name]", Pii.Mask("Hallo Herr Muster, das Mustermuseum. Gruß Erika", Pii.PersonNames("Erika Muster")));

    [Fact]
    public void Only_a_tag_can_be_a_script()
    {
        Assert.False(HtmlSafe.ContainsScript("<p>Die Einstellung onclick = aus und javascript: im Text</p>"));
        Assert.True(HtmlSafe.ContainsScript("<p onclick=\"x()\">a</p>"));
        Assert.True(HtmlSafe.ContainsScript("<a href=\"javascript:x()\">a</a>"));
    }
}
