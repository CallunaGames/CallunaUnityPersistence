using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Calluna.DI;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace Calluna.Persistence
{
    /// <summary>
    /// Handles all write operations for <see cref="GameDataPersistence"/>: synchronous commits,
    /// async background writes, and the pending-write flush used during DI cleanup.
    /// <para>
    /// Extracted from <see cref="GameDataPersistence"/> so that load orchestration and write
    /// mechanics live in separate classes.
    /// </para>
    /// </summary>
    internal class GameDataWriter : Injectable
    {
        private SaveLoader _saveLoader;
        private string _gameDataId;
        private int _currentVersion;

        private readonly object _writeLock = new object();
        private Task<SaveResult> _pendingWrite;
        private List<(string Id, JToken Data)> _pendingSnapshot;
        // Whether the background write still picks up a queued snapshot. Not the task's IsCompleted: the
        // task is still running for a moment after it found nothing queued, and a snapshot queued in that
        // moment would never be written.
        private bool _writeInProgress;
        private bool _mainThreadFallbackWarningLogged;

        /// <summary>
        /// Called with the result of every write <see cref="SaveAsync"/> carries out - on the thread that
        /// wrote, i.e. possibly a background thread.
        /// </summary>
        internal Action<SaveResult> OnWriteCompleted;

        private bool RequiresMainThread =>
            _saveLoader is IMainThreadSaveLoader ||
            Application.platform == RuntimePlatform.WebGLPlayer;

        void Injectable.Inject(Resolver resolver)
        {
            _saveLoader = resolver.Resolve<SaveLoader>();
            Arguments arguments = resolver.Resolve<Arguments>();
            _gameDataId = arguments.GameDataId;
            _currentVersion = arguments.CurrentVersion;
        }

        /// <summary>
        /// Writes a serialized snapshot to the underlying <see cref="SaveLoader"/> on the
        /// calling thread. Wraps all writes in a single batch transaction when the backend
        /// supports it so that only one disk sync is needed per save round.
        /// </summary>
        internal void CommitToStorage(List<(string Id, JToken Data)> toWrite) =>
            Commit(toWrite, null, _currentVersion);

        /// <summary>
        /// Writes <paramref name="toWrite"/>, deletes <paramref name="toDelete"/> and stores
        /// <paramref name="version"/> as the save version - in a single batch when the backend
        /// supports it, so either all of it is stored or (on failure) nothing.
        /// </summary>
        internal void Commit(IReadOnlyCollection<(string Id, JToken Data)> toWrite,
            IReadOnlyCollection<string> toDelete, int version)
        {
            if (_saveLoader is IBatchableSaveLoader batchable)
            {
                batchable.BeginBatch();
                try
                {
                    WriteEntries(toWrite, toDelete, version);
                    batchable.CommitBatch();
                }
                catch
                {
                    batchable.RollbackBatch();
                    throw;
                }
            }
            else
            {
                WriteEntries(toWrite, toDelete, version);
            }
        }

        /// <summary>
        /// Dispatches a pre-serialized snapshot to a background thread. If the backend requires
        /// main-thread access (e.g. <see cref="PlayerPrefsSaveLoader"/>) or the platform does not
        /// support background threads (WebGL), falls back to a synchronous write with a one-time
        /// warning.
        /// </summary>
        internal Task<SaveResult> SaveAsync(List<(string Id, JToken Data)> snapshot)
        {
            if (RequiresMainThread)
            {
                if (!_mainThreadFallbackWarningLogged)
                {
                    Debug.LogWarning(
                        "GameDataPersistence.SaveAsync: the active SaveLoader requires main-thread " +
                        "access. Falling back to a synchronous write. This warning is logged once.");
                    _mainThreadFallbackWarningLogged = true;
                }

                return Task.FromResult(Write(snapshot));
            }

            // "Latest wins" concurrency policy: if a write is in progress, store this snapshot
            // so it is committed immediately after the current write completes, replacing any
            // previously queued snapshot.
            lock (_writeLock)
            {
                if (_writeInProgress)
                {
                    _pendingSnapshot = snapshot;
                    return _pendingWrite;
                }

                _writeInProgress = true;
                _pendingWrite = Task.Run(() => WriteSnapshotBackground(snapshot));
                return _pendingWrite;
            }
        }

        /// <summary>
        /// Blocks the calling thread until any in-progress background write completes.
        /// </summary>
        internal void FlushPendingWrite()
        {
            Task pending;
            lock (_writeLock)
            {
                pending = _pendingWrite;
            }
            pending?.GetAwaiter().GetResult();
        }

        // -----------------------------------------------------------------------
        // Private
        // -----------------------------------------------------------------------

        private void WriteEntries(IReadOnlyCollection<(string Id, JToken Data)> toWrite,
            IReadOnlyCollection<string> toDelete, int version)
        {
            if (toWrite != null)
                foreach ((string id, JToken data) in toWrite)
                    _saveLoader.Save(id, data);
            if (toDelete != null)
                foreach (string id in toDelete)
                    _saveLoader.Delete(id);
            _saveLoader.Save(GameDataPersistence.VersionKey, version);
        }

        // Returns the result of the last write - a caller whose snapshot was queued behind a running write
        // gets the result of its own snapshot (or of a newer one that replaced it).
        private SaveResult WriteSnapshotBackground(List<(string Id, JToken Data)> snapshot)
        {
            while (true)
            {
                SaveResult result;
                try
                {
                    result = Write(snapshot);
                }
                catch
                {
                    // Write reports failures as a result; only OnWriteCompleted can throw here. Later
                    // saves must still start a write of their own.
                    lock (_writeLock)
                        _writeInProgress = false;
                    throw;
                }

                // If a newer snapshot arrived while we were writing, commit it now.
                lock (_writeLock)
                {
                    snapshot = _pendingSnapshot;
                    _pendingSnapshot = null;
                    if (snapshot == null)
                    {
                        _writeInProgress = false;
                        return result;
                    }
                }
            }
        }

        private SaveResult Write(List<(string Id, JToken Data)> snapshot)
        {
            SaveResult result;
            try
            {
                CommitToStorage(snapshot);
                result = SaveResult.Saved();
            }
            catch (Exception e)
            {
                Debug.LogError($"SaveAsync failed for game data '{_gameDataId}'");
                Debug.LogException(e);
                result = SaveResult.Failed($"Writing game data '{_gameDataId}' failed", e);
            }
            OnWriteCompleted?.Invoke(result);
            return result;
        }

        internal class Arguments
        {
            public string GameDataId;
            public int CurrentVersion;
        }
    }
}
