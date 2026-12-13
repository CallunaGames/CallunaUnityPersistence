## [1.13.0] - 2026-12-13

Requires `com.calluna.core` 1.7.0 and `com.calluna.di` 1.6.0. Consolidates 1.13.0-pre.1 and pre.2, tested in the game (Recording build: load, save, restart, runtime backup, restoring backups, failed restores, a save of a newer version).

### Added
- **Backups at runtime**: `GameDataPersistence.CreateBackupAsync()` backs up the current state while the game runs - `Load()` only backs up what it loaded, so a long session had no backup of its progress. Every `DataSaveLoader` is serialized (dirty or not) and verified first, on the calling thread; returns a `Task<bool>` that never faults.
- `IDataSaveLoader.Verify(JToken)` (default: no check) and `DataSaveLoader.Verify`: checks that data the loader just serialized could be loaded again, without applying it. `DataSaveLoader<TData>` deserializes it as `Load` would. A state that fails is not backed up.
- **Keep Older Backups** (`GameDataInstaller`, on by default): per save version the oldest backup younger than a day, the oldest between a day and a week old and the newest one older than a week are kept in addition to the newest **Backups Per Version** - up to 3 more files per version. With frequent backups the newest ones alone only reach back a short time.
- `SqliteSaveLoaderInstaller` **Synchronous** (`SqliteSynchronousMode`: `Default`, `Normal`, `Off`): `Normal` syncs at WAL checkpoints - an OS crash or power loss may lose the last commits but can't corrupt the database, at nearly the speed of `Off`. Replaces the **Synchronous Off** toggle; scenes and prefabs saved with it keep their setting.

### Changed
- **`SqliteSaveLoader` runs one operation at a time**, and a batch keeps other threads out until it's committed or rolled back. Before, operations ran concurrently on the shared connection: a `Load`/`Save` on the main thread during a background `SaveAsync()` ran inside that save's transaction - a rollback took its write along - and a batch begun after `Clean()` shared its short-lived connection with other threads. A main-thread operation now waits for a running background save (a few ms).
- **`SqliteSaveLoader.Clear()` and `Archive` (`ArchiveStoredData`, `RestoreBackup`) throw `TimeoutException`** when an operation doesn't finish within 5 s, and leave the database untouched. Before, they closed the connection anyway and deleted or moved the files of a database still in use. The files are now moved or deleted before another operation can reopen the database. `Clean()` still closes after the timeout, so quitting can't hang.
- **A backup is read back before it counts**: a file that didn't reach the disk as written is dropped and rotates no older backup away.
- A backup whose data can't be read (readable header, broken or empty `Data`) doesn't count among the kept backups and is not deleted. Before, it took the place of a good one, which rotation then deleted.
- A save with a version but no data (it loads as a new game) is no longer backed up.

### Fixed
- `SaveAsync()`: a snapshot queued in the moment the running background write finished was never written (the write had already checked for queued snapshots, but its task wasn't completed yet). The returned task still completed as saved.

## [1.12.0] - 2026-11-08

Requires `com.calluna.core` 1.7.0 and `com.calluna.di` 1.6.0. Consolidates 1.12.0-pre.1 and pre.2. Makes a second `GameDataPersistence` for settings in a JSON file (cloud-synced) next to the save game safe to use.

### Added
- **Reset Unreadable Data** (`GameDataInstaller`, off by default): broken data is kept aside as `<file>.unreadable-<time>` and every `DataSaveLoader` gets its default, instead of failing the load and blocking every save. Broken means: the SaveLoader throws `UnreadableDataException`, or a migrator or `DataSaveLoader` throws. The load succeeds with `DataWasReset`, and the new `GameDataLoadResult.RecoveredFrom` names the failure. Other storage errors (a locked file, denied access), data of a newer version and configuration errors still fail. For data that is cheap to lose but must never block the game, e.g. settings.
- `UnreadableDataException`: a SaveLoader throws it when the stored data itself is broken, as opposed to a failure that may pass. `PersistentDataPathSaveLoader`: an empty, `null` or invalid JSON file. `SqliteSaveLoader`: a corrupt database, a file that isn't one, an entry that isn't valid JSON. `PlayerPrefsSaveLoader`: an entry that isn't valid JSON. The original exception is the inner exception.
- `PersistentDataPathSaveLoaderInstaller` **Indented**: writes human-readable JSON with the bound `JsonSerializerSettings`.
- `JsonSerializer.Serialize(value, formatting)`: serializes with the bound settings, only the formatting replaced.
- README: *Several GameDataPersistence instances* (own DI scope, own file, Game Data Id and backup folder).

### Changed
- **Stored data of a newer version fails the load** (`GameDataLoadFailure.NewerVersion`, `LoadingFailed`), nothing is written. Before, an older game version loaded it without migration, dropped what it didn't know and saved the rest under its older version - the newer game then migrated it again. Relevant for downgrades, e.g. switching from a beta branch back, or a cloud-synced file shared by two game versions.
- **A successful `Load()` clears `LoadingFailed`** (and sets `DataWasReset` to the outcome of that load). Before, only `Initialize()` cleared it, so a retry after `ArchiveStoredData()` or `RestoreBackup()` within the same context still blocked every save.
- **`PersistentDataPathSaveLoader` writes atomically and keeps no file open.** The content goes to `<file>.tmp`, flushed to disk, which then replaces the file - a crash while writing leaves the previous file. Before, the file was truncated and rewritten in place (a crash left it empty or cut off) and stayed open with read-only sharing until `Clean()`, so other programs couldn't replace it. A write costs about 2-4 ms instead of 0.1 ms for a small file; the open streams (1.1, to save allocations) date from before batched saves.
- **Broken stored data throws `UnreadableDataException`** instead of the backend's own exception (Newtonsoft's for invalid JSON, `SQLiteException` for a corrupt database) - catch that one if you handled those. `PersistentDataPathSaveLoader` also treats an empty file or `null` as broken; before, it was silently read as no data and the next save overwrote it with defaults. A missing file is still no data, and reading no longer creates an empty file.

### Fixed
- `PersistentDataPathSaveLoader` is thread-safe: a `SaveAsync()` write on the background thread no longer races with the main thread (including `Clean()` closing the streams in the middle of a write).
- `SqliteSaveLoader`: a connection that fails to open (e.g. not a database) is closed right away instead of keeping the file open until garbage collection, so the file can be kept aside (`ArchiveStoredData`).
- Docs: the package CLAUDE.md (version, backends), README on which installers bind `JsonSerializer`, the doubled summary of `Save()`; the tests of `PersistentDataPathSaveLoader` no longer leave files in `persistentDataPath`.

## [1.11.0] - 2026-10-20

Requires `com.calluna.core` 1.7.0 and `com.calluna.di` 1.6.0. Tested in the game (failed autosaves with a write-protected save file).

### Added
- **Save results.** `Save()` returns a `SaveResult` and `SaveAsync()` a `Task<SaveResult>`: `Saved`, `Skipped` (loading failed or a restored backup must not be overwritten - nothing written on purpose) or `Failed` (with the exception). Before, a failed write was only logged - `SaveAsync()`'s task completed normally, so callers couldn't tell a failed save from a successful one. The task never faults; existing callers that treat it as a `Task` keep working.
- `GameDataPersistence.OnSaveFailed`: raised on the main thread for every failed save, also for background writes nobody awaits. `ConsecutiveSaveFailures` (reset by the next successful save) and `LastSaveResult` let the game decide when to tell the player.

### Changed
- `SaveAsync()` with a SaveLoader that needs the main thread (PlayerPrefs, WebGL) no longer throws when the write fails; it returns `Failed` like the background write.

## [1.10.0] - 2026-10-02

Requires `com.calluna.core` 1.7.0 and `com.calluna.di` 1.6.0.

### Added
- `GameDataPersistence` is a `QuitHandler`: when the application quits it waits for a running `SaveAsync` or backup write, so the process doesn't end in the middle of one (the files were already safe through atomic writes, but the last state or backup could be lost). It doesn't save by itself - a game that saves on quit does so in its own `QuitHandler`.

## [1.9.0] - 2026-10-01

Requires `com.calluna.core` 1.7.0 and `com.calluna.di` 1.5.2. Consolidates 1.9.0-pre.1 and pre.2, tested in the game (failed loads, restoring backups, a broken backup, starting over, quitting, a corrupt database).

### Added
- **Backups.** Every successful `GameDataPersistence.Load()` backs up the loaded data as a JSON file (background thread, atomic write). A load that migrated also backs up the data before the migration under its old save version. Retention per save version: the newest N (default 3) plus the newest backup of the previous game build; the newest M save versions (default 3) up to the current one; backups of newer save versions are never deleted. A failed load creates and deletes no backups. Configured in `GameDataInstaller`: Create Backups, Backups Per Version, Backup Versions Kept, Backup Folder.
- `GameDataPersistence.GetBackups()` and `RestoreBackup(GameDataBackup)`: restore a backup after a failed load. The replaced save is kept aside (`<file>.before-restore-<time>`) by `SqliteSaveLoader` and `PersistentDataPathSaveLoader`; the backup is not modified. Saving is blocked until the next `Load()`.
- `GameDataPersistence.ArchiveStoredData(label)`: keeps the stored data aside (`<file>.<label>-<time>`) instead of losing it - e.g. before starting over after a failed load, so the broken save is still available for support. Returns false if the SaveLoader can't do that (PlayerPrefs).
- `GameDataPersistence.LastLoadResult` (`GameDataLoadResult`): why loading failed - `Configuration`, `Storage`, `Migration` or `DataSaveLoader` - with the ids of the failed loaders, the stored version and the exceptions.

### Changed
- **A throwing `DataSaveLoader` now fails the load** (`LoadingFailed = true`). Before, the loader silently got its default data, `LoadingFailed` stayed `false`, and the next save wrote the default over the real data. All loaders are still tried, so every failure is reported.
- **A failed load writes nothing.** Migrated data is only stored once every `DataSaveLoader` has loaded it - before, it was written before the loaders ran, so a failing loader left the save migrated to a version the previous game version can't load.

---

## [1.8.0] - 2026-09-30

Requires `com.calluna.core` 1.7.0 and `com.calluna.di` 1.5.2. Uses no API that core 2.0.0 removes.

### Fixed
- `GameDataPersistence.Save()` and `OverrideSave()` now wait for a background write started by `SaveAsync()`. Before, a synchronous save during a running async write could be followed by the async write's queued, older snapshot - overwriting newer data with older.
- After stored data below `MinSupportedVersion` was reset, the next `Save()` writes every loader, including ones with dirty tracking that report `IsDirty == false`. Before, their stale data stayed in storage and the new version key declared it current, so it was loaded on the next start.
- A slice that a `GameDataMigrator` removes from the dictionary is now deleted from storage. The migrated data is written in one batch (one SQLite transaction instead of one per key).
- `SqliteSaveLoader.Has()` and `PersistentDataPathSaveLoader.Has()` returned `false` for existing data until another call had opened the database or read the file. They now open/read it like `Load()` - without creating a missing database or file.
- `SqliteSaveLoader`: operations after `Clean()` reopened a connection that was never closed. They now run on a short-lived connection that is closed right away (keeping the intent that nothing stays open after cleanup, without losing a final save that runs after the loader's cleanup). `PersistentDataPathSaveLoader` likewise no longer reopens its file streams after `Clean()`.
- `SqliteSaveLoader.Clean()` could close the connection between `BeginBatch` and `CommitBatch`, since the lock was only held per operation. A batch now holds it until it is committed or rolled back.
- `package.json`: dependencies are version numbers instead of Git URLs (which UPM doesn't support in package dependencies) - `com.calluna.core` 1.7.0, `com.calluna.di` 1.5.2; `unity` / `unityRelease` corrected to `6000.0` / `33f1`.

### Changed
- `GameDataPersistence` no longer uses the implicit `T -> Observable<T>` conversion, which core 2.0.0 removes.
- `JsonSerializer` has one configuration: a bound `JsonSerializerSettings` (e.g. with converters) now applies to `JToken`s as well - i.e. to every `DataSaveLoader` - not only to strings. Without bound settings the former token defaults apply to both: invariant culture, null values omitted, no indentation. Strings produced by `Serialize()` therefore no longer contain `null` properties; reading them is unaffected.
- `PersistentDataPathSaveLoader` and `PlayerPrefsSaveLoader` support batches: a `GameDataPersistence` save rewrites the file / calls `PlayerPrefs.Save()` once instead of once per key.
- Test assembly: root namespace `Calluna.Persistence.Tests` (was `Calluna.Template.Tests`).

### Deprecated
- Editor window **Calluna > Game Data Viewer**: shows the single-blob PlayerPrefs format replaced in 1.6.0. Removed in 2.0.0.

## [1.7.1] - 2026-07-22

### Fixed
- `SqliteSaveLoader.Clean()` could close the underlying connection while a background write dispatched by `GameDataWriter.SaveAsync()` was still in progress, since DI cleanup order is not guaranteed. This produced `SQLiteException: bad parameter or other API misuse` on quit. `Clean()` now waits for any in-flight operation to finish before closing the connection (bounded by a 5s timeout, after which it logs a warning and closes anyway rather than hanging indefinitely).

## [1.7.0] - 2026-04-09

### Added
- `GameDataPersistence.SaveAsync()`: serializes all dirty loaders on the calling (main) thread, then writes the resulting data to storage on a background thread. Call this instead of `Save()` to avoid stalling the game loop during I/O.
- `GameDataPersistence.FlushPendingWrite()`: blocks the calling thread until any in-flight background write started by `SaveAsync()` has completed. Use this before quitting or loading a new scene to ensure data is fully persisted.
- `SqliteSaveLoader` now supports a `SynchronousOff` connection option (`PRAGMA synchronous=OFF`), reducing fsync overhead for faster writes when full durability guarantees are not required.
- SQLite sample (`Samples~/SqliteSample`) demonstrating save, load, and clear via `SqliteSaveLoader`.

### Fixed
- `PersistentDataPathSample/SaveLoadTester` was not unregistering its `Clear` button listener in `Clean()`, causing a stale callback to remain after the component was torn down.

## [1.6.0] - 2026-04-08

### Breaking Changes
- `GameDataPersistence` no longer stores all save data as a single JSON blob. Each `DataSaveLoader` is now saved as its own key in the underlying `SaveLoader`, and the data version is stored under the reserved key `__version__`. Existing save files in the old single-blob format are automatically migrated to the new format on the first `Load()` call — no data loss occurs. The `GameDataId` field on `GameDataInstaller` must still match the value used before upgrading so the migration can find the old blob.
- `GameDataPersistence.OverrideSave` now writes each entry in the supplied dictionary as its own key and writes the version under `__version__`, rather than saving a single `GameData` blob.

### Added
- `SqliteSaveLoader`: a new `SaveLoader` backed by a local SQLite database. Uses sqlite-net (MIT, included as source in `Runtime/ThirdParty/SQLite.cs`) and the native sqlite3 library. The native `sqlite3.dll` for Windows x64 is bundled with this package; macOS, Linux, iOS, and Android provide sqlite3 as a system library. Each key-value pair is a separate row, so only rows for changed data are written on each save. Not supported on WebGL.
- `SqliteSaveLoaderInstaller`: a `MonoInstaller` that binds `SqliteSaveLoader`. Configure the database file name via the `File Name` Inspector field (default: `SaveData.db`).
- `IDataSaveLoader.IsDirty` (default: `true`) and `IDataSaveLoader.MarkClean()` (default: no-op): opt-in dirty tracking. `GameDataPersistence.Save()` skips serialization for loaders that report `IsDirty == false`, reducing CPU overhead when most data has not changed. All loaders are marked clean after a successful save. Existing `IDataSaveLoader` implementations are unaffected — the defaults preserve always-dirty behaviour.
- `DataSaveLoader.IsDirty` and `DataSaveLoader.MarkClean()` are exposed as `virtual` so `MonoBehaviour`-based subclasses can `override` them with standard C# syntax to opt into dirty tracking.
- `GameDataPersistence.Save()` now collects serialized data from all dirty loaders before writing anything. If any `GetSerializedData()` call throws, no data is written to storage, preventing partial saves that would leave data in an inconsistent state.
- SQLite sample (`Samples~/SqliteSample`) demonstrating save, load, and clear via `SqliteSaveLoader`.

## [1.5.0] - 2026-04-07

### Breaking Changes
- `DataMigrator` renamed to `VersionedDataMigrator` and `DataMigrator<T>` renamed to `VersionedDataMigrator<T>`. Update all references and subclasses.
- `DataMigrationStep` renamed to `VersionedDataMigrationStep` and `DataMigrationStep<TFrom, TTo>` renamed to `VersionedDataMigrationStep<TFrom, TTo>`. Update all references and subclasses.
- `VersionedDataMigrator.DataType` and `VersionedDataMigrator.Migrate()` are now `internal`; external code that overrode or called these members must be removed.
- `VersionedSaveData` is now `internal`; callers that referenced this type directly must remove those references.
- `GameData` and `GameDataEntry` are now `internal`; callers that referenced these types directly must remove those references.
- `LoadGameDataOnInit` and `SaveGameDataOnClean` are now `internal`; these components are managed automatically by `GameDataInstaller` and must not be added to scenes or referenced from user code directly.
- `TextFileReadWriter` is now `internal`; users who referenced this class directly must remove those usages and rely on `PersistentDataPathSaveLoaderInstaller` to wire the dependency instead.
- `GameDataPersistence.Arguments` is now `internal`; callers that constructed or referenced this class directly must configure persistence through `GameDataInstaller` in the Inspector instead.
- `VersionedDataMigrator<T>` now validates at construction time that migration steps form a contiguous chain from version 1 to the highest registered version. A missing step for any intermediate version throws `InvalidOperationException` immediately rather than failing silently at runtime.

### Added
- `PlayerPrefsSaveLoaderInstaller`: a new `MonoInstaller` that binds `PlayerPrefsSaveLoader` as the `SaveLoader` and wires a `JsonSerializer`. Add this to your `MonoContext` instead of assembling the bindings manually.
- `PersistentDataPathSaveLoaderInstaller`: a new `MonoInstaller` that binds `PersistentDataPathSaveLoader` as the `SaveLoader`, wires `TextFileReadWriter` and `JsonSerializer`, and exposes a `FileName` field in the Inspector. Add this to your `MonoContext` instead of assembling the bindings manually.

### Fixed
- `GameData` save data was silently discarded on load because `internal` fields on `GameData` and `GameDataEntry` were invisible to Newtonsoft.Json serialization. All affected fields now carry `[JsonProperty]` and round-trip correctly.

## [1.4.0] - 2026-04-06

### Breaking Changes
- `DataMigrator` renamed to `VersionedDataMigrator`. Update all references and subclasses.
- `DataMigrator<T>` renamed to `VersionedDataMigrator<T>`. Update all generic usage and subclasses.
- `DataMigrationStep` renamed to `VersionedDataMigrationStep`. Update all references and subclasses.
- `DataMigrationStep<TFrom, TTo>` renamed to `VersionedDataMigrationStep<TFrom, TTo>`. Update all generic usage and subclasses.
- `VersionedDataMigrator.DataType` is now `internal abstract`; external code that overrode this property must be removed.
- `GameDataPersistence.Arguments` is now `internal`; callers that constructed or referenced this class directly must switch to configuring persistence through `GameDataInstaller` in the Inspector.
- `GameDataEntry.Data` has been renamed to `GameDataEntry.Payload` and its type changed from `string` to `JToken`. Any code that read or wrote `GameDataEntry.Data` as a serialized JSON string must be updated to use `Payload` as a `JToken`. `DataSaveLoader.Load` now accepts a `JToken` instead of a `string`, and `DataSaveLoader.GetSerializedData` now returns a `JToken`. `GameDataPersistence.OverrideSave` now takes `Dictionary<string, JToken>` instead of `Dictionary<string, string>`.

### Added
- `GameDataPersistence.DataWasReset` observable: becomes `true` when loaded save data is older than the configured `LastSupportedVersion`, allowing UI to react to a forced reset.
- `GameDataInstaller` now exposes `Current Version` and `Last Supported Version` fields in the Inspector. When the stored data version is below `LastSupportedVersion`, all game data is automatically reset to defaults instead of migrating.

### Fixed
- Game data was silently overwriting the first save entry for every `DataSaveLoader` in the collection due to a missing index increment in the save loop. All entries are now saved correctly.
- `JsonSerializer.SerializeToToken` now uses `JToken.FromObject` instead of `JObject.FromObject`, allowing values that are not JSON objects (e.g. arrays, primitives) to be serialized without error.
