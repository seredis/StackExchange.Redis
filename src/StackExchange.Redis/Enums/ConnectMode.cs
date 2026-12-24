namespace StackExchange.Redis
{
    /// <summary>
    /// Which servers are dialled while connecting, and which are left until a command needs them.
    /// </summary>
    /// <remarks>
    /// Set through <see cref="ConfigurationOptions.ConnectMode"/>, or <c>connectMode=</c> in a configuration string.
    /// </remarks>
    public enum ConnectMode
    {
        /// <summary>
        /// Connect to every server while connecting. The default, and the historical behaviour.
        /// </summary>
        Eager = 0,

        /// <summary>
        /// Connect to one configured server while connecting, and to any other server the first time a command
        /// needs it.
        /// </summary>
        /// <remarks>
        /// <para>
        /// Connecting still requires a working connection: the configured endpoints are tried in order until one
        /// answers, so an unreachable server, a bad password or a TLS problem fails the connect as it does under
        /// <see cref="Eager"/>. That one connection also describes the whole deployment, such as the cluster's
        /// slot map and which servers are replicas, so commands are routed correctly from the first one.
        /// </para>
        /// <para>
        /// This suits a client that only ever uses a small part of a large cluster, which is usually because
        /// its keys share a hash tag (such as <c>{tenant}:orders</c>), placing them all in one slot. That
        /// client connects only to the servers for that slot, instead of to every node of the cluster.
        /// </para>
        /// <para>
        /// A server that has not been needed yet is not a failure: <see cref="IServer.IsConnected"/> reports
        /// <see langword="false"/> for it, but it raises no connection-failed event and does not make a health
        /// check unhealthy. The first command to each server waits for its connection to open.
        /// </para>
        /// </remarks>
        OnDemand = 1,
    }
}
