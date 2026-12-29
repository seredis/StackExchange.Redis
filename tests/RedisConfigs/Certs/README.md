# Test certificates

Used by the TLS test servers in `../Basic` (`tls-ciphers-6384.conf`). The tests accept any server certificate, so
nothing here is trusted by anything; the files only need to be valid enough for the servers to start and for a
handshake to complete.

- `ca.crt`: a self-signed test CA. Its private key is not kept.
- `redis.crt` / `redis.key`: the server certificate (RSA 2048, because the 6384 server pins an `ECDHE-RSA` TLS 1.2
  cipher), signed by that CA, for `localhost` and `127.0.0.1`.

To regenerate them (any OpenSSL 3.x; this is what made the current set):

```sh
openssl req -x509 -newkey rsa:4096 -sha256 -days 3650 -nodes -keyout ca.key -out ca.crt \
  -subj "/O=Redis Test/CN=Certificate Authority" \
  -addext "basicConstraints=critical,CA:TRUE" -addext "keyUsage=critical,keyCertSign,cRLSign"
openssl req -newkey rsa:2048 -sha256 -nodes -keyout redis.key -out redis.csr -subj "/O=Redis Test/CN=Generic-cert"
openssl x509 -req -in redis.csr -CA ca.crt -CAkey ca.key -CAcreateserial -sha256 -days 3650 -out redis.crt \
  -extfile <(printf "subjectAltName=DNS:localhost,IP:127.0.0.1\nextendedKeyUsage=serverAuth\nkeyUsage=critical,digitalSignature,keyEncipherment")
rm ca.key ca.srl redis.csr
```
