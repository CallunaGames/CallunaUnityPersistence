# Calluna Unity Persistence

A Unity UPM package for game data persistence. Provides serialization, versioning, and migration of save data with three storage backends: PlayerPrefs, persistent data path (file-based), and SQLite.

---

## SaveLoader

`SaveLoader` is the low-level key-value persistence interface. Use it directly when you need to save and load individual, independent values by string key.

**Class hierarchy**

```
interface SaveLoader
    class PlayerPrefsSaveLoader : SaveLoader, Injectable
    class PersistentDataPathSaveLoader : SaveLoader, Injectable, Cleanable
    class SqliteSaveLoader : SaveLoader, Injectable, Cleanable

class PlayerPrefsSaveLoaderInstaller : MonoInstaller
class PersistentDataPathSaveLoaderInstaller : MonoInstaller
class SqliteSaveLoaderInstaller : MonoInstaller
```

**Interface**

```csharp
public interface SaveLoader
{
    event Action OnClear;

    bool Has(string id);
    T Load<T>(string id, T defaultValue = default);
    void Save<T>(string id, T value);
    void Delete(string id);
    void Clear();
}
```

### PlayerPrefsSaveLoader

Stores primitives (`int`, `float`, `bool`, `string`) directly in `PlayerPrefs`. Complex types are JSON-serialised and stored as strings. Calls `PlayerPrefs.Save()` after every change - within a `GameDataPersistence` save only once, at the end. A failed save can't undo the values it already set, since `PlayerPrefs` has no transactions.

Use `PlayerPrefsSaveLoaderInstaller` to wire it. Add the MonoBehaviour to your scene's MonoContext — no further configuration is needed.

### PersistentDataPathSaveLoader

Stores all data as a `Dictionary<string, JToken>` in a single JSON file under `Application.persistentDataPath`. The file is read once, on first access. Every change rewrites it - within a `GameDataPersistence` save only once, at the end - atomically: the content goes to `<file>.tmp`, which then replaces the file, so a crash while writing leaves the previous file instead of an empty or cut-off one. No file is kept open, so cloud sync or a player's editor can read and replace it while the game runs (the loader doesn't notice outside changes; its next write overwrites them). `Has()` and `Load()` don't create the file. Thread-safe, for `SaveAsync()`.

A file that exists but is empty or isn't a JSON object can't be read: `Has()` and `Load()` throw `UnreadableDataException`, which `GameDataPersistence` reports as a `Storage` failure - see *Reset Unreadable Data* to recover from it automatically.

An atomic write costs about 2-4 ms for a small file on an SSD (a flush to disk plus the file swap; measured on Windows), against about 0.1 ms for the open stream before 1.12.0 - negligible for saves that run once per batch.

Use `PersistentDataPathSaveLoaderInstaller` to wire it. Add the MonoBehaviour to your scene's MonoContext and set the **File Name** field in the Inspector (default: `SaveData.txt`). **Indented** writes human-readable JSON, e.g. for a settings file players may open.

### SqliteSaveLoader

Stores each key-value pair as a separate row in a local SQLite database under `Application.persistentDataPath`. Because each key has its own row, only the rows that actually change need to be written on each save — no full-file rewrite. A `GameDataPersistence` save is one transaction. A corrupt database (or a file that isn't one) and an entry that isn't valid JSON throw `UnreadableDataException`; a busy or locked database throws SQLite's own exception.

The connection is opened on first use (`Has()` doesn't create a missing database) and closed by `Clean()`, which waits for running operations and transactions to finish. Operations after `Clean()` - e.g. a final save that the DI cleanup happens to run after the loader's cleanup - still work, but on a short-lived connection that is closed right away.

Use `SqliteSaveLoaderInstaller` to wire it. Add the MonoBehaviour to your scene's MonoContext and configure it in the Inspector.

**Inspector fields**

| Field | Default | Description |
|---|---|---|
| File Name | `SaveData.db` | Database file name. Must end in `.db`, `.sqlite`, `.sqlite3`, or `.db3`. If no extension is provided, `.db` is appended automatically. |
| Full Mutex | `false` | Opens the connection with `SQLITE_OPEN_FULLMUTEX` so it is safe to use from multiple threads. **Enable this when using `GameDataPersistence.SaveAsync()`.** |
| Synchronous | `Default` | `PRAGMA synchronous`. `Default` (FULL): every commit is synced to disk (~2 ms per transaction). `Normal`: synced at WAL checkpoints - an OS crash or power loss may lose the last commits, the database stays consistent; recommended for save games. `Off`: never synced (~0.1 ms) - an OS crash or power loss can corrupt the database. An application crash loses nothing in any mode. |

**Bundled dependencies:** the native `sqlite3.dll` for Windows x64 is included in `Runtime/Plugins/`. On macOS, Linux, iOS, and Android, the system sqlite3 library is used automatically. **WebGL is not supported.**

---

### Usage

```csharp
public class MyComponent : MonoBehaviour, Injectable
{
    private SaveLoader _saveLoader;

    public void Inject(Resolver resolver)
    {
        _saveLoader = resolver.Resolve<SaveLoader>();
    }

    void SaveData()
    {
        _saveLoader.Save("score", 9001);
        _saveLoader.Save("playerName", "Ada");
    }

    void LoadData()
    {
        int score = _saveLoader.Load("score", 0);
        string name = _saveLoader.Load("playerName", "Unknown");
    }
}
```

---

## VersionedDataSaveLoader

`VersionedDataSaveLoader` wraps a `SaveLoader` to add automatic version-based migration for a single typed value. Use it when a single save slot needs to evolve across game versions.

**Class hierarchy**

```
class VersionedDataSaveLoader : Injectable
```

**Public API**

```csharp
T Load<T>(string id, T defaultValue = default);
void Save<T>(string id, T value, int version);
```

- `Load<T>` returns `defaultValue` when no data is stored for the given id. When data is found it is migrated from its stored version to the current version automatically. **Throws `ArgumentException`** if no `VersionedDataMigrator` has been registered for `T` — even when no migration is needed.
- `Save<T>` serialises `value` and stores it alongside `version` under `id`.

### Usage

```csharp
// Save at the current version
_versionedSaveLoader.Save("myData", myValue, version: 2);

// Load — migrations from the stored version up to the current version are applied automatically
MyData loaded = _versionedSaveLoader.Load<MyData>("myData", defaultValue: new MyData());
```

---

## VersionedDataMigrator and VersionedDataMigrationStep

`VersionedDataMigrator<T>` and `VersionedDataMigrationStep` define a sequential migration chain for a single typed value. Used exclusively with `VersionedDataSaveLoader`.

**Class hierarchy**

```
abstract class VersionedDataMigrator
    class VersionedDataMigrator<T> : VersionedDataMigrator

abstract class VersionedDataMigrationStep
    abstract class VersionedDataMigrationStep<TFrom, TTo> : VersionedDataMigrationStep, Injectable
```

Each `VersionedDataMigrationStep` declares its `TargetVersion` and converts from one data shape to the next. Steps are applied in ascending version order until the data reaches the current version. **All version numbers from 1 to the highest `TargetVersion` must be covered** — a gap throws `InvalidOperationException` at construction time.

A `VersionedDataMigrator` must be registered for every type you load via `VersionedDataSaveLoader.Load<T>`, even when no migration steps are needed (pass an empty or `null` step list in that case).

### Usage

```csharp
// Define migration steps
public class DataV0ToV1 : VersionedDataMigrationStep<DataV0, DataV1>
{
    public override int TargetVersion => 1;

    protected override DataV1 Migrate(DataV0 data)
    {
        return new DataV1 { Value = data.Value + 0.34f };
    }
}

public class DataV1ToV2 : VersionedDataMigrationStep<DataV1, DataV2>
{
    public override int TargetVersion => 2;

    protected override DataV2 Migrate(DataV1 data)
    {
        return new DataV2 { Value = "Data Value: " + data.Value };
    }
}

// Assemble the migrator (typically inside a MonoInstaller)
var steps = new List<VersionedDataMigrationStep>
{
    resolver.Resolve<DataV0ToV1>(),
    resolver.Resolve<DataV1ToV2>(),
};
VersionedDataMigrator migrator = new VersionedDataMigrator<DataV2>(steps);

// Bind the migrator so VersionedDataSaveLoader can pick it up
binder.Bind<IEnumerable<VersionedDataMigrator>>()
    .To<List<VersionedDataMigrator>>()
    .FromMethod(() => new List<VersionedDataMigrator> { migrator })
    .AsSingle();
```

---

## Choosing a migration approach

| | `VersionedDataMigrator` | `GameDataMigrator` |
|---|---|---|
| **Scope** | A single typed value stored under one key | The entire composite `GameData` blob |
| **Use with** | `VersionedDataSaveLoader` (low-level) | `GameDataPersistence` (high-level) |
| **When to use** | You are saving one independent value and it needs to evolve across versions | You are using the `GameData` system and need to migrate, rename, or restructure data across multiple domains simultaneously |
| **Granularity** | Per-type: each step converts `TFrom → TTo` | Global: receives and mutates the full `Dictionary<string, JToken>` |

If you are using the `GameData` system, always use `GameDataMigrator`. If you are using `VersionedDataSaveLoader` standalone, always use `VersionedDataMigrator`. Do not mix them for the same data.

---

## GameData System

The `GameData` system is the high-level persistence layer. It coordinates multiple `DataSaveLoader` instances, each stored under its own key in the underlying `SaveLoader`. The reserved key `__version__` stores the current data version. Use it when your game has multiple distinct data domains that must be saved, loaded, and migrated together.

> **Upgrading from v1.5?** The old single-blob format is automatically detected and migrated to the new per-key format on the first `Load()` call — no data is lost. Make sure the **Game Data Id** field in `GameDataInstaller` still matches the value you had before upgrading.

### GameDataPersistence

`GameDataPersistence` is the main orchestrator. It coordinates load, save, version checking, and migration across all registered `DataSaveLoader` instances.

**Class hierarchy**

```
class GameDataPersistence : Injectable, Initializable
```

**Public API**

```csharp
ReadonlyObservable<bool> LoadingFailed { get; }
ReadonlyObservable<bool> DataWasReset  { get; }
GameDataLoadResult LastLoadResult { get; }
SaveResult? LastSaveResult { get; }
int ConsecutiveSaveFailures { get; }
event Action<SaveResult> OnSaveFailed;

void Load();
SaveResult Save();
Task<SaveResult> SaveAsync();
void FlushPendingWrite();
void OverrideSave(Dictionary<string, JToken> data, int version);

IReadOnlyList<GameDataBackup> GetBackups();
Task<bool> CreateBackupAsync();
void RestoreBackup(GameDataBackup backup);
```

- `Load()` loads each `DataSaveLoader`'s key individually, applies any pending `GameDataMigrator` steps in ascending version order, and dispatches data to each loader. The migrated data is written back in one batch; a slice a migrator removed from the dictionary is deleted from storage. If the stored version is below `MinSupportedVersion` all data is discarded, defaults are used, and `DataWasReset` is set to `true` - the next `Save()` then writes every loader, dirty or not, so no stale data survives under the new version. Loading fails - `LoadingFailed` becomes `true` and `LastLoadResult` tells why (`Configuration`, `Storage`, `NewerVersion`, `Migration` or `DataSaveLoader` with the ids of the failed loaders) - if the data can't be read, was saved by a newer game version (stored version above `CurrentVersion`: loading it would drop what this version doesn't know), a migrator throws or **any** `DataSaveLoader` throws. All loaders are still tried, so every failed one is reported. A failed load writes nothing: migrated data is only stored once every loader has loaded it, so the save keeps its old version and data. While the stored data is the one that failed, saving stays blocked; a later successful `Load()` (after `RestoreBackup()` or `ArchiveStoredData()`) clears `LoadingFailed` again. On success a backup is created (see *Backups* below).
- **Reset Unreadable Data** (`GameDataInstaller`, off by default): data that can't be read, migrated or loaded is kept aside as `<file>.unreadable-<time>` (needs a SaveLoader that can archive: file or SQLite) and every loader gets its default instead. The load succeeds, `DataWasReset` becomes `true`, `LastLoadResult.RecoveredFrom` names the failure (with its exceptions), and the next `Save()` writes every loader. A `Storage` failure is only reset when the SaveLoader throws `UnreadableDataException` - the stored data itself is broken (empty or invalid JSON file, corrupt database); other storage errors (a locked file, denied access) may pass and still fail, like `NewerVersion` data and `Configuration` failures. Meant for data that is cheap to lose but must never block the game, e.g. settings; a save game's failed load belongs in front of the player (backups, start over).
- `Save()` is a no-op when `LoadingFailed` is `true`. It first waits for a background write started by `SaveAsync()`, so an older queued snapshot can't overwrite the newer data. Only loaders where `IsDirty == true` are serialised. All dirty loaders are serialised before anything is written — if any serialisation fails the entire write is aborted, leaving storage unchanged. After a successful write, `MarkClean()` is called on every loader.
- `SaveAsync()` serialises dirty loaders on the calling (main) thread, then dispatches the write to a background thread so the caller is not blocked by I/O. Fire-and-forget is safe; await the returned `Task` only if you need to react to completion. **Dirty flags are not cleared after an async save** — the final synchronous `Save()` on DI cleanup handles that. Falls back to a synchronous write (with a one-time warning) when the underlying `SaveLoader` requires main-thread access (e.g. `PlayerPrefsSaveLoader`) or the platform does not support background threads (WebGL). When using `SqliteSaveLoader` with `SaveAsync()`, enable the **Full Mutex** toggle in `SqliteSaveLoaderInstaller`.
- **Save results.** `Save()` and `SaveAsync()` never throw (the task never faults); they return a `SaveResult`: `Saved`, `Skipped` (nothing written on purpose - loading failed or a restored backup must not be overwritten) or `Failed` with the `Exception`. Every failed save - also a background write nobody awaits - raises `OnSaveFailed` on the main thread; `ConsecutiveSaveFailures` counts them until the next successful save. Use it to tell the player (e.g. a toast after the first failure of a streak) or to report it - mind that IO exception messages contain file paths.
- `FlushPendingWrite()` blocks the calling thread until any in-progress background write started by `SaveAsync()` completes. Called automatically by the DI cleanup path before the final `Save()`, so no write is lost on scene teardown. You only need to call this manually if you are managing the DI lifecycle yourself.
- `OverrideSave()` writes each entry in the supplied dictionary as its own key and updates `__version__`, in one batch after waiting for a background write; use with care. Also a no-op when `LoadingFailed` is `true`.

### Backups

With **Create Backups** enabled in `GameDataInstaller` (the default), every successful `Load()` backs up the loaded data as a JSON file in the backup folder - written on a background thread, atomically (a quit mid-write never leaves a truncated backup). If the load migrated the data, the state before the migration is backed up as well, under its old save version - the last state the previous game version can load.

A failed load creates no backup and rotates none away: the existing backups stay unchanged. Retention per save version: the newest **Backups Per Version**, plus the newest backup of the game build (`Application.version`) before the latest one - so a buggy release that doesn't change the save version can't rotate away the last good build's backup. Backups are kept for the newest **Backup Versions Kept** save versions up to the current one; backups of a newer save version (from a newer game, after a downgrade) are never deleted. With **Keep Older Backups** (the default) three older ones stay in addition: the oldest backup younger than a day, the oldest between a day and a week old, and the newest one older than a week (ages counted from the newest backup) - so a save that broke unnoticed still has a backup from before, however many were created since.

`CreateBackupAsync()` backs up the current state while the game runs - call it on the main thread from time to time (e.g. every half hour), otherwise a long session has no backup of its progress. Only a state that would load again is backed up: every `DataSaveLoader` is serialized and asked to `Verify` its data (a `DataSaveLoader<TData>` deserializes it, as loading would; override `Verify` for stricter checks) - about the cost of a save and a load of all data on the calling thread. The task returns `false` if a loader fails, the game data isn't loaded or the file can't be written. Every backup file is read back and compared before it counts.

When loading failed, offer the player to restore one:

```csharp
if (_persistence.LoadingFailed.Value)
{
    IReadOnlyList<GameDataBackup> backups = _persistence.GetBackups(); // newest first
    // Let the player choose, e.g. "Load backup from {backups[0].CreatedUtc.ToLocalTime()}" / "Start over" / "Quit".
    _persistence.RestoreBackup(backups[0]);
    // The data in memory is the broken one - reload, e.g. restart the game.
}
```

- `GetBackups()` returns the backups this game version can load (save versions from `MinSupportedVersion` to `CurrentVersion`), newest first.
- `RestoreBackup()` replaces the stored data with the backup's. `SqliteSaveLoader` and `PersistentDataPathSaveLoader` keep the replaced save next to it (e.g. `SaveData.db.before-restore-20260930_191500`) for support. The backup file itself is not modified, so it can be restored again if loading it fails too. Afterwards saving is blocked until the next `Load()`, so the replaced in-memory state can't be written over the restored data - reload the game data right away.
- `ArchiveStoredData(label)` keeps the stored data aside the same way without restoring anything - e.g. before starting over (`SaveLoader.Clear()`) after a failed load, so the broken save isn't lost.
- Keep the backup folder out of cloud sync if the save folder is synced (e.g. a Steam Auto-Cloud exclusion, or an absolute folder outside the synced one).

### Usage — async saves

Call `SaveAsync()` from a MonoBehaviour (e.g. in response to a game event) to offload the disk write to a background thread. The `Save Data On Clean` path in `GameDataInstaller` will flush any pending write and perform a final synchronous save on scene teardown automatically.

```csharp
public class AutoSaveTrigger : MonoBehaviour, Injectable
{
    private GameDataPersistence _persistence;

    public void Inject(Resolver resolver)
    {
        _persistence = resolver.Resolve<GameDataPersistence>();
    }

    // Called when the player clears a level, enters a safe zone, etc.
    public void TriggerAutoSave()
    {
        // Fire-and-forget: I/O runs on a background thread.
        _ = _persistence.SaveAsync();
    }

    // Await the result if you need to react to it:
    public async void TriggerAutoSaveAndShowIndicator()
    {
        SaveResult result = await _persistence.SaveAsync();
        if (result.Succeeded)
            ShowSaveCompleteIndicator();
    }
}
```

> **SQLite + async:** enable **Full Mutex** in `SqliteSaveLoaderInstaller` whenever `SaveAsync()` is used, so the connection is safe to access from the background write thread.

### GameDataInstaller

`GameDataInstaller` is the scene-level `MonoInstaller` that wires the `GameData` system. Add it to your scene and configure it in the Inspector.

**Inspector fields**

| Field | Default | Description |
|---|---|---|
| Game Data Id | `__GameData__` | The key used to detect and migrate legacy single-blob save data from v1.5 and earlier. Must match the value that was set before upgrading. |
| Current Version | `0` | The version number written on every `Save()`. |
| Min Supported Version | `0` | Saves below this version are discarded and data is reset. |
| Migrators | *(empty)* | `GameDataMigrator` MonoBehaviours applied on `Load()`. |
| Save Loaders | *(empty)* | `DataSaveLoader` MonoBehaviours whose data is included in the blob. |
| Load Data On Init | `true` | Automatically calls `Load()` during DI initialisation. |
| Save Data On Clean | `true` | Automatically calls `Save()` during DI cleanup. |
| Reset Unreadable Data | `false` | Unreadable data is kept aside and reset to defaults instead of failing the load (see `Load()` above). |
| Create Backups | `true` | Backs up the game data after every successful load (see *Backups*). |
| Backups Per Version | `3` | Backups kept per save data version (plus the newest backup of the previous build). |
| Backup Versions Kept | `3` | Save data versions to keep backups of. |
| Keep Older Backups | `true` | Keeps up to 3 older backups per save data version in addition (younger than a day, a day to a week, older than a week). |
| Backup Folder | `Backups` | Relative to `Application.persistentDataPath`, or absolute. Give every `GameDataInstaller` its own folder (or turn backups off): instances sharing one rotate each other's backups away. |

### Several GameDataPersistence instances

All types are bound without an id, so a second instance - e.g. a settings file next to the save game - lives in its own DI scope: a child `GameObjectContext`, or a `ScopedFactory` whose `InitScope` installs a `PersistentDataPathSaveLoaderInstaller` and a `GameDataInstaller` (a scope creates no `NonLazy` instances, so turn **Load Data On Init** / **Save Data On Clean** off and call `Load()` / `Save()` yourself). The child scope shadows `SaveLoader`, `JsonSerializer` and `GameDataPersistence`, while its `DataSaveLoader`s still resolve the parent's bindings. Code that resolves `GameDataPersistence` or `SaveLoader` gets the instance of its own scope - keep the game's save handling outside the settings scope. Give each instance its own file, Game Data Id and backup folder.

### DataSaveLoader

`DataSaveLoader<TData>` is the base class for per-domain save/load logic. Subclass it once per data type and register the instance in `GameDataInstaller`.

**Class hierarchy**

```
interface IDataSaveLoader
    abstract class DataSaveLoader : MonoBehaviour, IDataSaveLoader
        abstract class DataSaveLoader<TData> : DataSaveLoader, Injectable
```

**Members to implement**

```csharp
public abstract string DataId { get; }                    // unique key within GameData
protected abstract TData GetDefaultData();                 // returned when no saved data exists
protected abstract void HandleLoadedData(TData data);      // called after deserialisation
protected abstract TData GetData();                        // called on every dirty Save()
```

**Optional dirty tracking**

By default `IsDirty` returns `true` so every `Save()` serialises the loader. To opt in to incremental saves, override `IsDirty` and `MarkClean()` with your own flag and set it to `true` whenever data changes:

```csharp
public class PlayerSaveLoader : DataSaveLoader<PlayerData>
{
    private bool _isDirty = true;
    public override bool IsDirty => _isDirty;
    public override void MarkClean() => _isDirty = false;

    public int Score
    {
        get => _data.Score;
        set { _data.Score = value; _isDirty = true; }
    }
    // ...
}
```

**Usage**

```csharp
public class PlayerSaveLoader : DataSaveLoader<PlayerData>
{
    public override string DataId => "player";

    protected override PlayerData GetDefaultData() => new PlayerData { Level = 1 };

    protected override void HandleLoadedData(PlayerData data)
    {
        // apply data to runtime state
        PlayerManager.Instance.ApplyData(data);
    }

    protected override PlayerData GetData()
    {
        return PlayerManager.Instance.CollectData();
    }
}
```

### GameDataMigrator

`GameDataMigrator` migrates the raw composite data dictionary when the stored version is older than the current version. Subclass it, assign a `Version`, and register the instance in the **Migrators** list of `GameDataInstaller`. Use `_serializer.SerializeToToken` when writing modified values back to the dictionary. Each migrator's `Version` must be greater than 0 and unique — duplicates throw `ArgumentException` at load time.

**Class hierarchy**

```
abstract class GameDataMigrator : MonoBehaviour, Injectable
```

**Usage**

```csharp
public class PlayerDataMigrator_v0Tov1 : GameDataMigrator
{
    public override int Version => 1;

    public override void Migrate(Dictionary<string, JToken> data)
    {
        PlayerData_v0 old = _serializer.Deserialize<PlayerData_v0>(data["player"]);
        PlayerData_v1 next = new PlayerData_v1 { Level = Mathf.RoundToInt(old.LevelFloat) };
        data["player"] = _serializer.SerializeToToken(next);
    }
}
```

Each migrator is applied only when `storedVersion < migrator.Version <= currentVersion`. Multiple migrators are sorted and applied in ascending version order.

---

## JsonSerializer

`JsonSerializer` is an injectable wrapper around Newtonsoft.Json. Inject it wherever serialisation is needed instead of calling Newtonsoft directly.

**Class hierarchy**

```
class JsonSerializer : Injectable
```

**Public API**

```csharp
string Serialize<T>(T value);
JToken SerializeToToken<T>(T value);
T Deserialize<T>(string stringData);
T Deserialize<T>(JToken token);
```

Use `SerializeToToken` / `Deserialize<T>(JToken)` when working inside `GameDataMigrator` or `PersistentDataPathSaveLoader` to avoid unnecessary string round-trips.

### Customising serialisation settings

The SaveLoader installers (`PlayerPrefsSaveLoaderInstaller`, `PersistentDataPathSaveLoaderInstaller`, `SqliteSaveLoaderInstaller`) bind `JsonSerializer` with default settings; `GameDataInstaller` uses the one they bind. They do **not** bind `JsonSerializerSettings`, so if you need custom formatting, culture, or converters you must bind it yourself before the installer runs:

```csharp
binder.Bind<JsonSerializerSettings>()
    .FromMethod(() => new JsonSerializerSettings { Formatting = Formatting.Indented })
    .AsSingle();
```

`JsonSerializer` resolves `JsonSerializerSettings` as optional — if no binding is present the defaults are used (invariant culture, null values omitted, no indentation), so this step is only needed when you want to override them. The settings apply to strings and to `JToken`s alike, i.e. also to the data of every `DataSaveLoader`. A bound `Newtonsoft.Json.JsonSerializer` replaces the serializer used for `JToken`s.

---

## Editor Tooling

### Game Data Viewer (deprecated)

**Deprecated in 1.8.0, removed in 2.0.0.** It shows the single-blob PlayerPrefs format that `GameDataPersistence` replaced with one key per `DataSaveLoader` in 1.6.0.

An editor window for inspecting and editing raw `GameData` JSON stored in PlayerPrefs. Open it via **Calluna > Game Data Viewer**.

Features:
- Load the JSON blob from any PlayerPrefs key (defaults to `__GameData__`).
- Edit the text in-window and copy it to the clipboard.
- Write clipboard content back to a PlayerPrefs key.

---

## ClearPlayerDataButton

`ClearPlayerDataButton` is a convenience MonoBehaviour that calls `SaveLoader.Clear()` when a UI `Button` is clicked. Attach it to a GameObject alongside a `Button` and wire the reference in the Inspector.

**Class hierarchy**

```
class ClearPlayerDataButton : MonoBehaviour, Injectable
```

---

## Samples

The following samples are available in the Package Manager under **Samples**.

| Sample | Description |
|---|---|
| **Player Prefs Sample** | Demonstrates `PlayerPrefsSaveLoader` and `VersionedDataSaveLoader` with a two-step migration chain (`DataV0 -> DataV1 -> DataV2`). |
| **Persistent Data Path Sample** | Demonstrates `PersistentDataPathSaveLoader` with file-based storage. |
| **Game Data Sample** | Demonstrates the full `GameData` system with multiple `DataSaveLoader` instances and `GameDataMigrator` steps. |
| **Failed Game Data Loading Sample** | Demonstrates how `GameDataPersistence.LoadingFailed` and `DataWasReset` observables behave when loading encounters an error or an unsupported version. |
| **Observables Sample** | Demonstrates subscribing to `GameDataPersistence.LoadingFailed`, `DataWasReset`, and `SaveLoader.OnClear` to react to persistence state changes at runtime. |
| **SQLite Sample** | Demonstrates `SqliteSaveLoader` as the persistence backend, including the `Full Mutex` and `Synchronous` Inspector settings. |
