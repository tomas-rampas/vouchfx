using Vouchfx.Engine.Abstractions;
using Xunit;

namespace Vouchfx.Engine.Abstractions.Tests;

public sealed class AuthoredTextEscaperTests
{
    [Theory]
    [InlineData("a\nb", @"a\u000ab")]
    [InlineData("a\tb", @"a\u0009b")]
    [InlineData("a\rb", @"a\u000db")]
    [InlineData("a\u001bb", @"a\u001bb")]
    [InlineData("a\u2028b", @"a\u2028b")]
    [InlineData("a\u202eb", @"a\u202eb")]
    [InlineData("a\U000E0001b", @"a\udb40\udc01b")]
    [InlineData("a\n", @"a\u000a")]
    public void Escape_CharacterThatCanBreakOrReorderALine_IsShownAsAnEscape(string text, string expected) =>
        Assert.Equal(expected, AuthoredTextEscaper.Escape(text));

    [Theory]
    [InlineData("")]
    [InlineData("order-id")]
    [InlineData("čeština 'quoted' {name}")]
    [InlineData("\U0001F600 done")]
    public void Escape_OrdinaryText_IsUnchanged(string text) =>
        Assert.Equal(text, AuthoredTextEscaper.Escape(text));
}
