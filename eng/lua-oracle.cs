#!/usr/bin/env dotnet
// Writes the expected free names for each Lua file in a directory, as Lua 5.1 itself sees them: the GETGLOBAL and
// SETGLOBAL lines of `luac5.1 -l`, run in a container. The tests compare the build's resolver against these files,
// so they need no Lua at build time and are graded against Lua rather than against tests written alongside it.
//
// usage: dotnet run eng/lua-oracle.cs [dir]     (default: tests/StackExchange.Redis.Build.Tests/LuaCorpus)
// writes <file>.lua.globals next to each <file>.lua: "<line> <GET|SET> <name>", sorted, or "error: <luac message>"
using System.Diagnostics;
using System.Text.RegularExpressions;

var dir = Path.GetFullPath(args.Length > 0 ? args[0] : "tests/StackExchange.Redis.Build.Tests/LuaCorpus");
if (!Directory.Exists(dir)) { Console.Error.WriteLine($"no such directory: {dir}"); return 1; }

const string Image = "lua51-oracle";
if (Run("docker", $"image inspect {Image}", null) != 0)
{
    Console.WriteLine($"building {Image}");
    if (Run("docker", $"build -q -t {Image} -", "FROM alpine:3\nRUN apk add --no-cache lua5.1\n") != 0) return 1;
}

// one container for the whole directory; luac's listing goes to <file>.luac, removed afterwards
var mount = dir.Replace('\\', '/');
if (Run("docker", $"run --rm -v \"{mount}:/c\" {Image} sh -c \"for f in /c/*.lua; do luac5.1 -l -p \\\"$f\\\" > \\\"$f.luac\\\" 2>&1; done; true\"", null) != 0) return 1;

var line = new Regex(@"^\s*\d+\s+\[(\d+)\]\s+(GET|SET)GLOBAL\s.*;\s+(\S+)\s*$");
int files = 0;
foreach (var lua in Directory.GetFiles(dir, "*.lua").Order(StringComparer.Ordinal))
{
    var listing = lua + ".luac";
    var raw = File.ReadAllLines(listing);
    File.Delete(listing);
    var errors = raw.Where(l => l.StartsWith("luac5.1:", StringComparison.Ordinal)).ToList();
    IEnumerable<string> output = errors.Count != 0
        ? ["error: " + errors[0].Substring(errors[0].IndexOf(':', "luac5.1: ".Length) + 1).Trim()]
        : raw.Select(l => line.Match(l)).Where(m => m.Success)
            .Select(m => (Line: int.Parse(m.Groups[1].Value), Kind: m.Groups[2].Value, Name: m.Groups[3].Value))
            .Distinct().OrderBy(x => x.Line).ThenBy(x => x.Kind, StringComparer.Ordinal).ThenBy(x => x.Name, StringComparer.Ordinal)
            .Select(x => $"{x.Line} {x.Kind} {x.Name}");
    File.WriteAllLines(lua + ".globals", output);
    files++;
}
Console.WriteLine($"wrote {files} .globals files in {dir}");
return 0;

static int Run(string file, string arguments, string? stdin)
{
    var psi = new ProcessStartInfo(file, arguments) { RedirectStandardInput = stdin is not null, RedirectStandardOutput = true, RedirectStandardError = true };
    using var p = Process.Start(psi)!;
    if (stdin is not null) { p.StandardInput.Write(stdin); p.StandardInput.Close(); }
    var err = p.StandardError.ReadToEndAsync();
    p.StandardOutput.ReadToEnd();
    p.WaitForExit();
    if (p.ExitCode != 0) Console.Error.WriteLine(err.Result);
    return p.ExitCode;
}
