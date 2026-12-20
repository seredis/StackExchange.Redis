Pub/Sub Message Order
===

When using the pub/sub API, there is a decision to be made as to whether messages from the same connection should be processed *sequentially* vs *concurrently*. It is strongly recommended that you use concurrent processing whenever possible

Processing them sequentially means that you don't need to worry (quite as much) about thread-safety, and means that you preserve the order of events -
they will be processed in exactly the same order in which they are received (via a queue) - but as a consequence it means that messages can delay each-other.

```csharp
var channel = multiplexer.GetSubscriber().Subscribe("messages");
channel.OnMessage(message =>
{
    Console.WriteLine((string)message.Message);
});
```

The other option is *concurrent* processing. This makes **no specific guarantees** about the order in which work gets processed, and your code is entirely
responsible for ensuring that concurrent messages don't corrupt your internal state - but it can be significantly faster and much more scalable.
This works *particularly* well if messages are generally unrelated.

```csharp
multiplexer.GetSubscriber().Subscribe("messages", (channel, message) => {
    Console.WriteLine((string)message);
});
```

Delivery around a reconnect
---

Redis pub/sub is fire-and-forget: a message published while the client is disconnected is not delivered later. When the connection comes back, the client restores its subscriptions by itself, so you don't need to subscribe again; anything published in the gap is lost. If you need every message, use [streams](Streams) instead.

If your code subscribes to a channel at the same moment the client is restoring the subscription to it after a reconnect, a message on that channel can briefly be delivered twice. Handlers that can't tolerate an occasional duplicate should de-duplicate, for example by an ID carried in the message.
