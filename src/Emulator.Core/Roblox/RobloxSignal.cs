using Emulator.Luau;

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

    /// <summary>The event's own name, without the instance's, which is how an error names it.</summary>
    public string EventName { get; init; } = name;

    /// <summary>
    /// The security level Roblox declares for the event. Reading one is always allowed;
    /// connecting to it is what needs the capability.
    /// </summary>
    public string Security { get; init; } = "None";

    /// <summary>
    /// The instance the event belongs to, for the environment log's path
    /// (<c>game.Players.PlayerAdded</c>). Null for a signal no instance owns, such as
    /// CollectionService's tag signals. Holding it costs nothing: the bridge keeps every
    /// instance for the life of the VM anyway (landmine 10).
    /// </summary>
    public RobloxInstance? Owner { get; init; }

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
        /// <summary>
        /// The handler as a registry reference, or -1 once <see cref="Release"/> has given
        /// it back.
        /// </summary>
        public int HandlerRef { get; private set; } = handlerRef;

        /// <summary>
        /// The thread that called Connect, held as a registry reference.
        /// </summary>
        /// <remarks>
        /// Recorded here because <c>getconnections</c> has to report it and it cannot be
        /// recovered afterwards. -1 when the connection was made by the emulator rather
        /// than by a script.
        /// </remarks>
        public int ThreadRef { get; private set; } = threadRef;

        /// <summary>
        /// The tag of the thread that made the connection, so that <c>checkcaller</c> and the
        /// thread identity are the same inside the handler as they were outside it.
        /// </summary>
        public IntPtr ThreadTag { get; init; }

        /// <summary>
        /// What a <c>Wait</c> does with the arguments, given where they are on the stack
        /// and how many. Null for an ordinary connection, which has a handler instead.
        /// </summary>
        public Action<Lua, int, int>? Waiter { get; init; }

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

        /// <summary>
        /// Gives back the registry references. Safe to call twice: the slots are reused, so
        /// a second release would free whatever had taken them since.
        /// </summary>
        public void Release(Lua L)
        {
            L.Unref(HandlerRef);
            L.Unref(ThreadRef);
            HandlerRef = Lua.NoRef;
            ThreadRef = Lua.NoRef;
        }
    }

    /// <summary>One queued firing: the connection to call and the arguments to pass.</summary>
    public sealed record PendingFire(Connection Connection, IReadOnlyList<object?> Arguments);

    private List<PendingFire> _pending = [];

    public Connection Connect(Connection connection)
    {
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

    /// <summary>
    /// Disconnects everything. Firings already queued are still delivered: they happened
    /// while the connection was live, and <c>Destroying</c> is always one of them.
    /// </summary>
    public void DisconnectAll()
    {
        lock (_gate)
        {
            foreach (Connection connection in _connections)
                connection.Connected = false;

            _connections.Clear();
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
    /// <remarks>
    /// Paired with its connections now rather than at dispatch, so a connection receives
    /// what fired while it was connected and nothing from before or after. One-shot
    /// connections are removed here for the same reason: this is their one firing.
    /// </remarks>
    public void Queue(params object?[] arguments)
    {
        lock (_gate)
        {
            if (_connections.Count == 0)
                return; // nothing is listening; do not accumulate

            foreach (Connection connection in _connections.ToArray())
            {
                if (!connection.Enabled)
                    continue;

                _pending.Add(new PendingFire(connection, arguments));

                if (connection.Once)
                {
                    connection.Connected = false;
                    _connections.Remove(connection);
                }
            }
        }

        Queued?.Invoke(this);
    }

    /// <summary>Takes everything queued since the last call.</summary>
    public List<PendingFire> TakePending()
    {
        lock (_gate)
        {
            List<PendingFire> taken = _pending;
            _pending = [];
            return taken;
        }
    }

    public IReadOnlyList<Connection> Snapshot()
    {
        lock (_gate)
        {
            return _connections.ToArray();
        }
    }
}
