using System.Text;
using StackExchange.Redis.Protocol;
using Xunit;

namespace StackExchange.Redis.Tests;

public class FirstArgumentResolveTests
{
    [Theory]
    [InlineData("*2\r\n$6\r\nCLIENT\r\n$7\r\nGETNAME\r\n", "GETNAME")]
    [InlineData("*4\r\n$6\r\nCLIENT\r\n$4\r\nKILL\r\n$2\r\nID\r\n$1\r\n5\r\n", "KILL")]
    [InlineData("*2\r\n$3\r\nGET\r\n$12\r\nabcdefghijkl\r\n", "abcdefghijkl")] // multi-digit length
    [InlineData("*2\r\n$3\r\nGET\r\n$0\r\n\r\n", "")] // empty argument
    public void FindsFirstArgument(string frame, string expected)
    {
        var bytes = Encoding.ASCII.GetBytes("xx" + frame + "yy"); // offset, and trailing bytes outside the frame
        Assert.True(RespRequestFrame.TryResolveFirstArgument(bytes, 2, bytes.Length - 4, out var range));
        Assert.Equal(expected, Encoding.ASCII.GetString(bytes, range.Offset, range.Length));
    }

    [Fact]
    public void FindsFirstArgumentOfWideFrame()
    {
        var sb = new StringBuilder("*41\r\n$4\r\nMSET\r\n");
        for (int i = 0; i < 40; i++) sb.Append("$2\r\n").Append(i.ToString("00")).Append("\r\n");
        var bytes = Encoding.ASCII.GetBytes(sb.ToString());
        Assert.True(RespRequestFrame.TryResolveFirstArgument(bytes, 0, bytes.Length, out var range));
        Assert.Equal("00", Encoding.ASCII.GetString(bytes, range.Offset, range.Length));
    }

    [Fact]
    public void CommandOnlyHasNoFirstArgument()
    {
        var bytes = Encoding.ASCII.GetBytes("*1\r\n$4\r\nPING\r\n");
        Assert.False(RespRequestFrame.TryResolveFirstArgument(bytes, 0, bytes.Length, out _));
    }
}
