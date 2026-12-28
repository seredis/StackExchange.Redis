# Post-quantum TLS

Encrypted traffic recorded today could be decrypted later by a sufficiently large quantum computer ("capture now,
decrypt later"). TLS 1.3 defends against this with a *hybrid post-quantum key exchange*, most commonly the group
`X25519MLKEM768`: classical X25519 combined with ML-KEM (FIPS 203), so the session keys stay safe unless both are broken.

For Redis this matters more than it might seem. What is most valuable in a recording is often not the cached data, but
the `AUTH` credentials sent at the start of every connection, which tend to stay valid for a long time.

## What it protects, and what it doesn't

- **Encryption (the key exchange):** this is what "capture now, decrypt later" attacks, and what a hybrid key exchange
  fixes. In TLS 1.3 the client certificate, if you use one, is sent inside the encrypted channel, so it is covered too.
- **Authentication (certificates and signatures):** a forged signature only helps an attacker who has a quantum computer
  *during* the handshake, so it can't be exploited after the fact. Post-quantum certificates (ML-DSA) are a separate,
  later step, and nothing in this client depends on them.
- **TLS 1.2 can't do it.** A hybrid key exchange needs TLS 1.3.

## Who decides

The key exchange is negotiated by the platform's TLS stack, not by this library. StackExchange.Redis uses
`SslStream`, and .NET has no API to choose key-exchange groups (proposed in
[dotnet/runtime#139970](https://github.com/dotnet/runtime/issues/139970)), so:

- **Linux:** the system's OpenSSL decides. OpenSSL 3.5 and later offer and prefer `X25519MLKEM768` by default;
  earlier versions don't support it.
- **Windows** (.NET and .NET Framework alike): SChannel decides. Recent Windows 11 and Windows Server 2025 updates
  support hybrid groups, but they are **off by default**. An administrator enables them machine-wide, through Group
  Policy (*Network > SSL Configuration Settings > ECC Curve Order*) or PowerShell
  (`Enable-TlsEccCurve -Name "X25519_MLKEM768" -Position 0`), and from then on .NET and .NET Framework applications
  both offer it, with no change to the application; see Microsoft's
  [TLS supported groups](https://learn.microsoft.com/windows/win32/secauthn/tls-supported-groups-in-windows-11-24h2-and-later).
- **macOS:** the default `SslStream` implementation doesn't offer it. .NET 10 added an opt-in Network.framework
  implementation (`System.Net.Security.UseNetworkFramework`), and Apple documents macOS 26's Network.framework as
  offering `X25519MLKEM768` by default; we haven't tested that combination.
- **The server:** whatever TLS library the server, proxy or managed service uses. Redis and Valkey built against
  OpenSSL 3.5 or later accept it by default. Redis 8.12 and Valkey 9.2.2 also have a `tls-groups` directive, to
  require or exclude particular groups.

Both ends must support it, and then it is used with no configuration in this library. If either end doesn't, the
connection falls back to a classical key exchange: it still works, it just isn't post-quantum.

## What we have checked

With default settings, against a server that accepts *only* `X25519MLKEM768` (December 2026):

| Client | TLS library | Hybrid key exchange |
|---|---|---|
| .NET 10 on Alpine 3.24 | OpenSSL 3.5 | Yes |
| .NET 10 on Ubuntu 24.04 (the default .NET container image) | OpenSSL 3.0 | No |
| .NET 10 on Azure Linux 3.0 | OpenSSL 3.3 | No |
| .NET 10 and 11, .NET Framework 4.8, on Windows 11 (default settings) | SChannel | No |
| .NET 10 and 11, .NET Framework 4.8, on Windows 11 with `X25519_MLKEM768` enabled | SChannel | Yes |

Every one of them connected to a classical TLS 1.3 server. The test suite records this for whichever platform it runs
on (`PostQuantumTlsTests`).

## What to do

- **Don't pin TLS 1.2.** Leave `SslProtocols` (`sslProtocols=`) unset, which lets the platform choose, or include TLS
  1.3. A connection that negotiates TLS 1.2 is logged at information level, saying that its key exchange can't be
  post-quantum.
- **On Windows, enable the hybrid groups** as described above, if your security policy calls for it. It is a
  machine-wide setting, so it affects every SChannel client on the machine, not just this library.
- **On Linux, use OpenSSL 3.5 or later.** That usually means the base image or distribution: for example Alpine 3.22+,
  Debian 13 (trixie) or Ubuntu 25.04+. Check with `openssl version`.
- **Check the server.** From a machine with OpenSSL 3.5 or later:

  ```sh
  openssl s_client -connect myserver:6380 -groups X25519MLKEM768 -brief </dev/null
  ```

  A handshake that reports `Negotiated TLS1.3 group: X25519MLKEM768` means the server supports it. For a managed
  service (Azure Managed Redis, Amazon ElastiCache, Redis Cloud and others), the provider's TLS endpoint decides; check
  their documentation.

The client can't report which group a TLS 1.3 connection used, because `SslStream` doesn't expose it yet
([dotnet/runtime#132239](https://github.com/dotnet/runtime/issues/132239), proposed for .NET 12). The negotiated
protocol and cipher suite are logged when each connection is established.
