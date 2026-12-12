using System;
using System.IO;
using System.Threading;
using Calluna.DI;
using Newtonsoft.Json;
using SQLite;
using UnityEngine;

namespace Calluna.Persistence
{
    /// <summary>
    /// A <see cref="SaveLoader"/> backed by a local SQLite database.
    /// Each key-value pair is stored as a separate row, so only the rows that change
    /// need to be written on each save — unlike the file-based backend which rewrites
    /// the entire file every time.
    /// <para>
    /// Uses sqlite-net (MIT) included as source, and the native sqlite3 library.
    /// On Windows the native <c>sqlite3.dll</c> is bundled with this package.
    /// On macOS, Linux, iOS, and Android, sqlite3 is a system library — nothing extra to install.
    /// </para>
    /// <para>
    /// The connection is opened on first use and closed by <see cref="Clean"/>. Operations after
    /// <see cref="Clean"/> - e.g. a final save that the DI cleanup runs after this loader's cleanup,
    /// since that order isn't guaranteed - still work, but on a short-lived connection that is closed
    /// right away, so no connection is left open after the loader was cleaned up.
    /// </para>
    /// <para>
    /// Thread-safe: one operation runs at a time, and a batch (the transaction of a save) keeps the
    /// others out until it's committed or rolled back. A <see cref="Load{T}"/> on the main thread
    /// therefore waits for a background save to finish instead of reading into its open transaction.
    /// </para>
    /// <para><b>Platform note:</b> WebGL is not supported.</para>
    /// </summary>
    public class SqliteSaveLoader : SaveLoader, IBatchableSaveLoader, IArchivableSaveLoader, Injectable, Cleanable
    {
        [Table("entries")]
        private class Entry
        {
            [PrimaryKey, Column("key")]
            public string Key { get; set; }

            [Column("value")]
            public string Value { get; set; }
        }

        public event Action OnClear;

        private JsonSerializer _serializer;
        private string _path;
        private SqliteSynchronousMode _synchronous;
        private bool _fullMutex;
        private SQLiteConnection _connection;
        private bool _isCleaned;
        // A batch begun after Clean() runs on its own connection, closed when the batch ends.
        private SQLiteConnection _batchConnection;

        // One operation at a time on the connection - held from BeginBatch until CommitBatch/RollbackBatch
        // (reentrant for the operations inside the batch), and by Clean(), Clear() and Archive() while they
        // close the connection and touch the files. Without it:
        // - DI cleanup order (which is not guaranteed) can close the connection while a background
        //   GameDataWriter.SaveAsync() write is still using it ("bad parameter or other API misuse");
        // - an operation of another thread runs inside the open transaction of a background save - its write
        //   is rolled back with it, or committed although the caller never asked for a batch;
        // - an operation reopens the database between Archive() closing it and moving its files.
        // Until 1.12 a ReaderWriterLockSlim that let operations and batches run concurrently.
        // Internal (rather than private) so tests can hold/release it directly to deterministically
        // simulate an in-flight operation, the same way BlockingSaveLoader does in GameDataWriterTests.
        internal readonly object _connectionLock = new object();

        public void Inject(Resolver resolver)
        {
            _serializer = resolver.Resolve<JsonSerializer>();
            Arguments arguments = resolver.Resolve<Arguments>();
            _path = Path.Combine(Application.persistentDataPath, arguments.FileName);
            _synchronous = arguments.Synchronous;
            _fullMutex = arguments.FullMutex;
        }

        // Internal (not a const/readonly) so tests can shrink it to keep the timeout test fast.
        internal static TimeSpan CleanLockTimeout = TimeSpan.FromSeconds(5);

        /// <summary>
        /// Closes the SQLite connection. Called automatically by the Calluna.DI system during cleanup.
        /// Later operations run on short-lived connections (see the class remarks).
        /// </summary>
        public void Clean()
        {
            // Waits for any in-flight operation (including a background SaveAsync write) to
            // finish before closing. Bounded so a stuck disk op can't hang the app on quit
            // forever - if that happens the connection is force-closed anyway and a warning
            // is logged, since leaving quit unable to complete is worse than a rare misuse error.
            bool acquired = Monitor.TryEnter(_connectionLock, CleanLockTimeout);
            try
            {
                if (!acquired)
                    Debug.LogWarning(
                        "SqliteSaveLoader.Clean: timed out waiting for in-flight operations to " +
                        "finish. Closing the connection anyway.");
                _connection?.Close();
                _connection = null;
                _isCleaned = true;
            }
            finally
            {
                if (acquired)
                    Monitor.Exit(_connectionLock);
            }
        }

        public bool Has(string id)
        {
            lock (_connectionLock)
            {
                // Don't create the database just to answer that it has no data.
                if (_connection == null && _batchConnection == null && !File.Exists(_path))
                    return false;
                return Run(connection => connection.Find<Entry>(id) != null);
            }
        }

        public T Load<T>(string id, T defaultValue = default)
        {
            Entry entry = RunLocked(connection => connection.Find<Entry>(id));
            if (entry == null)
                return defaultValue;
            try
            {
                return _serializer.Deserialize<T>(entry.Value);
            }
            catch (JsonReaderException e)
            {
                throw new UnreadableDataException($"The entry '{id}' in '{_path}' isn't valid JSON.", e);
            }
        }

        public void Save<T>(string id, T value)
        {
            string json = _serializer.Serialize(value);
            RunLocked(connection => connection.InsertOrReplace(new Entry { Key = id, Value = json }));
        }

        public void Delete(string id)
        {
            RunLocked(connection => connection.Delete<Entry>(id));
        }

        void IBatchableSaveLoader.BeginBatch()
        {
            // Held until CommitBatch/RollbackBatch - see _connectionLock.
            Monitor.Enter(_connectionLock);
            try
            {
                if (_isCleaned)
                {
                    _batchConnection = OpenConnection();
                    _batchConnection.BeginTransaction();
                }
                else
                {
                    Connection.BeginTransaction();
                }
            }
            catch
            {
                CloseBatchConnection();
                Monitor.Exit(_connectionLock);
                throw;
            }
        }

        void IBatchableSaveLoader.CommitBatch()
        {
            if (!Monitor.IsEntered(_connectionLock))
                throw new InvalidOperationException("CommitBatch without a batch begun on this thread.");
            try
            {
                (_batchConnection ?? Connection).Commit();
            }
            finally
            {
                EndBatch();
            }
        }

        void IBatchableSaveLoader.RollbackBatch()
        {
            // A CommitBatch that threw already ended the batch (sqlite-net rolls a failed commit back) -
            // by now the connection may be running another thread's batch.
            if (!Monitor.IsEntered(_connectionLock))
                return;
            try
            {
                (_batchConnection ?? Connection).Rollback();
            }
            finally
            {
                EndBatch();
            }
        }

        /// <exception cref="TimeoutException">An operation didn't finish in time - nothing was deleted.</exception>
        public void Clear()
        {
            RunWithClosedConnection("Clear", () => DeleteDatabaseFiles(_path));
            OnClear?.Invoke();
        }

        /// <exception cref="TimeoutException">An operation didn't finish in time - nothing was moved.</exception>
        void IArchivableSaveLoader.Archive(string suffix)
        {
            RunWithClosedConnection("Archive", () =>
            {
                // Closing the last connection checkpoints the WAL, but a crashed session may have left
                // -wal/-shm files - they belong to the archived database.
                foreach (string file in new[] { _path, _path + "-wal", _path + "-shm" })
                {
                    if (File.Exists(file))
                        File.Move(file, InsertSuffix(file, suffix));
                }
            });
        }

        // "Save.db-wal" + ".x" => "Save.db.x-wal", so the archived journal still sits next to its database.
        private string InsertSuffix(string file, string suffix) => _path + suffix + file.Substring(_path.Length);

        // -----------------------------------------------------------------------
        // Private
        // -----------------------------------------------------------------------

        // Lazy-open: the connection is created on first use so that
        // Application.persistentDataPath is always ready when accessed.
        private SQLiteConnection Connection => _connection ??= OpenConnection();

        private TResult RunLocked<TResult>(Func<SQLiteConnection, TResult> operation)
        {
            lock (_connectionLock)
                return Run(operation);
        }

        // Must be called with the lock held.
        private TResult Run<TResult>(Func<SQLiteConnection, TResult> operation)
        {
            try
            {
                if (_batchConnection != null)
                    return operation(_batchConnection);
                if (!_isCleaned)
                    return operation(Connection);
                using SQLiteConnection shortLived = OpenConnection();
                return operation(shortLived);
            }
            // Only a broken database - not a busy/locked one or denied access, which may pass.
            catch (SQLiteException e) when (e.Result is SQLite3.Result.Corrupt or SQLite3.Result.NonDBFile)
            {
                throw new UnreadableDataException($"'{_path}' is corrupt ({e.Result}).", e);
            }
        }

        private void EndBatch()
        {
            CloseBatchConnection();
            Monitor.Exit(_connectionLock);
        }

        private void CloseBatchConnection()
        {
            _batchConnection?.Close();
            _batchConnection = null;
        }

        // Closes the connection and runs the file operation while no other operation can reopen the
        // database. Unlike Clean() it gives up when an operation doesn't finish in time: moving or deleting
        // the files of a database that is still being written would lose or corrupt data.
        private void RunWithClosedConnection(string name, Action fileOperation)
        {
            if (!Monitor.TryEnter(_connectionLock, CleanLockTimeout))
                throw new TimeoutException(
                    $"SqliteSaveLoader.{name}: timed out waiting for in-flight operations to finish. " +
                    $"'{_path}' was left unchanged.");
            try
            {
                if (_batchConnection != null || _connection is { IsInTransaction: true })
                    throw new InvalidOperationException($"SqliteSaveLoader.{name} can't run inside a batch.");
                _connection?.Close();
                _connection = null;
                fileOperation();
            }
            finally
            {
                Monitor.Exit(_connectionLock);
            }
        }

        private SQLiteConnection OpenConnection()
        {
            SQLiteOpenFlags flags = SQLiteOpenFlags.ReadWrite | SQLiteOpenFlags.Create;
            if (_fullMutex)
                flags |= SQLiteOpenFlags.FullMutex;

            SQLiteConnection conn = new SQLiteConnection(_path, flags);
            try
            {
                // WAL mode avoids a rollback journal file and per-write fsync, giving significantly
                // better write throughput for the many small writes produced by per-key saves.
                conn.ExecuteScalar<string>("PRAGMA journal_mode=WAL;");

                // See SqliteSynchronousMode. Default sets nothing: SQLite's own default (FULL).
                if (_synchronous == SqliteSynchronousMode.Normal)
                    conn.ExecuteScalar<string>("PRAGMA synchronous=NORMAL;");
                else if (_synchronous == SqliteSynchronousMode.Off)
                    conn.ExecuteScalar<string>("PRAGMA synchronous=OFF;");

                conn.CreateTable<Entry>();
                return conn;
            }
            catch
            {
                // E.g. not a database: the file mustn't stay open until the GC finalizes the connection -
                // keeping it aside (ArchiveStoredData) moves it right after.
                conn.Close();
                throw;
            }
        }

        private static void DeleteDatabaseFiles(string path)
        {
            // SQLite may create -wal and -shm journal files alongside the main database.
            if (File.Exists(path)) File.Delete(path);
            if (File.Exists(path + "-wal")) File.Delete(path + "-wal");
            if (File.Exists(path + "-shm")) File.Delete(path + "-shm");
        }

        internal class Arguments
        {
            public string FileName;

            /// <summary>
            /// When <c>true</c>, opens the connection with <c>SQLITE_OPEN_FULLMUTEX</c> so it
            /// is safe to use from multiple threads. Required when async saves are enabled.
            /// </summary>
            public bool FullMutex;

            /// <summary>See <see cref="SqliteSynchronousMode"/>.</summary>
            public SqliteSynchronousMode Synchronous;
        }
    }
}
