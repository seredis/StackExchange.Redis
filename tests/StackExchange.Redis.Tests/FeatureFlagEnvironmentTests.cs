using System.Collections.Generic;
using Xunit;

namespace StackExchange.Redis.Tests;

/// <summary>Feature flag <c>Foo</c> can be set from the environment as <c>SEREDIS_FOO</c>.</summary>
[Collection(NonParallelCollection.Name)]
public class FeatureFlagEnvironmentTests
{
    [Theory]
    [InlineData("1", true)]
    [InlineData("true", true)]
    [InlineData(" YES ", true)]
    [InlineData("0", false)]
    [InlineData("false", false)]
    [InlineData("no", false)]
    public void AFlagFollowsItsVariable(string value, bool expected)
    {
        var original = ConnectionMultiplexer.GetFeatureFlag("SingleReadLoop");
        try
        {
            ConnectionMultiplexer.SetFeatureFlag("SingleReadLoop", !expected);
            ConnectionMultiplexer.ApplyEnvironmentFeatureFlags(name => name == "SEREDIS_SINGLEREADLOOP" ? value : null);
            Assert.Equal(expected, ConnectionMultiplexer.GetFeatureFlag("SingleReadLoop"));
        }
        finally
        {
            ConnectionMultiplexer.SetFeatureFlag("SingleReadLoop", original);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("maybe")]
    public void AnAbsentOrUnreadableValueLeavesTheFlagAlone(string? value)
    {
        var original = ConnectionMultiplexer.GetFeatureFlag("SingleReadLoop");
        try
        {
            foreach (var state in new[] { true, false })
            {
                ConnectionMultiplexer.SetFeatureFlag("SingleReadLoop", state);
                ConnectionMultiplexer.ApplyEnvironmentFeatureFlags(name => name == "SEREDIS_SINGLEREADLOOP" ? value : null);
                Assert.Equal(state, ConnectionMultiplexer.GetFeatureFlag("SingleReadLoop"));
            }
        }
        finally
        {
            ConnectionMultiplexer.SetFeatureFlag("SingleReadLoop", original);
        }
    }

    [Theory]
    [InlineData("4194304", true, 4194304)] // a number of bytes: on, at that size
    [InlineData("1", true, ConnectionMultiplexer.LargeReceiveBufferBytes)] // "1" is "on", not one byte
    [InlineData("true", true, ConnectionMultiplexer.LargeReceiveBufferBytes)]
    [InlineData("00", false, ConnectionMultiplexer.LargeReceiveBufferBytes)] // any zero is off
    [InlineData("-1", true, ConnectionMultiplexer.LargeReceiveBufferBytes)] // non-zero is on; not a usable size
    [InlineData("99999999999", true, ConnectionMultiplexer.LargeReceiveBufferBytes)] // too big for a buffer size
    public void ANumberSetsTheFlagAndIsKeptAsItsValue(string value, bool expected, int expectedSize)
    {
        var original = ConnectionMultiplexer.GetFeatureFlag("LargeReceiveBuffer");
        try
        {
            ConnectionMultiplexer.SetFeatureFlag("LargeReceiveBuffer", !expected);
            ConnectionMultiplexer.ApplyEnvironmentFeatureFlags(name => name == "SEREDIS_LARGERECEIVEBUFFER" ? value : null);
            Assert.Equal(expected, ConnectionMultiplexer.GetFeatureFlag("LargeReceiveBuffer"));
            Assert.Equal(expectedSize, ConnectionMultiplexer.LargeReceiveBufferSize);
        }
        finally
        {
            ConnectionMultiplexer.ApplyEnvironmentFeatureFlags(name => name == "SEREDIS_LARGERECEIVEBUFFER" ? "1" : null); // drops any value
            ConnectionMultiplexer.SetFeatureFlag("LargeReceiveBuffer", original);
        }
    }

    [Fact]
    public void EveryFlagIsLookedUpByItsUpperCaseName()
    {
        var asked = new List<string>();
        ConnectionMultiplexer.ApplyEnvironmentFeatureFlags(name =>
        {
            asked.Add(name);
            return null;
        });

        Assert.Contains("SEREDIS_DEDICATEDTHREADS", asked);
        Assert.Contains("SEREDIS_PREVENTTHREADTHEFT", asked);
        Assert.Contains("SEREDIS_SINGLEREADLOOP", asked);
        Assert.Contains("SEREDIS_LARGERECEIVEBUFFER", asked);
        Assert.DoesNotContain("SEREDIS_NONE", asked);
    }
}
