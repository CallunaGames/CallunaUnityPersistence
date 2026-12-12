using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Calluna.DI;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace Calluna.Persistence
{
    public class GameDataPersistence : Injectable, Initializable, QuitHandler
    {
        public ReadonlyObservable<bool> LoadingFailed => _loadFailed;
        public ReadonlyObservable<bool> DataWasReset => _dataWasReset;

        /// <summary>
        /// Raised on the main thread when a <see cref="Save"/> or <see cref="SaveAsync"/> failed - also for
        /// a background write nobody awaits. Not raised for skipped saves.
        /// </summary>
        public event Action<SaveResult> OnSaveFailed;

        /// <summary>Failed saves since the last successful one (main thread; skipped saves don't count).</summary>
        public int ConsecutiveSaveFailures { get; private set; }

        /// <summary>The result of the last save that was carried out (saved or failed).</summary>
        public SaveResult? LastSaveResult { get; private set; }

        /// <summary>
        /// Reserved key used to store the save data version in the underlying SaveLoader.
        /// Do not use this string as a DataSaveLoader.DataId.
        /// </summary>
        internal const string VersionKey = "__version__";

        // Only relevant when migrating pre-v1.6 save files that used the legacy single-blob format.
        private const int CurrentGameDataStructureVersion = 1;

        private int minSupportedVersion => _arguments.MinSupportedVersion;
        private int currentVersion => _arguments.CurrentVersion;

        private Arguments _arguments;
        private SaveLoader _saveLoader;
        private JsonSerializer _serializer;
        private GameDataWriter _writer;

        private Dictionary<string, IDataSaveLoader> _saveLoaders = new Dictionary<string, IDataSaveLoader>();
        private List<IGameDataMigrator> _migrators;
        private List<GameDataStructureMigrationStep> _structureSteps;
        private readonly Observable<bool> _loadFailed = new Observable<bool>(false);
        private readonly Observable<bool> _dataWasReset = new Observable<bool>(false);

        // Set when stored data below MinSupportedVersion was reset: the next saves then write every
        // loader, dirty or not. Otherwise a loader with dirty tracking would keep its stale stored
        // data, which the new version key would then declare current. Cleared by the next
        // successful Save().
        private bool _saveAllLoaders;

        // Whether the running Load() reset the data to defaults (too old, or unreadable and kept aside).
        private bool _resetDuringLoad;

        // Suffix label of stored data that Reset Unreadable Data kept aside.
        private const string UnreadableDataLabel = "unreadable";

        // Null when backups are disabled.
        private GameDataBackupStore _backups;
        // Set by RestoreBackup: the loaded (possibly broken) state must not be saved over the restored
        // data. Cleared by the next Load().
        private bool _backupRestored;

        // Results of background writes are handed to the main thread, so OnSaveFailed runs there.
        private SynchronizationContext _mainThreadContext;
        private int _mainThreadId;

        void Initializable.Initialize()
        {
            _loadFailed.Value = false;
            _dataWasReset.Value = false;
        }

        void Injectable.Inject(Resolver resolver)
        {
            _arguments = resolver.Resolve<Arguments>();
            _saveLoader = resolver.Resolve<SaveLoader>();
            _serializer = resolver.Resolve<JsonSerializer>();
            _writer = resolver.Resolve<GameDataWriter>();
            _writer.OnWriteCompleted = ReportFromAnyThread;
            _mainThreadContext = SynchronizationContext.Current;
            _mainThreadId = Thread.CurrentThread.ManagedThreadId;
            _backups = _arguments.Backups != null ? new GameDataBackupStore(_arguments.Backups) : null;

            // Structure migration steps are only used when reading the legacy single-blob format
            // produced by versions prior to v1.6. Add a new step here if the blob schema changes.
            _structureSteps = new List<GameDataStructureMigrationStep>
            {
                new GameDataStructureMigration_v0Tov1(_serializer),
            };
            _structureSteps.Sort((a, b) => a.TargetVersion.CompareTo(b.TargetVersion));
        }

        /// <summary>The outcome of the last <see cref="Load"/>, including what failed.</summary>
        public GameDataLoadResult LastLoadResult { get; private set; } = GameDataLoadResult.NotLoaded;

        /// <summary>
        /// Loads the saved GameData. Uses the default value of each DataSaveLoader if no data is found.
        /// Resets data if the stored version is below MinSupportedVersion.
        /// On first load after upgrading from v1.5 or earlier, automatically migrates the legacy
        /// single-blob format to the new per-key format transparently.
        /// <para>
        /// Loading fails - <see cref="LoadingFailed"/> becomes true and <see cref="LastLoadResult"/>
        /// tells why - if the data can't be read, was saved by a newer game version (above
        /// CurrentVersion), a migrator throws or any DataSaveLoader throws. All DataSaveLoaders are
        /// still tried, so every failed one is reported. A failed load writes nothing: migrated data is
        /// only stored once every DataSaveLoader has loaded it.
        /// </para>
        /// <para>
        /// While the stored data is the one that failed, saving stays blocked - a save would overwrite it.
        /// A later successful <see cref="Load"/> (e.g. after <see cref="RestoreBackup"/> or
        /// <see cref="ArchiveStoredData"/>) clears <see cref="LoadingFailed"/> again.
        /// </para>
        /// <para>
        /// With <c>Reset Unreadable Data</c> (see <see cref="GameDataInstaller"/>) broken data - the
        /// SaveLoader throws <see cref="UnreadableDataException"/>, or a migrator or DataSaveLoader throws -
        /// is kept aside as <c>&lt;file&gt;.unreadable-&lt;time&gt;</c> and every DataSaveLoader gets its
        /// default instead: the load succeeds, <see cref="DataWasReset"/> becomes true and
        /// <see cref="GameDataLoadResult.RecoveredFrom"/> tells what failed. Other storage errors (e.g. a
        /// locked file), data of a newer game version and an invalid setup still fail.
        /// </para>
        /// </summary>
        public void Load()
        {
            _backupRestored = false;
            GameDataLoadResult result = LoadData();
            if (!result.Succeeded && CanResetUnreadableData(result))
                result = ResetUnreadableData(result);

            LastLoadResult = result;
            _loadFailed.Value = !result.Succeeded;
            _dataWasReset.Value = _resetDuringLoad;
            if (result.Succeeded)
                return;

            Debug.LogError($"Failed to load game data '{_arguments.GameDataId}': {result}");
            foreach (Exception exception in result.Exceptions)
                Debug.LogException(exception);
        }

        /// <summary>
        /// Saves the data of all dirty DataSaveLoaders synchronously on the calling thread. Never throws:
        /// a failure is logged, returned and raised as <see cref="OnSaveFailed"/>.
        /// Loaders that report <c>IsDirty == false</c> are skipped.
        /// After a successful write all loaders are marked clean.
        /// <para>
        /// Waits for a background write started by <see cref="SaveAsync"/> first - otherwise that
        /// write, holding an older snapshot, could finish after this one and overwrite newer data.
        /// </para>
        /// </summary>
        public SaveResult Save()
        {
            if (_loadFailed.Value)
            {
                Debug.LogError("Save was aborted since loading of the GameData failed initially");
                return SaveResult.Skipped("Loading the game data failed");
            }
            if (IsBlockedByRestore("Save"))
                return SaveResult.Skipped("A backup was restored");

            SaveResult result;
            try
            {
                _writer.FlushPendingWrite();
                List<(string Id, JToken Data)> snapshot = SerializeDirtyLoaders();
                _writer.CommitToStorage(snapshot);

                foreach (IDataSaveLoader saveLoader in _saveLoaders.Values)
                    saveLoader.MarkClean();
                _saveAllLoaders = false;
                result = SaveResult.Saved();
            }
            catch (Exception e)
            {
                Debug.LogError($"Failed to save game data '{_arguments.GameDataId}'");
                Debug.LogException(e);
                result = SaveResult.Failed($"Saving game data '{_arguments.GameDataId}' failed", e);
            }
            ReportFromAnyThread(result);
            return result;
        }

        /// <summary>
        /// Saves data from all dirty DataSaveLoaders. Serialization runs on the calling thread
        /// (main thread) so that live game state is captured safely. The write to storage is
        /// dispatched to a background thread so the caller is not blocked by I/O.
        /// <para>
        /// If the underlying <see cref="SaveLoader"/> requires main-thread access (e.g.
        /// <see cref="PlayerPrefsSaveLoader"/>) or the platform does not support background
        /// threads (WebGL), this method falls back to a synchronous write and logs a one-time
        /// warning.
        /// </para>
        /// <para>
        /// <b>Dirty flags are not cleared</b> after an async save. Call <see cref="Save"/> to
        /// clear them — this happens automatically on DI cleanup when <c>Save Data On Clean</c>
        /// is enabled in <see cref="GameDataInstaller"/>.
        /// </para>
        /// </summary>
        /// <returns>
        /// A task with the <see cref="SaveResult"/> that completes when the write finishes; it never
        /// faults. Fire-and-forget is safe - a failure is also raised as <see cref="OnSaveFailed"/>.
        /// When a write is already running, the snapshot is written right after it (a newer one replaces
        /// it) and the task reports that write.
        /// </returns>
        public Task<SaveResult> SaveAsync()
        {
            if (_loadFailed.Value)
            {
                Debug.LogError("SaveAsync was aborted since loading of the GameData failed initially");
                return Task.FromResult(SaveResult.Skipped("Loading the game data failed"));
            }
            if (IsBlockedByRestore("SaveAsync"))
                return Task.FromResult(SaveResult.Skipped("A backup was restored"));

            List<(string Id, JToken Data)> snapshot;
            try
            {
                snapshot = SerializeDirtyLoaders();
            }
            catch (Exception e)
            {
                Debug.LogError($"Failed to serialize game data '{_arguments.GameDataId}'");
                Debug.LogException(e);
                SaveResult failed = SaveResult.Failed($"Serializing game data '{_arguments.GameDataId}' failed", e);
                ReportFromAnyThread(failed);
                return Task.FromResult(failed);
            }

            return _writer.SaveAsync(snapshot);
        }

        // Writes report from the thread they ran on; the state and the event are updated on the main thread.
        private void ReportFromAnyThread(SaveResult result)
        {
            if (_mainThreadContext == null || Thread.CurrentThread.ManagedThreadId == _mainThreadId)
                Report(result);
            else
                _mainThreadContext.Post(_ => Report(result), null);
        }

        private void Report(SaveResult result)
        {
            LastSaveResult = result;
            if (result.Succeeded)
            {
                ConsecutiveSaveFailures = 0;
                return;
            }
            ConsecutiveSaveFailures++;
            try
            {
                OnSaveFailed?.Invoke(result);
            }
            catch (Exception e)
            {
                Debug.LogException(e);
            }
        }

        /// <summary>
        /// Blocks the calling thread until any in-progress background write - a <see cref="SaveAsync"/>
        /// or a backup - completes. <see cref="Save"/> and <see cref="OverrideSave"/> call it first; on
        /// quit <see cref="HandleQuit"/> does, so the process doesn't end in the middle of a write.
        /// </summary>
        public void FlushPendingWrite()
        {
            _writer.FlushPendingWrite();
            _backups?.FlushPendingWrite();
        }

        /// <summary>
        /// Waits for running background writes when the application quits. Doesn't save by itself -
        /// whether to save is the game's decision (e.g. not after a failed load); a game that saves
        /// on quit does so in its own <see cref="QuitHandler"/>, in any order relative to this one.
        /// </summary>
        void QuitHandler.HandleQuit() => FlushPendingWrite();

        /// <summary>
        /// The backups that can be restored - save versions from MinSupportedVersion up to the current
        /// one - newest first. Empty if backups are disabled.
        /// </summary>
        public IReadOnlyList<GameDataBackup> GetBackups()
        {
            if (_backups == null)
                return Array.Empty<GameDataBackup>();
            return _backups.List()
                .Where(backup => backup.SaveVersion >= minSupportedVersion && backup.SaveVersion <= currentVersion)
                .ToList();
        }

        /// <summary>
        /// Backs up the current state of the game data while the game runs - <see cref="Load"/> only backs
        /// up what it loaded, so without this a long session has no backup of its progress. Call it on the
        /// main thread, e.g. every half hour.
        /// <para>
        /// Only a state that can be loaded again is backed up: every DataSaveLoader is serialized (dirty or
        /// not) and asked to <see cref="IDataSaveLoader.Verify"/> its data - a
        /// <see cref="DataSaveLoader{TData}"/> deserializes it, as loading would. Both run on the calling
        /// thread and take about as long as a save and a load of all data. The file is then written on
        /// a background thread and read back before it counts as a backup.
        /// </para>
        /// </summary>
        /// <returns>
        /// A task telling whether the backup was created; it never faults. False - with a logged warning or
        /// error - if backups are disabled, the game data isn't loaded (or failed to, or a backup was
        /// restored), a DataSaveLoader fails to serialize or verify, or the file can't be written.
        /// </returns>
        public Task<bool> CreateBackupAsync()
        {
            if (_backups == null)
            {
                Debug.LogWarning($"No backup of game data '{_arguments.GameDataId}': backups are disabled.");
                return Task.FromResult(false);
            }
            if (ReferenceEquals(LastLoadResult, GameDataLoadResult.NotLoaded) || !LastLoadResult.Succeeded ||
                _loadFailed.Value || _backupRestored)
            {
                Debug.LogWarning(
                    $"No backup of game data '{_arguments.GameDataId}': it isn't loaded, so the state in memory " +
                    "isn't the player's.");
                return Task.FromResult(false);
            }

            Dictionary<string, JToken> data = new Dictionary<string, JToken>(_saveLoaders.Count);
            foreach (IDataSaveLoader saveLoader in _saveLoaders.Values)
            {
                try
                {
                    JToken serialized = saveLoader.GetSerializedData();
                    saveLoader.Verify(serialized);
                    data[saveLoader.DataId] = serialized;
                }
                catch (Exception e)
                {
                    Debug.LogError(
                        $"No backup of game data '{_arguments.GameDataId}': the data of '{saveLoader.DataId}' " +
                        "can't be serialized or wouldn't load again.");
                    Debug.LogException(e);
                    return Task.FromResult(false);
                }
            }
            if (data.Count == 0)
                return Task.FromResult(false);

            try
            {
                return _backups.CreateAsync(new[] { (currentVersion, data) }, currentVersion, Application.version,
                    DateTime.UtcNow);
            }
            catch (Exception e)
            {
                Debug.LogWarning($"Failed to back up game data '{_arguments.GameDataId}': {e}");
                return Task.FromResult(false);
            }
        }

        /// <summary>
        /// Replaces the stored game data with <paramref name="backup"/>. The replaced data is kept next to
        /// the save (e.g. <c>Lofelia.db.before-restore-&lt;time&gt;</c>) where the SaveLoader supports it.
        /// The backup itself stays unchanged, so it can be restored again if loading it fails.
        /// <para>
        /// The data in memory is the replaced one, so saving is blocked until the next <see cref="Load"/>:
        /// reload the game data (e.g. restart the game) right after restoring.
        /// </para>
        /// </summary>
        /// <exception cref="InvalidOperationException">Backups are disabled.</exception>
        /// <exception cref="ArgumentException">The backup's save version can't be loaded by this game version.</exception>
        /// <exception cref="Exception">The backup can't be read or written - the stored data is then unchanged
        /// unless the SaveLoader already kept it aside.</exception>
        public void RestoreBackup(GameDataBackup backup)
        {
            if (_backups == null)
                throw new InvalidOperationException("Game data backups are disabled.");
            if (backup.SaveVersion < minSupportedVersion || backup.SaveVersion > currentVersion)
                throw new ArgumentException(
                    $"{backup} can't be loaded: supported save versions are {minSupportedVersion} to {currentVersion}.",
                    nameof(backup));

            FlushPendingWrite();
            Dictionary<string, JToken> data = _backups.ReadData(backup);

            ArchiveStoredData("before-restore");

            // Data the backup doesn't have must not survive from the replaced save.
            HashSet<string> toDelete = new HashSet<string>(_arguments.SaveLoaders.Select(loader => loader.DataId));
            toDelete.ExceptWith(data.Keys);
            List<(string Id, JToken Data)> entries = data.Select(pair => (pair.Key, pair.Value)).ToList();
            _writer.Commit(entries, toDelete, backup.SaveVersion);
            _backupRestored = true;
            Debug.Log($"Restored game data '{_arguments.GameDataId}' from {backup}.");
        }

        /// <summary>
        /// Saves custom data entries with a specific version. Use with caution!
        /// Each entry in <paramref name="data"/> is stored as its own key in the underlying SaveLoader,
        /// in a single batch. Waits for a background write started by <see cref="SaveAsync"/> first.
        /// </summary>
        public void OverrideSave(Dictionary<string, JToken> data, int version)
        {
            if (_loadFailed.Value)
            {
                Debug.LogError("Override save was aborted since loading of the GameData failed initially");
                return;
            }
            if (IsBlockedByRestore("OverrideSave"))
                return;

            try
            {
                _writer.FlushPendingWrite();
                List<(string Id, JToken Data)> entries = new List<(string, JToken)>(data.Count);
                foreach (KeyValuePair<string, JToken> pair in data)
                    entries.Add((pair.Key, pair.Value));
                _writer.Commit(entries, null, version);
            }
            catch (Exception e)
            {
                Debug.LogError("Failed to perform override save of game data");
                Debug.LogException(e);
            }
        }

        // -----------------------------------------------------------------------
        // Private — serialization
        // -----------------------------------------------------------------------

        /// <summary>
        /// Serializes all dirty DataSaveLoaders into an in-memory snapshot.
        /// Must be called on the main thread. Throws if any serialization fails so that
        /// no partial snapshot is handed to the write phase.
        /// </summary>
        private List<(string Id, JToken Data)> SerializeDirtyLoaders()
        {
            List<(string Id, JToken Data)> result = null;
            foreach (IDataSaveLoader saveLoader in _saveLoaders.Values)
            {
                if (!saveLoader.IsDirty && !_saveAllLoaders) continue;
                JToken serialized = saveLoader.GetSerializedData();
                result ??= new List<(string, JToken)>(_saveLoaders.Count);
                result.Add((saveLoader.DataId, serialized));
            }
            return result;
        }

        // -----------------------------------------------------------------------
        // Private — load helpers
        // -----------------------------------------------------------------------

        private GameDataLoadResult LoadData()
        {
            _saveAllLoaders = false;
            _resetDuringLoad = false;
            try
            {
                InitMigrators();
                BuildSaveLoaderMap();
            }
            catch (Exception e)
            {
                return GameDataLoadResult.Failed(GameDataLoadFailure.Configuration, null, e);
            }

            int? storedVersion = null;
            Dictionary<string, JToken> loadedData;
            try
            {
                MigrateFromLegacyBlobIfNeeded();
                if (_saveLoader.Has(VersionKey))
                    storedVersion = _saveLoader.Load<int>(VersionKey, 0);
                loadedData = storedVersion >= minSupportedVersion
                    ? LoadAllData()
                    : new Dictionary<string, JToken>();
            }
            catch (Exception e)
            {
                return GameDataLoadResult.Failed(GameDataLoadFailure.Storage, storedVersion, e);
            }

            // Data of a newer game version: the loaders would drop what they don't know, and the next
            // save would store the rest under the older version - the newer game would then migrate it again.
            if (storedVersion > currentVersion)
            {
                return GameDataLoadResult.Failed(GameDataLoadFailure.NewerVersion, storedVersion,
                    new InvalidOperationException(
                        $"The stored data has version {storedVersion}, newer than the current version {currentVersion} - " +
                        "it was saved by a newer game version."));
            }

            // No save yet, or one too old to migrate: every loader gets its default.
            if (storedVersion == null || storedVersion < minSupportedVersion)
            {
                if (storedVersion != null)
                {
                    Debug.LogWarning(
                        $"The loaded data version {storedVersion} is below the minimum supported version {minSupportedVersion}. The game data was reset.");
                    _resetDuringLoad = true;
                    _saveAllLoaders = true;
                }
                return DispatchToLoaders(loadedData, storedVersion);
            }

            bool migrate = storedVersion < currentVersion;
            // The state before a migration is the last one the previous game version can load - backed
            // up as well, once the load succeeded.
            Dictionary<string, JToken> beforeMigration = migrate && _backups != null ? DeepClone(loadedData) : null;
            HashSet<string> removedByMigration = null;
            if (migrate)
            {
                try
                {
                    removedByMigration = new HashSet<string>(loadedData.Keys);
                    MigrateData(loadedData, storedVersion.Value);
                    removedByMigration.ExceptWith(loadedData.Keys);
                }
                catch (Exception e)
                {
                    return GameDataLoadResult.Failed(GameDataLoadFailure.Migration, storedVersion, e);
                }
            }

            GameDataLoadResult loaderResult = DispatchToLoaders(loadedData, storedVersion);
            if (!loaderResult.Succeeded)
                return loaderResult;

            if (migrate)
            {
                try
                {
                    // A slice a migrator removed must not stay in storage.
                    List<(string Id, JToken Data)> migrated = new List<(string, JToken)>(loadedData.Count);
                    foreach (KeyValuePair<string, JToken> pair in loadedData)
                        migrated.Add((pair.Key, pair.Value));
                    _writer.Commit(migrated, removedByMigration, currentVersion);
                }
                catch (Exception e)
                {
                    return GameDataLoadResult.Failed(GameDataLoadFailure.Storage, storedVersion, e);
                }
            }

            CreateBackups(loadedData, beforeMigration, storedVersion.Value);
            return GameDataLoadResult.Success(storedVersion);
        }

        // Only after a successful load: the data is known to be loadable. A failed load creates no
        // backup and removes none, so the existing ones stay until a load succeeds again.
        private void CreateBackups(Dictionary<string, JToken> loadedData, Dictionary<string, JToken> beforeMigration,
            int storedVersion)
        {
            // A save with a version but no data loads as a new game - nothing worth restoring, and it
            // would take the place of a backup that is.
            if (_backups == null || loadedData.Count == 0)
                return;
            try
            {
                List<(int, Dictionary<string, JToken>)> backups = new List<(int, Dictionary<string, JToken>)>(2)
                {
                    // Without a migration the data keeps its stored version.
                    (beforeMigration != null ? currentVersion : storedVersion, loadedData)
                };
                if (beforeMigration != null)
                    backups.Add((storedVersion, beforeMigration));
                _backups.CreateAsync(backups, currentVersion, Application.version, DateTime.UtcNow);
            }
            catch (Exception e)
            {
                Debug.LogWarning($"Failed to back up game data '{_arguments.GameDataId}': {e}");
            }
        }

        /// <summary>
        /// Keeps the stored game data aside instead of losing it - e.g. before starting over after a
        /// failed load, so the broken save is still available for support. The data is moved to
        /// <c>&lt;file&gt;.&lt;label&gt;-&lt;time&gt;</c> (e.g. <c>Lofelia.db.before-start-over-20261001_134500</c>);
        /// afterwards the SaveLoader is empty, as after <see cref="SaveLoader.Clear"/> - but without
        /// raising <see cref="SaveLoader.OnClear"/>.
        /// </summary>
        /// <returns>False if the SaveLoader can't keep data aside (e.g. PlayerPrefs) - nothing changed then.</returns>
        public bool ArchiveStoredData(string label)
        {
            if (_saveLoader is not IArchivableSaveLoader archivable)
                return false;
            FlushPendingWrite();
            archivable.Archive($".{label}-{DateTime.Now:yyyyMMdd_HHmmss}");
            return true;
        }

        // Storage failures only when the SaveLoader says the data itself is broken - how the data is stored,
        // and which errors may pass (a locked file, denied access), only the SaveLoader knows. Migration
        // and DataSaveLoader failures are about the data's content.
        private bool CanResetUnreadableData(GameDataLoadResult result)
        {
            if (!_arguments.ResetUnreadableData)
                return false;
            return result.Failure switch
            {
                GameDataLoadFailure.Storage => result.Exceptions.Any(e => e is UnreadableDataException),
                GameDataLoadFailure.Migration or GameDataLoadFailure.DataSaveLoader => true,
                _ => false,
            };
        }

        private GameDataLoadResult ResetUnreadableData(GameDataLoadResult failed)
        {
            try
            {
                // Without a place to keep the data aside, it stays and loading fails.
                if (!ArchiveStoredData(UnreadableDataLabel))
                    return failed;
            }
            catch (Exception e)
            {
                Debug.LogWarning($"Couldn't keep the unreadable game data '{_arguments.GameDataId}' aside: {e}");
                return failed;
            }

            Debug.LogWarning(
                $"Game data '{_arguments.GameDataId}' couldn't be loaded ({failed}: " +
                $"{string.Join("; ", failed.Exceptions.Select(e => $"{e.GetType().Name}: {e.Message}"))}). " +
                $"It was kept aside with the suffix '.{UnreadableDataLabel}-<time>' and reset to defaults.");

            GameDataLoadResult retry = LoadData();
            if (!retry.Succeeded)
                return retry;

            _resetDuringLoad = true;
            // Loaders with dirty tracking must write their defaults into the now empty storage.
            _saveAllLoaders = true;
            return GameDataLoadResult.Recovered(failed);
        }

        private static Dictionary<string, JToken> DeepClone(Dictionary<string, JToken> data) =>
            data.ToDictionary(pair => pair.Key, pair => pair.Value.DeepClone());

        private bool IsBlockedByRestore(string operation)
        {
            if (!_backupRestored)
                return false;
            Debug.LogWarning($"{operation} was skipped: a backup was restored, reload the game data before saving.");
            return true;
        }

        // Tries every loader, so all failures are reported, not only the first.
        private GameDataLoadResult DispatchToLoaders(Dictionary<string, JToken> loadedData, int? storedVersion)
        {
            List<string> failedIds = null;
            List<Exception> exceptions = null;
            foreach (IDataSaveLoader saveLoader in _saveLoaders.Values)
            {
                try
                {
                    if (loadedData.TryGetValue(saveLoader.DataId, out JToken serializedData))
                        saveLoader.Load(serializedData);
                    else
                        saveLoader.LoadDefault();
                }
                catch (Exception e)
                {
                    (failedIds ??= new List<string>()).Add(saveLoader.DataId);
                    (exceptions ??= new List<Exception>()).Add(e);
                }
            }

            return failedIds == null
                ? GameDataLoadResult.Success(storedVersion)
                : new GameDataLoadResult(GameDataLoadFailure.DataSaveLoader, storedVersion, failedIds, exceptions);
        }

        private void BuildSaveLoaderMap()
        {
            _saveLoaders = new Dictionary<string, IDataSaveLoader>(_arguments.SaveLoaders.Count);
            foreach (IDataSaveLoader loader in _arguments.SaveLoaders)
            {
                if (!_saveLoaders.TryAdd(loader.DataId, loader))
                    throw new InvalidOperationException(
                        $"Duplicate DataSaveLoader id '{loader.DataId}'. Each loader must have a unique DataId.");
            }
        }

        private Dictionary<string, JToken> LoadAllData()
        {
            Dictionary<string, JToken> result = new Dictionary<string, JToken>(_saveLoaders.Count);
            foreach (IDataSaveLoader loader in _saveLoaders.Values)
            {
                JToken token = _saveLoader.Load<JToken>(loader.DataId, null);
                if (token != null)
                    result[loader.DataId] = token;
            }
            return result;
        }

        /// <summary>
        /// Detects and converts the legacy single-blob GameData format (used in v1.5 and earlier)
        /// to the new per-key format. Runs at most once per installation — after conversion the
        /// VersionKey is present and this method becomes a fast no-op.
        /// </summary>
        private void MigrateFromLegacyBlobIfNeeded()
        {
            if (_saveLoader.Has(VersionKey))
                return;

            JObject rawData = _saveLoader.Load<JObject>(_arguments.GameDataId, null);
            if (rawData == null)
                return;

            int structureVersion = rawData["StructureVersion"]?.Value<int>() ?? 0;
            GameData data;
            if (structureVersion < CurrentGameDataStructureVersion)
            {
                string json = _serializer.Serialize(rawData);
                foreach (GameDataStructureMigrationStep step in _structureSteps)
                {
                    if (structureVersion < step.TargetVersion && step.TargetVersion <= CurrentGameDataStructureVersion)
                        json = step.Migrate(json);
                }
                data = _serializer.Deserialize<GameData>(json);
            }
            else
            {
                data = _serializer.Deserialize<GameData>(rawData);
            }

            if (data.Entries != null)
            {
                foreach (GameDataEntry entry in data.Entries)
                    _saveLoader.Save(entry.Id, entry.Payload);
            }

            _saveLoader.Save(VersionKey, data.Version);
            _saveLoader.Delete(_arguments.GameDataId);
        }

        private void InitMigrators()
        {
            if (_arguments.Migrators == null || _arguments.Migrators.Count == 0)
            {
                _migrators = new List<IGameDataMigrator>(0);
                return;
            }

            ValidateVersions(_arguments.Migrators);
            _migrators = new List<IGameDataMigrator>(_arguments.Migrators);
            _migrators.Sort((a, b) => a.Version.CompareTo(b.Version));
        }

        private void MigrateData(Dictionary<string, JToken> loadedData, int dataVersion)
        {
            foreach (IGameDataMigrator migrator in _migrators)
            {
                if (dataVersion < migrator.Version && migrator.Version <= currentVersion)
                    migrator.Migrate(loadedData);
            }
        }

        private static void ValidateVersions(IReadOnlyList<IGameDataMigrator> migrators)
        {
            HashSet<int> versions = new HashSet<int>(migrators.Count);
            foreach (IGameDataMigrator migrator in migrators)
            {
                if (migrator.Version <= 0)
                    throw new ArgumentException("Game data migrator version is invalid. It must be greater than 0.");
                if (!versions.Add(migrator.Version))
                    throw new ArgumentException("Game data migrator has already been registered with version " +
                                                migrator.Version);
            }
        }

        internal class Arguments
        {
            /// <summary>
            /// Key used to detect and migrate legacy single-blob save data (v1.5 and earlier).
            /// Must match the value that was configured in GameDataInstaller before upgrading.
            /// </summary>
            public string GameDataId;
            public int MinSupportedVersion;
            public int CurrentVersion;
            public IReadOnlyList<IGameDataMigrator> Migrators;
            public IReadOnlyList<IDataSaveLoader> SaveLoaders;

            /// <summary>Null disables backups.</summary>
            public GameDataBackupStore.Settings Backups;

            /// <summary>See <see cref="GameDataPersistence.Load"/>.</summary>
            public bool ResetUnreadableData;
        }
    }
}
