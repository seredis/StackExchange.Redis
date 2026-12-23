using System;
using System.Globalization;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace StackExchange.Redis.Tests;

/// <summary>Decimal values in and out of <see cref="RedisValue"/> (#2579).</summary>
public class RedisValueDecimalTests(ITestOutputHelper log)
{
    [Theory]
    [InlineData("1.50")]
    [InlineData("-0.000000001")]
    [InlineData("123456789.123456789")] // more digits than a double holds
    [InlineData("79228162514264337593543950335")] // decimal.MaxValue
    [InlineData("5")]
    public void WrittenAsInvariantTextAndReadBackExactly(string text)
    {
        var value = decimal.Parse(text, CultureInfo.InvariantCulture);
        RedisValue redis = value;
        Assert.Equal(text, (string?)redis);
        Assert.Equal(value, (decimal)redis);

        // and from the bytes a server would return
        RedisValue fromServer = Encoding.UTF8.GetBytes(text);
        Assert.True(fromServer.TryParse(out decimal parsed));
        Assert.Equal(value, parsed);
        Assert.Equal(text, parsed.ToString(CultureInfo.InvariantCulture)); // scale kept
    }

    [Theory]
    [InlineData("5", "Int64")] // whole, no scale: native integer storage, same text
    [InlineData("-42", "Int64")]
    [InlineData("0", "Int64")]
    [InlineData("5.00", "ShortBlob")] // whole but scaled: must stay text, or the scale is lost
    [InlineData("1.50", "ShortBlob")] // fits in 8 bytes: inline
    [InlineData("-1234.5", "ShortBlob")]
    [InlineData("12345.678", "ByteArray")] // 9 bytes
    [InlineData("9223372036854775808", "ByteArray")] // whole, no scale, but past long.MaxValue
    [InlineData("79228162514264337593543950335", "ByteArray")]
    public void StoredNativelyInlineOrAsBytes(string text, string expectedKind)
    {
        RedisValue value = decimal.Parse(text, CultureInfo.InvariantCulture);
        Assert.Equal(expectedKind, value.Type.ToString());
        Assert.Equal(text, (string?)value);
    }

    [Fact]
    public void TheTextIsAlwaysTheDecimalsOwn()
    {
        // formatted to UTF-8 without a string; it must agree with ToString exactly, scale and sign included
        decimal[] values =
        [
            0m, -0m, 0.0m, -0.00m, 1m, -1m, 1.0m, 0.1m, 0.0000000000000000000000000001m, -0.0000000000000000000000000001m,
            decimal.MaxValue, decimal.MinValue, long.MaxValue, long.MinValue, (decimal)long.MaxValue + 1, 1234567.890m,
            3.14159265358979323846264338m, 100m, 100.000m, 1e-10m,
        ];
        foreach (var d in values)
        {
            Assert.Equal(d.ToString(CultureInfo.InvariantCulture), (string?)(RedisValue)d);
            Assert.Equal(d, (decimal)(RedisValue)d);
        }
    }

    [Fact]
    public void TheCultureDoesNotMatter()
    {
        var previous = Thread.CurrentThread.CurrentCulture;
        try
        {
            Thread.CurrentThread.CurrentCulture = new CultureInfo("de-DE"); // ',' is the decimal separator there
            RedisValue redis = 1.5m;
            Assert.Equal("1.5", (string?)redis);
            Assert.Equal(1.5m, (decimal)redis);
        }
        finally
        {
            Thread.CurrentThread.CurrentCulture = previous;
        }
    }

    [Fact]
    public void NullableAndNull()
    {
        Assert.True(((RedisValue)(decimal?)null).IsNull);
        Assert.Equal(2.5m, (decimal)(RedisValue)(decimal?)2.5m);
        Assert.Null((decimal?)RedisValue.Null);
        Assert.Equal(0m, (decimal)RedisValue.Null); // as for the other numeric types
    }

    [Theory]
    [InlineData("abc")]
    [InlineData("1.2.3")]
    [InlineData("inf")]
    public void TextThatIsNotADecimal(string text)
    {
        RedisValue redis = text;
        Assert.False(redis.TryParse(out decimal _));
        Assert.Throws<InvalidCastException>(() => (decimal)redis);
    }

    [Fact]
    public void NumericStorage()
    {
        Assert.Equal(42m, (decimal)(RedisValue)42L);
        Assert.Equal(ulong.MaxValue, (decimal)(RedisValue)ulong.MaxValue);
        Assert.Equal(0.25m, (decimal)(RedisValue)0.25);
        Assert.False(((RedisValue)double.PositiveInfinity).TryParse(out decimal _));
    }

    [Fact]
    public void AcceptedWhereAnObjectIs()
    {
        var value = RedisValue.TryParse(1.25m, out var valid);
        Assert.True(valid);
        Assert.Equal("1.25", (string?)value);
    }

    [Fact]
    public async Task RoundTripsThroughAServer()
    {
        using var server = new InProcessTestServer(log);
        await using var conn = await ConnectionMultiplexer.ConnectAsync(server.GetClientConfig());
        var db = conn.GetDatabase();

        await db.StringSetAsync("price", 1234.5600m);
        Assert.Equal(1234.5600m, (decimal)await db.StringGetAsync("price"));
        Assert.Equal("1234.5600", (string?)await db.StringGetAsync("price"));
    }
}
