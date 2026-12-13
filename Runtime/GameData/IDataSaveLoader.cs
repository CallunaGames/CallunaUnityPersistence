using Newtonsoft.Json.Linq;

namespace Calluna.Persistence
{
    public interface IDataSaveLoader
    {
        string DataId { get; }
        void Load(JToken value);
        void LoadDefault();
        JToken GetSerializedData();

        /// <summary>
        /// Returns true if this loader's data has changed since the last successful Save().
        /// Defaults to true so all loaders are saved unless they explicitly opt into dirty tracking.
        /// To opt in: override IsDirty and MarkClean() with your own flag, and set that flag to true
        /// whenever data is mutated.
        /// </summary>
        bool IsDirty => true;

        /// <summary>
        /// Called automatically by GameDataPersistence after a successful Save().
        /// Loaders that opt into dirty tracking should clear their dirty flag here.
        /// </summary>
        void MarkClean() { }

        /// <summary>
        /// Checks that <paramref name="value"/> - data this loader just serialized - could be loaded
        /// again, without applying it: throws if not. Called by
        /// <see cref="GameDataPersistence.CreateBackupAsync"/> before the data is backed up. Defaults to
        /// no check; <see cref="DataSaveLoader{TData}"/> deserializes the data.
        /// </summary>
        void Verify(JToken value) { }
    }
}
