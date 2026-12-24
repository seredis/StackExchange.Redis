using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using StackExchange.Redis.Build.Lua;
using Xunit;

namespace StackExchange.Redis.Build.Tests;

/// <summary>
/// Rewritten bodies run on real servers: the bindings convert as documented, error line numbers still match the
/// declaration, and lists come through whole. Set <c>LUA_SERVERS</c> to a comma-separated list of endpoints.
/// </summary>
public class LuaBindingOnServer
{
    public static TheoryData<string> Servers()
    {
        var data = new TheoryData<string>();
        foreach (var s in (Environment.GetEnvironmentVariable("LUA_SERVERS") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries)) data.Add(s);
        if (data.Count == 0) data.Add("");
        return data;
    }

    private static async Task<IDatabase> Connect(string server)
    {
        Assert.SkipWhen(server.Length == 0, "set LUA_SERVERS to run against real servers");
        var muxer = await ConnectionMultiplexer.ConnectAsync(server + ",allowAdmin=true");
        return muxer.GetDatabase();
    }

    private static string Bound(string body, params (string Name, LuaParameterKind Kind)[] parameters)
    {
        var result = LuaBinder.Bind(body, parameters.Select(p => new LuaParameter(p.Name, p.Kind)).ToList());
        Assert.True(result.Body is not null, string.Join("; ", result.Diagnostics));
        return result.Body!;
    }

    [Theory]
    [MemberData(nameof(Servers))]
    public async Task DesignExample(string server)
    {
        var db = await Connect(server);
        var key = (RedisKey)("lua:push:" + Guid.NewGuid());
        var script = Bound("""
            local i = count
            local res
            math.randomseed(seed)
            while (i > 0) do
                res = redis.call('LPUSH', key, math.random())
                i = i-1
            end
            return res
            """, ("key", LuaParameterKind.Key), ("count", LuaParameterKind.Number), ("seed", LuaParameterKind.Number));
        var result = await db.ScriptEvaluateAsync(script, [key], [3, 42]);
        Assert.Equal(3, (long)result);
    }

    [Theory]
    [MemberData(nameof(Servers))]
    public async Task ErrorLinesMatchTheDeclaration(string server)
    {
        var db = await Connect(server);
        var script = Bound("local a = key\nlocal b = n\nreturn redis.call('NOSUCHCOMMAND', a, b)", ("key", LuaParameterKind.Key), ("n", LuaParameterKind.Number));
        var ex = await Assert.ThrowsAsync<RedisServerException>(() => db.ScriptEvaluateAsync(script, ["k"], [1]));
        Assert.Contains("user_script:3", ex.Message);

        // with a shebang the bindings go on line 2, and line 3 is still line 3
        script = Bound("#!lua\nlocal a = key\nreturn redis.call('NOSUCHCOMMAND', a)", ("key", LuaParameterKind.Key));
        ex = await Assert.ThrowsAsync<RedisServerException>(() => db.ScriptEvaluateAsync(script, ["k"]));
        Assert.Contains("user_script:3", ex.Message);
    }

    [Theory]
    [MemberData(nameof(Servers))]
    public async Task BodyStartingWithAParenthesis(string server)
    {
        var db = await Connect(server);
        // without the ';' this reads as KEYS[1](function() ... end)(), a call on the binding's value
        var script = Bound("(function() end)() return key", ("key", LuaParameterKind.Key));
        Assert.Equal("k", (string?)await db.ScriptEvaluateAsync(script, ["k"]));

        var unterminated = "local key=KEYS[1] (function() end)() return key";
        await Assert.ThrowsAsync<RedisServerException>(() => db.ScriptEvaluateAsync(unterminated, ["k"]));
    }

    [Theory]
    [MemberData(nameof(Servers))]
    public async Task Conversions(string server)
    {
        var db = await Connect(server);
        var script = Bound(
            "return { type(k), type(s), type(n), tostring(b1), tostring(b2), s, tostring(n) }",
            ("k", LuaParameterKind.Key), ("s", LuaParameterKind.Value), ("n", LuaParameterKind.Number),
            ("b1", LuaParameterKind.Boolean), ("b2", LuaParameterKind.Boolean));
        var result = (string?[])(await db.ScriptEvaluateAsync(script, ["key"], ["text", 1.5, true, false]))!;
        Assert.Equal(["string", "string", "number", "true", "false", "text", "1.5"], result);
    }

    [Theory]
    [MemberData(nameof(Servers))]
    public async Task Lists(string server)
    {
        var db = await Connect(server);
        var script = Bound(
            "local out = { first, #keys, #vals, n } for _, k in ipairs(keys) do out[#out+1] = k end for _, v in ipairs(vals) do out[#out+1] = v end return out",
            ("first", LuaParameterKind.Key), ("keys", LuaParameterKind.KeyList), ("n", LuaParameterKind.Number), ("vals", LuaParameterKind.ValueList));

        var result = (RedisResult[])(await db.ScriptEvaluateAsync(script, ["{t}a", "{t}b", "{t}c"], [7, "x", "y"]))!;
        Assert.Equal(["{t}a", "2", "2", "7", "{t}b", "{t}c", "x", "y"], result.Select(r => r.ToString()));

        // empty lists
        result = (RedisResult[])(await db.ScriptEvaluateAsync(script, ["{t}a"], [7]))!;
        Assert.Equal(["{t}a", "0", "0", "7"], result.Select(r => r.ToString()));

        // a long list, past where unpack() fails
        var big = Enumerable.Range(0, 50_000).Select(i => (RedisValue)i).ToArray();
        var count = Bound("return #vals", ("vals", LuaParameterKind.ValueList));
        Assert.Equal(50_000, (long)await db.ScriptEvaluateAsync(count, null, big));
    }

    [Theory]
    [MemberData(nameof(Servers))]
    public async Task NumbersAreDoubles(string server)
    {
        var db = await Connect(server);
        var script = Bound("return tostring(n)", ("n", LuaParameterKind.Number));
        // 2^53 + 1 is not a double: the binding rounds it, as the design says
        var text = (string?)await db.ScriptEvaluateAsync(script, null, [9007199254740993L]);
        Assert.NotEqual("9007199254740993", text);
    }
}
