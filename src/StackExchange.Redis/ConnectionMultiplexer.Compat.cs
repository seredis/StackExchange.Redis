using System;
using System.ComponentModel;
using System.Threading.Tasks;

namespace StackExchange.Redis;

public partial class ConnectionMultiplexer
{
    /// <summary>
    /// No longer used.
    /// </summary>
    [Obsolete("No longer used.", error: true)]
    [Browsable(false), EditorBrowsable(EditorBrowsableState.Never)]
    public static TaskFactory Factory { get => Task.Factory; set { } }

    /// <summary>
    /// Gets or sets whether asynchronous operations should be invoked in a way that guarantees their original delivery order.
    /// </summary>
    [Obsolete("Not supported; if you require ordered pub/sub, please see " + nameof(ChannelMessageQueue) + ".", error: true)]
    [Browsable(false), EditorBrowsable(EditorBrowsableState.Never)]
    public bool PreserveAsyncOrder { get => false; set { } }
}
