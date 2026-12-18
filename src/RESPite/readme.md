# RESPite

RESPite is a lower-level RESP (Redis, etc) utility library: high-performance parsing and writing of the RESP
protocol, without the connection management, routing and command surface of a full client. It is the IO core
of StackExchange.Redis, and is open for direct use - for example, `RespReader` to consume replies.

A few wire-level pieces (buffer pooling and frame scanning) are still marked experimental (`SER004`), and may change
between versions; see https://seredis.dev/exp/SER004.
