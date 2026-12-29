# Post-quantum TLS: findings and follow-ups (notes)

Status: notes, not a spec. Records what was measured in December 2026, what the library can and cannot
control, and the .NET runtime issues whose outcome decides the next client changes. The user-facing page is
[docs/PostQuantumTls.md](../docs/PostQuantumTls.md); this file is the working record behind it.

## The threat, and what it covers

"Capture now, decrypt later" threatens the **key exchange** only: traffic recorded today could be decrypted once
a large enough quantum computer exists. The fix is a hybrid post-quantum group, `X25519MLKEM768` (codepoint
`0x11EC`), which exists only in TLS 1.3.

- **Authentication** (server certificates, client certificates) cannot be attacked after the fact; a forged
  signature only helps someone who can forge it *during* the handshake. Post-quantum certificates are a separate,
  later track. Chrome's change from 15 March 2027 (distrusting ECDSA P-256 CA keys that chain to its root store) is
  on that track, and private PKI, which most Redis TLS uses, is out of its scope.
- In TLS 1.3 the client certificate travels encrypted, so it is protected by the key exchange too.
- The most valuable thing to capture on a Redis connection is the `AUTH`/`HELLO` credential, then the data.

## What the library controls: almost nothing

The group is negotiated by the platform TLS stack under `SslStream`. .NET has no API to choose groups, nor to read
the negotiated one. What we can do:

- Not prevent it: don't pin TLS 1.2. `SslProtocols` that excludes TLS 1.3 rules out a post-quantum exchange; the
  docs for `sslProtocols` say so.
- Not log it (yet): we can't tell which group a TLS 1.3 connection used. A "below TLS 1.3, so not post-quantum"
  line was tried and dropped. What it reported was true, but it missed most of the cases that matter: a TLS 1.3
  connection with a classical key exchange (the common case today, on Windows defaults and OpenSSL < 3.5) wasn't
  reported, so anyone counting the line would undercount non-post-quantum connections badly. Logging waits for
  #132239, when the group itself can be reported.
- Describe failures as TLS failures: a handshake failure (for example no group in common) used to be reported as
  "check that passwords ... are configured correctly". It is now worded as a TLS problem (#3593; v3: #3594).

## Measured

A plain `SslStream` client against an OpenSSL 3.5 server that accepts only `X25519MLKEM768`:

| Client | TLS stack | Hybrid group negotiated |
|---|---|---|
| .NET 10 on Alpine 3.24 | OpenSSL 3.5 | Yes |
| .NET 10 on Ubuntu 24.04 | OpenSSL 3.0.13 | No |
| .NET 10 on Azure Linux 3.0 | OpenSSL 3.3.7 | No |
| .NET 10/11, .NET Framework 4.8, Windows 11 (26340), default settings | SChannel | No |
| Same, after `Enable-TlsEccCurve -Name X25519_MLKEM768 -Position 0` | SChannel | Yes |

macOS was not measured. .NET 10's opt-in Network.framework backend (`System.Net.Security.UseNetworkFramework`)
might offer it on macOS 26; untested.

Servers: Redis 8.12+ and Valkey 9.2.2+ have a `tls-groups` directive; older versions take OpenSSL's default list.
The test image (`redislabs/client-libs-test:8.12.2`) is Debian trixie with OpenSSL 3.5.10.

Test coverage: port 6385 in the docker topology accepts only TLS 1.3 with `X25519MLKEM768`
(`tests/RedisConfigs/Basic/tls-pq-6385.conf`). `PostQuantumTlsTests` connects to it, and skips rather than fails
on platforms that can't be expected to offer the group (anything but Linux with OpenSSL 3.5+), so the test records
per-platform reality instead of failing CI on Ubuntu runners.

## Defaults: nothing disabled

We do not require a post-quantum exchange by default, and cannot: requiring it today would break Windows (off by
default), most current Linux distributions (OpenSSL < 3.5) and, as far as is publicly documented, most managed
Redis services; and without an API to read the group, we couldn't even enforce it. The strongest honest opt-in is
"require TLS 1.3" via `SslProtocols`.

## Waiting on .NET

| Runtime issue | What it would let us do |
|---|---|
| [dotnet/runtime#132239](https://github.com/dotnet/runtime/issues/132239) (read the negotiated group; proposed for 12.0, prototype in draft PR #139504) | Log the negotiated group on connect, which reports every connection rather than only those below TLS 1.3; optionally expose it on the connection's diagnostics. |
| [dotnet/runtime#139970](https://github.com/dotnet/runtime/issues/139970) (choose groups on `Ssl*AuthenticationOptions`) | A configuration option to prefer or require hybrid groups per connection, instead of machine-wide OS settings. |
| [dotnet/runtime#139971](https://github.com/dotnet/runtime/issues/139971) (expose the TLS alert behind a handshake failure) | Say "no key-exchange group in common" (or "certificate rejected") precisely in the connect error, instead of the generic TLS wording from #3593. |
| [dotnet/runtime#139972](https://github.com/dotnet/runtime/issues/139972) (group, resumption and HelloRetryRequest on handshake telemetry) | Nothing in the library: operators get fleet-wide numbers from the runtime's own Activity/EventSource. |

Related: [dotnet/runtime#128871](https://github.com/dotnet/runtime/issues/128871) adds an experimental low-level
TLS API in .NET 11 (`TlsContext`, `TlsSession`, `TlsBufferSession`; `SYSLIB5007`). It takes the same
authentication options, so #139970 would apply to it as well. It is a possible future replacement for the
`SslStream` adapter in the IO loop, but it is experimental, adds no group control today, and is not part of
this work.

When #132239 or #139970 ship, the client change is gated on the target framework (a `net12.0`-or-later API), and
older targets keep today's behaviour. Per the TFM policy, that is a reason to add the TFM only if the feature is
wanted.

## Open questions

- **Managed services.** Which of Azure Managed Redis, Redis Cloud / Redis Enterprise, ElastiCache and others offer
  `X25519MLKEM768` on their TLS endpoints, by default or per database? Some (Upstash) document that the client must
  ask for it, which `SslStream` cannot do. Update the docs page as answers arrive.
- **SChannel per-connection groups.** Whether SChannel can take a group list per credential, which decides whether
  #139970 is implementable on Windows.
- **.NET Framework.** Measured to follow the Windows setting on Windows 11; not checked on older Windows Server.
- **macOS.** Both backends untested.

## Backport

The only client change so far is the handshake-failure wording (#3593, ported to v3 as #3594). 3.x uses the
same `SslStream` path, so its post-quantum behaviour is identical; the docs apply to 3.x as written.
