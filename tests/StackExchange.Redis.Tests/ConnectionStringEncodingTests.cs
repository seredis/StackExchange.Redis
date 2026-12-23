using System;
using Xunit;

namespace StackExchange.Redis.Tests;

/// <summary>The <c>encode=%</c> directive (#680): values that the comma-separated format cannot otherwise carry.</summary>
public class ConnectionStringEncodingTests
{
    [Theory]
    [InlineData("pa,ss")]
    [InlineData(" leading")]
    [InlineData("trailing ")]
    [InlineData("100%")]
    [InlineData("line\nbreak")]
    [InlineData("café, naïve")]
    [InlineData("   ")]
    public void ValuesTheFormatCannotCarryRoundTrip(string password)
    {
        var options = new ConfigurationOptions { Password = password, ClientName = "app,1" };
        options.EndPoints.Add("localhost", 6379);

        var text = options.ToString();
        Assert.StartsWith("encode=%,", text);

        var parsed = ConfigurationOptions.Parse(text);
        Assert.Equal(password, parsed.Password);
        Assert.Equal("app,1", parsed.ClientName);
        Assert.Equal(text, parsed.ToString());
    }

    [Theory]
    [InlineData("localhost:6379,password=abc")]
    [InlineData("localhost:6379,password=a=b+c/d==")] // base64-ish: '=' and '+' need nothing
    [InlineData("localhost:6379,name=my app,user=café")] // inner spaces and Unicode need nothing either
    public void StringsThatAlreadyRoundTripAreWrittenAsBefore(string configuration)
    {
        var text = ConfigurationOptions.Parse(configuration).ToString();
        Assert.DoesNotContain("encode=", text);
        Assert.Equal(configuration, text);
    }

    [Fact]
    public void EncodedTokensAreDecodedAsUriComponents()
    {
        var options = ConfigurationOptions.Parse("encode=%, localhost:6379 , password=%20a%2Cb+c%25%C3%A9 ,name=x");
        Assert.Equal(" a,b+c%é", options.Password); // '+' is a plus, not a space
        Assert.Equal("x", options.ClientName);
        Assert.Single(options.EndPoints);
    }

    [Fact]
    public void WithoutTheDirectiveNothingIsDecoded()
        => Assert.Equal("a%2Cb", ConfigurationOptions.Parse("localhost,password=a%2Cb").Password);

    [Fact]
    public void ACommandRenameSurvives()
    {
        var options = ConfigurationOptions.Parse("localhost,$INFO=,$PING=p%ng");
        var text = options.ToString();
        Assert.StartsWith("encode=%,", text);
        Assert.Equal(text, ConfigurationOptions.Parse(text).ToString());
    }

    [Theory]
    [InlineData("localhost,encode=%", "must be the first token")]
    [InlineData("encode=\\,localhost", "is not supported")]
    [InlineData("encode=%,localhost,password=%zz", "invalid escape")]
    [InlineData("encode=%,localhost,password=abc%4", "invalid escape")]
    [InlineData("encode=%,localhost,password=%FF", "not valid UTF-8")]
    public void MistakesAreReportedWhereTheyAre(string configuration, string expected)
    {
        var ex = Assert.Throws<ArgumentException>(() => ConfigurationOptions.Parse(configuration));
        Assert.Contains(expected, ex.Message);
    }
}
