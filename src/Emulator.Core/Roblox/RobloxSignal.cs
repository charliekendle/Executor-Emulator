namespace Emulator.Core.Roblox;

/// <summary>
/// An emulated RBXScriptSignal.
/// </summary>
/// <remarks>
/// Connections are stored as Luau registry references so a handler stays alive while
/// connected. Firing does not happen at the moment of <see cref="Queue"/>: the engine
/// events this models (ChildAdded, Changed) are raised from inside property setters, and
/// re-entering Luau there would let a handler mutate the tree mid-walk. Instead events
/// are queued and dispatched by the script host between steps, which also gives the
/// emulator a single place to stop dispatch when a script is halted.
/// </remarks>
public sealed class RobloxSignal(string name)
{
    private readonly List<Connection> _connections = [];
    private readonly Lock _gate = new();

    public string Name { get; } = name;

    /// <summary>
    /// Called when a firing is queued, so the dispatcher knows this signal has work.
    /// </summary>
    /// <remarks>
    /// Set by <see cref="RobloxBridge"/> when Luau first obtains a handle to the signal.
    /// Without it, events raised from the managed model - ChildAdded, AncestryChanged -
    /// would sit in the queue forever, because the dispatcher only visits signals it has
    /// been told are dirty and scanning every signal each pump would not scale.
    /// </remarks>
    public Action<RobloxSignal>? Queued { get; set; }

    public sealed class Connection(int handlerRef, bool once, int threadRef)
    {
        public int HandlerRef { get; } = handlerRef;

        /// <summary>
        /// The thread that called Connect, held as a registry reference.
        /// </summary>
        /// <remarks>
        /// Recorded here because <c>getconnections</c> has to report it and it cannot be
        /// recovered afterwards. -1 when the connection was made by the emulator rather
        /// than by a script.
        /// </remarks>
        public int ThreadRef { get; } = threadRef;

        public bool Once { get; } = once;

        public bool Connected { get; set; } = true;

        /// <summary>
        /// False once <c>getconnections</c>'s <c>Disable</c> has been used.
        /// </summary>
        /// <remarks>
        /// Distinct from <see cref="Connected"/>: a disabled connection is still attached
        /// to the signal and can be enabled again, it just does not receive events.
        /// </remarks>
        public bool Enabled { get; set; } = true;
    }

    /// <summary>One queued firing: the handler to call and the arguments to pass.</summary>
    public sealed record PendingFire(int HandlerRef, IReadOnlyList<object?> Arguments, bool Once);

    private readonly Queue<IReadOnlyList<object?>> _pending = new();

    public Connection Connect(int handlerRef, bool once = false, int threadRef = -1)
    {
        var connection = new Connection(handlerRef, once, threadRef);

        lock (_gate)
        {
            _connections.Add(connection);
        }

        return connection;
    }

    public void Disconnect(Connection connection)
    {
        lock (_gate)
        {
            connection.Connected = false;
            _connections.Remove(connection);
        }
    }

    public void DisconnectAll()
    {
        lock (_gate)
        {
            foreach (Connection connection in _connections)
                connection.Connected = false;

            _connections.Clear();
            _pending.Clear();
        }
    }

    public int ConnectionCount
    {
        get
        {
            lock (_gate)
            {
                return _connections.Count;
            }
        }
    }

    /// <summary>Records a firing to be dispatched later. Does not enter Luau.</summary>
    public void Queue(params object?[] arguments)
    {
        lock (_gate)
        {
            if (_connections.Count == 0)
                return; // nothing is listening; do not accumulate

            _pending.Enqueue(arguments);
        }

        Queued?.Invoke(this);
    }

    /// <summary>
    /// Takes everything queued and pairs it with the handlers that should receive it.
    /// One-shot connections are removed as they are taken.
    /// </summary>
    public List<PendingFire> TakePending()
    {
        var result = new List<PendingFire>();

        lock (_gate)
        {
            while (_pending.Count > 0)
            {
                IReadOnlyList<object?> arguments = _pending.Dequeue();

                foreach (Connection connection in _connections.ToArray())
                {
                    if (!connection.Connected || !connection.Enabled)
                        continue;

                    result.Add(new PendingFire(connection.HandlerRef, arguments, connection.Once));

                    if (connection.Once)
                    {
                        connection.Connected = false;
                        _connections.Remove(connection);
                    }
                }
            }
        }

        return result;
    }

    public IReadOnlyList<Connection> Snapshot()
    {
        lock (_gate)
        {
            return _connections.ToArray();
        }
    }
}
