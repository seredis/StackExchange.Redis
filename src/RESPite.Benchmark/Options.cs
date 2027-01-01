using System;
using System.Collections.Generic;
using System.Globalization;
using StackExchange.Redis;

namespace RESPite.Benchmark;

internal enum ConnectionModel
{
    Mux,
    Lease,
}

internal enum PipelineMode
{
    Window,
    Batch,
}

internal enum ApiMode
{
    Group,
    Raw,
    Classic,
}

internal enum KeyMode
{
    Pooled,
    Format,
}

/// <summary>The command line: <c>redis-benchmark</c>'s options where they apply, and this tool's own.</summary>
internal sealed class Options
{
    public const int MaxPooledKeys = 1_000_000;

    public string Host { get; private set; } = "127.0.0.1";

    public int Port { get; private set; } = 6379;

    public string? Password { get; private set; }

    public string? User { get; private set; }

    public int? Database { get; private set; }

    public bool Resp3 { get; private set; }

    public bool Tls { get; private set; }

    public string? Configuration { get; private set; }

    public int Clients { get; private set; } = 50;

    public long Requests { get; private set; } = 100_000;

    public double? DurationSeconds { get; private set; }

    public double WarmupSeconds { get; private set; } = 1;

    public int DataSize { get; private set; } = 3;

    public int Pipeline { get; private set; } = 1;

    /// <summary>The <c>-r</c> keyspace length; <see langword="null"/> when <c>__rand_int__</c> is left as it is.</summary>
    public long? KeyspaceLength { get; private set; }

    public ulong Seed { get; private set; } = 0x5EED_5EED_5EED_5EEDUL;

    public bool Loop { get; private set; }

    public bool Quiet { get; private set; }

    public bool Csv { get; private set; }

    public bool ShowErrors { get; private set; }

    public bool Keep { get; private set; }

    public bool AllocationTypes { get; private set; }

    public int Precision { get; private set; } = 3;

    public ConnectionModel Connections { get; private set; } = ConnectionModel.Mux;

    public int MuxCount { get; private set; } = 1;

    public PipelineMode PipelineMode { get; private set; } = PipelineMode.Window;

    public ApiMode Api { get; private set; } =
#if NEWCORE
        ApiMode.Group;
#else
        ApiMode.Classic;
#endif

    public KeyMode Keys { get; private set; } = KeyMode.Pooled;

    public HashSet<string> Tests { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Everything after <c>--</c>: one custom command.</summary>
    public string[]? Custom { get; private set; }

    /// <summary>Which argument of <see cref="Custom"/> (after the command name, zero-based) is the key.</summary>
    public int? KeyArgument { get; private set; }

    public bool Help { get; private set; }

    public List<string> Notes { get; } = [];

    public bool ShouldRun(string test) => Tests.Count == 0 || Tests.Contains(test);

    public static Options Parse(string[] args)
    {
        var o = new Options();
        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            switch (arg)
            {
                case "--":
                    o.Custom = args[(i + 1)..];
                    if (o.Custom.Length == 0) throw new ArgumentException("-- needs a command after it");
                    i = args.Length;
                    break;
                case "-h": o.Host = Next(args, ref i); break;
                case "-p": o.Port = Int(args, ref i, 1); break;
                case "-a": o.Password = Next(args, ref i); break;
                case "--user": o.User = Next(args, ref i); break;
                case "--dbnum": o.Database = Int(args, ref i, 0); break;
                case "-3": o.Resp3 = true; break;
                case "--tls": o.Tls = true; break;
                case "-u": o.ApplyUri(Next(args, ref i)); break;
                case "--config": o.Configuration = Next(args, ref i); break;
                case "-c": o.Clients = Int(args, ref i, 1); break;
                case "-n": o.Requests = Long(args, ref i, 1); break;
                case "--duration": o.DurationSeconds = Double(args, ref i, 0.001); break;
                case "--warmup": o.WarmupSeconds = Double(args, ref i, 0); break;
                case "-d": o.DataSize = Int(args, ref i, 0); break;
                case "-P": o.Pipeline = Int(args, ref i, 1); break;
                case "-r": o.KeyspaceLength = Long(args, ref i, 0); break;
                case "--seed": o.Seed = (ulong)Long(args, ref i, 0); break;
                case "-l": o.Loop = true; break;
                case "-q": o.Quiet = true; break;
                case "--csv": o.Csv = true; break;
                case "-e": o.ShowErrors = true; break;
                case "--keep": o.Keep = true; break;
                case "--alloc-types": o.AllocationTypes = true; break;
                case "--precision": o.Precision = Int(args, ref i, 0); break;
                case "-t":
                    foreach (var t in Next(args, ref i).Split(','))
                    {
                        if (!string.IsNullOrWhiteSpace(t)) o.Tests.Add(t.Trim());
                    }
                    break;
                case "--mux":
                    o.Connections = ConnectionModel.Mux;
                    if (i + 1 < args.Length && int.TryParse(args[i + 1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var k) && k > 0)
                    {
                        o.MuxCount = k;
                        i++;
                    }
                    break;
                case "--lease": o.Connections = ConnectionModel.Lease; break;
                case "--pipeline": o.PipelineMode = Enum<PipelineMode>(args, ref i); break;
                case "--api": o.Api = Enum<ApiMode>(args, ref i); break;
                case "--keys": o.Keys = Enum<KeyMode>(args, ref i); break;
                case "--key-arg": o.KeyArgument = Int(args, ref i, 0); break;
                case "--threads":
                    _ = Int(args, ref i, 1);
                    o.Notes.Add("--threads is ignored: clients are async loops on the thread pool");
                    break;
                case "--cluster":
                    o.Notes.Add("--cluster is detected from the server; the option is accepted for parity");
                    break;
                case "--help" or "-?":
                    o.Help = true;
                    break;
                default:
                    throw new ArgumentException($"unknown option: {arg}");
            }
        }

        // expand redis-benchmark's test groups
        if (o.Tests.Remove("ping")) o.Tests.Add("PING_MBULK");
        if (o.Tests.Remove("lrange"))
        {
            o.Tests.Add("LRANGE_100");
            o.Tests.Add("LRANGE_300");
            o.Tests.Add("LRANGE_500");
            o.Tests.Add("LRANGE_600");
        }

        if (o.Tests.Contains("PING_INLINE"))
        {
            o.Tests.Remove("PING_INLINE");
            o.Notes.Add("PING_INLINE is not offered: the library never sends inline commands");
        }

#if !NEWCORE
        if (o.Api != ApiMode.Classic) throw new ArgumentException("this build supports --api classic only");
        if (o.Connections == ConnectionModel.Lease) throw new ArgumentException("this build does not support --lease");
#endif
        if (o.Api == ApiMode.Classic && o.Connections == ConnectionModel.Lease)
        {
            throw new ArgumentException("--lease needs --api group or raw: the classic API has no leased connections");
        }

        if (o.Custom is not null && o.Api == ApiMode.Classic)
        {
            throw new ArgumentException("a custom command needs --api raw (or group, which sends it the same way)");
        }

        if (o.KeyspaceLength is > MaxPooledKeys && o.Keys == KeyMode.Pooled)
        {
            o.Keys = KeyMode.Format;
            o.Notes.Add($"-r is above {MaxPooledKeys:#,##0}, so keys are formatted per command");
        }

        return o;
    }

    public ConfigurationOptions CreateConfiguration()
    {
        var config = Configuration is null ? new ConfigurationOptions() : ConfigurationOptions.Parse(Configuration);
        if (Configuration is null || config.EndPoints.Count == 0) config.EndPoints.Add(Host, Port);
        if (Password is not null) config.Password = Password;
        if (User is not null) config.User = User;
        if (Database is { } db) config.DefaultDatabase = db;
        if (Resp3) config.Protocol = RedisProtocol.Resp3;
        if (Tls) config.Ssl = true;

        // the library's own broadcast channel is not what is being measured
        config.ConfigurationChannel = "";
        config.AbortOnConnectFail = true;
        return config;
    }

    private void ApplyUri(string value)
    {
        var uri = new Uri(value);
        Host = uri.Host;
        if (uri.Port > 0) Port = uri.Port;
        if (uri.Scheme == "rediss") Tls = true;
        if (uri.UserInfo is { Length: > 0 } info)
        {
            var colon = info.IndexOf(':');
            if (colon < 0)
            {
                Password = Uri.UnescapeDataString(info);
            }
            else
            {
                if (colon > 0) User = Uri.UnescapeDataString(info.Substring(0, colon));
                Password = Uri.UnescapeDataString(info.Substring(colon + 1));
            }
        }

        var path = uri.AbsolutePath.Trim('/');
        if (path.Length > 0) Database = int.Parse(path, CultureInfo.InvariantCulture);
    }

    private static string Next(string[] args, ref int i)
    {
        if (i + 1 >= args.Length) throw new ArgumentException($"{args[i]} needs a value");
        return args[++i];
    }

    private static int Int(string[] args, ref int i, int min)
        => (int)Long(args, ref i, min);

    private static long Long(string[] args, ref int i, long min)
    {
        var name = args[i];
        var s = Next(args, ref i);
        if (!long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) || value < min)
        {
            throw new ArgumentException($"{name}: expected a whole number of at least {min}, got '{s}'");
        }

        return value;
    }

    private static double Double(string[] args, ref int i, double min)
    {
        var name = args[i];
        var s = Next(args, ref i);
        if (!double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) || value < min)
        {
            throw new ArgumentException($"{name}: expected a number of at least {min}, got '{s}'");
        }

        return value;
    }

    private static T Enum<T>(string[] args, ref int i)
        where T : struct, System.Enum
    {
        var name = args[i];
        var s = Next(args, ref i);
        if (!System.Enum.TryParse<T>(s, ignoreCase: true, out var value))
        {
            throw new ArgumentException($"{name}: expected one of {string.Join(", ", System.Enum.GetNames(typeof(T))).ToLowerInvariant()}, got '{s}'");
        }

        return value;
    }

    public const string Usage = """
        Usage: resp-benchmark [options] [-- <custom command>]

        Connection (shortcuts onto one ConfigurationOptions):
          -h <host>            Server host (default 127.0.0.1)
          -p <port>            Server port (default 6379)
          -a <password>        Password
          --user <user>        ACL user
          --dbnum <n>          Database number
          -3                   RESP3
          --tls                TLS
          -u <uri>             redis://[user:password@]host[:port][/db] (rediss:// for TLS)
          --config <string>    A StackExchange.Redis configuration string; the shortcuts apply on top

        Load:
          -c <clients>         Parallel clients (default 50)
          -n <requests>        Total requests per test (default 100000)
          --duration <secs>    Run each test for a time instead of -n
          --warmup <secs>      Untimed warm-up per test (default 1)
          -d <size>            Value size in bytes (default 3)
          -P <depth>           Commands in flight per client (default 1)
          -r <keyspacelen>     Replace __rand_int__ with a random number in [0, keyspacelen)
          --seed <n>           Random seed (default fixed)

        Shape:
          --mux [k]            Clients share k multiplexers (default; k = 1)
          --lease              Each client leases its own connection (SER104)
          --pipeline <mode>    window (default) or batch, when -P > 1
          --api <api>          group (default), raw or classic
          --keys <mode>        pooled (default) or format

        Tests and output:
          -t <tests>           Comma-separated tests; 'ping' and 'lrange' select groups
          --key-arg <i>        Which argument of a custom command is the key (zero-based, after the name)
          -q                   One line per test
          --csv                CSV output
          --precision <n>      Decimal places for latency (default 3)
          -e                   Print the first server errors of each test
          -l                   Loop forever
          --keep               Do not delete the fixed keys at the end
          --alloc-types        Rank what is allocated during each test, by type (sampled)
        """;
}
