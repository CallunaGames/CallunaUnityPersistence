using System;
using System.IO;
using Calluna.DI;
using UnityEngine;

namespace Calluna.Persistence
{
    /// <summary>
    /// Scene-level MonoInstaller that binds <see cref="SqliteSaveLoader"/> as the <see cref="SaveLoader"/>
    /// and wires all required internal dependencies including <see cref="JsonSerializer"/>.
    /// Add this to your MonoContext when you want SQLite-backed persistence.
    /// Configure the database file name via the <see cref="_fileName"/> Inspector field.
    /// <para><b>Platform note:</b> WebGL is not supported.</para>
    /// </summary>
    public class SqliteSaveLoaderInstaller : MonoInstaller
    {
        [SerializeField] private string _fileName = "SaveData.db";

        [Tooltip("Opens the connection with SQLITE_OPEN_FULLMUTEX so it is safe to use from " +
                 "multiple threads. Enable this when using GameDataPersistence.SaveAsync().")]
        [SerializeField] private bool _fullMutex = false;

        [Tooltip("PRAGMA synchronous. Default (FULL): every commit is synced to disk. Normal: synced at WAL " +
                 "checkpoints - an OS crash or power loss may lose the last commits, the database stays " +
                 "consistent. Off: never synced - fastest, but an OS crash or power loss can corrupt the " +
                 "database. An application crash loses nothing in any mode.")]
        [SerializeField] private SqliteSynchronousMode _synchronous = SqliteSynchronousMode.Default;

        // Replaced by _synchronous in 1.13. Still read so scenes and prefabs saved before keep their
        // setting; OnValidate moves it over when the object is next edited.
        [SerializeField, HideInInspector] private bool _synchronousOff = false;

        private static readonly string[] ValidExtensions = { ".db", ".sqlite", ".sqlite3", ".db3" };

        public override void InstallBindings(Binder binder)
        {
            binder.Bind<SaveLoader>()
                .ToNew<SqliteSaveLoader>()
                .WithArgument(new SqliteSaveLoader.Arguments
                {
                    FileName = ResolveFileName(_fileName),
                    FullMutex = _fullMutex,
                    Synchronous = _synchronousOff ? SqliteSynchronousMode.Off : _synchronous,
                })
                .AsSingle();

            binder.BindToNewSelf<JsonSerializer>()
                .AsSingle();
        }

        private void OnValidate()
        {
            if (!_synchronousOff)
                return;
            _synchronous = SqliteSynchronousMode.Off;
            _synchronousOff = false;
        }

        private static string ResolveFileName(string fileName)
        {
            string extension = Path.GetExtension(fileName);
            if (string.IsNullOrEmpty(extension))
                return fileName + ".db";
            if (Array.IndexOf(ValidExtensions, extension.ToLowerInvariant()) < 0)
                throw new ArgumentException(
                    $"SqliteSaveLoaderInstaller: invalid file extension '{extension}' for '{fileName}'. " +
                    $"Expected one of: {string.Join(", ", ValidExtensions)}");
            return fileName;
        }
    }
}
