using Hub.Common;
using Xunit;

namespace Hub.Common.Tests;

public class CorrelationIdTests
{
    [Theory]
    [InlineData("abc-123")]
    [InlineData("order.2026_12")]
    public void ResolveReturnsIncomingValueWhenValid(string value) =>
        Assert.Equal(value, CorrelationId.Resolve(value));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("has space")]
    [InlineData("<script>")]
    public void ResolveGeneratesNewIdWhenMissingOrInvalid(string? value)
    {
        var result = CorrelationId.Resolve(value);
        Assert.Equal(32, result.Length);
    }

    [Fact]
    public void ResolveRejectsValuesLongerThan64()
    {
        var tooLong = new string('a', 65);
        Assert.NotEqual(tooLong, CorrelationId.Resolve(tooLong));
    }
}
