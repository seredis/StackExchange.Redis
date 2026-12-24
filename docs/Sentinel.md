# Sentinel

[Redis Sentinel](https://redis.io/docs/latest/operate/oss_and_stack/management/sentinel/) watches a primary and its replicas, and promotes a replica when the primary fails. StackExchange.Redis connects through the sentinels: it asks them which node is the primary for a named service, connects to that node and its replicas, and follows failovers by itself.

## Connecting

List the sentinels, not the data nodes, and name the service with `serviceName`:

```csharp
var conn = await ConnectionMultiplexer.ConnectAsync(
    "sentinel1:26379,sentinel2:26379,sentinel3:26379,serviceName=myprimary");
var db = conn.GetDatabase();
```

- **List every sentinel** you have, not just one. Any one of them can answer, so the client can still find the primary while one sentinel is down. If you omit the port, it defaults to 26379.
- **Create one multiplexer and share it**, as with any other deployment. `GetDatabase()` is cheap, and the database you get keeps working across failovers.
- **Credentials:** `user` and `password` apply to the data nodes. If the sentinels use different credentials, set `sentinelUser` and `sentinelPassword` as well; otherwise the sentinels get `user` and `password` too.
- **Startup:** with `abortConnect=true` (the default), `Connect` throws if no sentinel can be reached or none knows the service. With `abortConnect=false`, you get a multiplexer that connects itself once a sentinel names a primary.

## Failover

You don't need to do anything when the primary changes. The client learns about a failover from sentinel's `+switch-master` announcement, from a reconnect poll when the connection to the primary drops, and from a periodic role check, which catches a primary demoted in place. It then moves writes to the new primary. Commands issued while it does so wait in the backlog and run once the new primary is connected (see `BacklogPolicy`).

For a few seconds after a failover, the old primary can still report itself as a primary, until sentinel turns it into a replica of the new one. Writes go to the node sentinel named, not to whichever node claims the role: anything the old primary accepted in that window would be discarded when it is converted. A node sentinel names that already reports itself as a replica is not followed, so a stale answer from one sentinel cannot move writes onto a replica.

The [sentinel section of the configuration docs](Configuration#basic-configuration-strings) describes each signal in detail.

## Reading from replicas

The client also discovers the service's replicas from sentinel, and keeps that list current as replicas are added and removed. By default, every command goes to the primary. To spread reads across the replicas, mark them:

```csharp
var value = await db.StringGetAsync("key", CommandFlags.PreferReplica);
```

`PreferReplica` falls back to the primary if no replica is available; `DemandReplica` fails instead. Writes always go to the primary. Replica reads can be slightly stale, because replication is asynchronous.

## Permissions

The sentinel user can be restricted to the ACL that the [Redis sentinel documentation](https://redis.io/docs/latest/operate/oss_and_stack/management/sentinel/#sentinel-access-control-list-authentication) recommends for clients. Since 4.0, the client learns that it is talking to a sentinel from the `HELLO` reply, which that ACL allows:

```
-@all +auth +client|getname +client|id +client|setname +command +hello +ping +role +sentinel|get-master-addr-by-name +sentinel|master +sentinel|myid +sentinel|replicas +sentinel|sentinels
```

We recommend also allowing the client to subscribe to sentinel's announcements, so it hears about a failover, a new replica or a new sentinel straight away rather than at its next poll:

```
+subscribe &+switch-master &+slave &+reset-master &+sentinel
```

On the sentinels the client also tries `INFO` and `CLIENT SETINFO`, and subscribes to its configuration-change channel (`__Booksleeve_MasterChanged` unless you set `configChannel`). It carries on without them if they're refused, so they're optional; allow them (`+info +client|setinfo &__Booksleeve_MasterChanged`) if you'd rather not see the refusals in the sentinel's ACL log.

**3.x:** before 4.0, the client detected a sentinel with `SENTINEL MASTERS`, so the ACL also needs `+sentinel|masters`. Without it, connecting fails with "Detected as: Standalone".
