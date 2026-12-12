using System.Collections.Generic;
using System.IO;
using Calluna.DI;
using UnityEngine;

namespace Calluna.Persistence
{
    public class GameDataInstaller : MonoInstaller
    {
        [SerializeField] private List<GameDataMigrator> _migrators = new List<GameDataMigrator>();
        [SerializeField] private List<DataSaveLoader> _saveLoaders = new List<DataSaveLoader>();
        [SerializeField] private string _gameDataId = "__GameData__";
        [SerializeField] private int _currentVersion = 0;
        [SerializeField, UnityEngine.Serialization.FormerlySerializedAs("_lastSupportedVersion")]
        private int _minSupportedVersion = 0;
        [SerializeField] private bool _loadDataOnInit = true;
        [SerializeField] private bool _saveDataOnClean = true;
        [Tooltip("Data that can't be read, migrated or loaded is kept aside (<file>.unreadable-<time>) and " +
                 "every DataSaveLoader gets its default, instead of failing the load and blocking saves. For " +
                 "data that is easy to lose but must never block the game, e.g. settings. Off for a save game: " +
                 "its failed load should be shown to the player (backups, start over).")]
        [SerializeField] private bool _resetUnreadableData;

        [Header("Backups")]
        [Tooltip("Backs up the game data after every successful load, so a save that can't be loaded " +
                 "can be restored from a backup (GameDataPersistence.GetBackups / RestoreBackup). " +
                 "GameDataPersistence.CreateBackupAsync backs up the current state while the game runs.")]
        [SerializeField] private bool _createBackups = true;
        [Tooltip("Backups kept per save data version (the newest ones). The newest backup of the game " +
                 "build before the latest one is kept in addition.")]
        [SerializeField, Min(1)] private int _backupsPerVersion = 3;
        [Tooltip("Save data versions to keep backups of: the current one and older ones, e.g. to roll " +
                 "back after an update. Backups of newer versions are never deleted.")]
        [SerializeField, Min(1)] private int _backupVersionsKept = 3;
        [Tooltip("Keeps older backups per save data version in addition: the oldest one younger than a day, " +
                 "the oldest one between a day and a week old, and the newest one older than a week (ages " +
                 "counted from the newest backup). So a save that broke unnoticed still has a backup from " +
                 "before, however many backups were created since. Up to 3 more files per version.")]
        [SerializeField] private bool _keepOlderBackups = true;
        [Tooltip("Folder of the backups - relative to Application.persistentDataPath, or absolute. " +
                 "Keep it out of cloud sync if the save folder is synced. Give every GameDataInstaller its " +
                 "own folder: instances sharing one rotate each other's backups away.")]
        [SerializeField] private string _backupFolder = "Backups";
        
        public override void InstallBindings(Binder binder)
        {
            GameDataPersistence.Arguments arguments = new GameDataPersistence.Arguments()
            {
                Migrators = _migrators.ConvertAll(x => (IGameDataMigrator)x),
                GameDataId = _gameDataId,
                SaveLoaders = _saveLoaders.ConvertAll(x => (IDataSaveLoader)x),
                MinSupportedVersion = _minSupportedVersion,
                CurrentVersion = _currentVersion,
                ResetUnreadableData = _resetUnreadableData,
                Backups = _createBackups
                    ? new GameDataBackupStore.Settings
                    {
                        Directory = Path.Combine(Application.persistentDataPath, _backupFolder),
                        BackupsPerVersion = _backupsPerVersion,
                        VersionsKept = _backupVersionsKept,
                        OlderBackupAges = _keepOlderBackups
                            ? new[] { System.TimeSpan.FromDays(1), System.TimeSpan.FromDays(7) }
                            : null,
                    }
                    : null,
            };
            
            binder.BindToNewSelf<GameDataWriter>()
                .WithArgument(new GameDataWriter.Arguments
                {
                    GameDataId = _gameDataId,
                    CurrentVersion = _currentVersion,
                })
                .AsSingle();

            binder.BindToNewSelf<GameDataPersistence>()
                .WithArgument(arguments)
                .AsSingle()
                .NonLazy();

            if (_loadDataOnInit)
            {
                binder.BindComponent<LoadGameDataOnInit>()
                    .FromNewComponentOnNewGameObject("LoadGameDataOnInit", transform)
                    .AsNonResolvable();
            }

            if (_saveDataOnClean)
            {
                binder.BindComponent<SaveGameDataOnClean>()
                    .FromNewComponentOnNewGameObject("SaveGameDataOnClean", transform)
                    .AsNonResolvable();
            }
        }
    }
}
