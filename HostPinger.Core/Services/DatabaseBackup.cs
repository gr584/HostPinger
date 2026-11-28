using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using HostPinger.Core.Data;
using HostPinger.Core.Options;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.Logging;

namespace HostPinger.Core.Services
{
    /// <summary>
    /// Copies the database out as a backup and swaps a validated backup in as a restore. One of
    /// the two runs at a time, and the other is turned away while it does; so is every change a
    /// page would make, at the <see cref="ChangeLockout"/>, whose hold a backup or a restore has
    /// from its button to its end. A restore's swap holds the <see cref="MaintenanceGate"/>, so it
    /// never overlaps a ping round, and shuts the <see cref="DatabaseFileGate"/>, which keeps
    /// every other connection off the file meanwhile; a snapshot lets the rounds go on. Both work
    /// beside the live file: the hardened service deployments leave the data directory as the
    /// only place this process can write.
    /// </summary>
    public sealed class DatabaseBackup(
        PingerPaths paths,
        IDbContextFactory<HostPingerDbContext> dbFactory,
        UserSettingsStore settings,
        MaintenanceGate maintenanceGate,
        DatabaseFileGate fileGate,
        HostSummaryCache hostSummaries,
        ILogger<DatabaseBackup> logger,
        ChangeLockout? lockout = null)
    {
        /// <summary>
        /// Room the disk must have beyond the file being written, so a snapshot or an upload
        /// cannot run the data directory to the last byte and take the live database down with it.
        /// </summary>
        public const long FreeSpaceMarginBytes = 64L * 1024 * 1024;

        private const string SnapshotPrefix = "hostpinger-backup-";
        private const string RestorePrefix = "hostpinger-restore-";
        private const string TempExtension = ".tmp";

        /// <summary>A temp file itself, and the names SQLite gives what it keeps beside one.</summary>
        private static readonly string[] TempFileSuffixes = [string.Empty, "-journal", "-wal", "-shm"];

        private static readonly byte[] SqliteHeader = "SQLite format 3\0"u8.ToArray();

        private const string NoSchemaRefusal = "No HostPinger schema was found in this file.";

        private const string DefinesCodeRefusal = "This file defines triggers or views, which a HostPinger database never has.";

        private const string NewerBackupRefusal = "This backup was made by a newer version of HostPinger.";

        private const string DefinesCodeQuery = "SELECT COUNT(*) FROM sqlite_master WHERE type IN ('trigger', 'view');";

        private const string DataBytesQuery =
            "SELECT (page_count - freelist_count) * page_size FROM pragma_page_count(), pragma_freelist_count(), pragma_page_size();";

        private const string FailedCheck = "The file failed SQLite's integrity check.";

        private const double BytesPerMb = 1024 * 1024;

        /// <summary>
        /// How often the check of an upload is asked whether to go on, and says how far it has got:
        /// every so many pages while SQLite walks the file's pages, and every so many steps of its
        /// program while it reads the rows. SQLite counts the two in the one setting.
        /// </summary>
        private const int CheckStep = 1000;

        /// <summary>
        /// Steps of SQLite's program that reading the rows takes for each page of the file: 260 to
        /// 280 on a HostPinger history, where the attempts are nearly all of the file. Only the
        /// check's bar depends on it.
        /// </summary>
        private const int CheckRowStepsPerPage = 270;

        /// <summary>
        /// The part of the check's bar given to the walk over the pages, which is most of its time,
        /// and nearly all of it for a file that is not in memory.
        /// </summary>
        private const double CheckWalkShare = 0.7;

        /// <summary>
        /// The pages a file has before its check is given a measure, 40 MB of them. A smaller file
        /// is checked in less time than a bar takes to read, and its walk is over before SQLite
        /// has asked once, so its bar would start most of the way along.
        /// </summary>
        private const int CheckMeasuredFromPages = 10 * CheckStep;

        private const string StayedInUse = "The database stayed in use, so nothing was replaced. Try the restore again.";

        private const string SnapshotLeftWaiting =
            "The backup was left waiting too long, so it was let go of and nothing was written.";

        private const string RestoreLeftWaiting =
            "The restore was left waiting too long, so it was let go of and nothing was replaced.";

        private const string PasswordWrong = "That is not the backup's password.";

        private const string PasswordNotGiven =
            "The backup's password was not given in time, so the upload was let go of and nothing was replaced.";

        // The one the stores and the pages share, or one of its own where none is shared, which
        // then only keeps a backup and a restore from running at once.
        private readonly ChangeLockout _lockout = lockout ?? new ChangeLockout();

        /// <summary>
        /// How long a restore waits for the file it is retiring to be let go of before it gives up,
        /// first by the application's own connections and then by SQLite: the provider's own
        /// default. Settable for the tests, which would otherwise spend half a minute holding a
        /// file open to see the restore refuse.
        /// </summary>
        internal int BusyTimeoutSeconds { get; init; } = 30;

        /// <summary>
        /// How often a snapshot under way says how far it has got. Settable for the tests, whose
        /// databases are copied in less time than this.
        /// </summary>
        internal TimeSpan SnapshotProgressInterval { get; init; } = TimeSpan.FromMilliseconds(250);

        /// <summary>
        /// What the disk beside the database has free. Settable for the tests, which cannot fill a
        /// disk to see a restore refuse for want of room.
        /// </summary>
        internal Func<long> MeasureFreeBytes { get; init; } =
            () => new DriveInfo(Path.GetDirectoryName(paths.DatabasePath)!).AvailableFreeSpace;

        /// <summary>
        /// Called with the database a restore replaces still at the path, whole and out of WAL mode,
        /// just before the backup goes over it. For the tests, which copy it there to see what
        /// became of a write that raced the restore.
        /// </summary>
        internal Func<Task>? BeforeReplacing { get; init; }

        /// <summary>
        /// Called once the backup is in place, before its settings are put in force. For the tests,
        /// which have no other way to act at that moment: to leave the page there.
        /// </summary>
        internal Func<Task>? AfterSwap { get; init; }

        /// <summary>A fresh path beside the database for an upload to be received into.</summary>
        internal string CreateRestoreTempPath() => TempPath(RestorePrefix);

        /// <summary>
        /// The hold a snapshot or a restore works under, started on its work, or why it has none.
        /// A page takes the hold when the button is pressed and hands it in as
        /// <paramref name="given"/>; without one this takes it here, or says which of the two
        /// already has it. One at a time, because each writes a file the size of the database
        /// beside it, having checked the disk has room for one, and two at once would each count
        /// on the same room. A hold handed in that was left waiting until it ran out is refused
        /// with <paramref name="leftWaiting"/>.
        /// </summary>
        private async Task<LockoutTake> HoldForAsync(
            ChangeLockout.Hold? given,
            LockoutActivity activity,
            string leftWaiting,
            CancellationToken cancellationToken)
        {
            if (given is null)
            {
                var take = await _lockout.TakeAsync(activity, cancellationToken);
                if (take.Hold is null)
                {
                    return take;
                }

                given = take.Hold;
            }
            else if (given.Activity != activity)
            {
                throw new ArgumentException($"The hold was taken for a {given.Activity}, not a {activity}.", nameof(given));
            }

            return given.TryStartWork() ? new LockoutTake(given, null) : new LockoutTake(null, leftWaiting);
        }

        /// <summary>
        /// Null when the disk beside the database has <paramref name="bytes"/> free beyond the
        /// margin, and otherwise the sentence that says <paramref name="what"/> needs more.
        /// </summary>
        private string? RoomRefusal(long bytes, string what)
        {
            var needed = bytes + FreeSpaceMarginBytes;
            var free = MeasureFreeBytes();
            return free < needed
                ? $"{what} needs about {needed >> 20} MB free beside the database. The disk has {free >> 20} MB."
                : null;
        }

        /// <summary>
        /// Writes a consistent, compacted copy of the database beside it and returns the path.
        /// The caller owns the file — streaming it out and deleting it are its business. If
        /// <paramref name="progress"/> is given, it hears how far the copy has got as a fraction, a
        /// few times a second, and 1 once the copy is done. Cancelling stops the copy where it is,
        /// and what had been written is deleted.
        /// </summary>
        /// <remarks>
        /// <para>
        /// <c>VACUUM INTO</c> rather than the online backup API because it leaves the free pages
        /// behind: a database pruned against its size limit is largely empty space, and the copy
        /// should weigh what the data weighs.
        /// </para>
        /// <para>
        /// It reads the file in one transaction, so in WAL mode the copy is of the moment it began,
        /// whatever the ping rounds write meanwhile, and they go on writing. They used to wait at the
        /// <see cref="MaintenanceGate"/> for the whole copy, which left a gap that long in every
        /// host's history: 75 seconds for the benchmarks' production-shaped database on the
        /// development machine. In rollback-journal mode that read would keep a round from
        /// committing until the provider gave up and the round's pings were lost, so there the
        /// rounds still wait for the copy at the gate.
        /// </para>
        /// <para>
        /// SQLite says nothing about how far a <c>VACUUM INTO</c> has got, so the fraction is the
        /// copy's size on disk against the database's pages that hold anything, which the copy
        /// writes out in turn. On a copy of the production database it grew steadily to within a
        /// percent of that. A file with rows deleted here and there packs tighter in the copy,
        /// which then ends smaller, so the fraction stops short until the 1 at the end.
        /// </para>
        /// <para>
        /// Runs on the thread pool, for the reason <see cref="ValidateBackupAsync"/> gives: a page
        /// waits on it, and a gigabyte takes seconds. Microsoft.Data.Sqlite looks at the token only
        /// before a statement starts, so a cancel interrupts the connection instead.
        /// </para>
        /// <para>
        /// Every failure is an <see cref="IOException"/>, as a restore's are, and a cancel is an
        /// <see cref="OperationCanceledException"/>. So is a refusal before anything is written: a
        /// snapshot or a restore already under way, or too little room beside the database for the
        /// copy, which is checked here, in turn, rather than by the page before it.
        /// </para>
        /// <para>
        /// Takes the <see cref="ChangeLockout"/>'s hold for as long as the copy is written, so
        /// nothing is changed from a page meanwhile. The hold is given back before this returns:
        /// the file is downloaded outside it.
        /// </para>
        /// </remarks>
        public Task<string> CreateSnapshotAsync(IProgress<double>? progress = null, CancellationToken cancellationToken = default) =>
            Task.Run(() => CreateSnapshotOnThisThreadAsync(null, progress, cancellationToken), cancellationToken);

        /// <summary>
        /// <see cref="CreateSnapshotAsync(IProgress{double}?, CancellationToken)"/> under
        /// <paramref name="hold"/>, which a page took when the button was pressed, so that every
        /// browser has been kept from changing anything since then. The hold is this call's from
        /// here on, and is given back however it ends; one left waiting until it ran out is
        /// refused as an <see cref="IOException"/>.
        /// </summary>
        public Task<string> CreateSnapshotAsync(
            ChangeLockout.Hold hold,
            IProgress<double>? progress = null,
            CancellationToken cancellationToken = default) =>
            Task.Run(
                async () =>
                {
                    try
                    {
                        return await CreateSnapshotOnThisThreadAsync(hold, progress, cancellationToken);
                    }
                    finally
                    {
                        // For the ways out before the copy took it over.
                        hold.Dispose();
                    }
                },
                CancellationToken.None);

        /// <remarks>
        /// The log says when the copy starts and how it ended: written, with its size and how long
        /// it took, cancelled, or not written and why, which the page shows only to whoever asked.
        /// </remarks>
        private async Task<string> CreateSnapshotOnThisThreadAsync(
            ChangeLockout.Hold? given,
            IProgress<double>? progress,
            CancellationToken cancellationToken)
        {
            var started = Stopwatch.GetTimestamp();
            try
            {
                var take = await HoldForAsync(given, LockoutActivity.Backup, SnapshotLeftWaiting, cancellationToken);
                if (take.Hold is not { } hold)
                {
                    throw new IOException(take.Refusal);
                }

                try
                {
                    return await WriteSnapshotAsync(started, progress, cancellationToken);
                }
                finally
                {
                    hold.Dispose();
                }
            }
            catch (OperationCanceledException)
            {
                // WriteSnapshotAsync deletes whatever it had written, however it stops.
                logger.LogInformation(
                    "The backup snapshot was cancelled after {Seconds:0.0} s, and nothing of it was kept.", SecondsSince(started));
                throw;
            }
            catch (Exception ex)
            {
                logger.LogWarning(CauseOf(ex), "The backup snapshot was not written: {Reason}", ex.Message);
                throw;
            }
        }

        private async Task<string> WriteSnapshotAsync(long started, IProgress<double>? progress, CancellationToken cancellationToken)
        {
            var snapshotPath = TempPath(SnapshotPrefix);

            // Asked before the copy's own connection opens, so the gate is always taken before a
            // pass at the file gate, as a round takes them. Only a restore changes the mode while
            // the service runs, and none can start while this holds the turn.
            using var maintenanceHold = await IsInWalModeAsync(cancellationToken)
                ? null
                : await maintenanceGate.AcquireAsync(cancellationToken);
            try
            {
                await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
                await db.Database.OpenConnectionAsync(cancellationToken);
                try
                {
                    var connection = (SqliteConnection)db.Database.GetDbConnection();
                    var dataBytes = Convert.ToInt64(await ScalarAsync(connection, DataBytesQuery, cancellationToken));

                    // The copy weighs about what the data does. Checked in turn, so nothing else of
                    // this class is writing beside the database meanwhile; a snapshot still waiting
                    // to be downloaded is on the disk already, and counted.
                    if (RoomRefusal(dataBytes, "Writing the snapshot") is { } noRoom)
                    {
                        throw new IOException(noRoom);
                    }

                    logger.LogInformation(
                        "Writing a backup snapshot of about {DataMb:0.0} MB beside the database.", dataBytes / BytesPerMb);

                    await using var command = connection.CreateCommand();
                    command.CommandText = "VACUUM INTO $path;";
                    command.Parameters.AddWithValue("$path", snapshotPath);

                    using var stopWatching = new CancellationTokenSource();
                    var watching = progress is null
                        ? Task.CompletedTask
                        : WatchSnapshotAsync(snapshotPath, dataBytes, progress, stopWatching.Token);
                    try
                    {
                        // Let go of before the connection goes back to the pool, so a cancel that
                        // comes late cannot interrupt whatever uses the connection next.
                        using (cancellationToken.Register(() => SQLitePCL.raw.sqlite3_interrupt(connection.Handle)))
                        {
                            await command.ExecuteNonQueryAsync(cancellationToken);
                        }
                    }
                    finally
                    {
                        await stopWatching.CancelAsync();
                        await watching;
                    }
                }
                finally
                {
                    await db.Database.CloseConnectionAsync();
                }

                // A cancel that came once the copy was done, too late to interrupt it.
                cancellationToken.ThrowIfCancellationRequested();
            }
            catch (Exception ex)
            {
                // A failed or interrupted VACUUM INTO can leave a partial target behind; a
                // half-written backup must not sit there waiting to be downloaded by the retry.
                File.Delete(snapshotPath);
                if (ex is not SqliteException)
                {
                    throw;
                }

                // An interrupted copy is the cancel it was interrupted for. Anything else SQLite
                // stopped on, such as a disk that filled, goes to the page as an IOException, which
                // it can catch without knowing SQLite's exception.
                if (cancellationToken.IsCancellationRequested)
                {
                    throw new OperationCanceledException("The snapshot was cancelled.", ex, cancellationToken);
                }

                throw new IOException(ex.Message, ex);
            }

            logger.LogInformation(
                "The backup snapshot is written: {SnapshotMb:0.0} MB, in {Seconds:0.0} s.",
                new FileInfo(snapshotPath).Length / BytesPerMb,
                SecondsSince(started));
            progress?.Report(1);
            return snapshotPath;
        }

        /// <summary>Whether the database is in WAL mode, where a read never holds up a ping round's write.</summary>
        private async Task<bool> IsInWalModeAsync(CancellationToken cancellationToken)
        {
            await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
            await db.Database.OpenConnectionAsync(cancellationToken);
            var connection = (SqliteConnection)db.Database.GetDbConnection();
            return await ScalarAsync(connection, "PRAGMA journal_mode;", cancellationToken) is "wal";
        }

        /// <summary>
        /// Tells <paramref name="progress"/> how much of <paramref name="dataBytes"/> the snapshot
        /// has reached, every <see cref="SnapshotProgressInterval"/> until stopped. Never 1, even
        /// when the copy outgrows the estimate: 1 is said once, when the copy is done.
        /// </summary>
        private async Task WatchSnapshotAsync(string snapshotPath, long dataBytes, IProgress<double> progress, CancellationToken stop)
        {
            try
            {
                using var timer = new PeriodicTimer(SnapshotProgressInterval);
                while (await timer.WaitForNextTickAsync(stop))
                {
                    progress.Report(Math.Min((double)WrittenBytes(snapshotPath) / Math.Max(dataBytes, 1), 0.99));
                }
            }
            catch (OperationCanceledException)
            {
            }
        }

        /// <summary>
        /// How much of the file has been written so far, asked through a handle of its own rather
        /// than FileInfo: Windows can keep an older length in the directory entry while another
        /// handle is still writing the file. Nothing yet when SQLite has not created it.
        /// </summary>
        private static long WrittenBytes(string path)
        {
            try
            {
                using var file = new FileStream(
                    path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 1);
                return file.Length;
            }
            catch (FileNotFoundException)
            {
                return 0;
            }
        }

        /// <summary>
        /// Whether <paramref name="candidatePath"/> is a database a restore can accept: null when
        /// it is, and otherwise the sentence to show whoever uploaded it. An older schema passes —
        /// the restore migrates it up, the same as starting a new build against an old file — but
        /// one carrying migrations this build has never heard of is refused rather than guessed at,
        /// and so is one defining anything that would run inside this application.
        /// </summary>
        /// <remarks>
        /// <para>
        /// Runs on the thread pool: Microsoft.Data.Sqlite does no asynchronous I/O, and the check
        /// reads the whole file, which for a gigabyte is seconds the page asking would otherwise
        /// sit frozen through. <paramref name="progress"/> hears how far the check of a file large
        /// enough to wait for has got, by an estimate that stays short of 1, and a cancel stops
        /// the check where it is.
        /// </para>
        /// <para>
        /// The check is SQLite's quick_check, which reads every page and every row and is what
        /// SQLite asks for before anything else is read from a file that came from outside. It
        /// does not look every row up in every index, as integrity_check does: that was nine
        /// tenths of the time a gigabyte took, and what it finds, an index that no longer matches
        /// its table, makes for wrong answers rather than a file that cannot be read. A backup
        /// written here has its indexes built anew by the snapshot.
        /// </para>
        /// </remarks>
        internal Task<string?> ValidateBackupAsync(
            string candidatePath,
            IProgress<double>? progress = null,
            CancellationToken cancellationToken = default) =>
            Task.Run(() => ValidateOnThisThreadAsync(candidatePath, progress, cancellationToken), cancellationToken);

        private async Task<string?> ValidateOnThisThreadAsync(
            string candidatePath,
            IProgress<double>? progress,
            CancellationToken cancellationToken)
        {
            if (!await HasSqliteHeaderAsync(candidatePath, cancellationToken))
            {
                return "This file is not an SQLite database.";
            }

            List<string> applied;
            try
            {
                // Pooling off so no handle outlives this method: a pooled read-only connection
                // would keep the candidate file open and fail the rename that swaps it in.
                var connectionString = new SqliteConnectionStringBuilder
                {
                    DataSource = candidatePath,
                    Mode = SqliteOpenMode.ReadOnly,
                    Pooling = false,
                }.ToString();

                await using var connection = new SqliteConnection(connectionString);
                await connection.OpenAsync(cancellationToken);

                if (!await PassesCheckAsync(connection, new FileInfo(candidatePath).Length, progress, cancellationToken))
                {
                    return FailedCheck;
                }

                var historyTables = await ScalarAsync(
                    connection,
                    "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = '__EFMigrationsHistory';",
                    cancellationToken);
                if (Convert.ToInt64(historyTables) == 0)
                {
                    return NoSchemaRefusal;
                }

                // The migrations create no triggers and no views, so a file holding either was
                // shaped by something else, and a trigger runs inside this application whenever
                // its table is written: one on the settings table can write its own password back
                // after every change, outlasting both the Password page and --remove-password.
                if (Convert.ToInt64(await ScalarAsync(connection, DefinesCodeQuery, cancellationToken)) > 0)
                {
                    return DefinesCodeRefusal;
                }

                // A level this build does not read is a newer build's file, like a migration it does
                // not know, and is refused here, before the password is asked for, rather than by the
                // migration of the candidate later on; see HostPingerDatabase.SchemaLevel.
                if (Convert.ToInt64(await ScalarAsync(connection, "PRAGMA user_version;", cancellationToken)) > HostPingerDatabase.SchemaLevel)
                {
                    return NewerBackupRefusal;
                }

                applied = [];
                await using var command = connection.CreateCommand();
                command.CommandText = "SELECT MigrationId FROM __EFMigrationsHistory;";
                await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    if (reader.IsDBNull(0))
                    {
                        return NoSchemaRefusal;
                    }

                    applied.Add(reader.GetString(0));
                }
            }
            catch (SqliteException ex)
            {
                // The check stopped for a cancel, which is how SQLite reports being told to stop.
                if (cancellationToken.IsCancellationRequested)
                {
                    throw new OperationCanceledException("The check was cancelled.", ex, cancellationToken);
                }

                // A file corrupt enough that reading it throws is the same answer as one whose
                // integrity check fails, told less politely.
                return FailedCheck;
            }

            // The migrations this build ships, read from the assembly: the context never opens.
            await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
            var known = db.Database.GetMigrations().ToList();
            if (!applied.TrueForAll(known.Contains))
            {
                return NewerBackupRefusal;
            }

            // An older backup is migrated beside the database before it goes into place, and the
            // migrations since 1.12.0 rebuild the history's indexes, and the one storing the
            // attempts' times as numbers its table: on a production-sized file the journal for the
            // indexes reached about a third of the file, and the table's rebuild, which writes the
            // whole history again into the room its old indexes leave, about half. The file itself
            // does not grow. Refused here rather than left to fill the disk partway through, with
            // half the file's size as the room it needs.
            if (known.Except(applied).Any()
                && RoomRefusal(HostPingerDatabase.MigrationRoomBytes(new FileInfo(candidatePath).Length), "This backup is from an older version, and migrating it") is { } noRoom)
            {
                return noRoom;
            }

            return null;
        }

        /// <summary>
        /// Whether the file open on <paramref name="connection"/> passes SQLite's quick_check,
        /// which stops at the first thing it finds wrong, since one is enough to refuse the file.
        /// </summary>
        /// <remarks>
        /// <para>
        /// Read through a memory map rather than a page at a time. The check walks each table's
        /// pages from the last to the first, and an operating system only reads ahead of a file
        /// read forwards: a gigabyte that was not in memory took over two minutes a page at a
        /// time and three seconds mapped, and no better with the whole file read into memory
        /// first where there was not the memory to keep it. SQLite maps as much of the file as it
        /// was built to allow, two gigabytes in the build this ships with, reads the rest as
        /// before, and reads all of it as before where mapping fails. A disk that fails under a
        /// mapped read ends the process rather than the check; the file is one this process has
        /// just written, on the disk the database itself is on.
        /// </para>
        /// <para>
        /// SQLite asks every <see cref="CheckStep"/> whether to go on, which is where a cancel
        /// stops it and where <paramref name="progress"/> comes from: the walk over the pages
        /// measured against the file's pages, then the rows against what a history's rows take,
        /// for a file of <see cref="CheckMeasuredFromPages"/> or more.
        /// </para>
        /// </remarks>
        private static async Task<bool> PassesCheckAsync(
            SqliteConnection connection,
            long fileBytes,
            IProgress<double>? progress,
            CancellationToken cancellationToken)
        {
            await ScalarAsync(
                connection, string.Create(CultureInfo.InvariantCulture, $"PRAGMA mmap_size = {fileBytes};"), cancellationToken);
            var pages = Convert.ToInt64(await ScalarAsync(connection, "PRAGMA page_count;", cancellationToken));

            var measured = progress is not null && pages >= CheckMeasuredFromPages;
            var walkCalls = Math.Max(1, pages / CheckStep);
            var rowCalls = Math.Max(1, pages * CheckRowStepsPerPage / CheckStep);
            long calls = 0;
            var percentSaid = 0;
            SQLitePCL.raw.sqlite3_progress_handler(
                connection.Handle,
                CheckStep,
                _ =>
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        return 1;
                    }

                    if (!measured)
                    {
                        return 0;
                    }

                    calls++;
                    var fraction = calls <= walkCalls
                        ? CheckWalkShare * calls / walkCalls
                        : CheckWalkShare + ((1 - CheckWalkShare) * (calls - walkCalls) / rowCalls);
                    var percent = (int)(Math.Min(fraction, 0.99) * 100);
                    if (percent > percentSaid)
                    {
                        percentSaid = percent;
                        progress!.Report(percent / 100.0);
                    }

                    return 0;
                },
                null);

            return await ScalarAsync(connection, "PRAGMA quick_check(1);", cancellationToken) is "ok";
        }

        /// <summary>
        /// Replaces the database with the validated file at <paramref name="candidatePath"/> and
        /// puts the backup's settings in force, so when this returns, its settings and password are
        /// the ones in force. The candidate file is consumed by the swap. The restored database is
        /// in WAL mode.
        /// <para>
        /// The candidate is brought up to date, checked and read where it lies, before anything is
        /// replaced and before the maintenance gate is taken: migrating an old backup of a
        /// production-sized database takes minutes, and ping rounds go on meanwhile rather than
        /// leaving a gap in the history. Everything a service start would do to the file is done to
        /// it there, and its settings are read there, so that once it is in place nothing is left
        /// to fail. Only the swap holds the gate: one rename of the candidate over the database,
        /// after which the settings read from it go into force from memory. No copy of the database
        /// it replaces is kept, even for that moment.
        /// </para>
        /// <para>
        /// Every failure is an <see cref="IOException"/>, and every one comes before the swap, with
        /// nothing replaced: a backup that cannot be migrated or lacks part of the schema, one whose
        /// settings will not read, or a database that stays in use.
        /// </para>
        /// <para>
        /// Runs on the thread pool, for the reason <see cref="ValidateBackupAsync"/> gives: an old
        /// backup's migration would otherwise hold the page asking for minutes.
        /// </para>
        /// <para>
        /// Checks no password. <see cref="RestoreUploadAsync"/>, which is how a page restores, asks
        /// for the backup's before it goes on to what this does.
        /// </para>
        /// <para>
        /// A size limit in the backup that this disk cannot safely hold, or none, is lowered to the
        /// safe limit in the backup itself before the swap, so that it is in force from the first
        /// round; what it was and what it became come back.
        /// </para>
        /// </summary>
        /// <returns>The backup's size limit and what it was lowered to, or null where it fit.</returns>
        internal Task<SizeLimitLowered?> RestoreAsync(string candidatePath, CancellationToken cancellationToken = default) =>
            Task.Run(
                () =>
                {
                    var started = Stopwatch.GetTimestamp();
                    return LogRestoreOutcomeAsync(started, async () =>
                    {
                        var take = await HoldForAsync(null, LockoutActivity.Restore, RestoreLeftWaiting, cancellationToken);
                        if (take.Hold is not { } hold)
                        {
                            throw new IOException(take.Refusal);
                        }

                        try
                        {
                            return await RestoreOnThisThreadAsync(candidatePath, started, cancellationToken);
                        }
                        finally
                        {
                            hold.Dispose();
                        }
                    });
                },
                CancellationToken.None);

        /// <summary>
        /// Restores the backup <paramref name="source"/> delivers, <paramref name="length"/> bytes of
        /// it: receives it beside the database, checks it as <see cref="ValidateBackupAsync"/> does,
        /// asks for the password it puts in force, if it puts one in force, and puts it in place as
        /// <see cref="RestoreAsync"/> does, all under the one hold on the
        /// <see cref="ChangeLockout"/>, so that nothing else of this class writes beside the
        /// database from the room check to the swap, and no page changes anything meanwhile.
        /// <paramref name="progress"/> hears which part is under way, how much of the upload has
        /// arrived while it arrives, and about how far the check has got.
        /// </summary>
        /// <param name="askPassword">
        /// Asks whoever restores the backup for its password, and gives what they answered. It is
        /// handed the sentence saying why the last answer was refused, null the first time, and a
        /// token that says to stop waiting. A backup that puts a password in force is only restored
        /// with that password, so whoever restores it can unlock HostPinger afterwards; a wrong
        /// answer is asked about again, with the file already here, for as long as the step's
        /// wait lasts. Not called for a backup that puts no password in force, or for a file that
        /// is refused.
        /// </param>
        /// <param name="cancellationToken">
        /// Cancelled is how whoever cannot give the password leaves: the upload is deleted, the turn
        /// given back and nothing replaced, and this ends in an
        /// <see cref="OperationCanceledException"/>.
        /// </param>
        /// <returns>
        /// Once the backup is in force, no refusal, and the backup's size limit and what it was
        /// lowered to where this disk could not safely hold it. Otherwise why nothing was replaced:
        /// a snapshot or another restore under way, too little room beside the database for the
        /// file, a refusal of the file itself, or a password that was not given in time.
        /// </returns>
        /// <remarks>
        /// Every failure is an <see cref="IOException"/>, as <see cref="RestoreAsync"/>'s are,
        /// except whatever reading <paramref name="source"/> throws, which comes out as it is: for a
        /// page, the browser failing to read the file it chose. However it ends, the file received
        /// does not outlive this call.
        /// </remarks>
        public Task<RestoreResult> RestoreUploadAsync(
            Stream source,
            long length,
            Func<string?, CancellationToken, Task<string>> askPassword,
            IProgress<RestoreProgress>? progress = null,
            CancellationToken cancellationToken = default) =>
            RestoreUploadCoreAsync(null, source, length, askPassword, progress, cancellationToken);

        /// <summary>
        /// <see cref="RestoreUploadAsync(Stream, long, Func{string?, CancellationToken, Task{string}}, IProgress{RestoreProgress}?, CancellationToken)"/>
        /// under <paramref name="hold"/>, which a page took when the button was pressed, so that
        /// every browser has been kept from changing anything since then: whatever the page asked
        /// before it got here, whether the browser is unlocked and for the current password, still
        /// holds when the database is replaced. The hold is this call's from here on, and is given
        /// back however it ends; one left waiting until it ran out comes back as a refusal.
        /// </summary>
        public async Task<RestoreResult> RestoreUploadAsync(
            ChangeLockout.Hold hold,
            Stream source,
            long length,
            Func<string?, CancellationToken, Task<string>> askPassword,
            IProgress<RestoreProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            try
            {
                return await RestoreUploadCoreAsync(hold, source, length, askPassword, progress, cancellationToken);
            }
            finally
            {
                // For the ways out before the restore took it over.
                hold.Dispose();
            }
        }

        /// <remarks>
        /// The log follows it: the start, the file received and checked, a wait for its password,
        /// an upgrade, and how it ended. Refusals and failures, which the page shows only to whoever
        /// restored, are warnings.
        /// </remarks>
        private async Task<RestoreResult> RestoreUploadCoreAsync(
            ChangeLockout.Hold? given,
            Stream source,
            long length,
            Func<string?, CancellationToken, Task<string>> askPassword,
            IProgress<RestoreProgress>? progress,
            CancellationToken cancellationToken)
        {
            var started = Stopwatch.GetTimestamp();
            return await LogRestoreOutcomeAsync(started, async () =>
            {
                var take = await HoldForAsync(given, LockoutActivity.Restore, RestoreLeftWaiting, cancellationToken);
                if (take.Hold is not { } hold)
                {
                    return Refused(take.Refusal);
                }

                try
                {
                    if (RoomRefusal(length, "Receiving the backup") is { } noRoom)
                    {
                        return Refused(noRoom);
                    }

                    logger.LogInformation("Restoring a backup: receiving its {UploadMb:0.0} MB.", length / BytesPerMb);
                    var candidatePath = CreateRestoreTempPath();
                    try
                    {
                        progress?.Report(new RestoreProgress(RestoreStep.Receiving, 0));
                        await ReceiveAsync(source, candidatePath, length, progress, cancellationToken);

                        progress?.Report(new RestoreProgress(RestoreStep.Checking, null));
                        var checking = progress is null
                            ? null
                            : new CheckReports(fraction => progress.Report(new RestoreProgress(RestoreStep.Checking, fraction)));
                        if (await ValidateBackupAsync(candidatePath, checking, cancellationToken) is { } invalid)
                        {
                            return Refused(invalid);
                        }

                        logger.LogInformation(
                            "The backup was received and passed its checks, {Seconds:0.0} s after the restore began.",
                            SecondsSince(started));

                        // After the file's own checks, so that nobody is asked for the password of a file
                        // that they would turn away.
                        if (await PasswordRefusalAsync(candidatePath, askPassword, hold, cancellationToken) is { } notGiven)
                        {
                            return Refused(notGiven);
                        }

                        progress?.Report(new RestoreProgress(RestoreStep.Replacing, null));
                        var lowered = await Task.Run(
                            () => RestoreOnThisThreadAsync(candidatePath, started, cancellationToken, progress), CancellationToken.None);
                        return new RestoreResult(Refusal: null, lowered);
                    }
                    finally
                    {
                        // The swap consumes the file; this catches every earlier exit — an upload that
                        // failed, a file refused, a password not given, a restore that replaced nothing
                        // — and what SQLite left beside it. A backup copied off a live database is in
                        // WAL mode, and the read-only connections that check one leave a -wal and -shm
                        // behind them.
                        DeleteTempFile(candidatePath);
                    }
                }
                finally
                {
                    hold.Dispose();
                }
            });

            RestoreResult Refused(string? refusal)
            {
                logger.LogWarning("The restore was refused: {Refusal}", refusal);
                return new RestoreResult(refusal);
            }
        }

        /// <summary>
        /// Runs <paramref name="restore"/>, begun at <paramref name="started"/>, and logs how it
        /// ended if it threw: cancelled, or failed and why. The restore logs its success itself, and
        /// a refusal where it makes one.
        /// </summary>
        /// <remarks>
        /// A cancel never comes after the swap, which nothing past it can be stopped from, so a
        /// cancelled restore has replaced nothing; the messages of its failures say so themselves.
        /// </remarks>
        private async Task<T> LogRestoreOutcomeAsync<T>(long started, Func<Task<T>> restore)
        {
            try
            {
                return await restore();
            }
            catch (OperationCanceledException)
            {
                logger.LogInformation(
                    "The restore was cancelled after {Seconds:0.0} s, and nothing was replaced.", SecondsSince(started));
                throw;
            }
            catch (Exception ex)
            {
                logger.LogWarning(CauseOf(ex), "The restore failed: {Reason}", ex.Message);
                throw;
            }
        }

        /// <summary>
        /// Null once <paramref name="askPassword"/> has given the password the backup at
        /// <paramref name="candidatePath"/> puts in force, which it is asked for until it does, or
        /// straight away when the backup puts none in force. Otherwise the refusal that says it was
        /// not given in time.
        /// </summary>
        /// <remarks>
        /// <para>
        /// The hold stays taken and the upload stays on the disk through the wait, and every
        /// browser is kept from changing anything meanwhile, which is why it is bounded, by the
        /// <see cref="ChangeLockout.WaitLimit"/> for the step as a whole: a wrong answer is asked
        /// about again, and buys no more time. The ping rounds go on; they only stop for the swap,
        /// which is yet to come.
        /// </para>
        /// <para>
        /// A wrong password is not counted against the address it came from, as a guess at the
        /// current password is: the hash it is checked against is the uploaded file's own, which
        /// whoever holds the file can try passwords against without asking HostPinger. A backup
        /// without a password row is checked against this install's configured password instead,
        /// which is either the one in force, which the page asks for before a restore, or one a
        /// stored row has overridden.
        /// </para>
        /// <para>
        /// Checked on the thread pool, because checking a password is a tenth of a second of
        /// hashing, or up to a second for a hash that a backup brings with a higher cost.
        /// </para>
        /// </remarks>
        private async Task<string?> PasswordRefusalAsync(
            string candidatePath,
            Func<string?, CancellationToken, Task<string>> askPassword,
            ChangeLockout.Hold hold,
            CancellationToken cancellationToken)
        {
            var hash = await ReadPasswordHashAsync(candidatePath, cancellationToken);
            if (string.IsNullOrEmpty(hash))
            {
                return null;
            }

            // Once for the step, not for each answer. The hold gives itself back when the wait
            // runs out, which is what its token says.
            if (!hold.TryStartWaiting())
            {
                return PasswordNotGiven;
            }

            logger.LogInformation(
                "The backup puts a password in force, so the restore waits up to {Minutes} minute(s) for it to be given.",
                _lockout.WaitLimit.TotalMinutes);

            using var waiting = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, hold.Ended);
            string? refused = null;
            while (true)
            {
                string password;
                try
                {
                    password = await askPassword(refused, waiting.Token);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    return PasswordNotGiven;
                }

                if (await Task.Run(() => PasswordHash.Verify(hash, password), cancellationToken))
                {
                    // Right, but too late if the wait ran out while it was being checked: the
                    // hold is gone, and with it what kept everything as it was asked about.
                    return hold.TryStartWork() ? null : PasswordNotGiven;
                }

                if (hold.Ended.IsCancellationRequested)
                {
                    return PasswordNotGiven;
                }

                refused = PasswordWrong;
            }
        }

        /// <summary>
        /// The hash of the password the backup at <paramref name="candidatePath"/> puts in force,
        /// read the way its settings will be loaded once it is in place: its own password row, an
        /// empty one meaning none, and without one this install's configured password.
        /// </summary>
        /// <remarks>
        /// Read before the backup is migrated, so that a mistyped password does not cost an old
        /// backup's migration first, which takes minutes on a production-sized file. The migrations
        /// create the settings table in a backup older than it and otherwise leave its rows as they
        /// are, so the password read here is the one the restore puts in force. On the thread pool,
        /// for the reason <see cref="ValidateBackupAsync"/> gives.
        /// </remarks>
        private Task<string?> ReadPasswordHashAsync(string candidatePath, CancellationToken cancellationToken) =>
            Task.Run<string?>(
                async () =>
                {
                    try
                    {
                        // Read-only and out of the pool, as validation's connection is, so that
                        // nothing holds the candidate open across the swap.
                        var options = new DbContextOptionsBuilder<HostPingerDbContext>()
                            .UseSqlite(new SqliteConnectionStringBuilder
                            {
                                DataSource = candidatePath,
                                Mode = SqliteOpenMode.ReadOnly,
                                Pooling = false,
                            }.ToString())
                            .Options;
                        await using var db = new HostPingerDbContext(options);
                        return await settings.PasswordHashInAsync(db, cancellationToken);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        // A settings table that cannot be read the way the restore would load it,
                        // which the restore would only have failed on later.
                        throw new IOException($"{ex.Message} Nothing was replaced.", ex);
                    }
                },
                cancellationToken);

        /// <summary>
        /// Writes what <paramref name="source"/> delivers to <paramref name="path"/>, telling
        /// <paramref name="progress"/> how much of <paramref name="length"/> has arrived, and
        /// refuses anything past <paramref name="length"/>, which is all the room was checked for.
        /// </summary>
        /// <remarks>
        /// Asynchronous all the way down rather than on the thread pool: the file is opened for
        /// asynchronous writes, and a page's upload arrives over its circuit, so a page that awaits
        /// this is free between the pieces.
        /// </remarks>
        private static async Task ReceiveAsync(
            Stream source,
            string path,
            long length,
            IProgress<RestoreProgress>? progress,
            CancellationToken cancellationToken)
        {
            await using var target = new FileStream(
                path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81_920, FileOptions.Asynchronous);
            var buffer = new byte[81_920];
            long received = 0;
            int read;
            while ((read = await source.ReadAsync(buffer, cancellationToken)) > 0)
            {
                received += read;
                if (received > length)
                {
                    throw new IOException($"More arrived than the {length:N0} bytes the file was said to hold.");
                }

                await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                progress?.Report(new RestoreProgress(RestoreStep.Receiving, length > 0 ? (double)received / length : 1));
            }
        }

        private async Task<SizeLimitLowered?> RestoreOnThisThreadAsync(
            string candidatePath,
            long started,
            CancellationToken cancellationToken,
            IProgress<RestoreProgress>? progress = null)
        {
            var (lowered, settingsRows) = await PrepareCandidateAsync(candidatePath, progress, cancellationToken);

            using (await maintenanceGate.AcquireAsync(cancellationToken))
            {
                // The host summary keeps a connection of its own open, outside the pool that
                // ClearAllPools empties, so it lets go of the file first and is resumed on whatever
                // sits at the path afterwards — the restored file, or the old one if the swap never
                // happened.
                await hostSummaries.SuspendAsync(cancellationToken);
                try
                {
                    // The pages' reads and writes take no turns at the gate above. The file gate
                    // waits for the connections they have open, and keeps new ones back through
                    // everything that follows: emptying the pool, the swap, and putting the
                    // backup's settings in force.
                    await fileGate.WhileShutAsync(
                        TimeSpan.FromSeconds(BusyTimeoutSeconds),
                        () => ReplaceAsync(candidatePath, settingsRows, cancellationToken),
                        cancellationToken);
                }
                catch (TimeoutException ex)
                {
                    throw new IOException(StayedInUse, ex);
                }
                finally
                {
                    hostSummaries.Resume();
                }
            }

            // Before the hold is given back, which is when the pages get their controls back: the
            // hosts are read from the restored file and handed to the pages first, so that no page
            // offers a change to a row it drew from the file just replaced, whose ids mean other
            // hosts in this one. A read that fails here is left to the summary's own loop.
            try
            {
                await hostSummaries.LoadAsync(CancellationToken.None);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "The hosts could not be read straight after the restore; the pages take them at the next read that works.");
            }

            logger.LogInformation("The backup is restored and in force, {Seconds:0.0} s after the restore began.", SecondsSince(started));

            if (lowered is { } limit)
            {
                logger.LogWarning(
                    "The restored backup's size limit, {From} MB, is more than this disk can safely hold, so it is {To} MB now. "
                    + "Whatever of its history is over that, the ping rounds prune from the oldest.",
                    limit.FromMb,
                    limit.ToMb);
            }

            return lowered;
        }

        /// <summary>
        /// Brings the candidate up to date the way a service start brings up a database
        /// (<see cref="HostPingerDatabase.InitializeAsync"/>) and checks it has every table and
        /// column this build reads, lowers a size limit in it that this disk cannot safely hold
        /// (see <see cref="FitSizeLimitAsync"/>), reads the settings it puts in force, then puts it
        /// in WAL mode, all on connections of its own that are closed again before the swap. So a
        /// file that would not start the service, or whose settings will not read, is refused
        /// here, with nothing replaced, rather than found out once it is in place. Validation reads
        /// the migration history, not the tables it vouches for, and a file can carry the one
        /// without the others; checked after the migrations, because an older backup is only
        /// complete after them.
        /// </summary>
        private async Task<(SizeLimitLowered? Lowered, Dictionary<string, string> SettingsRows)> PrepareCandidateAsync(
            string candidatePath,
            IProgress<RestoreProgress>? progress,
            CancellationToken cancellationToken)
        {
            SizeLimitLowered? lowered;
            Dictionary<string, string> settingsRows;
            try
            {
                // Out of the pool, so that nothing holds the candidate open across the swap.
                var options = new DbContextOptionsBuilder<HostPingerDbContext>()
                    .UseSqlite(new SqliteConnectionStringBuilder { DataSource = candidatePath, Pooling = false }.ToString())
                    .Options;
                await using (var db = new HostPingerDbContext(options))
                {
                    // Validation refuses these already. Asked again because migrating the file writes
                    // to it, which would run a trigger, and because a restore that relied on its
                    // caller having validated would let the next caller that forgot plant one.
                    await db.Database.OpenConnectionAsync(cancellationToken);
                    try
                    {
                        await using var command = db.Database.GetDbConnection().CreateCommand();
                        command.CommandText = DefinesCodeQuery;
                        if (Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken)) > 0)
                        {
                            throw new InvalidDataException(DefinesCodeRefusal);
                        }
                    }
                    finally
                    {
                        await db.Database.CloseConnectionAsync();
                    }

                    await UpgradeCandidateAsync(db, candidatePath, progress, cancellationToken);
                    if (await FindMissingSchemaAsync(db, cancellationToken) is { } missing)
                    {
                        throw new InvalidDataException($"The backup has no {missing}.");
                    }

                    lowered = await FitSizeLimitAsync(db, cancellationToken);

                    // A new stamp for every restore, written into the candidate so that it lasts
                    // as long as the database does: every unlock issued before the swap stops
                    // counting, even where the backup brings the password already in force. See
                    // UserSettingsStore.UnlockStamp.
                    await UserSettingsStore.StageAsync(
                        db,
                        UserSettingsStore.RestoreStampKey,
                        Convert.ToHexString(RandomNumberGenerator.GetBytes(8)),
                        cancellationToken);
                    await db.SaveChangesAsync(cancellationToken);
                    settingsRows = await UserSettingsStore.StoredInAsync(db, cancellationToken);
                }

                await EnterWalAsync(candidatePath, BusyTimeoutSeconds, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // A migration that fails on the file, a disk that fills partway through it: the
                // live database has not been touched, which is what the reader needs to know.
                throw new IOException($"{ex.Message} Nothing was replaced.", ex);
            }

            return (lowered, settingsRows);
        }

        /// <summary>
        /// Lowers the size limit the candidate in <paramref name="db"/> puts in force to the safe
        /// limit for this disk where it is more than that, or none: the limit came from the install
        /// the backup was taken on, whose disk may have been bigger, and kept, it would let the
        /// restored database grow until this disk was full. Written into the candidate, so that it
        /// is in force from the first round after the swap.
        /// </summary>
        /// <remarks>
        /// Measured against the room the database will have once the restore is done: what is free
        /// now, the database being replaced, which is deleted after the swap, and the candidate,
        /// which becomes the database. A candidate already larger than the limit it is given keeps
        /// all of its history through the restore, and the ping rounds after it prune the oldest of
        /// it down to the limit, a slice a round.
        /// </remarks>
        /// <returns>What the limit was and what it is now, or null where it fit.</returns>
        private async Task<SizeLimitLowered?> FitSizeLimitAsync(HostPingerDbContext db, CancellationToken cancellationToken)
        {
            var limitMb = (await settings.PingerInAsync(db, cancellationToken)).MaxDatabaseSizeMb;
            var candidateBytes = await DatabasePruner.GetDatabaseSizeBytesAsync(db, cancellationToken);
            var safeMb = DatabaseSizeLimit.SafeLimitMbFor(
                MeasureFreeBytes() + DatabaseSizeLimit.FootprintBytes(paths.DatabasePath) + candidateBytes);
            if (limitMb > 0 && limitMb <= safeMb)
            {
                return null;
            }

            await UserSettingsStore.StageAsync(
                db, UserSettingsStore.MaxDatabaseSizeMbKey, safeMb.ToString(CultureInfo.InvariantCulture), cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
            return new SizeLimitLowered(limitMb, safeMb, Math.Max(0, candidateBytes - ((long)safeMb * 1024 * 1024)));
        }

        /// <summary>
        /// Moves the candidate over the database and puts the settings read from it in force. The
        /// candidate was brought up to date, checked and read where it lay, so nothing after the
        /// move can find it wanting, and there is nothing to put back.
        /// </summary>
        /// <summary>
        /// Brings the candidate up to date. A backup from an older version is migrated here, which
        /// rebuilds the attempts' table for one from 1.14.0 or earlier, and takes as long as the start
        /// would. While it runs, <paramref name="progress"/> hears the time it has taken and what its
        /// journal files have written, as the start's banner shows, and the swap once it is done.
        /// </summary>
        private async Task UpgradeCandidateAsync(
            HostPingerDbContext db,
            string candidatePath,
            IProgress<RestoreProgress>? progress,
            CancellationToken cancellationToken)
        {
            if (await HostPingerDatabase.MigrationRoomBytesAsync(db, candidatePath, cancellationToken) == 0)
            {
                await HostPingerDatabase.InitializeAsync(db, cancellationToken);
                return;
            }

            logger.LogInformation(
                "The backup comes from an older version of HostPinger, so it is upgraded before it replaces the database, "
                + "which takes as long as a start after an update would. The ping rounds go on meanwhile.");
            var started = Stopwatch.GetTimestamp();
            using var sampling = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var sampler = progress is null
                ? Task.CompletedTask
                : JournalFiles.SampleAsync(
                    candidatePath,
                    JournalFiles.SampleInterval,
                    written => progress.Report(new RestoreProgress(
                        RestoreStep.Upgrading, null, written, Stopwatch.GetElapsedTime(started))),
                    sampling.Token);
            try
            {
                await HostPingerDatabase.InitializeAsync(db, cancellationToken);
            }
            finally
            {
                await sampling.CancelAsync();
                await sampler;
            }

            logger.LogInformation("The backup is upgraded, in {Seconds:0.0} s.", SecondsSince(started));
            progress?.Report(new RestoreProgress(RestoreStep.Replacing, null));
        }

        private async Task ReplaceAsync(
            string candidatePath,
            Dictionary<string, string> settingsRows,
            CancellationToken cancellationToken)
        {
            try
            {
                // Pooled idle connections hold the old file open past their last use; on Windows
                // that is enough to fail the swap.
                SqliteConnection.ClearAllPools();

                // A fresh install has no file there to take out of anything.
                if (File.Exists(paths.DatabasePath))
                {
                    await LeaveWalAsync(paths.DatabasePath, BusyTimeoutSeconds, cancellationToken);
                }

                // A journal left beside the database belongs to the file being replaced. SQLite
                // would roll it into whatever sits at the database path, and rolled into the
                // restored file it is corruption, not recovery.
                DeleteSidecars();

                if (BeforeReplacing is { } beforeReplacing)
                {
                    await beforeReplacing();
                }

                await SwapIntoPlaceAsync(candidatePath, cancellationToken);
            }
            catch (SqliteException ex)
            {
                // A file SQLite will not work on is a failed restore to report, like the file kept
                // busy above.
                throw new IOException($"{ex.Message} Nothing was replaced.", ex);
            }

            // From here the restore is done, whatever becomes of the page that asked for it. Until
            // the settings read from the backup go in, the ones in force describe the file just
            // replaced; the backup's password and the restore's stamp going in also invalidate
            // every unlock cookie issued before, with nothing further to do.
            if (AfterSwap is { } afterSwap)
            {
                await afterSwap();
            }

            settings.PutInForce(settingsRows);
        }

        /// <summary>
        /// The first table or column of the model that the open database lacks, named for the
        /// person restoring, or null when it has them all.
        /// </summary>
        private static async Task<string?> FindMissingSchemaAsync(HostPingerDbContext db, CancellationToken cancellationToken)
        {
            var connection = db.Database.GetDbConnection();
            await db.Database.OpenConnectionAsync(cancellationToken);
            try
            {
                foreach (var entity in db.Model.GetEntityTypes())
                {
                    if (entity.GetTableName() is not { } table)
                    {
                        continue;
                    }

                    // SQLite matches names without regard to case, and so does this.
                    var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    await using (var command = connection.CreateCommand())
                    {
                        command.CommandText = "SELECT name FROM pragma_table_info($table);";
                        var parameter = command.CreateParameter();
                        parameter.ParameterName = "$table";
                        parameter.Value = table;
                        command.Parameters.Add(parameter);
                        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                        while (await reader.ReadAsync(cancellationToken))
                        {
                            columns.Add(reader.GetString(0));
                        }
                    }

                    if (columns.Count == 0)
                    {
                        return $"{table} table";
                    }

                    var storeObject = StoreObjectIdentifier.Table(table, entity.GetSchema());
                    foreach (var property in entity.GetProperties())
                    {
                        if (property.GetColumnName(storeObject) is { } column && !columns.Contains(column))
                        {
                            return $"{column} column in its {table} table";
                        }
                    }
                }

                return null;
            }
            finally
            {
                await db.Database.CloseConnectionAsync();
            }
        }

        private void DeleteSidecars()
        {
            File.Delete(paths.DatabasePath + "-journal");
            File.Delete(paths.DatabasePath + "-wal");
            File.Delete(paths.DatabasePath + "-shm");
        }

        /// <summary>
        /// Takes the file about to be replaced out of WAL mode. SQLite only leaves it once no other
        /// connection has the file open, so this is what waits out a read still in progress on it,
        /// for as long as the provider retries a busy command, and leaving it folds whatever the
        /// -wal still holds into the file, which leaves nothing of it beside the database. The
        /// application's own connections have been waited for at the <see cref="DatabaseFileGate"/>
        /// by now, so what is left to wait for here is a connection from outside it, another
        /// process's. That wait is what keeps the restored file safe: the last connection to close
        /// on a WAL database deletes the -wal and -shm beside it by name, and after the swap those
        /// names are the restored file's. A file already in rollback-journal mode has neither, and
        /// is left as it is.
        /// </summary>
        private static async Task LeaveWalAsync(string databasePath, int busyTimeoutSeconds, CancellationToken cancellationToken)
        {
            try
            {
                await SetJournalModeAsync(databasePath, "DELETE", busyTimeoutSeconds, cancellationToken);
            }
            catch (SqliteException ex) when (ex.SqliteErrorCode is 5 or 6)
            {
                // SQLITE_BUSY and SQLITE_LOCKED: something held the file for the whole wait. An
                // IOException, so the page reports it as a failed restore like any other.
                throw new IOException(StayedInUse, ex);
            }
        }

        /// <summary>
        /// Puts the file about to go into place into WAL mode. A backup is written by VACUUM INTO,
        /// which leaves it in rollback-journal mode, and there a read keeps a write from committing: a ping round that comes due during
        /// a long read waits on it, and past the timeout gives up and loses its pings. Done while
        /// the file is still the candidate, so nothing opens the restored database in the old mode.
        /// Where the file system cannot do WAL, SQLite says so by keeping the old mode, and the
        /// restore goes on in it, as a new database does.
        /// </summary>
        private static Task EnterWalAsync(string candidatePath, int busyTimeoutSeconds, CancellationToken cancellationToken) =>
            SetJournalModeAsync(candidatePath, "WAL", busyTimeoutSeconds, cancellationToken);

        /// <summary>
        /// Sets a file's journal mode on a connection of its own, outside the pool so that it is
        /// closed when this returns rather than kept, holding the file, across the swap.
        /// </summary>
        private static async Task SetJournalModeAsync(string path, string mode, int busyTimeoutSeconds, CancellationToken cancellationToken)
        {
            var connectionString = new SqliteConnectionStringBuilder
            {
                DataSource = path,
                Mode = SqliteOpenMode.ReadWrite,
                Pooling = false,
                DefaultTimeout = busyTimeoutSeconds,
            }.ToString();

            await using var connection = new SqliteConnection(connectionString);
            await connection.OpenAsync(cancellationToken);
            await ScalarAsync(connection, $"PRAGMA journal_mode = {mode};", cancellationToken);
        }

        /// <summary>What the data directory's disk has free, for the headroom checks.</summary>
        internal long AvailableFreeBytes() => MeasureFreeBytes();

        /// <summary>
        /// Sweeps snapshot and upload temp files an earlier run left behind — a download that
        /// died with the process, an upload interrupted by a restart — and what SQLite keeps beside
        /// them while it writes one. VACUUM INTO journals the copy it writes, and a restore migrates
        /// an upload in rollback-journal mode and then puts it in WAL mode, so a run stopped partway
        /// through leaves a journal, a -wal or a -shm under the temp file's name; the migration's
        /// journal can reach a third of the upload. Anything current is held open, so at startup
        /// every one of them is an orphan.
        /// </summary>
        public static void DeleteLeftoverTempFiles(PingerPaths paths)
        {
            var directory = Path.GetDirectoryName(paths.DatabasePath)!;
            foreach (var prefix in new[] { SnapshotPrefix, RestorePrefix })
            {
                foreach (var leftover in Directory.EnumerateFiles(directory, prefix + "*")
                    .Where(path => TempFileSuffixes.Any(suffix => path.EndsWith(TempExtension + suffix, StringComparison.Ordinal))))
                {
                    try
                    {
                        File.Delete(leftover);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        // A file that will not delete is disk clutter, not a reason the service
                        // cannot start. Windows refuses a read-only file, or one its permissions
                        // deny, with UnauthorizedAccessException rather than IOException.
                    }
                }
            }
        }

        /// <summary>
        /// One atomic rename of the candidate over the database, so a crash at any moment leaves
        /// the database or the backup at the path, never neither, and no copy of the one it
        /// replaced: the old file's space goes with the rename. Retried briefly because a page's
        /// periodic read can hold the file at just the wrong instant on Windows. A
        /// hostpinger.db.pre-restore that an earlier version's restore kept beside the database is
        /// left alone.
        /// </summary>
        private async Task SwapIntoPlaceAsync(string candidatePath, CancellationToken cancellationToken)
        {
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    File.Move(candidatePath, paths.DatabasePath, overwrite: true);
                    return;
                }
                catch (IOException) when (attempt < 5)
                {
                    SqliteConnection.ClearAllPools();
                    await Task.Delay(200, cancellationToken);
                }
            }
        }

        private static async Task<bool> HasSqliteHeaderAsync(string candidatePath, CancellationToken cancellationToken)
        {
            await using var stream = new FileStream(
                candidatePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, SqliteHeader.Length,
                FileOptions.Asynchronous);
            var header = new byte[SqliteHeader.Length];
            var read = await stream.ReadAtLeastAsync(header, header.Length, throwOnEndOfStream: false, cancellationToken);
            return read == header.Length && header.AsSpan().SequenceEqual(SqliteHeader);
        }

        private static async Task<object?> ScalarAsync(SqliteConnection connection, string sql, CancellationToken cancellationToken)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = sql;
            return await command.ExecuteScalarAsync(cancellationToken);
        }

        private static double SecondsSince(long started) => Stopwatch.GetElapsedTime(started).TotalSeconds;

        /// <summary>
        /// What a failure's log line carries beside its message: for an <see cref="IOException"/>,
        /// which is what this class's own refusals and failures are, the exception it wraps, if
        /// any, since the message says the rest; for anything else, the exception itself.
        /// </summary>
        private static Exception? CauseOf(Exception ex) => ex is IOException ? ex.InnerException : ex;

        /// <summary>Deletes a temp file and whatever SQLite keeps beside it.</summary>
        private static void DeleteTempFile(string path)
        {
            foreach (var suffix in TempFileSuffixes)
            {
                File.Delete(path + suffix);
            }
        }

        /// <summary>Passes the check's reports on as they are made, on the thread that makes them.</summary>
        private sealed class CheckReports(Action<double> report) : IProgress<double>
        {
            public void Report(double value) => report(value);
        }

        private string TempPath(string prefix) => Path.Combine(
            Path.GetDirectoryName(paths.DatabasePath)!,
            $"{prefix}{Guid.NewGuid():N}{TempExtension}");
    }

    /// <summary>Which part of a restore from an upload is under way.</summary>
    public enum RestoreStep
    {
        /// <summary>The upload arriving, and being written beside the database.</summary>
        Receiving,

        /// <summary>The file received being checked, as <see cref="DatabaseBackup.ValidateBackupAsync"/> checks it.</summary>
        Checking,

        /// <summary>
        /// A backup from an older version being migrated beside the database, before the swap; see
        /// <see cref="RestoreProgress.JournalBytes"/>.
        /// </summary>
        Upgrading,

        /// <summary>The file being made ready and swapped in.</summary>
        Replacing,
    }

    /// <summary>How far a restore from an upload has got.</summary>
    /// <param name="Step">The part under way.</param>
    /// <param name="Fraction">
    /// How much of the upload has arrived, while it is arriving, and about how far the check has
    /// got, once it has a measure: an estimate that stays short of 1. Null for a check that has
    /// none yet, and for the upgrade and the swap, which SQLite gives no measure of.
    /// </param>
    /// <param name="JournalBytes">
    /// While <see cref="RestoreStep.Upgrading"/>: what the candidate's journal files come to, what
    /// the migration has written and not yet committed. A measure of work done, not of what is left.
    /// </param>
    /// <param name="Elapsed">While <see cref="RestoreStep.Upgrading"/>: how long the migration has taken so far.</param>
    public readonly record struct RestoreProgress(
        RestoreStep Step,
        double? Fraction,
        long? JournalBytes = null,
        TimeSpan? Elapsed = null);

    /// <summary>What came of a restore from an upload.</summary>
    /// <param name="Refusal">
    /// Why nothing was replaced, as the sentence to show whoever sent the upload; null once the
    /// backup is in force.
    /// </param>
    /// <param name="LimitLowered">
    /// Once the backup is in force: the size limit it brought and what that was lowered to, where
    /// it was more than this disk can safely hold, or none. Null where it fit.
    /// </param>
    public sealed record RestoreResult(string? Refusal, SizeLimitLowered? LimitLowered = null);

    /// <summary>A restored backup's size limit, lowered to what this disk can safely hold.</summary>
    /// <param name="FromMb">The limit the backup put in force: zero or less for none.</param>
    /// <param name="ToMb">The limit in force now, the safe limit for this disk with the backup in place.</param>
    /// <param name="OverBytes">
    /// How much the restored file is over the new limit. The file can hold free pages, which a
    /// prune's vacuum gives back before any history goes, so this is the most that could be pruned,
    /// not what will be.
    /// </param>
    public sealed record SizeLimitLowered(int FromMb, int ToMb, long OverBytes);
}
