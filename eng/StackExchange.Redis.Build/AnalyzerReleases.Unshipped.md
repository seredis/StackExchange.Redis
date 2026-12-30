; Unshipped analyzer release
; Tracks the diagnostics reported by the analyzers/generators shipped inside the StackExchange.Redis package.
; This is the analyzer equivalent of PublicAPI.Unshipped.txt: a diagnostic ID is a public contract once
; released, because consumers put them in NoWarn and .editorconfig. See Diagnostics.cs for the SER3xx map.
; https://github.com/dotnet/roslyn-analyzers/blob/main/src/Microsoft.CodeAnalysis.Analyzers/ReleaseTrackingAnalyzers.Help.md
;
; The initial set is recorded directly in AnalyzerReleases.Shipped.md under 3.1. New rules added after that
; release go here first, and move across when they ship.

### New Rules

Rule ID | Category | Severity | Notes
--------|----------|----------|-------
SER305  | Usage    | Error    | QueuedResultAnalyzer: waiting for a command queued on a transaction or batch, before Execute[Async]() sends it, never completes
SER306  | Usage    | Warning  | QueuedResultAnalyzer: waiting for a fire-and-forget result reads the default value rather than the server's answer
SER307  | Usage    | Warning  | QueuedResultAnalyzer: blocking on a redis call instead of awaiting it, which ties up a thread-pool thread while the reply needs one of its own
SER308  | Usage    | Warning  | QueuedResultAnalyzer: calling the library's own Wait/WaitAll/TryWait helpers, which block the calling thread
SER309  | Usage    | Warning  | ConfigurationTextAnalyzer: configuration text that may include the password is being logged, formatted or otherwise output
SER310  | Usage    | Info     | CancellationAnalyzer: a redis call that cannot honour the CancellationToken parameter its enclosing method accepts
SER311  | Usage    | Warning  | RespInterpolationAnalyzer: literal text in a RESP interpolated command is parsed and encoded on every call, where a fragment or resolved command is prepared once
SER351  | Build    | Warning  | RespFragmentGenerator: a [Resp] declaration that cannot be implemented, which would otherwise be skipped silently
SER312  | Usage    | Error    | LuaScriptAnalyzer, RedisScriptGenerator: a Lua script, written as a constant, that the server would refuse to compile
SER313  | Usage    | Warning  | LuaScriptAnalyzer, RedisScriptGenerator: a script reads a name that is not a local, a parameter or a server global
SER314  | Usage    | Warning  | LuaScriptAnalyzer, RedisScriptGenerator: a script assigns to an undeclared name, which Redis refuses at run time
SER352  | Build    | Error    | RedisScriptGenerator: a [RedisScript] declaration that cannot be implemented
SER353  | Build    | Warning  | RedisScriptGenerator: a [RedisScript] parameter the script never reads
SER354  | Build    | Error    | RedisScriptGenerator: a [RedisScript] parameter the script redeclares
SER355  | Build    | Error    | RedisScriptGenerator: @name, LuaScript.Prepare's syntax, in a [RedisScript] body
SER356  | Build    | Warning  | RedisScriptGenerator: a [RedisScript] body that reads KEYS or ARGV as well as bound parameters
