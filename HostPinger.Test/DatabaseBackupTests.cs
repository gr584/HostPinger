using HostPinger.Core.Data;
using HostPinger.Core.Options;
using HostPinger.Core.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework.Constraints;

namespace HostPinger.Test
{
    /// <summary>
    /// Exercises <see cref="DatabaseBackup"/> against real files, because what it does — copy,
    /// validate, swap — is exactly the part an in-memory database cannot stand in for.
    /// </summary>
    public class DatabaseBackupTests
    {
        /// <summary>The last migration 1.12.0 shipped, with both index rebuilds still to come.</summary>
        private const string LastIn1_12 = "20260829041132_AddUserSettings";

        /// <summary>The last migration with the attempts' times stored as text.</summary>
        private const string LastWithTextTimes = "20261016020813_AddRoundtripToPartialPingIndexes";

        private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

        /// <summary>The password of the backups the uploads restore.</summary>
        private const string BackupPassword = "the backup's password";

        /// <summary>Its hash, made once for the run: each one is a tenth of a second of hashing.</summary>
        private static readonly string BackupHash = PasswordHash.Hash(BackupPassword);

        private string _directory = null!;
        private string _dbPath = null!;

        /// <summary>
        /// Where <see cref="KeepWhatIsReplacedAsync"/> copies the database a restore replaces, which
        /// goes with the rename that puts the backup in its place.
        /// </summary>
        private string _replaced = null!;

        private DatabaseFileGate _fileGate = null!;
        private DbContextOptions<HostPingerDbContext> _options = null!;
        private UserSettingsStore _store = null!;
        private HostSummaryCache _summaries = null!;
        private DatabaseBackup _backup = null!;
        private TestLogger<DatabaseBackup> _log = null!;

        [SetUp]
        public async Task SetUp()
        {
            _directory = Path.Combine(Path.GetTempPath(), $"hostpinger-test-{Guid.NewGuid():N}");
            Directory.CreateDirectory(_directory);
            _dbPath = Path.Combine(_directory, "hostpinger.db");
            _replaced = Path.Combine(_directory, "replaced.db");

            // Through a gate of its own, as the application's factory goes through one, so that a
            // restore's own connections have to be let through it.
            _fileGate = new DatabaseFileGate();
            _options = OptionsFor(_dbPath, _fileGate);

            // Migrated rather than EnsureCreated, because validation and restore both read the
            // migration history — the shape a real database has.
            await using (var db = new HostPingerDbContext(_options))
            {
                await db.Database.MigrateAsync();
            }

            _store = new UserSettingsStore(
                new TestDb.Factory(_options),
                new TestOptionsMonitor<PingerOptions>(new PingerOptions()),
                new TestOptionsMonitor<SecurityOptions>(new SecurityOptions()));
            _summaries = new HostSummaryCache(new TestDb.Factory(_options), _store, NullLogger<HostSummaryCache>.Instance);
            _log = new TestLogger<DatabaseBackup>();
            _backup = new DatabaseBackup(
                new PingerPaths(_dbPath),
                new TestDb.Factory(_options),
                _store,
                new MaintenanceGate(),
                _fileGate,
                _summaries,
                _log)
            {
                BeforeReplacing = KeepWhatIsReplacedAsync,
            };
        }

        [TearDown]
        public void TearDown()
        {
            _summaries.Dispose();
            SqliteConnection.ClearAllPools();
            Directory.Delete(_directory, recursive: true);
        }

        [Test]
        public async Task CreateSnapshot_ProducesStandaloneEqualDatabase()
        {
            await SeedHostWithAttemptsAsync(_options, "seeded.example", attempts: 250);

            var snapshotPath = await _backup.CreateSnapshotAsync();

            Assert.That(Path.GetDirectoryName(snapshotPath), Is.EqualTo(_directory),
                "the snapshot must land beside the database, the only directory the service can write");

            await using (var copy = new HostPingerDbContext(OptionsFor(snapshotPath)))
            {
                Assert.Multiple(async () =>
                {
                    Assert.That(await copy.Hosts.Select(h => h.Address).SingleAsync(), Is.EqualTo("seeded.example"));
                    Assert.That(await copy.PingAttempts.CountAsync(), Is.EqualTo(250));
                    Assert.That(await IntegrityCheckAsync(snapshotPath), Is.EqualTo("ok"));
                });
            }

            await using var source = new HostPingerDbContext(_options);
            Assert.That(await source.PingAttempts.CountAsync(), Is.EqualTo(250),
                "taking a snapshot must leave the live database untouched");
            Assert.That(Lines(_log), StartingAs(new[]
            {
                (LogLevel.Information, "Writing a backup snapshot of about "),
                (LogLevel.Information, "The backup snapshot is written: "),
            }), "the log says when the copy starts and when it is done");
        }

        [Test]
        public async Task ValidateBackup_RejectsGarbageFile()
        {
            var garbagePath = Path.Combine(_directory, "garbage.bin");
            await File.WriteAllBytesAsync(garbagePath, [1, 2, 3, 4, 5, 6, 7, 8]);

            Assert.That(await _backup.ValidateBackupAsync(garbagePath), Is.EqualTo("This file is not an SQLite database."));
        }

        [Test]
        public async Task ValidateBackup_RejectsDatabaseWithoutMigrationHistory()
        {
            // EnsureCreated builds the schema without recording migrations, which is also the
            // shape of any foreign SQLite file: valid database, not a HostPinger one.
            var foreignPath = Path.Combine(_directory, "foreign.db");
            await using (var db = new HostPingerDbContext(OptionsFor(foreignPath)))
            {
                await db.Database.EnsureCreatedAsync();
            }

            Assert.That(await _backup.ValidateBackupAsync(foreignPath), Is.EqualTo("No HostPinger schema was found in this file."));
        }

        /// <summary>
        /// A history row with no id is nothing a migration writes, so the file is refused like any
        /// other without HostPinger's schema. Reading the id threw instead, past everything that
        /// reports a refused file, which left the page's overlay on the check with nothing said.
        /// </summary>
        [Test]
        public async Task ValidateBackup_RejectsAMigrationHistoryWithNoId()
        {
            var craftedPath = Path.Combine(_directory, "crafted.db");
            await using (var connection = new SqliteConnection($"Data Source={craftedPath};Pooling=False"))
            {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = "CREATE TABLE __EFMigrationsHistory (MigrationId TEXT);"
                    + "INSERT INTO __EFMigrationsHistory VALUES (NULL);";
                await command.ExecuteNonQueryAsync();
            }

            Assert.That(await _backup.ValidateBackupAsync(craftedPath), Is.EqualTo("No HostPinger schema was found in this file."));
        }

        [Test]
        public async Task ValidateBackup_RejectsNewerMigrations()
        {
            var newerPath = Path.Combine(_directory, "newer.db");
            await using (var db = new HostPingerDbContext(OptionsFor(newerPath)))
            {
                await db.Database.MigrateAsync();
                await db.Database.ExecuteSqlRawAsync(
                    "INSERT INTO __EFMigrationsHistory (MigrationId, ProductVersion) VALUES ('99991231000000_FromTheFuture', '99.0.0');");
            }

            Assert.That(await _backup.ValidateBackupAsync(newerPath), Is.EqualTo("This backup was made by a newer version of HostPinger."));
        }

        /// <summary>
        /// A schema level above this build's is a newer build's file, refused by the check, before a
        /// restore asks for its password, as a migration it does not know is.
        /// </summary>
        [Test]
        public async Task ValidateBackup_RejectsANewerSchemaLevel()
        {
            var newerPath = Path.Combine(_directory, "newer-level.db");
            await using (var db = new HostPingerDbContext(OptionsFor(newerPath)))
            {
                await db.Database.MigrateAsync();
                await db.Database.ExecuteSqlRawAsync($"PRAGMA user_version = {HostPingerDatabase.SchemaLevel + 1};");
            }

            Assert.That(await _backup.ValidateBackupAsync(newerPath), Is.EqualTo("This backup was made by a newer version of HostPinger."));
        }

        [Test]
        public async Task ValidateBackup_AcceptsOlderDatabase()
        {
            // A backup from an older build has the earlier migrations and not the later ones;
            // deleting the newest history row reproduces that shape without keeping old builds
            // around. Restore migrates such a file up, so validation must let it through.
            var olderPath = Path.Combine(_directory, "older.db");
            await using (var db = new HostPingerDbContext(OptionsFor(olderPath)))
            {
                await db.Database.MigrateAsync();
                await db.Database.ExecuteSqlRawAsync(
                    "DELETE FROM __EFMigrationsHistory WHERE MigrationId = (SELECT MAX(MigrationId) FROM __EFMigrationsHistory);");
            }

            Assert.That(await _backup.ValidateBackupAsync(olderPath), Is.Null);
        }

        [Test]
        public async Task ValidateBackup_AcceptsItsOwnSnapshot()
        {
            var snapshotPath = await _backup.CreateSnapshotAsync();

            Assert.That(await _backup.ValidateBackupAsync(snapshotPath), Is.Null);
        }

        /// <summary>
        /// The migrations define no triggers and no views, so a file with either was shaped by
        /// something else. The trigger here writes the backup's own password back whenever the
        /// settings change, which is what a restored one of these did: neither the Password page
        /// nor --remove-password could get rid of the password it planted.
        /// </summary>
        [TestCase("CREATE TRIGGER KeepPassword AFTER UPDATE ON UserSettings BEGIN UPDATE UserSettings SET Value = 'planted' WHERE Key = 'Security:PasswordHash'; END;")]
        [TestCase("CREATE VIEW Everything AS SELECT * FROM Hosts;")]
        public async Task ValidateBackup_RefusesAFileDefiningATriggerOrAView(string definition)
        {
            var craftedPath = Path.Combine(_directory, "crafted.db");
            await using (var db = new HostPingerDbContext(OptionsFor(craftedPath)))
            {
                await db.Database.MigrateAsync();
                await db.Database.ExecuteSqlRawAsync(definition);
            }

            Assert.That(await _backup.ValidateBackupAsync(craftedPath),
                Is.EqualTo("This file defines triggers or views, which a HostPinger database never has."));
        }

        /// <summary>
        /// A restore moves the backup over the database and puts its settings in force, and keeps
        /// no copy of the database it replaced: the old file goes with the rename.
        /// </summary>
        [Test]
        public async Task Restore_MovesTheBackupOverTheDatabaseAndPutsItsSettingsInForce()
        {
            await SeedHostWithAttemptsAsync(_options, "current.example", attempts: 1);
            await StagePasswordAsync(_options, "current-hash");

            var backupPath = Path.Combine(_directory, "uploaded.db");
            var backupOptions = OptionsFor(backupPath);
            await using (var db = new HostPingerDbContext(backupOptions))
            {
                await db.Database.MigrateAsync();
            }

            await SeedHostWithAttemptsAsync(backupOptions, "backup.example", attempts: 3);
            await StagePasswordAsync(backupOptions, "backup-hash");

            await _store.LoadAsync();
            Assert.That(_store.PasswordHash, Is.EqualTo("current-hash"), "the state before the restore");

            await _backup.RestoreAsync(backupPath);

            await using var live = new HostPingerDbContext(_options);
            Assert.Multiple(async () =>
            {
                Assert.That(await live.Hosts.Select(h => h.Address).SingleAsync(), Is.EqualTo("backup.example"),
                    "the live path must now answer with the backup's data");
                Assert.That(await live.PingAttempts.CountAsync(), Is.EqualTo(3));
                Assert.That(_store.PasswordHash, Is.EqualTo("backup-hash"),
                    "the settings snapshot must already reflect the restored file");
                Assert.That(await AddressesAsync(_replaced), Is.EqualTo(new[] { "current.example" }),
                    "the database replaced was whole until the backup went over it");
                Assert.That(FilesBesideTheDatabase(), Is.Empty,
                    "and nothing of it is kept, while the swap consumes the uploaded file");
            });
        }

        /// <summary>
        /// A backup brings the size limit of the install it was taken on, whose disk may have been
        /// bigger. One this disk cannot safely hold is lowered to the safe limit in the backup
        /// before the swap, so it is in force from the first round, and the restore says what it
        /// was and what it is, and how much of the restored history is over it. That much is the
        /// oldest, and the rounds prune it a slice at a time; the restore itself keeps it all.
        /// </summary>
        [Test]
        public async Task Restore_LowersABackupsSizeLimitThatThisDiskCannotSafelyHold()
        {
            var backupPath = await BackupWithAsync("backup.example", "backup-hash");
            await SeedHostWithAttemptsAsync(OptionsFor(backupPath), "busy.example", attempts: 40_000);
            await StageSizeLimitAsync(OptionsFor(backupPath), "500000");
            SqliteConnection.ClearAllPools();
            var log = new TestLogger<DatabaseBackup>();
            var crampedAfterwards = Cramped(freeBytes: 0, log);

            var lowered = await crampedAfterwards.RestoreAsync(backupPath);

            var restoredBytes = Convert.ToInt64(await ScalarAsync(_dbPath, "SELECT page_count * page_size FROM pragma_page_count(), pragma_page_size();"));
            Assert.Multiple(async () =>
            {
                Assert.That(lowered?.FromMb, Is.EqualTo(500_000));
                Assert.That(lowered?.ToMb, Is.EqualTo(1), "the least a limit can be, on a disk with nothing free");
                Assert.That(lowered?.OverBytes, Is.EqualTo(restoredBytes - (1024 * 1024)).Within(16 * 1024));
                Assert.That(_store.CurrentPinger.MaxDatabaseSizeMb, Is.EqualTo(1), "in force");
                Assert.That(await ScalarAsync(_dbPath, "SELECT Value FROM UserSettings WHERE Key = 'Pinger:MaxDatabaseSizeMb';"),
                    Is.EqualTo("1"), "and stored in the restored file");
                Assert.That(await ScalarAsync(_dbPath, "SELECT COUNT(*) FROM PingAttempts;"), Is.EqualTo(40_003L),
                    "the restore itself prunes nothing");
                Assert.That(log.Entries.Where(e => e.Level >= LogLevel.Warning).Select(e => e.Message), Has.One.Items
                    .And.All.StartsWith("The restored backup's size limit, 500000 MB,"));
                Assert.That(log.Entries[^1].Message, Does.StartWith("The restored backup's size limit"),
                    "after the line that says the restore is done");
            });
        }

        /// <summary>
        /// The room the safe limit is measured against is the room the database will have once the
        /// restore is done: what is free now, the database being replaced, which is deleted after
        /// the swap, and the backup, which becomes the database. Here the two databases are about
        /// the same size and the free space is just the margin, so leaving either out halves it.
        /// </summary>
        [Test]
        public async Task Restore_MeasuresTheSafeLimitAgainstTheRoomItLeaves()
        {
            await SeedHostWithAttemptsAsync(_options, "current.example", attempts: 150_000);
            var backupPath = await BackupWithAsync("backup.example", "backup-hash");
            await SeedHostWithAttemptsAsync(OptionsFor(backupPath), "busy.example", attempts: 150_000);
            await StageSizeLimitAsync(OptionsFor(backupPath), "500000");
            SqliteConnection.ClearAllPools();
            var replacedBytes = DatabaseSizeLimit.FootprintBytes(_dbPath);
            var backupBytes = new FileInfo(backupPath).Length;
            var expected = DatabaseSizeLimit.SafeLimitMbFor(DatabaseBackup.FreeSpaceMarginBytes + replacedBytes + backupBytes);
            Assert.That(expected, Is.GreaterThan(4), "both databases count for something");

            var lowered = await Cramped(freeBytes: DatabaseBackup.FreeSpaceMarginBytes).RestoreAsync(backupPath);

            Assert.That(lowered?.ToMb, Is.EqualTo(expected).Within(1));
        }

        /// <summary>A backup's size limit that this disk can hold is restored as it is.</summary>
        [Test]
        public async Task Restore_KeepsABackupsSizeLimitThatFits()
        {
            var backupPath = await BackupWithAsync("backup.example", "backup-hash");
            await StageSizeLimitAsync(OptionsFor(backupPath), "300");
            SqliteConnection.ClearAllPools();

            var lowered = await Cramped(freeBytes: 2048L * 1024 * 1024).RestoreAsync(backupPath);

            Assert.Multiple(() =>
            {
                Assert.That(lowered, Is.Null);
                Assert.That(_store.CurrentPinger.MaxDatabaseSizeMb, Is.EqualTo(300));
            });
        }

        /// <summary>
        /// A backup with no size limit gets the safe one: one storing the 0 that used to turn
        /// pruning off, and one storing none, which leaves this install's configured limit in
        /// force, here the default 1024 MB, more than the disk can take.
        /// </summary>
        [TestCase("0", 0)]
        [TestCase(null, 1024)]
        public async Task Restore_GivesABackupWithoutASafeSizeLimitTheSafeOne(string? stored, int brought)
        {
            var backupPath = await BackupWithAsync("backup.example", "backup-hash");
            if (stored is not null)
            {
                await StageSizeLimitAsync(OptionsFor(backupPath), stored);
            }

            SqliteConnection.ClearAllPools();

            var lowered = await Cramped(freeBytes: 100L * 1024 * 1024).RestoreAsync(backupPath);

            Assert.Multiple(() =>
            {
                Assert.That(lowered?.FromMb, Is.EqualTo(brought));
                Assert.That(lowered?.ToMb, Is.InRange(1, 99));
                Assert.That(_store.CurrentPinger.MaxDatabaseSizeMb, Is.EqualTo(lowered?.ToMb));
                Assert.That(lowered?.OverBytes, Is.Zero, "the backup is well under it");
            });
        }

        /// <summary>The upload's restore hands back what became of the backup's size limit.</summary>
        [Test]
        public async Task RestoreUpload_SaysWhatTheBackupsSizeLimitWasLoweredTo()
        {
            var backupPath = await BackupWithAsync("backup.example", BackupHash);
            await StageSizeLimitAsync(OptionsFor(backupPath), "500000");
            SqliteConnection.ClearAllPools();
            var upload = new UploadStream(await File.ReadAllBytesAsync(backupPath));

            // Room for the upload with the margin, and not much more.
            var result = await Cramped(freeBytes: 70L * 1024 * 1024).RestoreUploadAsync(upload, upload.Size, Answering(BackupPassword));

            Assert.Multiple(() =>
            {
                Assert.That(result.Refusal, Is.Null);
                Assert.That(result.LimitLowered, Is.EqualTo(new SizeLimitLowered(500_000, 3, 0)));
                Assert.That(_store.CurrentPinger.MaxDatabaseSizeMb, Is.EqualTo(3));
            });
        }

        /// <summary>
        /// The host summary keeps a connection of its own open, which a swap leaves pointing at the
        /// file it replaced. A restore has it let go and read again, so the Hosts page shows the
        /// backup's hosts rather than the ones that were restored over.
        /// </summary>
        [Test]
        public async Task Restore_HandsTheHostSummaryTheRestoredHosts()
        {
            await SeedHostWithAttemptsAsync(_options, "current.example", attempts: 1);
            var backupPath = Path.Combine(_directory, "uploaded.db");
            var backupOptions = OptionsFor(backupPath);
            await using (var db = new HostPingerDbContext(backupOptions))
            {
                await db.Database.MigrateAsync();
            }

            await SeedHostWithAttemptsAsync(backupOptions, "backup.example", attempts: 1);
            await _store.LoadAsync();
            await _summaries.LoadAsync();
            Assert.That(_summaries.Current.Rows.Select(r => r.Host.Address), Is.EqualTo(new[] { "current.example" }),
                "the state before the restore");

            await _backup.RestoreAsync(backupPath);
            await _summaries.PollAsync();

            Assert.That(_summaries.Current.Rows.Select(r => r.Host.Address), Is.EqualTo(new[] { "backup.example" }));
        }

        /// <summary>
        /// A backup comes out of VACUUM INTO in rollback-journal mode, where a long read keeps the
        /// ping rounds from committing. The restore puts it into WAL mode, the mode a new database
        /// starts in, and takes the file it replaces out of WAL mode before the rename, whichever
        /// mode that file was in, so that nothing of its -wal is left under the names that are the
        /// restored file's afterwards: a new database is in WAL mode, and one restored before this
        /// was in the other.
        /// </summary>
        [TestCase("wal")]
        [TestCase("delete")]
        public async Task Restore_PutsTheRestoredDatabaseInWalMode(string replacedMode)
        {
            await SeedHostWithAttemptsAsync(_options, "current.example", attempts: 1);
            var backupPath = await _backup.CreateSnapshotAsync();
            SqliteConnection.ClearAllPools();
            await using (var connection = new SqliteConnection($"Data Source={_dbPath};Pooling=False"))
            {
                await connection.OpenAsync();
                await ScalarAsync(connection, $"PRAGMA journal_mode = {replacedMode};");
            }

            Assert.Multiple(async () =>
            {
                Assert.That(await JournalModeAsync(_dbPath), Is.EqualTo(replacedMode));
                Assert.That(await JournalModeAsync(backupPath), Is.EqualTo("delete"), "the mode VACUUM INTO writes");
            });

            await _backup.RestoreAsync(backupPath);

            Assert.Multiple(async () =>
            {
                Assert.That(await JournalModeAsync(_dbPath), Is.EqualTo("wal"));
                Assert.That(await JournalModeAsync(_replaced), Is.EqualTo("delete"),
                    "the file replaced had left WAL mode before the backup went over it");

                // Switching the upload to WAL mode happens on a connection of its own, closed before
                // the swap; nothing of it may be left under the upload's name.
                Assert.That(Directory.GetFiles(_directory, Path.GetFileName(backupPath) + "*"), Is.Empty,
                    "nothing of the upload is left, a -wal or -shm included");
            });
        }

        /// <summary>
        /// A read still running on the database being replaced is waited out before the swap. The last
        /// connection to close on a WAL database deletes the -wal and -shm beside it by name, and
        /// after the swap those are the restored file's: had the restore gone ahead, closing this
        /// one would have taken them, and whatever was written to the restored file meanwhile would
        /// be invisible to every connection opened after.
        /// </summary>
        [Test]
        public async Task Restore_WaitsOutAReadStillOpenOnTheDatabaseItReplaces()
        {
            await SeedHostWithAttemptsAsync(_options, "current.example", attempts: 1);
            var backupPath = await _backup.CreateSnapshotAsync();

            // Outside the pool, the way a read still running is out of ClearAllPools' reach.
            var reading = new SqliteConnection($"Data Source={_dbPath};Pooling=False");
            await reading.OpenAsync();
            await ScalarAsync(reading, "SELECT COUNT(*) FROM Hosts;");

            // On a thread of its own, because the provider waits out a busy file by sleeping.
            var restore = Task.Run(() => _backup.RestoreAsync(backupPath));
            await Task.WhenAny(restore, Task.Delay(TimeSpan.FromSeconds(2)));
            var restoredWhileReading = restore.IsCompleted;
            await reading.DisposeAsync();
            await restore.WaitAsync(TimeSpan.FromSeconds(30));

            // Written through the pool, where the restore left connections to the restored file
            // open, and read back on a connection opened afterwards.
            await SeedHostWithAttemptsAsync(_options, "after.example", attempts: 1);
            await using var afterwards = new SqliteConnection($"Data Source={_dbPath};Pooling=False");
            await afterwards.OpenAsync();

            Assert.Multiple(async () =>
            {
                Assert.That(restoredWhileReading, Is.False, "the swap waits for the read to finish");
                Assert.That(
                    await ScalarAsync(afterwards, "SELECT COUNT(*) FROM Hosts WHERE Address = 'after.example';"),
                    Is.EqualTo(1L));
            });
        }

        /// <summary>
        /// What a run stopped partway through a snapshot or a restore leaves: the temp file, and
        /// the journal, -wal or -shm SQLite was keeping beside it, which used to stay for good. The
        /// database's own files, and anything else that only starts with the same name, stay.
        /// </summary>
        [Test]
        public async Task DeleteLeftoverTempFiles_SweepsOnlyItsOwn()
        {
            string[] leftovers =
            [
                "hostpinger-backup-dead.tmp", "hostpinger-backup-dead.tmp-journal",
                "hostpinger-restore-dead.tmp", "hostpinger-restore-dead.tmp-journal",
                "hostpinger-restore-dead.tmp-wal", "hostpinger-restore-dead.tmp-shm",
            ];
            foreach (var leftover in leftovers)
            {
                await File.WriteAllTextAsync(Path.Combine(_directory, leftover), "left behind by a crash");
            }

            var notOurs = Path.Combine(_directory, "hostpinger-backup-notes.txt");
            await File.WriteAllTextAsync(notOurs, "somebody's own file");
            var databaseFiles = Directory.GetFiles(_directory, "hostpinger.db*");

            DatabaseBackup.DeleteLeftoverTempFiles(new PingerPaths(_dbPath));

            Assert.Multiple(() =>
            {
                Assert.That(leftovers.Where(leftover => File.Exists(Path.Combine(_directory, leftover))), Is.Empty);
                Assert.That(databaseFiles, Does.Contain(_dbPath));
                Assert.That(databaseFiles.Where(File.Exists), Is.EquivalentTo(databaseFiles),
                    "the database and whatever SQLite keeps beside it are not leftovers");
                Assert.That(File.Exists(notOurs), "a name the sweep does not make is not one of its files");
            });
        }

        /// <summary>
        /// Where an upload lands: beside the database, where the hardened services can write, under
        /// a name of its own each time, and one the sweep at startup recognises as its own.
        /// </summary>
        [Test]
        public void CreateRestoreTempPath_IsBesideTheDatabaseFreshEachTimeAndSweptAtStartup()
        {
            var first = _backup.CreateRestoreTempPath();
            var second = _backup.CreateRestoreTempPath();
            File.WriteAllText(first, "an upload cut off by a restart");

            DatabaseBackup.DeleteLeftoverTempFiles(new PingerPaths(_dbPath));

            Assert.Multiple(() =>
            {
                Assert.That(Path.GetDirectoryName(first), Is.EqualTo(_directory));
                Assert.That(first, Is.Not.EqualTo(second));
                Assert.That(File.Exists(first), Is.False, "swept as a leftover");
            });
        }

        /// <summary>What the headroom checks compare against: the free space of the disk the database is on.</summary>
        [Test]
        public void AvailableFreeBytes_IsWhatTheDatabasesDiskHasFree()
        {
            var expected = new DriveInfo(_directory).AvailableFreeSpace;

            Assert.That(_backup.AvailableFreeBytes(), Is.Positive.And.EqualTo(expected).Within(256L * 1024 * 1024));
        }

        /// <summary>
        /// A snapshot that fails partway leaves nothing behind for a retried download to find.
        /// The attempts table is damaged in the middle, so the copy has begun writing the snapshot
        /// by the time it reaches the damage and gives up.
        /// </summary>
        [Test]
        public async Task CreateSnapshot_LeavesNothingBehindWhenItFails()
        {
            await SeedHostWithAttemptsAsync(_options, "damaged.example", attempts: 5000);
            var brokenPath = Path.Combine(_directory, "broken.db");
            File.Copy(await _backup.CreateSnapshotAsync(), brokenPath);
            await using (var connection = new SqliteConnection($"Data Source={brokenPath};Pooling=False"))
            {
                await connection.OpenAsync();
                var pageSize = Convert.ToInt64(await ScalarAsync(connection, "PRAGMA page_size;"));
                var pages = Convert.ToInt64(await ScalarAsync(connection, "PRAGMA page_count;"));
                await connection.CloseAsync();
                await using var file = new FileStream(brokenPath, FileMode.Open, FileAccess.Write);
                file.Position = pages / 2 * pageSize;
                await file.WriteAsync(Enumerable.Repeat((byte)0x7F, (int)pageSize * 4).ToArray());
            }

            foreach (var leftover in Directory.EnumerateFiles(_directory, "hostpinger-backup-*"))
            {
                File.Delete(leftover);
            }

            var log = new TestLogger<DatabaseBackup>();
            var backup = new DatabaseBackup(
                new PingerPaths(brokenPath),
                new TestDb.Factory(OptionsFor(brokenPath)),
                _store,
                new MaintenanceGate(),
                _fileGate,
                _summaries,
                log);

            Assert.That(async () => await backup.CreateSnapshotAsync(),
                Throws.InstanceOf<IOException>().With.InnerException.InstanceOf<SqliteException>());
            Assert.Multiple(() =>
            {
                Assert.That(Directory.EnumerateFiles(_directory, "hostpinger-backup-*"), Is.Empty);
                Assert.That(Lines(log), StartingAs(new[]
                {
                    (LogLevel.Information, "Writing a backup snapshot of about "),
                    (LogLevel.Warning, "The backup snapshot was not written: "),
                }));
                Assert.That(log.Entries[^1].Exception, Is.InstanceOf<SqliteException>(), "with what SQLite stopped on");
            });
        }

        /// <summary>
        /// A snapshot says how far it has got while it runs, not only once it is done: fractions
        /// that only grow, short of 1 until the 1 at the end. The database is filled until copying
        /// it takes many of the shortened intervals.
        /// </summary>
        [Test]
        public async Task CreateSnapshot_SaysHowFarItHasGot()
        {
            await FillAsync(_dbPath, megabytes: 40);
            var reports = new List<double>();

            await SnapshotsWatchedEvery(TimeSpan.FromMilliseconds(1)).CreateSnapshotAsync(new Recorder<double>(reports.Add));

            Assert.Multiple(() =>
            {
                Assert.That(reports, Is.Ordered);
                Assert.That(reports[^1], Is.EqualTo(1));
                Assert.That(reports[..^1], Has.All.InRange(0, 0.99));
                Assert.That(reports, Has.Some.InRange(0.1, 0.9), "partway through, not only before and after");
            });
        }

        /// <summary>
        /// In WAL mode a backup no longer holds the ping rounds off while it copies. A round coming
        /// due partway through takes the gate and writes, and what it writes lands in the database
        /// and not in the copy, which is of the moment the copy began, and whole.
        /// </summary>
        [Test]
        public async Task CreateSnapshot_LetsTheRoundsRunWhileItCopies()
        {
            await FillAsync(_dbPath, megabytes: 40);
            var gate = new MaintenanceGate();
            var round = (string?)null;
            var backup = new DatabaseBackup(new PingerPaths(_dbPath), new TestDb.Factory(_options), _store, gate, _fileGate, _summaries, NullLogger<DatabaseBackup>.Instance)
            {
                SnapshotProgressInterval = TimeSpan.FromMilliseconds(1),
            };

            var snapshotPath = await backup.CreateSnapshotAsync(new Recorder<double>(fraction =>
            {
                if (fraction is > 0 and < 1 && round is null)
                {
                    round = RoundPartwayThrough(gate, TimeSpan.FromSeconds(1),
                        () => SeedHostWithAttemptsAsync(_options, "during.example", attempts: 1).GetAwaiter().GetResult());
                }
            }));

            Assert.Multiple(async () =>
            {
                Assert.That(round, Is.EqualTo("ran"));
                Assert.That(await AddressesAsync(_dbPath), Is.EqualTo(new[] { "during.example" }));
                Assert.That(await AddressesAsync(snapshotPath), Is.Empty, "the copy is of the moment it began");
                Assert.That(await IntegrityCheckAsync(snapshotPath), Is.EqualTo("ok"));
            });
        }

        /// <summary>
        /// In rollback-journal mode the copy's read would keep a round from committing until the
        /// provider gave up and the round's pings were lost, so there a backup still holds the
        /// rounds off at the gate while it copies, and lets go once it is done.
        /// </summary>
        [Test]
        public async Task CreateSnapshot_HoldsTheRoundsOffInRollbackJournalMode()
        {
            await FillAsync(_dbPath, megabytes: 40);
            SqliteConnection.ClearAllPools();
            await using (var connection = new SqliteConnection($"Data Source={_dbPath};Pooling=False"))
            {
                await connection.OpenAsync();
                await ScalarAsync(connection, "PRAGMA journal_mode = DELETE;");
            }

            var gate = new MaintenanceGate();
            var round = (string?)null;
            var backup = new DatabaseBackup(new PingerPaths(_dbPath), new TestDb.Factory(_options), _store, gate, _fileGate, _summaries, NullLogger<DatabaseBackup>.Instance)
            {
                SnapshotProgressInterval = TimeSpan.FromMilliseconds(1),
            };

            await backup.CreateSnapshotAsync(new Recorder<double>(fraction =>
            {
                if (fraction is > 0 and < 1 && round is null)
                {
                    round = RoundPartwayThrough(gate, TimeSpan.FromMilliseconds(300), () => { });
                }
            }));

            Assert.That(round, Is.EqualTo("held off"));
            using (await gate.AcquireAsync().WaitAsync(Patience))
            {
            }
        }

        /// <summary>
        /// Cancelling stops the copy where it is, where the token alone would let Microsoft.Data.Sqlite
        /// run it to the end; deletes what had been written; and lets go of the maintenance gate, so
        /// the next snapshot goes ahead.
        /// </summary>
        [Test]
        public async Task CreateSnapshot_CancelledStopsTheCopyAndLeavesNothing()
        {
            await FillAsync(_dbPath, megabytes: 40);
            using var cancel = new CancellationTokenSource();
            var reports = new List<double>();
            var log = new TestLogger<DatabaseBackup>();
            var backup = SnapshotsWatchedEvery(TimeSpan.FromMilliseconds(1), log);

            // Once the copy has begun writing, so there is a part-written file to delete.
            var cancelled = backup.CreateSnapshotAsync(
                new Recorder<double>(fraction =>
                {
                    reports.Add(fraction);
                    if (fraction > 0)
                    {
                        cancel.Cancel();
                    }
                }),
                cancel.Token);

            Assert.That(async () => await cancelled, Throws.InstanceOf<OperationCanceledException>());
            Assert.Multiple(() =>
            {
                Assert.That(reports.Max(), Is.LessThan(0.5), "stopped soon after the cancel, not at the end");
                Assert.That(Directory.EnumerateFiles(_directory, "hostpinger-backup-*"), Is.Empty);
                Assert.That(Lines(log), StartingAs(new[]
                {
                    (LogLevel.Information, "Writing a backup snapshot of about "),
                    (LogLevel.Information, "The backup snapshot was cancelled after "),
                }));
            });
            Assert.That(File.Exists(await backup.CreateSnapshotAsync().WaitAsync(Patience)), "the gate was let go of");
        }

        /// <summary>
        /// The check of a file large enough to wait for says about how far it has got as it goes,
        /// always further and never done, which is said by the step after it starting. A small
        /// file's has no measure: it is over before a bar could be read, and the first thing it
        /// could say is most of the way.
        /// </summary>
        [Test]
        public async Task ValidateBackup_SaysHowFarTheCheckHasGot()
        {
            await SeedHostWithAttemptsAsync(_options, "checked.example", attempts: 2000);
            var small = await _backup.CreateSnapshotAsync();
            await FillAsync(_dbPath, megabytes: 40);
            var copy = await _backup.CreateSnapshotAsync();
            var smallReports = new List<double>();
            var reports = new List<double>();

            var smallRefusal = await _backup.ValidateBackupAsync(small, new Recorder<double>(smallReports.Add));
            var refusal = await _backup.ValidateBackupAsync(copy, new Recorder<double>(reports.Add));

            Assert.Multiple(() =>
            {
                Assert.That(smallRefusal, Is.Null);
                Assert.That(smallReports, Is.Empty);
                Assert.That(refusal, Is.Null);
                Assert.That(reports, Has.Count.GreaterThan(1).And.Ordered.And.Unique);
                Assert.That(reports, Has.All.GreaterThan(0).And.All.LessThan(1));
            });
        }

        /// <summary>
        /// A cancel stops the check where it is rather than after the rest of the file: the check
        /// of a large upload outlasts the page that asked for it otherwise, with the restore's turn
        /// taken and the upload on the disk until it ends.
        /// </summary>
        [Test]
        public async Task ValidateBackup_StopsCheckingWhenCancelled()
        {
            await SeedHostWithAttemptsAsync(_options, "checked.example", attempts: 2000);
            await FillAsync(_dbPath, megabytes: 40);
            var copy = await _backup.CreateSnapshotAsync();
            using var cancel = new CancellationTokenSource();
            var reports = new List<double>();

            var cancelled = _backup.ValidateBackupAsync(
                copy,
                new Recorder<double>(fraction =>
                {
                    reports.Add(fraction);
                    cancel.Cancel();
                }),
                cancel.Token);

            // A check left to finish is cancelled too, by the next thing asked of the file, and has
            // nothing more to say meanwhile. Only one that SQLite was stopped in carries SQLite's
            // word for it.
            Assert.That(
                async () => await cancelled,
                Throws.InstanceOf<OperationCanceledException>()
                    .With.InnerException.InstanceOf<SqliteException>()
                    .With.InnerException.Property(nameof(SqliteException.SqliteErrorCode)).EqualTo(9));
            Assert.That(reports, Has.Count.EqualTo(1));
        }

        /// <summary>
        /// A file that starts like a database and is damaged after its header is refused, whether
        /// the damage is somewhere SQLite only notices when it checks — a page of an index that is
        /// no longer a page of one — or somewhere it cannot read past at all, the schema itself.
        /// </summary>
        [TestCase("index")]
        [TestCase("schema")]
        public async Task ValidateBackup_RejectsAFileDamagedAfterItsHeader(string damaged)
        {
            await SeedHostWithAttemptsAsync(_options, "damaged.example", attempts: 2000);
            var copy = await _backup.CreateSnapshotAsync();
            long offset;
            int length;
            await using (var connection = new SqliteConnection($"Data Source={copy};Pooling=False"))
            {
                await connection.OpenAsync();
                var pageSize = Convert.ToInt64(await ScalarAsync(connection, "PRAGMA page_size;"));
                if (damaged == "schema")
                {
                    // The rest of the first page, after the file header, is where the schema lives.
                    offset = 100;
                    length = (int)pageSize - 100;
                }
                else
                {
                    // An index page opens with what kind of page it is and where its entries lie.
                    // Nothing reads this index until something asks for a host's history, so only
                    // the check stands between the file and the swap.
                    var root = Convert.ToInt64(await ScalarAsync(
                        connection, "SELECT rootpage FROM sqlite_master WHERE name = 'IX_PingAttempts_HostId_TimestampUtc';"));
                    offset = (root - 1) * pageSize;
                    length = 8;
                }
            }

            await using (var file = new FileStream(copy, FileMode.Open, FileAccess.Write))
            {
                file.Position = offset;
                await file.WriteAsync(Enumerable.Repeat((byte)0x7F, length).ToArray());
            }

            Assert.That(await _backup.ValidateBackupAsync(copy), Is.EqualTo("The file failed SQLite's integrity check."));
        }

        /// <summary>
        /// Restoring onto an install that has no database yet moves the backup into place.
        /// </summary>
        [Test]
        public async Task Restore_IntoAFreshInstallMovesTheBackupIntoPlace()
        {
            await SeedHostWithAttemptsAsync(_options, "backed-up.example", attempts: 1);
            var backupPath = await _backup.CreateSnapshotAsync();
            SqliteConnection.ClearAllPools();
            foreach (var suffix in new[] { "", "-wal", "-shm" })
            {
                File.Delete(_dbPath + suffix);
            }

            await _backup.RestoreAsync(backupPath);

            await using var db = new HostPingerDbContext(_options);
            Assert.Multiple(async () =>
            {
                Assert.That(await db.Hosts.Select(h => h.Address).ToListAsync(), Is.EqualTo(new[] { "backed-up.example" }));
                Assert.That(FilesBesideTheDatabase(), Is.Empty, "the backup consumed by the move");
            });
        }

        /// <summary>
        /// A connection that holds the database open for the whole of the restore's wait stops the
        /// restore before it replaces anything, with a reason the page can show, rather than a swap
        /// that would let that connection delete the restored file's -wal as it closed.
        /// </summary>
        [Test]
        public async Task Restore_RefusesWhileTheDatabaseStaysInUse()
        {
            await SeedHostWithAttemptsAsync(_options, "kept.example", attempts: 1);
            var backupPath = await _backup.CreateSnapshotAsync();
            await SeedHostWithAttemptsAsync(_options, "since.example", attempts: 1);
            var backup = new DatabaseBackup(
                new PingerPaths(_dbPath),
                new TestDb.Factory(_options),
                _store,
                new MaintenanceGate(),
                _fileGate,
                _summaries,
                NullLogger<DatabaseBackup>.Instance)
            {
                BusyTimeoutSeconds = 1,
            };

            await using (var holding = new SqliteConnection($"Data Source={_dbPath};Pooling=False"))
            {
                await holding.OpenAsync();
                await ScalarAsync(holding, "PRAGMA journal_mode = WAL;");

                var refusal = await Assert.ThrowsAsync<IOException>(() => backup.RestoreAsync(backupPath));
                Assert.That(refusal!.Message, Is.EqualTo("The database stayed in use, so nothing was replaced. Try the restore again."));
            }

            SqliteConnection.ClearAllPools();
            await using var db = new HostPingerDbContext(_options);
            Assert.Multiple(async () =>
            {
                Assert.That(await db.Hosts.CountAsync(h => h.Address == "since.example"), Is.EqualTo(1), "the database was not replaced");
                Assert.That(File.Exists(backupPath), Is.True, "the backup was not consumed");
            });
        }

        /// <summary>
        /// A page writing while a restore waits for the file — another browser saving a host, say —
        /// used to open a connection that went back into the pool still holding the file, so the
        /// restore gave up once its wait ran out; and one that came after the file had left WAL mode
        /// wrote into the file being replaced. Now the page's connection waits at the gate until the
        /// restored file is in place, and the write lands there. The restore's wait is held open
        /// here by a connection from outside the gate, as another process's would be.
        /// </summary>
        [Test]
        public async Task Restore_HoldsBackAPageWriteUntilTheRestoredFileIsInPlace()
        {
            await SeedHostWithAttemptsAsync(_options, "current.example", attempts: 1);
            var backupPath = await BackupWithAsync("backup.example", "backup-hash");

            await using var outside = new SqliteConnection($"Data Source={_dbPath};Pooling=False");
            await outside.OpenAsync();
            await ScalarAsync(outside, "SELECT COUNT(*) FROM Hosts;");

            var restore = Task.Run(() => _backup.RestoreAsync(backupPath));
            await WaitUntilAsync(() => _fileGate.IsShut, "the restore shuts the gate before it waits for the file");
            var write = Task.Run(() => SeedHostWithAttemptsAsync(_options, "written-meanwhile.example", attempts: 1));

            // Long enough for a write that was not held back to have finished.
            await Task.WhenAny(write, Task.Delay(TimeSpan.FromSeconds(1)));
            var writtenWhileShut = write.IsCompleted;
            await outside.CloseAsync();
            await restore.WaitAsync(Patience);
            await write.WaitAsync(Patience);

            Assert.Multiple(async () =>
            {
                Assert.That(writtenWhileShut, Is.False, "the write waits for the restore");
                Assert.That(await AddressesAsync(_dbPath), Is.EqualTo(new[] { "backup.example", "written-meanwhile.example" }),
                    "the write lands in the restored file");
                Assert.That(await AddressesAsync(_replaced), Is.EqualTo(new[] { "current.example" }),
                    "and nothing of it in the file replaced");
                Assert.That(await IntegrityCheckAsync(_dbPath), Is.EqualTo("ok"));
            });
        }

        /// <summary>
        /// In rollback-journal mode an open connection holds no lock between its statements, so
        /// SQLite has nothing to say about it and only the gate keeps a restore from swapping the
        /// file under a page's write. Swapped then, the write's journal sat beside the restored file
        /// under the live name, and the restored file was the next to open it: it rolled the
        /// journal in, with pages of the file it replaced. Here the write is held open on purpose,
        /// over every one of the current file's attempts, until the restore is waiting for it.
        /// </summary>
        [Test]
        public async Task Restore_WaitsForAWriteUnderWayEvenInRollbackJournalMode()
        {
            await SeedHostWithAttemptsAsync(_options, "current.example", attempts: 2000);
            var backupPath = await BackupWithAsync("backup.example", "backup-hash");
            SqliteConnection.ClearAllPools();
            await using (var connection = new SqliteConnection($"Data Source={_dbPath};Pooling=False"))
            {
                await connection.OpenAsync();
                await ScalarAsync(connection, "PRAGMA journal_mode = DELETE;");
            }

            Task restore;
            await using (var page = new HostPingerDbContext(_options))
            {
                await page.Database.OpenConnectionAsync();
                await page.Database.ExecuteSqlRawAsync("BEGIN IMMEDIATE;");
                await page.Database.ExecuteSqlRawAsync("UPDATE PingAttempts SET RoundtripMs = 1000;");

                restore = Task.Run(() => _backup.RestoreAsync(backupPath));
                await WaitUntilAsync(() => _fileGate.IsShut, "the restore asks for the gate");
                await Task.Delay(TimeSpan.FromMilliseconds(300));
                Assert.That(restore.IsCompleted, Is.False, "the restore waits for the write");
                await page.Database.ExecuteSqlRawAsync("COMMIT;");
            }

            await restore.WaitAsync(Patience);

            Assert.Multiple(async () =>
            {
                Assert.That(await IntegrityCheckAsync(_dbPath), Is.EqualTo("ok"));
                Assert.That(await AddressesAsync(_dbPath), Is.EqualTo(new[] { "backup.example" }));
                Assert.That(await ScalarAsync(_dbPath, "SELECT COUNT(*) FROM PingAttempts WHERE RoundtripMs < 1000;"), Is.EqualTo(3L),
                    "the restored file's history is its own");
                Assert.That(await ScalarAsync(_replaced, "SELECT COUNT(*) FROM PingAttempts WHERE RoundtripMs = 1000;"),
                    Is.EqualTo(2000L), "the write committed, to the file replaced");
            });
        }

        /// <summary>
        /// A host's delete takes its history in batches, each committed on its own, and used to let
        /// go of its connection between them. A restore that swapped the file meanwhile had the
        /// remaining batches take the restored file's host with that id, a different host; and the
        /// delete's connection, back in the pool between batches, held the file so that the restore
        /// could rarely get it anyway. Now the delete keeps its connection to the end, and a restore
        /// waits for it and then swaps a file the delete has finished with. The delete is held at
        /// its first statement by a write lock from outside the gate, until the restore is waiting.
        /// </summary>
        [Test]
        public async Task Restore_WaitsForAHostDeleteUnderWayAndLeavesTheRestoredHostsAlone()
        {
            // Four batches' worth, so the delete has statements left after its first.
            await SeedHostWithAttemptsAsync(_options, "doomed.example", attempts: 4 * HostStore.DeleteBatchSize);
            var backupPath = await BackupWithAsync("backup.example", "backup-hash");
            await _store.LoadAsync();
            await _summaries.LoadAsync();
            await _summaries.StartAsync(CancellationToken.None);
            var hosts = new HostStore(new TestDb.Factory(_options), _summaries, NullLogger<HostStore>.Instance);
            var id = _summaries.Current.Rows.Single().Host.Id;

            Task restore;
            Task delete;
            await using (var writeLock = new SqliteConnection($"Data Source={_dbPath};Pooling=False"))
            {
                await writeLock.OpenAsync();
                await ScalarAsync(writeLock, "BEGIN IMMEDIATE;");
                delete = hosts.DeleteAsync(id);
                await WaitUntilAsync(() => _fileGate.OpenConnections == 1, "the delete has its connection open");

                restore = Task.Run(() => _backup.RestoreAsync(backupPath));
                await WaitUntilAsync(() => _fileGate.IsShut, "the restore asks for the gate");
                await Task.Delay(TimeSpan.FromMilliseconds(300));
                Assert.That(restore.IsCompleted, Is.False, "the restore waits for the delete");
                await ScalarAsync(writeLock, "ROLLBACK;");
            }

            await delete.WaitAsync(Patience);
            await restore.WaitAsync(Patience);
            await _summaries.StopAsync(CancellationToken.None);

            Assert.That(id, Is.EqualTo(1), "the host deleted has the id the backup's host has");
            Assert.Multiple(async () =>
            {
                Assert.That(await AddressesAsync(_dbPath), Is.EqualTo(new[] { "backup.example" }));
                Assert.That(await ScalarAsync(_dbPath, "SELECT COUNT(*) FROM PingAttempts;"), Is.EqualTo(3L),
                    "the restored host keeps its history");
                Assert.That(await AddressesAsync(_replaced), Is.Empty, "the delete finished in the file replaced");
                Assert.That(await ScalarAsync(_replaced, "SELECT COUNT(*) FROM PingAttempts;"), Is.EqualTo(0L));
            });
        }

        /// <summary>
        /// A settings save reads the rows it changes, writes them, and then updates the snapshot of
        /// settings in force, which a restore replaces with the rows it read from the backup once
        /// the backup is in place. A restore that swapped the file partway through used to leave the
        /// save writing to the restored file rows it had read from the other, and the snapshot
        /// describing either file. Now the save keeps one connection throughout, so the restore
        /// waits for it: the save goes to the file replaced, and what is in force afterwards is the
        /// restored file's. Here the
        /// interval is stored in the current file and not in the backup, which is what made the
        /// save's update fail against the restored file.
        /// </summary>
        [Test]
        public async Task Restore_PutsTheBackupsSettingsInForceOverASaveThatStartedBeforeIt()
        {
            await StagePasswordAsync(_options, "current-hash");
            var backupPath = await BackupWithAsync("backup.example", "backup-hash");
            DatabaseBackup? backup = null;
            Task? restore = null;
            var store = new UserSettingsStore(
                new TestDb.Factory(_options),
                new TestOptionsMonitor<PingerOptions>(new PingerOptions()),
                new TestOptionsMonitor<SecurityOptions>(new SecurityOptions()))
            {
                AfterStage = async () =>
                {
                    if (restore is null && backup is not null)
                    {
                        restore = Task.Run(() => backup.RestoreAsync(backupPath));
                        await WaitUntilAsync(() => _fileGate.IsShut, "the restore asks for the gate");
                    }
                },
            };
            await store.SaveAsync(new PingerSettingsUpdate { IntervalSeconds = 20 });
            await store.LoadAsync();
            backup = new DatabaseBackup(new PingerPaths(_dbPath), new TestDb.Factory(_options), store, new MaintenanceGate(), _fileGate, _summaries, NullLogger<DatabaseBackup>.Instance)
            {
                BeforeReplacing = KeepWhatIsReplacedAsync,
            };

            await store.SaveAsync(new PingerSettingsUpdate { IntervalSeconds = 77 });
            await restore!.WaitAsync(Patience);

            var defaults = new PingerOptions();
            Assert.Multiple(async () =>
            {
                Assert.That(store.PasswordHash, Is.EqualTo("backup-hash"));
                Assert.That(store.CurrentPinger.IntervalSeconds, Is.EqualTo(defaults.IntervalSeconds),
                    "the backup stores no interval, so the default is in force");
                Assert.That(await ScalarAsync(_dbPath, "SELECT COUNT(*) FROM UserSettings WHERE Key = 'Pinger:IntervalSeconds';"),
                    Is.EqualTo(0L), "and the restored file still stores none");
                Assert.That(await ScalarAsync(_replaced, "SELECT Value FROM UserSettings WHERE Key = 'Pinger:IntervalSeconds';"),
                    Is.EqualTo("77"), "the save went to the file replaced");
            });
        }

        /// <summary>
        /// A page that keeps a connection open for the whole of the restore's wait stops the restore
        /// before anything is replaced, as a connection from outside does, and the gate opens again
        /// afterwards rather than leaving every page waiting at it.
        /// </summary>
        [Test]
        public async Task Restore_RefusesWhileAPageKeepsItsConnectionOpenAndOpensTheGateAgain()
        {
            await SeedHostWithAttemptsAsync(_options, "current.example", attempts: 1);
            var backupPath = await BackupWithAsync("backup.example", "backup-hash");
            var backup = new DatabaseBackup(
                new PingerPaths(_dbPath),
                new TestDb.Factory(_options),
                _store,
                new MaintenanceGate(),
                _fileGate,
                _summaries,
                NullLogger<DatabaseBackup>.Instance)
            {
                BusyTimeoutSeconds = 1,
            };

            IOException? refusal;
            await using (var page = new HostPingerDbContext(_options))
            {
                await page.Database.OpenConnectionAsync();
                refusal = await Assert.ThrowsAsync<IOException>(() => backup.RestoreAsync(backupPath));
            }

            Assert.That(refusal!.Message, Is.EqualTo("The database stayed in use, so nothing was replaced. Try the restore again."));
            Assert.Multiple(async () =>
            {
                Assert.That(_fileGate.IsShut, Is.False);
                Assert.That(await AddressesAsync(_dbPath).WaitAsync(Patience), Is.EqualTo(new[] { "current.example" }),
                    "the database was not replaced, and is open to the pages again");
            });
        }

        /// <summary>
        /// Validation vouches for the migration history, and a file can carry that without the
        /// tables it describes. Swapped in, such a file used to stay in place with the settings
        /// unreadable, and the service could not start on it until somebody put the undo copy back
        /// by hand. Now it is found out where it lies, before anything is replaced.
        /// </summary>
        [Test]
        public async Task Restore_RefusesABackupThatLacksATable_ReplacingNothing()
        {
            await SeedHostWithAttemptsAsync(_options, "current.example", attempts: 1);
            await StagePasswordAsync(_options, "current-hash");
            await _store.LoadAsync();

            var backupPath = Path.Combine(_directory, "uploaded.db");
            var backupOptions = OptionsFor(backupPath);
            await using (var db = new HostPingerDbContext(backupOptions))
            {
                await db.Database.MigrateAsync();
            }

            await StagePasswordAsync(backupOptions, "backup-hash");
            await using (var db = new HostPingerDbContext(backupOptions))
            {
                await db.Database.ExecuteSqlRawAsync("DROP TABLE ResolverErrors;");
            }

            Assert.That(await _backup.ValidateBackupAsync(backupPath), Is.Null, "nothing up front looks at the tables");

            var failure = await Assert.ThrowsAsync<IOException>(() => _backup.RestoreAsync(backupPath));

            await AssertNothingWasReplacedAsync(failure!, "The backup has no ResolverErrors table. Nothing was replaced.");
        }

        /// <summary>
        /// An older backup is migrated before it is restored, and a migration can fail on it —
        /// here the last one, which converts each attempt's time to a number and refuses one it
        /// cannot read rather than storing it wrong. That is found out before the swap, so the
        /// database it was meant to replace never leaves.
        /// </summary>
        [Test]
        public async Task Restore_RefusesABackupThatCannotBeMigrated_ReplacingNothing()
        {
            await SeedHostWithAttemptsAsync(_options, "current.example", attempts: 1);
            await StagePasswordAsync(_options, "current-hash");
            await _store.LoadAsync();

            var backupPath = Path.Combine(_directory, "uploaded.db");
            await using (var db = new HostPingerDbContext(OptionsFor(backupPath)))
            {
                await db.GetService<IMigrator>().MigrateAsync(LastWithTextTimes);
            }

            await SeedHostWithAttemptsAsync(OptionsFor(backupPath), "older.example", attempts: 0);
            await ExecuteAsync(backupPath, "INSERT INTO PingAttempts (HostId, TimestampUtc, RoundtripMs) VALUES (1, 'not a time', 5);");

            Assert.That(await _backup.ValidateBackupAsync(backupPath), Is.Null, "an older backup is accepted");

            var failure = await Assert.ThrowsAsync<IOException>(() => _backup.RestoreAsync(backupPath));

            Assert.That(failure!.Message, Does.Contain("NOT NULL constraint failed: ef_temp_PingAttempts.TimestampUtc"));
            Assert.That(failure.Message, Does.EndWith(" Nothing was replaced."));
            await AssertNothingWasReplacedAsync(failure, failure.Message);
        }

        /// <summary>
        /// A restore checks for triggers and views itself rather than trusting its caller to have
        /// validated the file: migrating it would run a trigger, and swapped in, one on the settings
        /// table outlasts both ways back from a password. Restored here without validating first.
        /// </summary>
        [Test]
        public async Task Restore_RefusesAFileDefiningATrigger_EvenUnvalidated()
        {
            await SeedHostWithAttemptsAsync(_options, "current.example", attempts: 1);
            await StagePasswordAsync(_options, "current-hash");
            await _store.LoadAsync();
            var backupPath = await BackupWithAsync("backup.example", "backup-hash");
            await using (var db = new HostPingerDbContext(OptionsFor(backupPath)))
            {
                await db.Database.ExecuteSqlRawAsync(
                    "CREATE TRIGGER keep_password AFTER UPDATE ON UserSettings BEGIN "
                    + "UPDATE UserSettings SET Value = 'backup-hash' WHERE Key = 'Security:PasswordHash'; END;");
            }

            SqliteConnection.ClearAllPools();
            var failure = await Assert.ThrowsAsync<IOException>(() => _backup.RestoreAsync(backupPath));

            await AssertNothingWasReplacedAsync(
                failure!, "This file defines triggers or views, which a HostPinger database never has. Nothing was replaced.");
        }

        /// <summary>
        /// A hostpinger.db.pre-restore that an earlier version's restore kept beside the database
        /// may be the only copy of what that restore replaced, which its page said was kept, and a
        /// restore now leaves it as it is: it neither replaces it nor deletes it. Here with a
        /// database at the path, where the replace that kept the copy used to overwrite it, and on
        /// a fresh install.
        /// </summary>
        [TestCase(true)]
        [TestCase(false)]
        public async Task Restore_LeavesAnEarlierVersionsUndoCopyAlone(bool withDatabase)
        {
            var earlierUndo = _dbPath + ".pre-restore";
            await SeedHostWithAttemptsAsync(_options, "current.example", attempts: 1);
            var backupPath = await BackupWithAsync("backup.example", "backup-hash");
            SqliteConnection.ClearAllPools();
            File.Copy(_dbPath, earlierUndo);
            await SeedHostWithAttemptsAsync(OptionsFor(earlierUndo), "an-earlier-undo.example", attempts: 1);
            SqliteConnection.ClearAllPools();
            if (!withDatabase)
            {
                foreach (var suffix in new[] { "", "-wal", "-shm" })
                {
                    File.Delete(_dbPath + suffix);
                }
            }

            await _backup.RestoreAsync(backupPath);

            Assert.Multiple(async () =>
            {
                Assert.That(await AddressesAsync(_dbPath), Is.EqualTo(new[] { "backup.example" }));
                Assert.That(await AddressesAsync(earlierUndo), Is.EqualTo(new[] { "current.example", "an-earlier-undo.example" }),
                    "the earlier undo is left where it was, as it was");
            });
        }

        /// <summary>
        /// Leaving the page once the backup is in place no longer stops the restore: given up
        /// there, it would leave the backup's file under the settings and password of the one it
        /// replaced. The page's token is cancelled at exactly that moment, and the restore still
        /// finishes, with the backup's password in force.
        /// </summary>
        [Test]
        public async Task Restore_FinishesWhenThePageLeavesOnceTheBackupIsInPlace()
        {
            await SeedHostWithAttemptsAsync(_options, "current.example", attempts: 1);
            await StagePasswordAsync(_options, "current-hash");
            await _store.LoadAsync();
            var backupPath = await BackupWithAsync("backup.example", "backup-hash");

            using var page = new CancellationTokenSource();
            var backup = new DatabaseBackup(new PingerPaths(_dbPath), new TestDb.Factory(_options), _store, new MaintenanceGate(), _fileGate, _summaries, NullLogger<DatabaseBackup>.Instance)
            {
                AfterSwap = () => page.CancelAsync(),
            };

            await backup.RestoreAsync(backupPath, page.Token);

            SqliteConnection.ClearAllPools();
            await using var live = new HostPingerDbContext(_options);
            Assert.Multiple(async () =>
            {
                Assert.That(page.IsCancellationRequested, Is.True, "the page left");
                Assert.That(await live.Hosts.Select(h => h.Address).SingleAsync(), Is.EqualTo("backup.example"));
                Assert.That(_store.PasswordHash, Is.EqualTo("backup-hash"));
            });
        }

        /// <summary>
        /// An older backup is migrated where it lies, without the maintenance gate: on a
        /// production-sized file that takes minutes, and holding the gate meanwhile left a gap of
        /// that length in every host's history. Here the test holds the gate, as a round would, and
        /// the backup is still brought up to date; only the swap waits.
        /// </summary>
        [Test]
        public async Task Restore_MigratesAnOlderBackupWithoutHoldingUpThePingRounds()
        {
            var backupPath = Path.Combine(_directory, "uploaded.db");
            await using (var db = new HostPingerDbContext(OptionsFor(backupPath)))
            {
                await db.GetService<IMigrator>().MigrateAsync(LastIn1_12);
            }

            int allMigrations;
            await using (var db = new HostPingerDbContext(_options))
            {
                allMigrations = db.Database.GetMigrations().Count();
            }

            var gate = new MaintenanceGate();
            var backup = new DatabaseBackup(new PingerPaths(_dbPath), new TestDb.Factory(_options), _store, gate, _fileGate, _summaries, NullLogger<DatabaseBackup>.Instance);
            Task restoring;
            using (await gate.AcquireAsync())
            {
                restoring = backup.RestoreAsync(backupPath);

                var deadline = DateTime.UtcNow + Patience;
                while (await AppliedMigrationsAsync(backupPath) < allMigrations)
                {
                    Assert.That(DateTime.UtcNow, Is.LessThan(deadline), "the backup is migrated while a round holds the gate");
                    await Task.Delay(50);
                }

                Assert.That(restoring.IsCompleted, Is.False, "the swap waits for the round");
            }

            await restoring.WaitAsync(Patience);
            SqliteConnection.ClearAllPools();
            await using var live = new HostPingerDbContext(_options);
            Assert.That(await live.Database.GetPendingMigrationsAsync(), Is.Empty);
        }

        /// <summary>
        /// Migrating an older backup needs room beside the database for the journal, which on a
        /// production-sized file reached about a third of it. Without that room the backup is
        /// refused up front rather than filling the disk partway through.
        /// </summary>
        [Test]
        public async Task ValidateBackup_RefusesAnOlderBackupWithoutRoomToMigrateIt()
        {
            var backupPath = Path.Combine(_directory, "uploaded.db");
            await using (var db = new HostPingerDbContext(OptionsFor(backupPath)))
            {
                await db.GetService<IMigrator>().MigrateAsync(LastIn1_12);
            }

            var cramped = new DatabaseBackup(new PingerPaths(_dbPath), new TestDb.Factory(_options), _store, new MaintenanceGate(), _fileGate, _summaries, NullLogger<DatabaseBackup>.Instance)
            {
                MeasureFreeBytes = () => 3L << 20,
            };

            Assert.That(await cramped.ValidateBackupAsync(backupPath), Is.EqualTo(
                "This backup is from an older version, and migrating it needs about 64 MB free beside the database. The disk has 3 MB."));
        }

        /// <summary>A backup with nothing to migrate needs no room beyond the upload it already is.</summary>
        [Test]
        public async Task ValidateBackup_AcceptsACurrentBackupWhateverRoomIsLeft()
        {
            var backupPath = await _backup.CreateSnapshotAsync();
            var cramped = new DatabaseBackup(new PingerPaths(_dbPath), new TestDb.Factory(_options), _store, new MaintenanceGate(), _fileGate, _summaries, NullLogger<DatabaseBackup>.Instance)
            {
                MeasureFreeBytes = () => 0,
            };

            Assert.That(await cramped.ValidateBackupAsync(backupPath), Is.Null);
        }

        /// <summary>
        /// What a restore refused before the swap must leave: the current database untouched at
        /// the path with its settings in force, and the failure saying why.
        /// </summary>
        private async Task AssertNothingWasReplacedAsync(IOException failure, string expectedMessage)
        {
            SqliteConnection.ClearAllPools();
            await using var live = new HostPingerDbContext(_options);
            Assert.Multiple(async () =>
            {
                Assert.That(failure.Message, Is.EqualTo(expectedMessage));
                Assert.That(await live.Hosts.Select(h => h.Address).SingleAsync(), Is.EqualTo("current.example"));
                Assert.That(await live.PingAttempts.CountAsync(), Is.EqualTo(1));
                Assert.That(_store.PasswordHash, Is.EqualTo("current-hash"), "the settings in force are the current database's");
            });
        }

        /// <summary>
        /// A backup from an older version is upgraded before the swap, which can take minutes, and
        /// the restore says so while it does: the time it has taken and what its journal has
        /// written, with no measure of what is left, which SQLite does not give. Then the swap.
        /// </summary>
        [Test]
        public async Task RestoreUpload_SaysItIsUpgradingAnOlderBackupAndHowLongItHasTaken()
        {
            await SeedHostWithAttemptsAsync(_options, "current.example", attempts: 1);
            var backupPath = Path.Combine(_directory, "uploaded.db");
            await using (var db = new HostPingerDbContext(OptionsFor(backupPath)))
            {
                await db.GetService<IMigrator>().MigrateAsync(LastWithTextTimes);
            }

            await SeedHostWithAttemptsAsync(OptionsFor(backupPath), "older.example", attempts: 0);
            await ExecuteAsync(backupPath, "INSERT INTO PingAttempts (HostId, TimestampUtc, RoundtripMs) VALUES (1, '2026-10-01 00:00:00.1234567', 5);");
            await StagePasswordAsync(OptionsFor(backupPath), BackupHash);
            SqliteConnection.ClearAllPools();
            var upload = new UploadStream(await File.ReadAllBytesAsync(backupPath));
            var reports = new List<RestoreProgress>();

            var refusal = (await _backup.RestoreUploadAsync(upload, upload.Size, Answering(BackupPassword), new Recorder<RestoreProgress>(reports.Add))).Refusal;

            var upgrading = reports.Where(r => r.Step == RestoreStep.Upgrading).ToList();
            Assert.Multiple(async () =>
            {
                Assert.That(refusal, Is.Null);
                Assert.That(await AddressesAsync(_dbPath), Is.EqualTo(new[] { "older.example" }));
                Assert.That(upgrading, Is.Not.Empty, "said nothing of the upgrade");
                Assert.That(upgrading.Select(r => r.Fraction), Has.All.Null, "a measure SQLite does not give");
                Assert.That(upgrading.Select(r => r.JournalBytes), Has.All.Not.Null);
                Assert.That(upgrading.Select(r => r.Elapsed), Has.All.Not.Null);
                Assert.That(upgrading.Select(r => r.Elapsed ?? TimeSpan.Zero), Is.Ordered);
                Assert.That(reports[^1].Step, Is.EqualTo(RestoreStep.Replacing), "the swap comes after the upgrade");
                Assert.That(Lines(_log), StartingAs(new[]
                {
                    (LogLevel.Information, "Restoring a backup: receiving its "),
                    (LogLevel.Information, "The backup was received and passed its checks, "),
                    (LogLevel.Information, "The backup puts a password in force, "),
                    (LogLevel.Information, "The backup comes from an older version of HostPinger, "),
                    (LogLevel.Information, "The backup is upgraded, in "),
                    (LogLevel.Information, "The backup is restored and in force, "),
                }));
            });
        }

        /// <summary>
        /// The page hands the browser's upload over as it is read, and the backup does the rest in
        /// one turn: receives the file beside the database, checks it and puts it in place, saying
        /// which it is on, the upload by how far it has got. Nothing of the upload is left.
        /// </summary>
        [Test]
        public async Task RestoreUpload_ReceivesChecksAndRestoresTheFileSayingWhichStepItIsOn()
        {
            await SeedHostWithAttemptsAsync(_options, "current.example", attempts: 1);
            var upload = new UploadStream(await File.ReadAllBytesAsync(await BackupWithAsync("backup.example", BackupHash)));
            var reports = new List<RestoreProgress>();

            var refusal = (await _backup.RestoreUploadAsync(upload, upload.Size, Answering(BackupPassword), new Recorder<RestoreProgress>(reports.Add))).Refusal;

            var received = reports.Where(r => r.Step == RestoreStep.Receiving).Select(r => r.Fraction).ToList();
            Assert.Multiple(async () =>
            {
                Assert.That(refusal, Is.Null);
                Assert.That(await AddressesAsync(_dbPath), Is.EqualTo(new[] { "backup.example" }));
                Assert.That(_store.PasswordHash, Is.EqualTo(BackupHash));
                Assert.That(reports.Select(r => r.Step).Distinct(), Is.EqualTo(new[]
                {
                    RestoreStep.Receiving, RestoreStep.Checking, RestoreStep.Replacing,
                }));
                Assert.That(received, Is.Ordered.And.Not.Empty);
                Assert.That(received[^1], Is.EqualTo(1));
                Assert.That(received.Count(fraction => fraction is > 0 and < 1), Is.Positive, "partway, not only before and after");
                Assert.That(reports.First(r => r.Step == RestoreStep.Checking).Fraction, Is.Null, "no measure until the check has one");
                Assert.That(
                    reports.Where(r => r.Step == RestoreStep.Checking && r.Fraction is not null).Select(r => r.Fraction),
                    Is.Ordered.And.All.LessThan(1));
                Assert.That(reports.Where(r => r.Step == RestoreStep.Replacing).Select(r => r.Fraction), Has.All.Null);
                Assert.That(Directory.EnumerateFiles(_directory, "hostpinger-restore-*"), Is.Empty);
                Assert.That(Lines(_log), StartingAs(new[]
                {
                    (LogLevel.Information, "Restoring a backup: receiving its "),
                    (LogLevel.Information, "The backup was received and passed its checks, "),
                    (LogLevel.Information, "The backup puts a password in force, "),
                    (LogLevel.Information, "The backup is restored and in force, "),
                }), "nothing of an upgrade for a current backup");
            });
        }

        /// <summary>A file the check turns away is refused in so many words, and none of it is kept.</summary>
        [Test]
        public async Task RestoreUpload_RefusesAFileThatFailsTheCheckAndKeepsNothingOfIt()
        {
            await SeedHostWithAttemptsAsync(_options, "current.example", attempts: 1);
            var upload = new UploadStream(Enumerable.Repeat((byte)0x2A, 100_000).ToArray());

            var refusal = (await _backup.RestoreUploadAsync(upload, upload.Size, NeverAsked)).Refusal;

            Assert.Multiple(async () =>
            {
                Assert.That(refusal, Is.EqualTo("This file is not an SQLite database."));
                Assert.That(await AddressesAsync(_dbPath), Is.EqualTo(new[] { "current.example" }));
                Assert.That(Directory.EnumerateFiles(_directory, "hostpinger-restore-*"), Is.Empty);
                Assert.That(Lines(_log), StartingAs(new[]
                {
                    (LogLevel.Information, "Restoring a backup: receiving its "),
                    (LogLevel.Warning, "The restore was refused: This file is not an SQLite database."),
                }));
            });
        }

        /// <summary>
        /// Without room beside the database for the file, the restore is refused before any of the
        /// upload is read: the page used to check this itself, out of turn, where two uploads at
        /// once could each count on the same room.
        /// </summary>
        [Test]
        public async Task RestoreUpload_RefusesWithoutRoomForTheFileBeforeReadingAnyOfIt()
        {
            await SeedHostWithAttemptsAsync(_options, "current.example", attempts: 1);
            var upload = new UploadStream(await File.ReadAllBytesAsync(await BackupWithAsync("backup.example", BackupHash)));
            var log = new TestLogger<DatabaseBackup>();
            var cramped = Cramped(freeBytes: 3L << 20, log);

            var refusal = (await cramped.RestoreUploadAsync(upload, upload.Size, NeverAsked)).Refusal;

            Assert.Multiple(async () =>
            {
                Assert.That(refusal, Is.EqualTo(
                    "Receiving the backup needs about 64 MB free beside the database. The disk has 3 MB."));
                Assert.That(upload.Position, Is.Zero, "nothing of the upload was read");
                Assert.That(await AddressesAsync(_dbPath), Is.EqualTo(new[] { "current.example" }));
                Assert.That(Directory.EnumerateFiles(_directory, "hostpinger-restore-*"), Is.Empty);
                Assert.That(Lines(log), Is.EqualTo(new[]
                {
                    (LogLevel.Warning,
                        "The restore was refused: Receiving the backup needs about 64 MB free beside the database. The disk has 3 MB."),
                }), "refused before it began receiving anything");
            });
        }

        /// <summary>
        /// An upload that stops partway — the browser can no longer read the file — fails the
        /// restore with what the browser said, leaves nothing of what had arrived, and gives the
        /// turn back for the next backup or restore.
        /// </summary>
        [Test]
        public async Task RestoreUpload_DeletesWhatItReceivedWhenTheUploadFails()
        {
            await SeedHostWithAttemptsAsync(_options, "current.example", attempts: 1);
            var upload = new UploadStream(await File.ReadAllBytesAsync(await BackupWithAsync("backup.example", BackupHash)), fail: true);

            var failure = await Assert.ThrowsAsync<IOException>(() => _backup.RestoreUploadAsync(upload, upload.Size, NeverAsked));

            Assert.Multiple(async () =>
            {
                Assert.That(failure!.Message, Is.EqualTo("The browser could not read the file."));
                Assert.That(Lines(_log), StartingAs(new[]
                {
                    (LogLevel.Information, "Restoring a backup: receiving its "),
                    (LogLevel.Warning, "The restore failed: The browser could not read the file."),
                }));
                Assert.That(upload.Position, Is.Positive, "it failed partway, not before the upload began");
                Assert.That(await AddressesAsync(_dbPath), Is.EqualTo(new[] { "current.example" }));
                Assert.That(Directory.EnumerateFiles(_directory, "hostpinger-restore-*"), Is.Empty);
                Assert.That(File.Exists(await _backup.CreateSnapshotAsync().WaitAsync(Patience)), "the turn was given back");
            });
        }

        /// <summary>
        /// The room was checked for the length the page gave, so more arriving than that is a
        /// failure rather than something to go on writing until the disk is full.
        /// </summary>
        [Test]
        public async Task RestoreUpload_RefusesMoreThanTheLengthItWasGiven()
        {
            await SeedHostWithAttemptsAsync(_options, "current.example", attempts: 1);
            var upload = new UploadStream(await File.ReadAllBytesAsync(await BackupWithAsync("backup.example", BackupHash)));

            var failure = await Assert.ThrowsAsync<IOException>(() => _backup.RestoreUploadAsync(upload, 50_000, NeverAsked));

            Assert.Multiple(async () =>
            {
                Assert.That(failure!.Message, Is.EqualTo("More arrived than the 50,000 bytes the file was said to hold."));
                Assert.That(await AddressesAsync(_dbPath), Is.EqualTo(new[] { "current.example" }));
                Assert.That(Directory.EnumerateFiles(_directory, "hostpinger-restore-*"), Is.Empty);
            });
        }

        /// <summary>
        /// The password is only asked for once the whole file has arrived and passed its checks, so
        /// that giving it is the last thing between the file and the swap, and a file that would be
        /// refused anyway never asks for one.
        /// </summary>
        [Test]
        public async Task RestoreUpload_AsksForThePasswordOnceTheFileHasArrivedAndPassedItsChecks()
        {
            await SeedHostWithAttemptsAsync(_options, "current.example", attempts: 1);
            var upload = new UploadStream(await File.ReadAllBytesAsync(await BackupWithAsync("backup.example", BackupHash)));
            var reports = new List<RestoreProgress>();
            List<RestoreStep>? stepsWhenAsked = null;
            long? readWhenAsked = null;

            var result = await _backup.RestoreUploadAsync(
                upload,
                upload.Size,
                (_, _) =>
                {
                    stepsWhenAsked = reports.Select(r => r.Step).Distinct().ToList();
                    readWhenAsked = upload.Position;
                    return Task.FromResult(BackupPassword);
                },
                new Recorder<RestoreProgress>(reports.Add));

            Assert.Multiple(() =>
            {
                Assert.That(result.Refusal, Is.Null);
                Assert.That(stepsWhenAsked, Is.EqualTo(new[] { RestoreStep.Receiving, RestoreStep.Checking }));
                Assert.That(readWhenAsked, Is.EqualTo(upload.Size));
                Assert.That(reports[^1].Step, Is.EqualTo(RestoreStep.Replacing), "the swap only starts once it is given");
            });
        }

        /// <summary>
        /// A backup that puts a password in force is only restored with that password, so that
        /// whoever restores it can unlock HostPinger afterwards. A wrong answer asks again, saying
        /// so, for as long as it takes, with the file that was received still waiting beside the
        /// database, so nothing is sent again. Until the right one comes nothing is replaced.
        /// </summary>
        [Test]
        public async Task RestoreUpload_AsksAgainAfterAWrongPasswordWithTheFileItHasAndReplacesNothingUntilItIsRight()
        {
            await SeedHostWithAttemptsAsync(_options, "current.example", attempts: 1);
            await StagePasswordAsync(_options, "current-hash");
            await _store.LoadAsync();
            var upload = new UploadStream(await File.ReadAllBytesAsync(await BackupWithAsync("backup.example", BackupHash)));
            var answers = new Queue<string>(["not the backup's password", "nor is this", BackupPassword]);
            var asked = new List<string?>();
            var waitingFiles = new List<int>();
            var addresses = new List<string>();

            var result = await _backup.RestoreUploadAsync(
                upload,
                upload.Size,
                async (refused, _) =>
                {
                    asked.Add(refused);
                    waitingFiles.Add(Directory.EnumerateFiles(_directory, "hostpinger-restore-*.tmp").Count());
                    addresses.AddRange(await AddressesAsync(_dbPath));
                    Assert.That(_store.PasswordHash, Is.EqualTo("current-hash"), "the settings in force are the current database's");
                    return answers.Dequeue();
                });

            Assert.Multiple(async () =>
            {
                Assert.That(result.Refusal, Is.Null);
                Assert.That(asked, Is.EqualTo(new[]
                {
                    null, "That is not the backup's password.", "That is not the backup's password.",
                }));
                Assert.That(waitingFiles, Is.EqualTo(new[] { 1, 1, 1 }), "the one file received, kept for every answer");
                Assert.That(addresses, Is.EqualTo(new[] { "current.example", "current.example", "current.example" }));
                Assert.That(await AddressesAsync(_dbPath), Is.EqualTo(new[] { "backup.example" }));
                Assert.That(_store.PasswordHash, Is.EqualTo(BackupHash));
                Assert.That(Directory.EnumerateFiles(_directory, "hostpinger-restore-*"), Is.Empty);
            });
        }

        /// <summary>
        /// Somebody who cannot give the password leaves, which the page does by cancelling: the
        /// current database and settings stay in force, nothing of the upload is kept, and the turn
        /// goes back for the next backup or restore.
        /// </summary>
        [Test]
        public async Task RestoreUpload_LeftAtThePasswordReplacesNothingAndLetsTheUploadGo()
        {
            await SeedHostWithAttemptsAsync(_options, "current.example", attempts: 1);
            await StagePasswordAsync(_options, "current-hash");
            await _store.LoadAsync();
            var upload = new UploadStream(await File.ReadAllBytesAsync(await BackupWithAsync("backup.example", BackupHash)));
            var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var leaving = new CancellationTokenSource();

            var restoring = _backup.RestoreUploadAsync(upload, upload.Size, NeverAnswering(asked), cancellationToken: leaving.Token);
            await asked.Task.WaitAsync(Patience);
            Assert.That(Directory.EnumerateFiles(_directory, "hostpinger-restore-*.tmp").Count(), Is.EqualTo(1),
                "the upload waits beside the database");
            await leaving.CancelAsync();

            await Assert.CatchAsync<OperationCanceledException>(() => restoring.WaitAsync(Patience));
            Assert.Multiple(async () =>
            {
                Assert.That(await AddressesAsync(_dbPath), Is.EqualTo(new[] { "current.example" }));
                Assert.That(_store.PasswordHash, Is.EqualTo("current-hash"), "the settings in force are the current database's");
                Assert.That(Directory.EnumerateFiles(_directory, "hostpinger-restore-*"), Is.Empty);
                Assert.That(Lines(_log), StartingAs(new[]
                {
                    (LogLevel.Information, "Restoring a backup: receiving its "),
                    (LogLevel.Information, "The backup was received and passed its checks, "),
                    (LogLevel.Information, "The backup puts a password in force, "),
                    (LogLevel.Information, "The restore was cancelled after "),
                }));
                Assert.That(_log.Entries[3].Message, Does.EndWith(" s, and nothing was replaced."));
                Assert.That(File.Exists(await _backup.CreateSnapshotAsync().WaitAsync(Patience)), "the turn was given back");
            });
        }

        /// <summary>
        /// An overlay left open must not keep every backup and restore off for good, so a password
        /// nobody gives lets the upload go: the restore says so, replaces nothing, and gives the turn
        /// back.
        /// </summary>
        [Test]
        public async Task RestoreUpload_LetsTheUploadGoWhenThePasswordIsNotGivenInTime()
        {
            await SeedHostWithAttemptsAsync(_options, "current.example", attempts: 1);
            var upload = new UploadStream(await File.ReadAllBytesAsync(await BackupWithAsync("backup.example", BackupHash)));
            var log = new TestLogger<DatabaseBackup>();
            var backup = WaitingForAPassword(TimeSpan.FromMilliseconds(50), log);
            var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            var result = await backup.RestoreUploadAsync(upload, upload.Size, NeverAnswering(asked)).WaitAsync(Patience);

            Assert.Multiple(async () =>
            {
                Assert.That(asked.Task.IsCompleted, "it did ask");
                Assert.That(result.Refusal, Is.EqualTo(
                    "The backup's password was not given in time, so the upload was let go of and nothing was replaced."));
                Assert.That(Lines(log), StartingAs(new[]
                {
                    (LogLevel.Information, "Restoring a backup: receiving its "),
                    (LogLevel.Information, "The backup was received and passed its checks, "),
                    (LogLevel.Information, "The backup puts a password in force, "),
                    (LogLevel.Warning, "The restore was refused: The backup's password was not given in time, "),
                }));
                Assert.That(await AddressesAsync(_dbPath), Is.EqualTo(new[] { "current.example" }));
                Assert.That(Directory.EnumerateFiles(_directory, "hostpinger-restore-*"), Is.Empty);
                Assert.That(File.Exists(await backup.CreateSnapshotAsync().WaitAsync(Patience)), "the turn was given back");
            });
        }

        /// <summary>
        /// The wait is for the step, not for each answer: every browser is kept from changing
        /// anything while it lasts, so a run of wrong answers must not draw it out. The first
        /// answer is wrong and comes with most of the wait gone; the second is never given, and is
        /// let go of when the one wait runs out rather than a whole wait later.
        /// </summary>
        [Test]
        public async Task RestoreUpload_WaitsOnceForAllTheAnswers()
        {
            await SeedHostWithAttemptsAsync(_options, "current.example", attempts: 1);
            var upload = new UploadStream(await File.ReadAllBytesAsync(await BackupWithAsync("backup.example", BackupHash)));
            var wait = TimeSpan.FromMilliseconds(1500);
            var backup = WaitingForAPassword(wait);
            var asked = 0;
            var firstAsked = DateTimeOffset.MinValue;
            var letGo = DateTimeOffset.MinValue;

            var result = await backup.RestoreUploadAsync(
                upload,
                upload.Size,
                async (_, cancellationToken) =>
                {
                    if (++asked == 1)
                    {
                        firstAsked = DateTimeOffset.UtcNow;
                        await Task.Delay(1000, cancellationToken);
                        return "not the backup's password";
                    }

                    try
                    {
                        await Task.Delay(Patience, cancellationToken);
                    }
                    finally
                    {
                        letGo = DateTimeOffset.UtcNow;
                    }

                    return BackupPassword;
                }).WaitAsync(Patience);

            Assert.Multiple(async () =>
            {
                Assert.That(asked, Is.EqualTo(2), "the wrong answer was asked about again");
                Assert.That(result.Refusal, Is.EqualTo(
                    "The backup's password was not given in time, so the upload was let go of and nothing was replaced."));
                Assert.That(letGo - firstAsked, Is.LessThan(wait + TimeSpan.FromMilliseconds(900)),
                    "let go of when the one wait ran out, not a second wait after the wrong answer");
                Assert.That(await AddressesAsync(_dbPath), Is.EqualTo(new[] { "current.example" }));
            });
        }

        /// <summary>
        /// The upload waits for its password under the restore's hold, so another backup or restore
        /// is turned away meanwhile, on the room counted for this one. The ping rounds do not wait
        /// on it: the swap is yet to come, so they go on until the password is given.
        /// </summary>
        [TestCase("restore")]
        [TestCase("backup")]
        public async Task WhileARestoreWaitsForItsPassword_AnotherIsTurnedAwayAndTheRoundsGoOn(string asked)
        {
            await SeedHostWithAttemptsAsync(_options, "current.example", attempts: 1);
            var gate = new MaintenanceGate();
            var backup = new DatabaseBackup(new PingerPaths(_dbPath), new TestDb.Factory(_options), _store, gate, _fileGate, _summaries, NullLogger<DatabaseBackup>.Instance);
            var first = new UploadStream(await File.ReadAllBytesAsync(await BackupWithAsync("first.example", BackupHash)));
            var second = new UploadStream(
                await File.ReadAllBytesAsync(await BackupWithAsync("second.example", BackupHash, "second.db")));
            var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var answer = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var restoring = backup.RestoreUploadAsync(
                first,
                first.Size,
                (_, _) =>
                {
                    waiting.TrySetResult();
                    return answer.Task;
                });
            await waiting.Task.WaitAsync(Patience);

            var refusal = asked == "restore"
                ? (await backup.RestoreUploadAsync(second, second.Size, NeverAsked)).Refusal
                : (await Assert.ThrowsAsync<IOException>(() => backup.CreateSnapshotAsync()))!.Message;

            // What a round takes, and its write, which would wait out the swap.
            using var patience = new CancellationTokenSource(Patience);
            using (await gate.AcquireAsync(patience.Token))
            {
                await SeedHostWithAttemptsAsync(_options, "written.example", attempts: 1).WaitAsync(Patience);
            }

            var addressesWhileWaiting = await AddressesAsync(_dbPath);
            answer.SetResult(BackupPassword);

            Assert.That((await restoring.WaitAsync(Patience)).Refusal, Is.Null);
            Assert.Multiple(async () =>
            {
                Assert.That(refusal, Is.EqualTo("A restore is under way. Try again once it has finished."));
                Assert.That(second.Position, Is.Zero, "nothing of the second upload was read");
                Assert.That(addressesWhileWaiting, Is.EqualTo(new[] { "current.example", "written.example" }));
                Assert.That(await AddressesAsync(_dbPath), Is.EqualTo(new[] { "first.example" }));
                Assert.That(Directory.EnumerateFiles(_directory, "hostpinger-backup-*"), Is.Empty, "no snapshot was written");
            });
        }

        /// <summary>
        /// SQLite matches a table's name without regard to case, so everything that loads settings
        /// reads a settings table named in another case. The check for the table looked for the
        /// exact name, found none, and so found no password: the backup went in without asking for
        /// the one it brings, and left none in force until the next start, when it took effect.
        /// </summary>
        [Test]
        public async Task RestoreUpload_ReadsASettingsTableNamedInAnotherCase()
        {
            await SeedHostWithAttemptsAsync(_options, "current.example", attempts: 1);
            var backupPath = await BackupWithAsync("backup.example", BackupHash);
            await using (var connection = new SqliteConnection($"Data Source={backupPath};Pooling=False"))
            {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = "ALTER TABLE UserSettings RENAME TO Renamed; ALTER TABLE Renamed RENAME TO usersettings;";
                await command.ExecuteNonQueryAsync();
            }

            var upload = new UploadStream(await File.ReadAllBytesAsync(backupPath));
            var asked = 0;

            var result = await _backup.RestoreUploadAsync(
                upload,
                upload.Size,
                (_, _) =>
                {
                    asked++;
                    return Task.FromResult(BackupPassword);
                });

            Assert.Multiple(() =>
            {
                Assert.That(result.Refusal, Is.Null);
                Assert.That(asked, Is.EqualTo(1), "it asked for the password the backup brings");
                Assert.That(_store.PasswordHash, Is.EqualTo(BackupHash), "and that password is in force");
            });
        }

        /// <summary>
        /// A backup whose password was removed puts none in force, even on an install that
        /// configures one, since the removal is a stored row and a stored row wins. So it is
        /// restored without asking for a password, and leaves nothing locked.
        /// </summary>
        [Test]
        public async Task RestoreUpload_DoesNotAskForAPasswordForABackupWhosePasswordWasRemoved()
        {
            await SeedHostWithAttemptsAsync(_options, "current.example", attempts: 1);
            var (store, backup) = ConfiguredWith(PasswordHash.Hash("configured"));
            var upload = new UploadStream(await File.ReadAllBytesAsync(await BackupWithAsync("backup.example", string.Empty)));

            var refusal = (await backup.RestoreUploadAsync(upload, upload.Size, NeverAsked)).Refusal;

            Assert.Multiple(async () =>
            {
                Assert.That(refusal, Is.Null);
                Assert.That(await AddressesAsync(_dbPath), Is.EqualTo(new[] { "backup.example" }));
                Assert.That(store.PasswordHash, Is.Empty, "no password in force");
            });
        }

        /// <summary>
        /// A backup with no password row puts this install's configured password in force once its
        /// settings load, so that is the password it takes — not the one the backup never had.
        /// </summary>
        [Test]
        public async Task RestoreUpload_TakesTheConfiguredPasswordForABackupStoringNone()
        {
            await SeedHostWithAttemptsAsync(_options, "current.example", attempts: 1);
            var configured = PasswordHash.Hash("configured");
            var (store, backup) = ConfiguredWith(configured);
            var bytes = await File.ReadAllBytesAsync(await BackupWithAsync("backup.example", hash: null));
            var answers = new Queue<string>([BackupPassword, "configured"]);
            var asked = new List<string?>();

            var result = await backup.RestoreUploadAsync(
                new UploadStream(bytes),
                bytes.Length,
                (refused, _) =>
                {
                    asked.Add(refused);
                    return Task.FromResult(answers.Dequeue());
                });

            Assert.Multiple(async () =>
            {
                Assert.That(asked, Is.EqualTo(new[] { null, "That is not the backup's password." }));
                Assert.That(result.Refusal, Is.Null);
                Assert.That(await AddressesAsync(_dbPath), Is.EqualTo(new[] { "backup.example" }));
                Assert.That(store.PasswordHash, Is.EqualTo(configured));
            });
        }

        /// <summary>
        /// A backup older than the settings table has none to read a password from, which is not a
        /// failure: like any backup storing no password, it puts this install's configured one in
        /// force, and takes that. The table only comes with the migrations, which wait for the
        /// password, so that getting it wrong does not cost a migration first.
        /// </summary>
        [Test]
        public async Task RestoreUpload_TakesTheConfiguredPasswordForABackupOlderThanTheSettingsTable()
        {
            await SeedHostWithAttemptsAsync(_options, "current.example", attempts: 1);
            var backupPath = Path.Combine(_directory, "uploaded.db");
            await using (var db = new HostPingerDbContext(OptionsFor(backupPath)))
            {
                await db.GetService<IMigrator>().MigrateAsync("20260811051236_AddResolverErrors");
            }

            // An attempt as the older build wrote it, its time as text: today's model would write a number.
            await SeedHostWithAttemptsAsync(OptionsFor(backupPath), "older.example", attempts: 0);
            await ExecuteAsync(backupPath, "INSERT INTO PingAttempts (HostId, TimestampUtc, RoundtripMs) VALUES (1, '2026-01-01 00:00:00', 5);");
            SqliteConnection.ClearAllPools();
            Assert.That(await ScalarAsync(backupPath, "SELECT COUNT(*) FROM sqlite_master WHERE name = 'UserSettings';"), Is.Zero,
                "the backup is older than the settings table");

            var configured = PasswordHash.Hash("configured");
            var (store, backup) = ConfiguredWith(configured);
            var bytes = await File.ReadAllBytesAsync(backupPath);
            var migrationsInTheBackup = await AppliedMigrationsAsync(backupPath);
            long? migrationsWhenAsked = null;

            var result = await backup.RestoreUploadAsync(
                new UploadStream(bytes),
                bytes.Length,
                async (_, _) =>
                {
                    migrationsWhenAsked = await AppliedMigrationsAsync(
                        Directory.EnumerateFiles(_directory, "hostpinger-restore-*.tmp").Single());
                    return "configured";
                });

            Assert.Multiple(async () =>
            {
                Assert.That(result.Refusal, Is.Null);
                Assert.That(migrationsWhenAsked, Is.EqualTo(migrationsInTheBackup), "asked before it was migrated");
                Assert.That(await AddressesAsync(_dbPath), Is.EqualTo(new[] { "older.example" }));
                Assert.That(store.PasswordHash, Is.EqualTo(configured));
            });
        }

        /// <summary>
        /// While one restore is under way, another restore or a backup is turned away before it
        /// starts. A second restore used to go ahead alongside, counting on the room the first had
        /// counted on, and finishing second it retired the first one's file as the undo copy in
        /// place of the database both had meant to replace.
        /// </summary>
        [TestCase("restore")]
        [TestCase("backup")]
        public async Task WhileARestoreIsUnderWay_AnotherIsTurnedAway(string asked)
        {
            await SeedHostWithAttemptsAsync(_options, "current.example", attempts: 1);
            var first = new UploadStream(await File.ReadAllBytesAsync(await BackupWithAsync("first.example", BackupHash)), hold: true);
            var second = new UploadStream(
                await File.ReadAllBytesAsync(await BackupWithAsync("second.example", BackupHash, "second.db")));
            var restoring = _backup.RestoreUploadAsync(first, first.Size, Answering(BackupPassword));
            await first.Held.Task.WaitAsync(Patience);

            var refusal = asked == "restore"
                ? (await _backup.RestoreUploadAsync(second, second.Size, NeverAsked)).Refusal
                : (await Assert.ThrowsAsync<IOException>(() => _backup.CreateSnapshotAsync()))!.Message;
            first.Release();

            Assert.That((await restoring.WaitAsync(Patience)).Refusal, Is.Null);
            Assert.Multiple(async () =>
            {
                Assert.That(refusal, Is.EqualTo("A restore is under way. Try again once it has finished."));
                Assert.That(second.Position, Is.Zero, "nothing of the second upload was read");
                Assert.That(await AddressesAsync(_dbPath), Is.EqualTo(new[] { "first.example" }));
                Assert.That(await AddressesAsync(_replaced), Is.EqualTo(new[] { "current.example" }),
                    "what the restore replaced was the database both meant to replace");
                Assert.That(Directory.EnumerateFiles(_directory, "hostpinger-backup-*"), Is.Empty, "no snapshot was written");
            });
        }

        /// <summary>
        /// While a backup is being written, a restore or another backup is turned away before it
        /// starts, rather than writing a second file beside the database on the room the first one
        /// counted on. The backup is held at its last report of progress, which comes before it
        /// gives its turn back.
        /// </summary>
        [TestCase("restore")]
        [TestCase("backup")]
        public async Task WhileABackupIsBeingWritten_AnotherIsTurnedAway(string asked)
        {
            await SeedHostWithAttemptsAsync(_options, "current.example", attempts: 1);
            var upload = new UploadStream(await File.ReadAllBytesAsync(await BackupWithAsync("backup.example", BackupHash)));
            using var held = new ManualResetEventSlim();
            var reporting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var writing = _backup.CreateSnapshotAsync(new Recorder<double>(fraction =>
            {
                if (fraction == 1)
                {
                    reporting.TrySetResult();
                    held.Wait(Patience);
                }
            }));
            await reporting.Task.WaitAsync(Patience);

            var refusal = asked == "restore"
                ? (await _backup.RestoreUploadAsync(upload, upload.Size, NeverAsked)).Refusal
                : (await Assert.ThrowsAsync<IOException>(() => _backup.CreateSnapshotAsync()))!.Message;
            held.Set();
            var snapshot = await writing.WaitAsync(Patience);

            Assert.Multiple(async () =>
            {
                Assert.That(refusal, Is.EqualTo("A backup is under way. Try again once it has finished."));
                Assert.That(upload.Position, Is.Zero, "nothing of the upload was read");
                Assert.That(await AddressesAsync(_dbPath), Is.EqualTo(new[] { "current.example" }), "nothing was restored");
                Assert.That(Directory.EnumerateFiles(_directory, "hostpinger-backup-*"), Is.EqualTo(new[] { snapshot }),
                    "and no second snapshot written");
            });
        }

        /// <summary>
        /// From a restore's start to its end, nothing a page would change is changed: a host, a
        /// setting, the size limit and, most of all, the password, which a restore must not replace
        /// if it was set after the restore started. Each is refused in the words the page shows,
        /// and the restore goes through on what was there when it started.
        /// </summary>
        [Test]
        public async Task WhileARestoreIsUnderWay_NothingIsChangedFromAPage()
        {
            await SeedHostWithAttemptsAsync(_options, "current.example", attempts: 1);
            var (lockout, store, backup, hosts, sizeLimit) = Sharing();
            var upload = new UploadStream(await File.ReadAllBytesAsync(await BackupWithAsync("backup.example", hash: null)), hold: true);
            var restoring = backup.RestoreUploadAsync(upload, upload.Size, NeverAsked);
            await upload.Held.Task.WaitAsync(Patience);
            const string Refused = "A restore is under way. Nothing can be changed until it has finished.";

            var host = await Assert.ThrowsAsync<ChangeRefusedException>(() => hosts.AddAsync("new", "new.example", isEnabled: true).WaitAsync(Patience));
            var pause = await Assert.ThrowsAsync<ChangeRefusedException>(() => hosts.SetEnabledAsync(1, isEnabled: false).WaitAsync(Patience));
            var edit = await Assert.ThrowsAsync<ChangeRefusedException>(() => hosts.UpdateAsync(1, "edited", "edited.example", isEnabled: true).WaitAsync(Patience));
            var delete = await Assert.ThrowsAsync<ChangeRefusedException>(() => hosts.DeleteAsync(1).WaitAsync(Patience));
            var setting = await Assert.ThrowsAsync<ChangeRefusedException>(() => store.SaveAsync(new PingerSettingsUpdate { IntervalSeconds = 99 }).WaitAsync(Patience));
            var password = await Assert.ThrowsAsync<ChangeRefusedException>(() => store.SavePasswordHashAsync("set-meanwhile").WaitAsync(Patience));
            var limit = await sizeLimit.SaveAsync(1);
            var whileRestoring = (await AddressesAsync(_dbPath), store.PasswordHash, lockout.Active);
            upload.Release();
            var result = await restoring.WaitAsync(Patience);

            Assert.Multiple(async () =>
            {
                Assert.That(
                    new[] { host!.Message, pause!.Message, edit!.Message, delete!.Message, setting!.Message, password!.Message, limit },
                    Is.All.EqualTo(Refused));
                Assert.That(whileRestoring.Item1, Is.EqualTo(new[] { "current.example" }), "nothing reached the database");
                Assert.That(whileRestoring.PasswordHash, Is.Null.Or.Empty, "and no password was set");
                Assert.That(whileRestoring.Active, Is.EqualTo(LockoutActivity.Restore));
                Assert.That(result.Refusal, Is.Null);
                Assert.That(await AddressesAsync(_dbPath), Is.EqualTo(new[] { "backup.example" }));
                Assert.That(lockout.Active, Is.Null, "the hold was given back");
            });

            // And a change goes through again.
            await store.SaveAsync(new PingerSettingsUpdate { IntervalSeconds = 99 });
            Assert.That(store.CurrentPinger.IntervalSeconds, Is.EqualTo(99));
        }

        /// <summary>
        /// A backup keeps the pages from changing anything too, for as long as its copy is
        /// written, and no longer: the file is downloaded with the hold already given back.
        /// </summary>
        [Test]
        public async Task WhileABackupIsBeingWritten_NothingIsChangedFromAPage()
        {
            await SeedHostWithAttemptsAsync(_options, "current.example", attempts: 1);
            var (lockout, store, backup, hosts, _) = Sharing();
            using var held = new ManualResetEventSlim();
            var reporting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var writing = backup.CreateSnapshotAsync(new Recorder<double>(fraction =>
            {
                if (fraction == 1)
                {
                    reporting.TrySetResult();
                    held.Wait(Patience);
                }
            }));
            await reporting.Task.WaitAsync(Patience);

            var host = await Assert.ThrowsAsync<ChangeRefusedException>(() => hosts.SetEnabledAsync(1, isEnabled: false).WaitAsync(Patience));
            var password = await Assert.ThrowsAsync<ChangeRefusedException>(() => store.SavePasswordHashAsync("set-meanwhile").WaitAsync(Patience));
            held.Set();
            var snapshot = await writing.WaitAsync(Patience);

            Assert.Multiple(() =>
            {
                const string Refused = "A backup is under way. Nothing can be changed until it has finished.";
                Assert.That(new[] { host!.Message, password!.Message }, Is.All.EqualTo(Refused));
                Assert.That(File.Exists(snapshot));
                Assert.That(lockout.Active, Is.Null, "the hold was given back with the copy written");
            });

            // And a change goes through again.
            await store.SavePasswordHashAsync("set-afterwards");
            Assert.That(store.PasswordHash, Is.EqualTo("set-afterwards"));
        }

        /// <summary>
        /// A page takes the hold when the button is pressed and hands it to the restore, which
        /// works under that one rather than asking for another, and gives it back when it is done.
        /// </summary>
        [Test]
        public async Task RestoreUpload_WorksUnderTheHoldHandedInAndGivesItBack()
        {
            await SeedHostWithAttemptsAsync(_options, "current.example", attempts: 1);
            var (lockout, _, backup, _, _) = Sharing();
            var upload = new UploadStream(await File.ReadAllBytesAsync(await BackupWithAsync("backup.example", hash: null)));
            var hold = (await lockout.TakeAsync(LockoutActivity.Restore)).Hold!;

            var result = await backup.RestoreUploadAsync(hold, upload, upload.Size, NeverAsked).WaitAsync(Patience);

            Assert.Multiple(async () =>
            {
                Assert.That(result.Refusal, Is.Null);
                Assert.That(await AddressesAsync(_dbPath), Is.EqualTo(new[] { "backup.example" }));
                Assert.That(hold.Ended.IsCancellationRequested, Is.True);
                Assert.That(lockout.Active, Is.Null);
            });
        }

        /// <summary>
        /// A hold left waiting until it ran out has let every browser change things again, so
        /// what was asked under it no longer holds, and a restore handed it replaces nothing.
        /// </summary>
        [Test]
        public async Task RestoreUpload_RefusesAHoldLeftWaitingTooLong()
        {
            await SeedHostWithAttemptsAsync(_options, "current.example", attempts: 1);
            var lockout = new ChangeLockout { WaitLimit = TimeSpan.FromMilliseconds(50) };
            var log = new TestLogger<DatabaseBackup>();
            var backup = new DatabaseBackup(
                new PingerPaths(_dbPath), new TestDb.Factory(_options), _store, new MaintenanceGate(), _fileGate, _summaries, log, lockout);
            var upload = new UploadStream(await File.ReadAllBytesAsync(await BackupWithAsync("backup.example", hash: null)));
            var hold = (await lockout.TakeAsync(LockoutActivity.Restore)).Hold!;
            var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var registration = hold.Ended.Register(() => ended.TrySetResult());
            await ended.Task.WaitAsync(Patience);

            var result = await backup.RestoreUploadAsync(hold, upload, upload.Size, NeverAsked).WaitAsync(Patience);

            Assert.Multiple(async () =>
            {
                Assert.That(result.Refusal, Is.EqualTo(
                    "The restore was left waiting too long, so it was let go of and nothing was replaced."));
                Assert.That(upload.Position, Is.Zero, "nothing of the upload was read");
                Assert.That(await AddressesAsync(_dbPath), Is.EqualTo(new[] { "current.example" }));
                Assert.That(Lines(log), Is.EqualTo(new[]
                {
                    (LogLevel.Warning,
                        "The restore was refused: The restore was left waiting too long, so it was let go of and nothing was replaced."),
                }));
            });
        }

        /// <summary>A restore cancelled before it has started on the hold handed in still gives it back.</summary>
        [Test]
        public async Task RestoreUpload_CancelledGivesTheHoldHandedInBack()
        {
            await SeedHostWithAttemptsAsync(_options, "current.example", attempts: 1);
            var (lockout, _, backup, _, _) = Sharing();
            var upload = new UploadStream(await File.ReadAllBytesAsync(await BackupWithAsync("backup.example", hash: null)), hold: true);
            var hold = (await lockout.TakeAsync(LockoutActivity.Restore)).Hold!;
            using var leaving = new CancellationTokenSource();

            var restoring = backup.RestoreUploadAsync(hold, upload, upload.Size, NeverAsked, cancellationToken: leaving.Token);
            await upload.Held.Task.WaitAsync(Patience);
            await leaving.CancelAsync();
            upload.Release();

            await Assert.CatchAsync<OperationCanceledException>(() => restoring.WaitAsync(Patience));
            Assert.Multiple(async () =>
            {
                Assert.That(lockout.Active, Is.Null);
                Assert.That(await AddressesAsync(_dbPath), Is.EqualTo(new[] { "current.example" }));
            });
        }

        /// <summary>
        /// The same for a backup: written under the hold the page took at the button, which is
        /// given back with the copy done, and refused under one that ran out.
        /// </summary>
        [Test]
        public async Task CreateSnapshot_WorksUnderTheHoldHandedInAndRefusesOneLeftWaitingTooLong()
        {
            await SeedHostWithAttemptsAsync(_options, "current.example", attempts: 1);
            var lockout = new ChangeLockout { WaitLimit = TimeSpan.FromMilliseconds(300) };
            var log = new TestLogger<DatabaseBackup>();
            var backup = new DatabaseBackup(
                new PingerPaths(_dbPath), new TestDb.Factory(_options), _store, new MaintenanceGate(), _fileGate, _summaries, log, lockout);

            var hold = (await lockout.TakeAsync(LockoutActivity.Backup)).Hold!;
            var snapshot = await backup.CreateSnapshotAsync(hold).WaitAsync(Patience);
            var givenBack = lockout.Active is null && hold.Ended.IsCancellationRequested;

            var left = (await lockout.TakeAsync(LockoutActivity.Backup)).Hold!;
            var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var registration = left.Ended.Register(() => ended.TrySetResult());
            await ended.Task.WaitAsync(Patience);
            var refused = await Assert.ThrowsAsync<IOException>(() => backup.CreateSnapshotAsync(left));

            Assert.Multiple(() =>
            {
                Assert.That(File.Exists(snapshot));
                Assert.That(givenBack, Is.True);
                Assert.That(refused!.Message, Is.EqualTo(
                    "The backup was left waiting too long, so it was let go of and nothing was written."));
                Assert.That(Directory.EnumerateFiles(_directory, "hostpinger-backup-*"), Is.EqualTo(new[] { snapshot }));
                Assert.That(Lines(log), StartingAs(new[]
                {
                    (LogLevel.Information, "Writing a backup snapshot of about "),
                    (LogLevel.Information, "The backup snapshot is written: "),
                    (LogLevel.Warning,
                        "The backup snapshot was not written: The backup was left waiting too long, so it was let go of and nothing was written."),
                }));
                Assert.That(log.Entries[^1].Exception, Is.Null, "a refusal, with nothing to log beside its reason");
            });
        }

        /// <summary>
        /// The hosts of the restored file reach the pages before the hold is given back, which is
        /// when the pages get their controls back. Ids are not carried from one file to the other,
        /// so a page handed its controls first could change a row it drew from the file just
        /// replaced, and land on whichever host has that id in this one.
        /// </summary>
        [Test]
        public async Task Restore_HandsThePagesTheRestoredHostsBeforeItGivesTheHoldBack()
        {
            await SeedHostWithAttemptsAsync(_options, "current.example", attempts: 1);
            await _summaries.LoadAsync();
            var (lockout, _, backup, _, _) = Sharing();
            var heard = new List<string>();
            _summaries.Updated += summary =>
            {
                lock (heard)
                {
                    heard.Add($"hosts: {string.Join(", ", summary.Rows.Select(row => row.Host.Address))}");
                }
            };
            lockout.Changed += () =>
            {
                lock (heard)
                {
                    heard.Add(lockout.Active is null ? "given back" : "taken");
                }
            };
            var upload = new UploadStream(await File.ReadAllBytesAsync(await BackupWithAsync("backup.example", hash: null)));

            var result = await backup.RestoreUploadAsync(upload, upload.Size, NeverAsked).WaitAsync(Patience);

            Assert.That(result.Refusal, Is.Null);
            Assert.That(heard, Is.EqualTo(new[] { "taken", "hosts: backup.example", "given back" }));
        }

        /// <summary>
        /// After a restore every browser has to be unlocked with the password the backup brought,
        /// even where that is the very password already in force, as it is for a backup of this
        /// install: each restore stamps the backup anew, so an unlock issued before it no longer
        /// counts. The stamp is in the restored database, so it holds across a restart too.
        /// </summary>
        [Test]
        public async Task Restore_ChangesWhatAnUnlockIsStampedWithEvenForTheSamePassword()
        {
            await SeedHostWithAttemptsAsync(_options, "current.example", attempts: 1);
            await StagePasswordAsync(_options, BackupHash);
            await _store.LoadAsync();
            var before = _store.UnlockStamp;

            var first = new UploadStream(await File.ReadAllBytesAsync(await BackupWithAsync("backup.example", BackupHash)));
            await _backup.RestoreUploadAsync(first, first.Size, Answering(BackupPassword)).WaitAsync(Patience);
            var afterFirst = _store.UnlockStamp;
            var second = new UploadStream(await File.ReadAllBytesAsync(await BackupWithAsync("backup.example", BackupHash, "second.db")));
            await _backup.RestoreUploadAsync(second, second.Size, Answering(BackupPassword)).WaitAsync(Patience);
            var afterSecond = _store.UnlockStamp;

            var (restarted, _) = ConfiguredWith(null);
            await restarted.LoadAsync();

            Assert.Multiple(() =>
            {
                Assert.That(_store.PasswordHash, Is.EqualTo(BackupHash), "the same password throughout");
                Assert.That(before, Is.Not.Empty);
                Assert.That(afterFirst, Is.Not.EqualTo(before));
                Assert.That(afterSecond, Is.Not.EqualTo(afterFirst).And.Not.EqualTo(before));
                Assert.That(restarted.UnlockStamp, Is.EqualTo(afterSecond), "read back from the restored file");
            });
        }

        /// <summary>
        /// Without room beside the database for the copy, the backup is refused before it writes
        /// anything, in so many words, which the page shows as the reason it could not be written.
        /// </summary>
        [Test]
        public async Task CreateSnapshot_RefusesWithoutRoomForTheCopyAndWritesNothing()
        {
            await SeedHostWithAttemptsAsync(_options, "current.example", attempts: 1);
            var log = new TestLogger<DatabaseBackup>();
            var cramped = Cramped(freeBytes: 3L << 20, log);

            var refusal = await Assert.ThrowsAsync<IOException>(() => cramped.CreateSnapshotAsync());

            Assert.Multiple(() =>
            {
                Assert.That(refusal!.Message, Is.EqualTo(
                    "Writing the snapshot needs about 64 MB free beside the database. The disk has 3 MB."));
                Assert.That(Directory.EnumerateFiles(_directory, "hostpinger-backup-*"), Is.Empty);
                Assert.That(log.Entries.Select(e => (e.Level, e.Message, e.Exception)), Is.EqualTo(new[]
                {
                    (LogLevel.Warning,
                        "The backup snapshot was not written: Writing the snapshot needs about 64 MB free beside the database. The disk has 3 MB.",
                        (Exception?)null),
                }), "a refusal, with nothing to log beside its reason");
            });
        }

        /// <summary>
        /// What a round coming due does, from a snapshot's report of progress: waits up to
        /// <paramref name="patience"/> for the gate and runs <paramref name="write"/> holding it,
        /// "ran", or gives up, "held off".
        /// </summary>
        private static string RoundPartwayThrough(MaintenanceGate gate, TimeSpan patience, Action write)
        {
            using var giveUp = new CancellationTokenSource(patience);
            try
            {
                using (gate.AcquireAsync(giveUp.Token).GetAwaiter().GetResult())
                {
                    write();
                }

                return "ran";
            }
            catch (OperationCanceledException)
            {
                return "held off";
            }
        }

        /// <summary>Snapshots that say how far they have got every <paramref name="interval"/>.</summary>
        private DatabaseBackup SnapshotsWatchedEvery(TimeSpan interval, ILogger<DatabaseBackup>? log = null) =>
            new(new PingerPaths(_dbPath), new TestDb.Factory(_options), _store, new MaintenanceGate(), _fileGate, _summaries,
                log ?? NullLogger<DatabaseBackup>.Instance)
            {
                SnapshotProgressInterval = interval,
            };

        /// <summary>
        /// What the restores here do just before the backup goes over the database: copy the
        /// database to <see cref="_replaced"/>, for the tests that look at what became of a write
        /// that raced the restore. On a fresh install there is none to copy.
        /// </summary>
        private Task KeepWhatIsReplacedAsync()
        {
            if (File.Exists(_dbPath))
            {
                File.Copy(_dbPath, _replaced, overwrite: true);
            }

            return Task.CompletedTask;
        }

        /// <summary>
        /// What a restore has left in the data directory, other than the database, what SQLite keeps
        /// beside it, and the copy <see cref="KeepWhatIsReplacedAsync"/> takes.
        /// </summary>
        private string[] FilesBesideTheDatabase() => Directory.GetFiles(_directory)
            .Select(path => Path.GetFileName(path))
            .Where(name => name is not ("hostpinger.db" or "hostpinger.db-wal" or "hostpinger.db-shm" or "replaced.db"))
            .ToArray();

        /// <summary>
        /// A restore onto an install that configures <paramref name="configured"/> as its password,
        /// in appsettings.json or the environment, with the store that holds the settings it loads.
        /// </summary>
        private (UserSettingsStore Store, DatabaseBackup Backup) ConfiguredWith(string? configured)
        {
            var store = new UserSettingsStore(
                new TestDb.Factory(_options),
                new TestOptionsMonitor<PingerOptions>(new PingerOptions()),
                new TestOptionsMonitor<SecurityOptions>(new SecurityOptions { PasswordHash = configured }));
            return (store, new DatabaseBackup(new PingerPaths(_dbPath), new TestDb.Factory(_options), store, new MaintenanceGate(), _fileGate, _summaries, NullLogger<DatabaseBackup>.Instance));
        }

        /// <summary>
        /// A backup with the stores a page changes things through, all sharing one lockout, as the
        /// application's do.
        /// </summary>
        private (ChangeLockout Lockout, UserSettingsStore Store, DatabaseBackup Backup, HostStore Hosts, DatabaseSizeLimit SizeLimit) Sharing()
        {
            var lockout = new ChangeLockout();
            var store = new UserSettingsStore(
                new TestDb.Factory(_options),
                new TestOptionsMonitor<PingerOptions>(new PingerOptions()),
                new TestOptionsMonitor<SecurityOptions>(new SecurityOptions()),
                lockout);
            var backup = new DatabaseBackup(
                new PingerPaths(_dbPath), new TestDb.Factory(_options), store, new MaintenanceGate(), _fileGate, _summaries, NullLogger<DatabaseBackup>.Instance, lockout);
            var hosts = new HostStore(new TestDb.Factory(_options), _summaries, NullLogger<HostStore>.Instance, lockout: lockout);
            var sizeLimit = new DatabaseSizeLimit(new PingerPaths(_dbPath), store, NullLogger<DatabaseSizeLimit>.Instance);
            return (lockout, store, backup, hosts, sizeLimit);
        }

        /// <summary>A restore that waits <paramref name="wait"/> at a backup's password, for all the answers together.</summary>
        private DatabaseBackup WaitingForAPassword(TimeSpan wait, ILogger<DatabaseBackup>? log = null) =>
            new(
                new PingerPaths(_dbPath),
                new TestDb.Factory(_options),
                _store,
                new MaintenanceGate(),
                _fileGate,
                _summaries,
                log ?? NullLogger<DatabaseBackup>.Instance,
                new ChangeLockout { WaitLimit = wait });

        /// <summary>The level and message of each line <paramref name="log"/> has, in order.</summary>
        private static IEnumerable<(LogLevel Level, string Message)> Lines(TestLogger<DatabaseBackup> log) =>
            log.Entries.Select(e => (e.Level, e.Message));

        /// <summary>
        /// Lines at these levels, in this order, whose messages start as these do: the sizes and
        /// times that follow are the machine's.
        /// </summary>
        /// <remarks>
        /// Only the logged message may run on past the expected start. A comparer that let either
        /// side be the shorter would pass a refusal logged without its reason, which renders as a
        /// prefix of the expected line. NUnit does not promise which side it hands the comparer
        /// first, so the expected side is told apart by being one of <paramref name="expected"/>.
        /// </remarks>
        private static EqualConstraint StartingAs(params (LogLevel Level, string Start)[] expected) =>
            Is.EqualTo(expected).Using<(LogLevel Level, string Message)>((x, y) =>
            {
                var (start, logged) = expected.Contains(x) ? (x, y) : (y, x);
                return start.Level == logged.Level && logged.Message.StartsWith(start.Message, StringComparison.Ordinal);
            });

        /// <summary>Somebody who gives <paramref name="password"/> every time they are asked.</summary>
        private static Func<string?, CancellationToken, Task<string>> Answering(string password) =>
            (_, _) => Task.FromResult(password);

        /// <summary>For a restore that has no call to ask for a password, which fails the test if it does.</summary>
        private static Task<string> NeverAsked(string? refused, CancellationToken cancellationToken) =>
            throw new AssertionException("A password was asked for.");

        /// <summary>
        /// Somebody who is asked, which sets <paramref name="asked"/>, and never answers, waiting
        /// the way the page does until told to stop.
        /// </summary>
        private static Func<string?, CancellationToken, Task<string>> NeverAnswering(TaskCompletionSource asked) =>
            (_, cancellationToken) =>
            {
                asked.TrySetResult();
                return new TaskCompletionSource<string>().Task.WaitAsync(cancellationToken);
            };

        /// <summary>A restore onto a disk with <paramref name="freeBytes"/> free beside the database.</summary>
        private DatabaseBackup Cramped(long freeBytes, ILogger<DatabaseBackup>? log = null) =>
            new(new PingerPaths(_dbPath), new TestDb.Factory(_options), _store, new MaintenanceGate(), _fileGate, _summaries,
                log ?? NullLogger<DatabaseBackup>.Instance)
            {
                MeasureFreeBytes = () => freeBytes,
            };

        /// <summary>
        /// A current backup holding one host and a password, as an upload would be; with a
        /// <paramref name="hash"/> of null, no password row at all.
        /// </summary>
        private async Task<string> BackupWithAsync(string address, string? hash, string fileName = "uploaded.db")
        {
            var backupPath = Path.Combine(_directory, fileName);
            var backupOptions = OptionsFor(backupPath);
            await using (var db = new HostPingerDbContext(backupOptions))
            {
                await db.Database.MigrateAsync();
            }

            await SeedHostWithAttemptsAsync(backupOptions, address, attempts: 3);
            if (hash is not null)
            {
                await StagePasswordAsync(backupOptions, hash);
            }

            SqliteConnection.ClearAllPools();
            return backupPath;
        }

        /// <summary>
        /// How many migrations a file records, read on a connection of its own that a restore
        /// working on the same file may keep waiting for a moment.
        /// </summary>
        private static async Task<long> AppliedMigrationsAsync(string path)
        {
            try
            {
                await using var connection = new SqliteConnection($"Data Source={path};Pooling=False;Default Timeout=1");
                await connection.OpenAsync();
                return Convert.ToInt64(await ScalarAsync(connection, "SELECT COUNT(*) FROM __EFMigrationsHistory;"));
            }
            catch (SqliteException)
            {
                return 0;
            }
        }

        private static DbContextOptions<HostPingerDbContext> OptionsFor(string path, DatabaseFileGate? gate = null)
        {
            var options = new DbContextOptionsBuilder<HostPingerDbContext>().UseSqlite($"Data Source={path}");
            if (gate is not null)
            {
                options.AddInterceptors(gate.Interceptor);
            }

            return options.Options;
        }

        private static async Task SeedHostWithAttemptsAsync(
            DbContextOptions<HostPingerDbContext> options, string address, int attempts)
        {
            await using var db = new HostPingerDbContext(options);
            var host = new MonitoredHost { Name = address, Address = address };
            db.Hosts.Add(host);
            await db.SaveChangesAsync();

            var start = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            db.PingAttempts.AddRange(Enumerable.Range(0, attempts).Select(i => new PingAttempt
            {
                HostId = host.Id,
                TimestampUtc = start.AddSeconds(i),
                RoundtripMs = i % 100,
            }));
            await db.SaveChangesAsync();
        }

        /// <summary>Adds about <paramref name="megabytes"/> of rows, in a table of their own.</summary>
        private static async Task FillAsync(string path, int megabytes)
        {
            await using var connection = new SqliteConnection($"Data Source={path};Pooling=False");
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "CREATE TABLE Filler (Data BLOB);"
                + "WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < $rows) "
                + "INSERT INTO Filler SELECT randomblob(4000) FROM n;";
            command.Parameters.AddWithValue("$rows", megabytes * 256);
            await command.ExecuteNonQueryAsync();
        }

        private static async Task StageSizeLimitAsync(DbContextOptions<HostPingerDbContext> options, string limitMb)
        {
            await using var db = new HostPingerDbContext(options);
            await UserSettingsStore.StageAsync(db, UserSettingsStore.MaxDatabaseSizeMbKey, limitMb);
            await db.SaveChangesAsync();
        }

        private static async Task StagePasswordAsync(DbContextOptions<HostPingerDbContext> options, string hash)
        {
            await using var db = new HostPingerDbContext(options);
            await UserSettingsStore.StageAsync(db, UserSettingsStore.PasswordHashKey, hash);
            await db.SaveChangesAsync();
        }

        private static async Task<string?> JournalModeAsync(string path)
        {
            await using var connection = new SqliteConnection($"Data Source={path};Mode=ReadWrite;Pooling=False");
            await connection.OpenAsync();
            return (string?)await ScalarAsync(connection, "PRAGMA journal_mode;");
        }

        /// <summary>
        /// Waits for <paramref name="condition"/>, which another thread brings about, failing the
        /// test with <paramref name="because"/> if it never does.
        /// </summary>
        private static async Task WaitUntilAsync(Func<bool> condition, string because)
        {
            var deadline = DateTime.UtcNow + Patience;
            while (!condition())
            {
                Assert.That(DateTime.UtcNow, Is.LessThan(deadline), because);
                await Task.Delay(10);
            }
        }

        /// <summary>The hosts' addresses in the file at <paramref name="path"/>, read from outside the gate.</summary>
        private static async Task<List<string>> AddressesAsync(string path)
        {
            await using var connection = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT Address FROM Hosts ORDER BY Id;";
            var addresses = new List<string>();
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                addresses.Add(reader.GetString(0));
            }

            return addresses;
        }

        /// <summary>One value read from the file at <paramref name="path"/>, from outside the gate.</summary>
        private static async Task<object?> ScalarAsync(string path, string sql)
        {
            await using var connection = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
            await connection.OpenAsync();
            return await ScalarAsync(connection, sql);
        }

        /// <summary>Runs <paramref name="sql"/> against the file at <paramref name="path"/>, outside EF.</summary>
        private static async Task ExecuteAsync(string path, string sql)
        {
            await using var connection = new SqliteConnection($"Data Source={path};Pooling=False");
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = sql;
            await command.ExecuteNonQueryAsync();
        }

        private static async Task<object?> ScalarAsync(SqliteConnection connection, string sql)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = sql;
            return await command.ExecuteScalarAsync();
        }

        private static async Task<string?> IntegrityCheckAsync(string path)
        {
            await using var connection = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA integrity_check;";
            return (string?)await command.ExecuteScalarAsync();
        }

        /// <summary>
        /// A backup's bytes handed over the way a browser's upload is, a piece at a time: held after
        /// the first piece until <see cref="Release"/>, when asked to, or failing there, as an
        /// upload does when the browser can no longer read the file.
        /// </summary>
        private sealed class UploadStream(byte[] bytes, bool hold = false, bool fail = false) : Stream
        {
            private const int Piece = 16 * 1024;

            private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private int _position;

            /// <summary>How long the upload is, which the page is told by the browser.</summary>
            public long Size => bytes.Length;

            /// <summary>Set once the first piece has been read, which is where a held upload waits.</summary>
            public TaskCompletionSource Held { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public override bool CanRead => true;

            public override bool CanSeek => false;

            public override bool CanWrite => false;

            public override long Length => throw new NotSupportedException();

            /// <summary>How much has been read so far.</summary>
            public override long Position
            {
                get => _position;
                set => throw new NotSupportedException();
            }

            public void Release() => _released.TrySetResult();

            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                if (_position > 0)
                {
                    Held.TrySetResult();
                    if (fail)
                    {
                        throw new IOException("The browser could not read the file.");
                    }

                    if (hold)
                    {
                        await _released.Task.WaitAsync(cancellationToken);
                    }
                }

                var count = Math.Min(Math.Min(buffer.Length, Piece), bytes.Length - _position);
                bytes.AsMemory(_position, count).CopyTo(buffer);
                _position += count;
                return count;
            }

            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            public override void Flush()
            {
            }

            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

            public override void SetLength(long value) => throw new NotSupportedException();

            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }

        /// <summary>
        /// Hears each report as it is made, on the thread that makes it, where Progress&lt;T&gt;
        /// would post them to the thread pool to arrive in any order.
        /// </summary>
        private sealed class Recorder<T>(Action<T> report) : IProgress<T>
        {
            public void Report(T value) => report(value);
        }
    }
}
