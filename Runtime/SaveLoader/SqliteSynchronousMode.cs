namespace Calluna.Persistence
{
    /// <summary>
    /// How often <see cref="SqliteSaveLoader"/> lets SQLite sync its writes to disk
    /// (<c>PRAGMA synchronous</c>). The database runs in WAL mode; an application crash never loses
    /// committed data in any mode.
    /// </summary>
    public enum SqliteSynchronousMode
    {
        /// <summary>SQLite's default (FULL): every commit is synced. Survives an OS crash or power loss
        /// without losing a commit; about 2 ms per transaction.</summary>
        Default = 0,

        /// <summary>Synced only when the WAL is checkpointed. An OS crash or power loss may lose the last
        /// commits, but the database stays consistent. The recommended trade-off for save games.</summary>
        Normal = 1,

        /// <summary>Never synced (about 0.1 ms per transaction). An OS crash or power loss may lose commits
        /// and can corrupt the database.</summary>
        Off = 2,
    }
}
