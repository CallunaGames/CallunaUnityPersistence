using System;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Calluna.DI;
using Calluna.Persistence;
using Moq;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace Calluna.Persistence.Tests
{
    /// <summary>
    /// Tests for <see cref="SqliteSaveLoader"/>.
    /// Each test uses a unique temp database file so tests are fully isolated.
    /// The file (and any WAL / SHM journals) is deleted in TearDown.
    /// </summary>
    [TestFixture]
    public class SqliteSaveLoaderTests
    {
        private string _tempFileName;
        private SqliteSaveLoader _loader;

        private class SamplePayload
        {
            public string Tag { get; set; }
            public int Count { get; set; }
        }

        [SetUp]
        public void SetUp()
        {
            _tempFileName = $"CallunaTest_{Guid.NewGuid():N}.db";
            _loader = BuildLoader(_tempFileName);
        }

        [TearDown]
        public void TearDown()
        {
            try { ((Cleanable)_loader).Clean(); } catch { /* ignore */ }
            DeleteIfExists(ActualPath);
            DeleteIfExists(ActualPath + "-wal");
            DeleteIfExists(ActualPath + "-shm");
        }

        // -----------------------------------------------------------------------
        // Helpers
        // -----------------------------------------------------------------------

        private static SqliteSaveLoader BuildLoader(string fileName,
            SqliteSynchronousMode synchronous = SqliteSynchronousMode.Default)
        {
            Mock<Resolver> serializerResolver = new Mock<Resolver>();
            serializerResolver.Setup(r => r.ResolveOptional<Newtonsoft.Json.JsonSerializerSettings>())
                .Returns((Newtonsoft.Json.JsonSerializerSettings)null);
            serializerResolver.Setup(r => r.ResolveOptional<Newtonsoft.Json.JsonSerializer>())
                .Returns((Newtonsoft.Json.JsonSerializer)null);

            JsonSerializer serializer = new JsonSerializer();
            ((Injectable)serializer).Inject(serializerResolver.Object);

            Mock<Resolver> loaderResolver = new Mock<Resolver>();
            loaderResolver.Setup(r => r.Resolve<JsonSerializer>()).Returns(serializer);
            loaderResolver.Setup(r => r.Resolve<SqliteSaveLoader.Arguments>())
                .Returns(new SqliteSaveLoader.Arguments { FileName = fileName, Synchronous = synchronous });

            SqliteSaveLoader loader = new SqliteSaveLoader();
            ((Injectable)loader).Inject(loaderResolver.Object);
            return loader;
        }

        private string ActualPath =>
            Path.Combine(UnityEngine.Application.persistentDataPath, _tempFileName);

        private static void DeleteIfExists(string path)
        {
            if (File.Exists(path)) File.Delete(path);
        }

        // -----------------------------------------------------------------------
        // Has
        // -----------------------------------------------------------------------

        [Test]
        [TestCase("has_missing_a")]
        [TestCase("has_missing_b")]
        [Description("Has() for a key that was never saved => returns false")]
        public void Has_MissingKey_ReturnsFalse(string key)
        {
            Assert.That(_loader.Has(key), Is.False);
        }

        [Test]
        [TestCase("has_after_save_1")]
        [TestCase("has_after_save_2")]
        [Description("Has() after Save() => returns true")]
        public void Has_AfterSave_ReturnsTrue(string key)
        {
            _loader.Save(key, 42);

            Assert.That(_loader.Has(key), Is.True);
        }

        // -----------------------------------------------------------------------
        // Load
        // -----------------------------------------------------------------------

        [Test]
        [TestCase("load_missing_1", "default_a")]
        [TestCase("load_missing_2", "default_b")]
        [Description("Load<T>() for a missing key => returns the provided default value")]
        public void Load_MissingKey_ReturnsDefaultValue(string key, string defaultValue)
        {
            string result = _loader.Load<string>(key, defaultValue);

            Assert.That(result, Is.EqualTo(defaultValue));
        }

        [Test]
        [TestCase("roundtrip_1", "Omega", 7)]
        [TestCase("roundtrip_2", "Lambda", -3)]
        [Description("Load<T>() after Save<T>() => returns correct deserialized value (round-trip)")]
        public void Load_AfterSave_ReturnsCorrectValue(string key, string tag, int count)
        {
            SamplePayload original = new SamplePayload { Tag = tag, Count = count };
            _loader.Save(key, original);

            SamplePayload result = _loader.Load<SamplePayload>(key);

            Assert.That(result, Is.Not.Null);
            Assert.That(result.Tag, Is.EqualTo(tag));
            Assert.That(result.Count, Is.EqualTo(count));
        }

        // -----------------------------------------------------------------------
        // Primitive round-trips
        // -----------------------------------------------------------------------

        [Test]
        [TestCase("prim_int_1", 0)]
        [TestCase("prim_int_2", 42)]
        [TestCase("prim_int_3", -7)]
        [Description("Save<int>() then Load<int>() => primitive int round-trips correctly")]
        public void Load_Int_RoundTrip_ReturnsOriginalValue(string key, int value)
        {
            _loader.Save(key, value);

            int result = _loader.Load<int>(key);

            Assert.That(result, Is.EqualTo(value));
        }

        [Test]
        [TestCase("prim_float_1", 0f)]
        [TestCase("prim_float_2", 3.14f)]
        [TestCase("prim_float_3", -1.5f)]
        [Description("Save<float>() then Load<float>() => primitive float round-trips correctly")]
        public void Load_Float_RoundTrip_ReturnsOriginalValue(string key, float value)
        {
            _loader.Save(key, value);

            float result = _loader.Load<float>(key);

            Assert.That(result, Is.EqualTo(value).Within(0.0001f));
        }

        [Test]
        [TestCase("prim_bool_true_1")]
        [TestCase("prim_bool_true_2")]
        [Description("Save<bool>(true) then Load<bool>() => true round-trips correctly")]
        public void Load_BoolTrue_RoundTrip_ReturnsTrue(string key)
        {
            _loader.Save(key, true);

            bool result = _loader.Load<bool>(key);

            Assert.That(result, Is.True);
        }

        [Test]
        [TestCase("prim_bool_false_1")]
        [TestCase("prim_bool_false_2")]
        [Description("Save<bool>(false) then Load<bool>() => false round-trips correctly")]
        public void Load_BoolFalse_RoundTrip_ReturnsFalse(string key)
        {
            _loader.Save(key, false);

            bool result = _loader.Load<bool>(key);

            Assert.That(result, Is.False);
        }

        [Test]
        [TestCase("prim_str_1", "hello")]
        [TestCase("prim_str_2", "world")]
        [TestCase("prim_str_3", "")]
        [Description("Save<string>() then Load<string>() => primitive string round-trips correctly")]
        public void Load_String_RoundTrip_ReturnsOriginalValue(string key, string value)
        {
            _loader.Save(key, value);

            string result = _loader.Load<string>(key);

            Assert.That(result, Is.EqualTo(value));
        }

        // -----------------------------------------------------------------------
        // Cross-instance persistence
        // -----------------------------------------------------------------------

        [Test]
        [TestCase("persist_key_1", "Gamma", 100)]
        [TestCase("persist_key_2", "Delta", 200)]
        [Description("Save<T>() persists data so a second loader instance reading the same file sees it")]
        public void Save_PersistsAcrossNewInstance(string key, string tag, int count)
        {
            SamplePayload original = new SamplePayload { Tag = tag, Count = count };
            _loader.Save(key, original);

            // Close connection so the second instance can open the file cleanly.
            ((Cleanable)_loader).Clean();

            SqliteSaveLoader secondLoader = BuildLoader(_tempFileName);
            SamplePayload result = secondLoader.Load<SamplePayload>(key);
            ((Cleanable)secondLoader).Clean();

            Assert.That(result, Is.Not.Null);
            Assert.That(result.Tag, Is.EqualTo(tag));
            Assert.That(result.Count, Is.EqualTo(count));
        }

        // -----------------------------------------------------------------------
        // Delete
        // -----------------------------------------------------------------------

        [Test]
        [TestCase("delete_key_1")]
        [TestCase("delete_key_2")]
        [Description("Delete() after Save() => Has() returns false")]
        public void Delete_AfterSave_HasReturnsFalse(string key)
        {
            _loader.Save(key, 1);

            _loader.Delete(key);

            Assert.That(_loader.Has(key), Is.False);
        }

        [Test]
        [TestCase("delete_absent_1")]
        [TestCase("delete_absent_2")]
        [Description("Delete() on a key that was never saved => no exception thrown, Has() still returns false")]
        public void Delete_AbsentKey_NoExceptionAndHasReturnsFalse(string key)
        {
            Assert.DoesNotThrow(() => _loader.Delete(key));
            Assert.That(_loader.Has(key), Is.False);
        }

        // -----------------------------------------------------------------------
        // Clear
        // -----------------------------------------------------------------------

        [Test]
        [TestCase("clear_key_1")]
        [TestCase("clear_key_2")]
        [Description("Clear() => database file is deleted, Has() returns false for a previously saved key")]
        public void Clear_DeletesFileAndResetsState(string key)
        {
            _loader.Save(key, 5);

            _loader.Clear();

            Assert.That(_loader.Has(key), Is.False);
            Assert.That(File.Exists(ActualPath), Is.False);
        }

        [Test]
        [TestCase("clear_event_1")]
        [TestCase("clear_event_2")]
        [Description("Clear() => OnClear event raised exactly once")]
        public void Clear_RaisesOnClearExactlyOnce(string key)
        {
            _loader.Save(key, 10);
            int callCount = 0;
            _loader.OnClear += OnClearHandler;

            _loader.Clear();

            Assert.That(callCount, Is.EqualTo(1));
            _loader.OnClear -= OnClearHandler;
            return;

            void OnClearHandler() => callCount++;
        }

        // -----------------------------------------------------------------------
        // Clean (connection management)
        // -----------------------------------------------------------------------

        [Test]
        [TestCase("clean_key_1", 11)]
        [TestCase("clean_key_2", 22)]
        [Description("Clean() closes the connection without throwing; a subsequent Save() reopens it correctly")]
        public void Clean_ClosesThenSubsequentSaveSucceeds(string key, int value)
        {
            _loader.Save(key, value);

            Assert.DoesNotThrow(() => ((Cleanable)_loader).Clean());

            Assert.DoesNotThrow(() => _loader.Save(key, value + 1));

            int result = _loader.Load<int>(key);
            Assert.That(result, Is.EqualTo(value + 1));
        }

        // -----------------------------------------------------------------------
        // Clean — must not close the connection out from under an in-flight operation
        // -----------------------------------------------------------------------

        [Test]
        [Description("Clean() called while an operation holds the connection's lock => blocks until the " +
                      "lock is released, then closes without throwing. Regression test for the shutdown race " +
                      "where DI cleanup order let Clean() close the connection while a background " +
                      "GameDataWriter.SaveAsync() write was still using it (SQLiteException: bad parameter or " +
                      "other API misuse).")]
        public void Clean_WhileOperationHoldsLock_WaitsForReleaseThenCloses()
        {
            // Open the connection before grabbing the lock ourselves.
            _loader.Save("warmup", 1);

            // Simulate an in-flight Save()/Load()/batch call the same way BlockingSaveLoader
            // simulates one in GameDataWriterTests — by holding the lock.
            bool held = true;
            Monitor.Enter(_loader._connectionLock);
            try
            {
                Task cleanTask = Task.Run(() => ((Cleanable)_loader).Clean());

                // While the simulated operation still holds the lock, Clean() must not complete.
                Assert.That(cleanTask.Wait(TimeSpan.FromMilliseconds(300)), Is.False,
                    "Clean() completed while an operation still held the lock.");

                Monitor.Exit(_loader._connectionLock);
                held = false;

                Assert.That(cleanTask.Wait(TimeSpan.FromSeconds(5)), Is.True,
                    "Clean() did not complete shortly after the lock was released.");
            }
            finally
            {
                if (held)
                    Monitor.Exit(_loader._connectionLock);
            }

            Assert.DoesNotThrow(() => _loader.Save("warmup", 2));
        }

        [Test]
        [Description("Clean() whose wait for the lock times out (e.g. a stuck operation) => logs a " +
                      "warning and closes the connection anyway instead of hanging the app on quit forever.")]
        public void Clean_LockWaitTimesOut_LogsWarningAndClosesAnyway()
        {
            _loader.Save("warmup", 1);

            LogAssert.Expect(LogType.Warning, new Regex("timed out waiting"));
            WhileAnotherThreadHoldsLock(() => Assert.DoesNotThrow(() => ((Cleanable)_loader).Clean()));

            // Clean() closed _connection despite the timeout, so this reopens it.
            Assert.DoesNotThrow(() => _loader.Save("warmup", 2));
        }

        // Runs the action with a 100 ms lock timeout while another thread holds the lock, as a stuck
        // operation would. Another thread: the lock is reentrant, so this one would just get it.
        private void WhileAnotherThreadHoldsLock(Action action)
        {
            TimeSpan original = SqliteSaveLoader.CleanLockTimeout;
            SqliteSaveLoader.CleanLockTimeout = TimeSpan.FromMilliseconds(100);
            ManualResetEventSlim lockHeldSignal = new ManualResetEventSlim(false);
            ManualResetEventSlim releaseGate = new ManualResetEventSlim(false);
            Task holderTask = Task.Run(() =>
            {
                lock (_loader._connectionLock)
                {
                    lockHeldSignal.Set();
                    releaseGate.Wait(TimeSpan.FromSeconds(5));
                }
            });

            try
            {
                Assert.That(lockHeldSignal.Wait(TimeSpan.FromSeconds(5)), Is.True,
                    "Background thread never signalled that it acquired the lock.");
                action();
            }
            finally
            {
                releaseGate.Set();
                holderTask.Wait(TimeSpan.FromSeconds(5));
                SqliteSaveLoader.CleanLockTimeout = original;
            }
        }

        // -----------------------------------------------------------------------
        // 1.13.0 — exclusive operations, Archive/Clear give up on a timeout, synchronous mode
        // -----------------------------------------------------------------------

        [Test]
        [Description("An operation of another thread while a batch is open => waits for the commit instead of " +
                     "running inside the batch's transaction (where a rollback would have taken it along).")]
        public void Batch_OperationOfAnotherThread_WaitsForCommit()
        {
            IBatchableSaveLoader batch = _loader;
            batch.BeginBatch();
            bool batchOpen = true;
            try
            {
                _loader.Save("inBatch", 1);
                Task other = Task.Run(() => _loader.Save("other", 2));

                Assert.That(other.Wait(TimeSpan.FromMilliseconds(300)), Is.False,
                    "The other thread's Save() ran while the batch was open.");

                batch.RollbackBatch();
                batchOpen = false;

                Assert.That(other.Wait(TimeSpan.FromSeconds(5)), Is.True);
            }
            finally
            {
                if (batchOpen)
                    batch.RollbackBatch();
            }

            Assert.That(_loader.Has("inBatch"), Is.False);
            Assert.That(_loader.Load<int>("other"), Is.EqualTo(2), "The rollback took the other thread's write along.");
        }

        [Test]
        [Description("RollbackBatch after a batch already ended => does nothing (GameDataWriter rolls back " +
                     "after a CommitBatch that threw, which ended the batch itself).")]
        public void RollbackBatch_WithoutBatch_DoesNothing()
        {
            _loader.Save("key", 1);

            Assert.DoesNotThrow(() => ((IBatchableSaveLoader)_loader).RollbackBatch());
            Assert.That(_loader.Load<int>("key"), Is.EqualTo(1));
        }

        [Test]
        [Description("Archive() while an operation doesn't finish in time => TimeoutException, the database " +
                     "stays where it is. Before 1.13.0 its files were moved while still in use.")]
        public void Archive_LockWaitTimesOut_ThrowsAndLeavesDatabase()
        {
            _loader.Save("key", 1);

            WhileAnotherThreadHoldsLock(() =>
                Assert.Throws<TimeoutException>(() => ((IArchivableSaveLoader)_loader).Archive(".archived")));

            Assert.That(File.Exists(ActualPath + ".archived"), Is.False);
            Assert.That(_loader.Load<int>("key"), Is.EqualTo(1));
        }

        [Test]
        [Description("Clear() while an operation doesn't finish in time => TimeoutException, nothing deleted, " +
                     "OnClear not raised.")]
        public void Clear_LockWaitTimesOut_ThrowsAndLeavesDatabase()
        {
            _loader.Save("key", 1);
            bool cleared = false;
            _loader.OnClear += () => cleared = true;

            WhileAnotherThreadHoldsLock(() => Assert.Throws<TimeoutException>(() => _loader.Clear()));

            Assert.That(cleared, Is.False);
            Assert.That(_loader.Load<int>("key"), Is.EqualTo(1));
        }

        [Test]
        [Description("Archive() inside a batch => InvalidOperationException, the batch can still be committed.")]
        public void Archive_InsideBatch_Throws()
        {
            IBatchableSaveLoader batch = _loader;
            batch.BeginBatch();
            _loader.Save("key", 1);

            Assert.Throws<InvalidOperationException>(() => ((IArchivableSaveLoader)_loader).Archive(".archived"));
            batch.CommitBatch();

            Assert.That(_loader.Load<int>("key"), Is.EqualTo(1));
        }

        [TestCase(SqliteSynchronousMode.Default)]
        [TestCase(SqliteSynchronousMode.Normal)]
        [TestCase(SqliteSynchronousMode.Off)]
        [Description("Every synchronous mode => data is saved and read back by a new instance.")]
        public void SynchronousMode_SavesAndLoads(SqliteSynchronousMode mode)
        {
            ((Cleanable)_loader).Clean();
            SqliteSaveLoader loader = BuildLoader(_tempFileName, mode);
            loader.Save("key", 5);
            ((Cleanable)loader).Clean();

            SqliteSaveLoader fresh = BuildLoader(_tempFileName, mode);
            try
            {
                Assert.That(fresh.Load<int>("key"), Is.EqualTo(5));
            }
            finally
            {
                ((Cleanable)fresh).Clean();
            }
        }

        // -----------------------------------------------------------------------
        // 1.8.0 — Has() before the connection is open, operations after Clean(), batches
        // -----------------------------------------------------------------------

        [Test]
        [Description("Has() as the first call on a new instance with existing data => true. Before 1.8.0 it " +
                     "returned false until another call had opened the connection.")]
        public void Has_FirstCallOnExistingDatabase_ReturnsTrue()
        {
            _loader.Save("existing", 1);
            ((Cleanable)_loader).Clean();

            SqliteSaveLoader fresh = BuildLoader(_tempFileName);
            try
            {
                Assert.That(fresh.Has("existing"), Is.True);
            }
            finally
            {
                ((Cleanable)fresh).Clean();
            }
        }

        [Test]
        [Description("Has() without a database file => false, and no database file is created.")]
        public void Has_NoDatabase_ReturnsFalseWithoutCreatingIt()
        {
            Assert.That(_loader.Has("anything"), Is.False);
            Assert.That(File.Exists(ActualPath), Is.False);
        }

        [Test]
        [Description("Save() and Load() after Clean() => work, without leaving a connection open " +
                     "(the database file can be deleted right away).")]
        public void AfterClean_SaveAndLoad_WorkWithoutLeavingConnectionOpen()
        {
            _loader.Save("key", 1);
            ((Cleanable)_loader).Clean();

            _loader.Save("key", 2);

            Assert.That(_loader.Load<int>("key"), Is.EqualTo(2));
            Assert.That(_loader.Has("key"), Is.True);
            Assert.DoesNotThrow(() => File.Delete(ActualPath), "A connection was left open after Clean().");
        }

        [Test]
        [Description("A batch after Clean() => committed on a short-lived connection, nothing left open.")]
        public void AfterClean_Batch_CommitsWithoutLeavingConnectionOpen()
        {
            _loader.Save("warmup", 0);
            ((Cleanable)_loader).Clean();
            IBatchableSaveLoader batch = _loader;

            batch.BeginBatch();
            _loader.Save("a", 1);
            _loader.Save("b", 2);
            batch.CommitBatch();

            SqliteSaveLoader fresh = BuildLoader(_tempFileName);
            try
            {
                Assert.That(fresh.Load<int>("a"), Is.EqualTo(1));
                Assert.That(fresh.Load<int>("b"), Is.EqualTo(2));
            }
            finally
            {
                ((Cleanable)fresh).Clean();
            }
            Assert.DoesNotThrow(() => File.Delete(ActualPath), "A connection was left open after the batch.");
        }

        [Test]
        [Description("Clean() during a batch => waits until the batch is committed, so the transaction isn't cut off.")]
        public void Clean_DuringBatch_WaitsUntilCommit()
        {
            IBatchableSaveLoader batch = _loader;
            ManualResetEventSlim inBatch = new ManualResetEventSlim(false);
            ManualResetEventSlim proceed = new ManualResetEventSlim(false);
            Task batchTask = Task.Run(() =>
            {
                batch.BeginBatch();
                _loader.Save("a", 1);
                inBatch.Set();
                proceed.Wait(TimeSpan.FromSeconds(5));
                _loader.Save("b", 2);
                batch.CommitBatch();
            });

            Assert.That(inBatch.Wait(TimeSpan.FromSeconds(5)), Is.True, "The batch never started.");
            Task cleanTask = Task.Run(() => ((Cleanable)_loader).Clean());
            Assert.That(cleanTask.Wait(200), Is.False, "Clean() must wait for the running batch.");

            proceed.Set();
            Assert.That(batchTask.Wait(TimeSpan.FromSeconds(5)), Is.True);
            Assert.That(cleanTask.Wait(TimeSpan.FromSeconds(5)), Is.True);

            SqliteSaveLoader fresh = BuildLoader(_tempFileName);
            try
            {
                Assert.That(fresh.Load<int>("a"), Is.EqualTo(1));
                Assert.That(fresh.Load<int>("b"), Is.EqualTo(2));
            }
            finally
            {
                ((Cleanable)fresh).Clean();
            }
        }

        [Test]
        [Description("RollbackBatch() => the batch's writes are discarded.")]
        public void Batch_Rollback_DiscardsWrites()
        {
            _loader.Save("warmup", 0);
            IBatchableSaveLoader batch = _loader;

            batch.BeginBatch();
            _loader.Save("a", 1);
            batch.RollbackBatch();

            Assert.That(_loader.Has("a"), Is.False);
        }

        // -----------------------------------------------------------------------
        // 1.9.0 — Archive (used by GameDataPersistence.RestoreBackup)
        // -----------------------------------------------------------------------

        [Test]
        [Description("Archive() => the database is moved aside with the suffix, and the next write starts a new one.")]
        public void Archive_MovesDatabaseAsideAndStartsEmpty()
        {
            _loader.Save("key", 1);
            string archived = ActualPath + ".archived";

            try
            {
                ((IArchivableSaveLoader)_loader).Archive(".archived");

                Assert.That(File.Exists(archived), Is.True);
                Assert.That(File.Exists(ActualPath), Is.False);
                Assert.That(_loader.Has("key"), Is.False);

                _loader.Save("other", 2);
                Assert.That(_loader.Load<int>("other"), Is.EqualTo(2));
            }
            finally
            {
                ((Cleanable)_loader).Clean();
                DeleteIfExists(archived);
                DeleteIfExists(archived + "-wal");
                DeleteIfExists(archived + "-shm");
            }
        }

        // -----------------------------------------------------------------------
        // 1.12.0 — UnreadableDataException for broken data only
        // -----------------------------------------------------------------------

        [Test]
        [Description("A file that isn't a database => UnreadableDataException, and the file isn't left open " +
                     "(it can be kept aside right away).")]
        public void NotADatabase_ThrowsUnreadableDataAndKeepsNoFileOpen()
        {
            File.WriteAllText(ActualPath, new string('x', 4096));

            Assert.Throws<UnreadableDataException>(() => _loader.Has("key"));
            Assert.Throws<UnreadableDataException>(() => _loader.Load("key", 0));
            Assert.DoesNotThrow(() => File.Move(ActualPath, ActualPath + ".moved"));
            DeleteIfExists(ActualPath + ".moved");
        }

        [Test]
        [Description("An entry that isn't valid JSON => UnreadableDataException.")]
        public void InvalidJsonEntry_ThrowsUnreadableData()
        {
            _loader.Save("key", 1);
            ((Cleanable)_loader).Clean();
            using (SQLite.SQLiteConnection connection = new SQLite.SQLiteConnection(ActualPath))
                connection.Execute("UPDATE entries SET value = ? WHERE key = ?", "{broken", "key");

            SqliteSaveLoader fresh = BuildLoader(_tempFileName);
            try
            {
                Assert.Throws<UnreadableDataException>(() => fresh.Load("key", 0));
            }
            finally
            {
                ((Cleanable)fresh).Clean();
            }
        }
    }
}
