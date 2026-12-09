using System.Text.RegularExpressions;
using HostPinger.Core.Options;
using HostPinger.Security;
using Microsoft.Data.Sqlite;
using Microsoft.Playwright;

namespace HostPinger.UITest
{
    /// <summary>
    /// The Configuration page against a real instance: the figures it reads about the database,
    /// and backup and restore, driven the way a person drives them. What the figures are is settled
    /// in DatabaseStatsTests and DatabaseReadsTests, and what <c>DatabaseBackup</c> does to files
    /// in DatabaseBackupTests; what only a browser can settle is that the page shows a figure it
    /// actually read, and the transport around backup and restore — that both ask for the current
    /// password, that the download button hands over a database, and that the file
    /// chosen for a restore can still be read for the upload. That last one is a regression
    /// test: the browser keeps the chosen file on the input element, and a confirm strip that
    /// replaced the input in the DOM lost the upload before it could be read.
    /// </summary>
    /// <remarks>
    /// Not parallel with anything, because the restore swaps the database file under the one
    /// application every fixture shares. The swap puts back a faithful copy of what was there,
    /// so the others find the world unchanged afterwards — but not while it happens.
    /// </remarks>
    [NonParallelizable]
    public class ConfigurationPageTests : BrowserTest
    {
        /// <summary>
        /// The size under the database settings is the size of the database the application is
        /// running on, read the way the page reads it, rather than the dash the page shows until a
        /// read has landed. Nothing writes while this fixture runs, so the two agree to the byte.
        /// Formatted in the same culture as the application, which this run passes on to it.
        /// </summary>
        [Test]
        public async Task Page_ShowsTheSizeOfTheDatabaseItRead()
        {
            long bytes;
            await using (var connection = new SqliteConnection($"Data Source={UiTestRun.DatabasePath};Mode=ReadOnly;Pooling=False"))
            {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = "SELECT page_count * page_size FROM pragma_page_count(), pragma_page_size();";
                bytes = Convert.ToInt64(await command.ExecuteScalarAsync());
            }

            await GoAsync("/configuration");

            await Assertions.Expect(Page.Locator(".config-value").First).ToHaveTextAsync(FormatBytes(bytes));
        }

        /// <summary>
        /// The capacity is projected against the settings in force rather than the defaults, and
        /// says which limit it projects against, so with the size limit saved as 5 MB the page names
        /// 5 MB. A page projecting against the default settings instead — the one change a mutation
        /// pass found no test could see, since this database holds too few attempts for any
        /// projection — names the default's 1 GB.
        /// </summary>
        [Test]
        public async Task Capacity_FollowsTheSizeLimitInForce()
        {
            await UnlockedConfigurationPageAsync();
            var (size, save) = (MaximumSize, SaveMaximumSize);
            var fiveMb = Page.GetByText("Not enough data yet to say how long 5 MB will last.");
            await Assertions.Expect(size).ToBeEnabledAsync();
            var original = await size.InputValueAsync();
            try
            {
                await size.FillAsync("5");
                await save.ClickAsync();

                await Assertions.Expect(fiveMb).ToBeVisibleAsync();
            }
            finally
            {
                await size.FillAsync(original);
                await save.ClickAsync();
                await Assertions.Expect(fiveMb).ToHaveCountAsync(0);
            }
        }

        /// <summary>
        /// The page says how large a limit this disk can safely take, and a save beyond it is
        /// refused, saying the same, with the limit in force left as it was. A limit of 0, which
        /// used to turn pruning off, is refused before it is sent.
        /// </summary>
        [Test]
        public async Task MaximumSize_ShowsTheSafeLimitAndRefusesMore()
        {
            await UnlockedConfigurationPageAsync();
            var (size, save) = (MaximumSize, SaveMaximumSize);
            await Assertions.Expect(size).ToBeEnabledAsync();
            var original = await size.InputValueAsync();
            var hint = Page.Locator(".safe-limit");
            await Assertions.Expect(hint).ToContainTextAsync("is safe on this disk");

            // Rendered with the hint, from the same read, so its absence is not a read still to come.
            await Assertions.Expect(Page.Locator(".nearly-full")).ToHaveCountAsync(0);
            var safe = (await hint.InnerTextAsync()).Split(" MB")[0].Replace("At most", string.Empty).Trim();
            try
            {
                await size.FillAsync("0");
                await save.ClickAsync();
                await Assertions.Expect(Page.GetByText("Enter a size between 1 and 1,000,000 MB.")).ToBeVisibleAsync();

                await size.FillAsync("1000000");
                await save.ClickAsync();
                await Assertions.Expect(Page.GetByText($"This disk can safely hold {safe} MB at most")).ToBeVisibleAsync();

                // Read back the way a page opened afresh reads it: from the settings in force.
                await GoAsync("/configuration");
                await Assertions.Expect(MaximumSize).ToHaveValueAsync(original);
            }
            finally
            {
                // Still unlocked: the unlock is the browser's, and outlasts the page.
                await GoAsync("/configuration");
                await MaximumSize.FillAsync(original);
                await SaveMaximumSize.ClickAsync();
                await Assertions.Expect(Page.GetByText("Saved — applied after the next ping round.")).ToBeVisibleAsync();
            }
        }

        /// <summary>The database section's size limit box, and the Save beside it.</summary>
        private ILocator MaximumSize => Page.Locator("#max-db-size");

        private ILocator SaveMaximumSize => Page.Locator(".input-group", new PageLocatorOptions { Has = MaximumSize })
            .GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = "Save" });

        /// <summary>The page's way of writing a size, which the assertion above has to match exactly.</summary>
        private static string FormatBytes(double bytes)
        {
            string[] units = ["bytes", "KB", "MB", "GB", "TB"];
            var unit = 0;
            while (bytes >= 1024 && unit < units.Length - 1)
            {
                bytes /= 1024;
                unit++;
            }

            return $"{bytes:0.#} {units[unit]}";
        }

        /// <summary>
        /// The download asks for the current password in an overlay, even in an unlocked browser,
        /// because the file carries its hash. The overlay opens on its password box, an empty box
        /// and a wrong password are each turned away inside it with their own sentence and the box
        /// emptied, Escape closes it, and the right password shows the snapshot being written in a
        /// progress bar, then hands over a database without navigating the page.
        /// </summary>
        [Test]
        public async Task Backup_DownloadsAnSqliteDatabaseOnlyForTheCurrentPassword()
        {
            await UnlockedConfigurationPageAsync();
            await ClickUntilAsync(Button("Download backup"), Overlay);
            await Assertions.Expect(CurrentPassword).ToBeFocusedAsync();

            await Button(Dialog, "Download").ClickAsync();
            await Assertions.Expect(Dialog.GetByText("Enter the current password.")).ToBeVisibleAsync();

            await CurrentPassword.FillAsync("not the password");
            await Button(Dialog, "Download").ClickAsync();
            await Assertions.Expect(Dialog.GetByText("That is not the current password.")).ToBeVisibleAsync();
            await Assertions.Expect(CurrentPassword).ToHaveValueAsync(string.Empty);

            await CurrentPassword.PressAsync("Escape");
            await Assertions.Expect(Overlay).ToBeHiddenAsync();

            // Which also clears the wrong one above off the tally the rest of the run shares.
            await Button("Download backup").ClickAsync();
            await CurrentPassword.FillAsync(WebApp.Password);
            await WatchProgressAsync();

            // Firefox closes the circuit's connection as soon as the page starts to navigate, even
            // to an attachment, and the circuit ends a minute later. Chromium, which drives these
            // tests, keeps the connection, but tells the page it is being left just the same.
            await Page.EvaluateAsync("() => addEventListener('beforeunload', () => window.leftThePage = true)");
            var download = await Page.RunAndWaitForDownloadAsync(() => Button(Dialog, "Download").ClickAsync());
            await Assertions.Expect(Overlay).ToBeHiddenAsync();
            Assert.That(await Page.EvaluateAsync<bool>("() => window.leftThePage === true"), Is.False,
                "the download navigated the page instead of starting from a download link");

            // The test's database is copied in a moment, so the bar is seen at the start and the
            // end, and rarely in between.
            var (labels, percents, _) = await ProgressSeenAsync();
            Assert.Multiple(() =>
            {
                Assert.That(labels, Is.EqualTo(new[] { "Preparing the backup…" }));
                Assert.That(percents, Has.All.InRange(0, 100));
                Assert.That(percents, Is.Ordered);
                Assert.That(percents[^1], Is.EqualTo(100), "done before the download started");
            });

            Assert.That(download.SuggestedFilename, Does.StartWith("hostpinger-backup-").And.EndWith(".db"));

            var header = new byte[16];
            await using (var stream = File.OpenRead((await download.PathAsync())!))
            {
                stream.ReadExactly(header);
            }

            Assert.That(header, Is.EqualTo("SQLite format 3\0"u8.ToArray()),
                "what the browser saves must open as an SQLite database");
        }

        /// <summary>
        /// The download's address is no use away from the unlocked browser it was made for. The
        /// page writes the snapshot before the browser asks for it, so a refusal has a file to
        /// deal with: asked for without the unlock cookie, the address is NotFound, the snapshot is
        /// deleted rather than left beside the database, and the token is spent, so the browser it
        /// was made for is turned away with it too.
        /// </summary>
        [Test]
        public async Task Backup_AddressIsRefusedWithoutTheUnlockAndTheSnapshotDeleted()
        {
            await UnlockedConfigurationPageAsync();

            // The page starts the download by clicking a link of its own, which a route does not
            // see. Held back here instead, so the address is still unspent.
            await Page.EvaluateAsync(@"() => document.addEventListener('click', e => {
                const link = e.target.closest('a[download]');
                if (link) {
                    e.preventDefault();
                    window.downloadAddress = link.href;
                }
            }, { capture: true })");

            await ClickUntilAsync(Button("Download backup"), Overlay);
            await CurrentPassword.FillAsync(WebApp.Password);
            await Button(Dialog, "Download").ClickAsync();
            var address = await (await Page.WaitForFunctionAsync("() => window.downloadAddress")).JsonValueAsync<string>();

            var snapshots = () => Directory.EnumerateFiles(
                Path.GetDirectoryName(UiTestRun.DatabasePath)!, "hostpinger-backup-*");
            Assert.That(snapshots(), Is.Not.Empty, "written, and waiting for the browser");

            await using var stranger = await UiTestRun.Browser.NewContextAsync();
            var refused = await stranger.APIRequest.GetAsync(address);
            var afterwards = await Page.APIRequest.GetAsync(address);

            Assert.Multiple(() =>
            {
                Assert.That(refused.Status, Is.EqualTo(404));
                Assert.That(snapshots(), Is.Empty);
                Assert.That(afterwards.Status, Is.EqualTo(404), "spent");
            });
        }

        /// <summary>
        /// A restore asks for the current password before anything else, because what it installs
        /// is the backup's: a wrong one is turned away before a file is even chosen, and the right
        /// one leads on to the step that says what a restore replaces, which is the only warning
        /// there is. Choosing a file there uploads and checks it, and the backup's password then
        /// restores it, with a progress bar through each step, and says so in the overlay, which
        /// stays until it is closed.
        /// </summary>
        [Test]
        public async Task Restore_AsksForTheCurrentPasswordFirstAndRestoresTheFileChosenAfter()
        {
            // A faithful copy of the running application's database, taken the way its own
            // backup takes one, so the restore changes nothing the other fixtures depend on.
            var uploadPath = Path.Combine(Path.GetTempPath(), $"hostpinger-ui-upload-{Guid.NewGuid():N}.db");
            try
            {
                await using (var connection = new SqliteConnection(
                    $"Data Source={UiTestRun.DatabasePath};Mode=ReadOnly;Pooling=False"))
                {
                    await connection.OpenAsync();
                    await using var command = connection.CreateCommand();
                    command.CommandText = "VACUUM INTO $path;";
                    command.Parameters.AddWithValue("$path", uploadPath);
                    await command.ExecuteNonQueryAsync();
                }

                await UnlockedConfigurationPageAsync();
                await ClickUntilAsync(Button("Restore backup"), Overlay);
                await Assertions.Expect(CurrentPassword).ToBeFocusedAsync();

                await CurrentPassword.FillAsync("not the password");
                await Button(Dialog, "Continue").ClickAsync();
                await Assertions.Expect(Dialog.GetByText("That is not the current password.")).ToBeVisibleAsync();
                await Assertions.Expect(CurrentPassword).ToHaveValueAsync(string.Empty);
                await Assertions.Expect(Button(Dialog, "Choose file")).ToHaveCountAsync(0);

                await CurrentPassword.FillAsync(WebApp.Password);
                await Button(Dialog, "Continue").ClickAsync();
                await AssertTheStepSaysWhatARestoreReplacesAsync();

                // This process holds the file open too: whatever the fixtures seeded through sits in
                // its connection pool, still attached to the file the restore is about to replace,
                // and a seed made afterwards would be written there, where the application never
                // looks. Let go of it first, so every later connection opens the restored file.
                // First rather than after, because a connection to a WAL database that closes last
                // deletes the -wal file by name, and after the swap that name is the new file's.
                SqliteConnection.ClearAllPools();
                await WatchProgressAsync();
                await ChooseTheBackupAsync(uploadPath);
                await GiveTheBackupPasswordAsync(WebApp.Password);

                await Assertions.Expect(Dialog.GetByText(
                        "Restored — the backup's hosts, history, settings and password now apply."))
                    .ToBeVisibleAsync();
                await Assertions.Expect(Button(Dialog, "Cancel")).ToHaveCountAsync(0);
                await AssertRestoreProgressAsync();
                Assert.That(File.Exists(UiTestRun.DatabasePath + ".pre-restore"), Is.False,
                    "no copy of the database that was replaced is kept");

                // The footer's, since the header's cross is called Close too.
                await Button(Dialog.Locator(".modal-footer"), "Close").ClickAsync();
                await Assertions.Expect(Overlay).ToBeHiddenAsync();
            }
            finally
            {
                File.Delete(uploadPath);
            }
        }

        /// <summary>
        /// A backup that passes validation but will not open — here a faithful copy missing one of
        /// its tables — is reported in the overlay, with the page still working, and the
        /// database it was meant to replace is the one the application runs on afterwards. Before,
        /// the failure escaped the page's catch and ended the circuit, and the half-restored file
        /// stayed in place; now it is found out before the swap, and nothing is replaced.
        /// </summary>
        [Test]
        public async Task Restore_ReportsABackupThatWillNotOpenAndKeepsTheDatabase()
        {
            var uploadPath = Path.Combine(Path.GetTempPath(), $"hostpinger-ui-upload-{Guid.NewGuid():N}.db");
            try
            {
                long hosts;
                await using (var connection = new SqliteConnection(
                    $"Data Source={UiTestRun.DatabasePath};Mode=ReadOnly;Pooling=False"))
                {
                    await connection.OpenAsync();
                    await using var command = connection.CreateCommand();
                    command.CommandText = "VACUUM INTO $path;";
                    command.Parameters.AddWithValue("$path", uploadPath);
                    await command.ExecuteNonQueryAsync();
                    command.CommandText = "SELECT COUNT(*) FROM Hosts;";
                    command.Parameters.Clear();
                    hosts = Convert.ToInt64(await command.ExecuteScalarAsync());
                }

                // Padded out too, so the upload takes long enough for the bar to be seen partway.
                // The file is refused, so the padding never reaches the database the run shares.
                await using (var connection = new SqliteConnection($"Data Source={uploadPath};Pooling=False"))
                {
                    await connection.OpenAsync();
                    await using var command = connection.CreateCommand();
                    command.CommandText = "DROP TABLE ResolverErrors;"
                        + "CREATE TABLE Padding (Data BLOB);"
                        + "WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 1000) "
                        + "INSERT INTO Padding SELECT randomblob(4000) FROM n;";
                    await command.ExecuteNonQueryAsync();
                }

                await UnlockedConfigurationPageAsync();

                // Chosen the same way, and for the same reasons, as the restore above.
                await ClickUntilAsync(Button("Restore backup"), Overlay);
                SqliteConnection.ClearAllPools();
                await WatchProgressAsync();
                await GiveTheRestorePasswordAndChooseAsync(uploadPath);
                await GiveTheBackupPasswordAsync(WebApp.Password);

                await Assertions.Expect(Dialog.GetByText(
                        "The restore failed: The backup has no ResolverErrors table. Nothing was replaced."))
                    .ToBeVisibleAsync();
                // Not to 100, and not every step's label, as the small restore above can ask. This
                // upload has a render for every percent, and Blazor stops rendering at ten the
                // browser has not acknowledged, then draws only the latest state, so what comes
                // last need never reach the page. DatabaseBackupTests pins the report of 100.
                var (_, uploaded, _) = await ProgressSeenAsync();
                Assert.Multiple(() =>
                {
                    Assert.That(uploaded, Is.Ordered);
                    Assert.That(uploaded, Has.Some.InRange(1, 99), "the bar followed the upload partway");
                    Assert.That(uploaded[^1], Is.GreaterThan(50), "and most of the way");
                });
                await Assertions.Expect(Page.Locator("#blazor-error-ui")).ToBeHiddenAsync();

                // The button the keyboard was on is gone, so Escape only reaches the overlay if it
                // has been handed the focus.
                await Assertions.Expect(Page.Locator(".modal")).ToBeFocusedAsync();
                await Page.Keyboard.PressAsync("Escape");
                await Assertions.Expect(Overlay).ToBeHiddenAsync();

                await using var check = new SqliteConnection($"Data Source={UiTestRun.DatabasePath};Mode=ReadOnly;Pooling=False");
                await check.OpenAsync();
                await using var query = check.CreateCommand();
                query.CommandText = "SELECT (SELECT COUNT(*) FROM Hosts), (SELECT COUNT(*) FROM sqlite_master WHERE name = 'ResolverErrors');";
                await using var reader = await query.ExecuteReaderAsync();
                await reader.ReadAsync();
                Assert.Multiple(() =>
                {
                    Assert.That(reader.GetInt64(0), Is.EqualTo(hosts), "the application runs on the database it had");
                    Assert.That(reader.GetInt64(1), Is.EqualTo(1), "with every table it had");
                });
            }
            finally
            {
                File.Delete(uploadPath);
            }
        }

        /// <summary>
        /// The overlay asks for the password before the file, but that order is only what the page
        /// offers: anyone with the browser's developer tools can put a file on the page's hidden
        /// input directly, with no password given. That asks for the password instead of uploading
        /// anything, and once it is given goes straight on with the same file. A password given for
        /// an earlier restore does not count, whether that was left by its Cancel or by Download
        /// backup on the page behind the overlay, which the keyboard can reach.
        /// </summary>
        [TestCase("Cancel")]
        [TestCase("Download backup")]
        public async Task Restore_ChosenWithoutThePasswordAsksForItInstead(string leavingBy)
        {
            // A faithful copy, as above, in case it restores after all.
            var uploadPath = Path.Combine(Path.GetTempPath(), $"hostpinger-ui-upload-{Guid.NewGuid():N}.db");
            try
            {
                await using (var connection = new SqliteConnection(
                    $"Data Source={UiTestRun.DatabasePath};Mode=ReadOnly;Pooling=False"))
                {
                    await connection.OpenAsync();
                    await using var command = connection.CreateCommand();
                    command.CommandText = "VACUUM INTO $path;";
                    command.Parameters.AddWithValue("$path", uploadPath);
                    await command.ExecuteNonQueryAsync();
                }

                await UnlockedConfigurationPageAsync();
                await ClickUntilAsync(Button("Restore backup"), Overlay);
                await CurrentPassword.FillAsync(WebApp.Password);
                await Button(Dialog, "Continue").ClickAsync();
                await Assertions.Expect(Button(Dialog, "Choose file")).ToBeVisibleAsync();
                if (leavingBy == "Download backup")
                {
                    await Button(leavingBy).FocusAsync();
                    await Page.Keyboard.PressAsync("Enter");
                    await Assertions.Expect(CurrentPassword).ToBeFocusedAsync();
                }

                await Button(Dialog, "Cancel").ClickAsync();
                await Assertions.Expect(Overlay).ToBeHiddenAsync();

                SqliteConnection.ClearAllPools();
                await Page.Locator("#restore-file").SetInputFilesAsync(uploadPath);
                await Assertions.Expect(CurrentPassword).ToBeFocusedAsync();

                await CurrentPassword.FillAsync(WebApp.Password);
                await Button(Dialog, "Continue").ClickAsync();
                await Assertions.Expect(BackupPassword).ToBeFocusedAsync();

                await Button(Dialog, "Cancel").ClickAsync();
                await Assertions.Expect(Overlay).ToBeHiddenAsync();
            }
            finally
            {
                File.Delete(uploadPath);
            }
        }

        /// <summary>
        /// A locked browser's buttons for changing anything are grey, as the Hosts page's are,
        /// rather than a faded blue that still reads as something to press; unlocked, they take
        /// their own colours back, even the pinger's Save, which stays disabled with nothing to save.
        /// </summary>
        [Test]
        public async Task Buttons_AreGreyWhileLocked()
        {
            var databaseSave = Button(Page.Locator(".input-group:has(#max-db-size)"), "Save");
            var pingerSave = Button(Page.Locator(".config-actions"), "Save");
            var download = Button("Download backup");
            var restore = Button("Restore backup");

            await GoAsync("/configuration");

            await Assertions.Expect(databaseSave).ToBeDisabledAsync();
            await Assertions.Expect(pingerSave).ToBeDisabledAsync();
            await Assertions.Expect(download).ToBeDisabledAsync();
            await Assertions.Expect(restore).ToBeDisabledAsync();
            await Assertions.Expect(databaseSave).ToHaveClassAsync(new Regex(@"\bbtn-outline-secondary\b"));
            await Assertions.Expect(pingerSave).ToHaveClassAsync(new Regex(@"\bbtn-outline-secondary\b"));
            await Assertions.Expect(download).ToHaveClassAsync(new Regex(@"\bbtn-outline-secondary\b"));
            await Assertions.Expect(restore).ToHaveClassAsync(new Regex(@"\bbtn-outline-secondary\b"));

            await UnlockedConfigurationPageAsync();

            await Assertions.Expect(databaseSave).ToBeEnabledAsync();
            await Assertions.Expect(pingerSave).ToBeDisabledAsync();
            await Assertions.Expect(databaseSave).ToHaveClassAsync(new Regex(@"\bbtn-outline-primary\b"));
            await Assertions.Expect(pingerSave).ToHaveClassAsync(new Regex(@"\bbtn-outline-primary\b"));
            await Assertions.Expect(download).ToHaveClassAsync(new Regex(@"\bbtn-outline-primary\b"));
            await Assertions.Expect(restore).ToHaveClassAsync(new Regex(@"\bbtn-outline-primary\b"));
        }

        /// <summary>
        /// Download backup and Restore backup are as wide as each other, the wider label's width,
        /// though they sit in different rows, and one line high; each still has only its own
        /// label for a name.
        /// </summary>
        [Test]
        public async Task Backup_ButtonsAreTheSameWidth()
        {
            await GoAsync("/configuration");
            // A box is only measured once it is drawn: before that it comes back null.
            await Assertions.Expect(Button("Download backup")).ToBeVisibleAsync();
            await Assertions.Expect(Button("Restore backup")).ToBeVisibleAsync();

            var download = await Button("Download backup").BoundingBoxAsync();
            var restore = await Button("Restore backup").BoundingBoxAsync();
            // The labels' own text, measured by range: the spans themselves stretch to the cell.
            var labels = await Page.Locator(".backup-button > span:not(.backup-button-sizer)").EvaluateAllAsync<double[]>(
                @"spans => spans.map(s => { const r = document.createRange(); r.selectNodeContents(s);
                                           return r.getBoundingClientRect().width; })");

            Assert.That(download, Is.Not.Null);
            Assert.That(restore, Is.Not.Null);
            Assert.That(labels, Has.Length.EqualTo(2));
            Assert.That(restore!.Width, Is.EqualTo(download!.Width).Within(0.5));
            Assert.That(download.Width, Is.GreaterThan(labels.Max()), "narrower than the wider label");
            // One line high, as the pinger card's buttons are, rather than a hidden second row.
            var cancel = await Button(Page.Locator(".config-actions"), "Cancel").BoundingBoxAsync();
            Assert.That(download.Height, Is.EqualTo(cancel!.Height).Within(0.5), "the hidden label takes a row of its own");
        }

        /// <summary>
        /// A locked browser has the restore's controls disabled, but that is only what the page
        /// offers, and a file put on the input regardless would start an upload if nothing else
        /// stood in the way. It is turned away instead, with the overlay never opened.
        /// </summary>
        [Test]
        public async Task Restore_ChosenFromALockedBrowserIsTurnedAway()
        {
            var uploadPath = await FaithfulCopyAsync();
            try
            {
                // A round trip through the page first: the input hears nothing until its circuit is
                // live, and the markup says the same before that as after.
                await GoAsync("/configuration");
                await Assertions.Expect(Button("Restore backup")).ToBeDisabledAsync();
                await ClickUntilAsync(Button("Unlock to change it"), Overlay);
                await PasswordBox.PressAsync("Escape");
                await Assertions.Expect(Overlay).ToBeHiddenAsync();

                await Page.Locator("#restore-file").SetInputFilesAsync(uploadPath);

                await Assertions.Expect(Page.GetByText("HostPinger is locked — unlock it to restore a backup."))
                    .ToBeVisibleAsync();
                await Assertions.Expect(Overlay).ToBeHiddenAsync();
            }
            finally
            {
                File.Delete(uploadPath);
            }
        }

        /// <summary>
        /// With no password in force there is no current password to ask for, but a restore still
        /// opens on the step that says what it replaces, which is the only warning there is, rather
        /// than going straight to the file picker as it once did. A backup with no password of its
        /// own then goes straight in once it has passed, asking for nothing. The test reaches that
        /// by restoring such a backup over the run's password, which shows the second half first,
        /// and brings the password back the same way for the fixtures that come after. In between,
        /// with no password in force, the top row offers to set one, and says a restore is under
        /// way in the same place once the next one's button is pressed.
        /// </summary>
        [Test]
        public async Task Restore_WithNoPasswordInvolvedStillWarnsAndAsksForNothing()
        {
            var withPassword = await FaithfulCopyAsync();
            var withoutPassword = await FaithfulCopyAsync();
            try
            {
                await using (var connection = new SqliteConnection($"Data Source={withoutPassword};Pooling=False"))
                {
                    await connection.OpenAsync();
                    await using var command = connection.CreateCommand();
                    command.CommandText = "UPDATE UserSettings SET Value = '' WHERE Key = $key;";
                    command.Parameters.AddWithValue("$key", UserSettingsStore.PasswordHashKey);
                    Assert.That(await command.ExecuteNonQueryAsync(), Is.EqualTo(1), "the run's password is a stored row");
                }

                const string Restored = "Restored — the backup's hosts, history, settings and password now apply.";
                await UnlockedConfigurationPageAsync();
                await ClickUntilAsync(Button("Restore backup"), Overlay);
                SqliteConnection.ClearAllPools();
                await GiveTheRestorePasswordAndChooseAsync(withoutPassword);
                await Assertions.Expect(Dialog.GetByText(Restored)).ToBeVisibleAsync();
                await Button(Dialog.Locator(".modal-footer"), "Close").ClickAsync();
                await Assertions.Expect(Overlay).ToBeHiddenAsync();

                // With no password in force the top row has nothing to lock or unlock, and offers
                // to set one instead, which keeps the place where a backup or a restore under way
                // is said.
                var setPassword = Page.Locator(".top-row").GetByRole(AriaRole.Link, new LocatorGetByRoleOptions { Name = "Set password", Exact = true });
                await Assertions.Expect(setPassword).ToHaveAttributeAsync("href", "password");

                await ClickUntilAsync(Button("Restore backup"), Overlay);
                await AssertTheStepSaysWhatARestoreReplacesAsync();
                await Assertions.Expect(CurrentPassword).ToHaveCountAsync(0);
                await Assertions.Expect(Page.Locator(".top-row .lockout-status")).ToHaveTextAsync("Restore in progress");
                await Assertions.Expect(setPassword).ToHaveCountAsync(0);

                SqliteConnection.ClearAllPools();
                await ChooseTheBackupAsync(withPassword);
                await GiveTheBackupPasswordAsync(WebApp.Password);
                await Assertions.Expect(Dialog.GetByText(Restored)).ToBeVisibleAsync();
            }
            finally
            {
                await SetThePasswordIfItIsGoneAsync();
                File.Delete(withPassword);
                File.Delete(withoutPassword);
            }
        }

        /// <summary>
        /// The backup's password is asked for after the upload and its check, in a step of its own.
        /// An empty box goes no further, and a wrong answer brings the step back, saying so above an
        /// empty box with the keyboard in it, as often as it takes. The bar shows the file was
        /// uploaded and checked the once, whatever was answered. Each wrong answer is logged with
        /// the address it came from, which the empty box is not.
        /// </summary>
        [Test]
        public async Task Restore_AsksAgainForAWrongBackupPasswordWithoutUploadingAgain()
        {
            // A faithful copy, as above, since it is restored in the end; its password is the run's.
            var uploadPath = await FaithfulCopyAsync();
            try
            {
                await UnlockedConfigurationPageAsync();
                await ClickUntilAsync(Button("Restore backup"), Overlay);
                const string WrongAnswer = "Failed restore from 127.0.0.1: the backup's password was wrong.";
                var loggedBefore = UiTestRun.LinesLogged(WrongAnswer);

                SqliteConnection.ClearAllPools();
                await WatchProgressAsync();
                await GiveTheRestorePasswordAndChooseAsync(uploadPath);
                await Assertions.Expect(BackupPassword).ToBeFocusedAsync();
                await Assertions.Expect(Button(Dialog, "Restore")).ToHaveClassAsync(new Regex(@"\bbtn-outline-danger\b"));

                await Button(Dialog, "Restore").ClickAsync();
                await Assertions.Expect(Dialog.GetByText("Enter the backup's password.")).ToBeVisibleAsync();
                await Assertions.Expect(BackupPassword).ToBeFocusedAsync();

                for (var attempt = 0; attempt < 2; attempt++)
                {
                    await BackupPassword.FillAsync("not the backup's password");
                    await Button(Dialog, "Restore").ClickAsync();

                    // In this order: the box empties when this answer has been judged, and the
                    // sentence would otherwise be the one the last answer left.
                    await Assertions.Expect(BackupPassword).ToHaveValueAsync(string.Empty);
                    await Assertions.Expect(Dialog.GetByText("That is not the backup's password.")).ToBeVisibleAsync();
                    await Assertions.Expect(BackupPassword).ToBeFocusedAsync();
                }

                // By the keyboard this time, which is how a typed password is usually sent.
                await BackupPassword.FillAsync(WebApp.Password);
                await BackupPassword.PressAsync("Enter");
                await Assertions.Expect(Dialog.GetByText(
                        "Restored — the backup's hosts, history, settings and password now apply."))
                    .ToBeVisibleAsync();

                var (labels, _, _) = await ProgressSeenAsync();
                Assert.That(labels, Is.EqualTo(new[]
                {
                    "Uploading the backup…", "Checking the backup…", "Checking the password…", "Putting the backup in place…",
                }));
                Assert.That(await Page.EvaluateAsync<bool>("() => window.progressSeen.noticeOverBar"), Is.False,
                    "what was said of a wrong answer does not stay up while the right one goes ahead");
                Assert.That(() => UiTestRun.LinesLogged(WrongAnswer) - loggedBefore, Is.EqualTo(2).After(5000, 50));

                await Button(Dialog.Locator(".modal-footer"), "Close").ClickAsync();
                await Assertions.Expect(Overlay).ToBeHiddenAsync();
            }
            finally
            {
                File.Delete(uploadPath);
            }
        }

        /// <summary>
        /// Somebody who cannot give the backup's password can leave, with Cancel or Escape, after any
        /// number of wrong answers. The application stays on the database it had, and nothing of the
        /// upload is kept. A click away is not leaving, since it would throw away an upload that may
        /// have taken a while. The upload held the turn backups and restores share, and leaving gives
        /// it back, so the backup a person might want next is not turned away.
        /// </summary>
        [TestCase("Cancel")]
        [TestCase("Escape")]
        public async Task Restore_CanBeLeftAtTheBackupsPasswordWithNothingReplaced(string leavingBy)
        {
            // A copy with a setting of its own, which would show had it been restored.
            var uploadPath = await FaithfulCopyAsync();
            try
            {
                await using (var connection = new SqliteConnection($"Data Source={uploadPath};Pooling=False"))
                {
                    await connection.OpenAsync();
                    await using var command = connection.CreateCommand();
                    command.CommandText = "INSERT INTO UserSettings (Key, Value) VALUES ('Pinger:RetryAttempts', '77') "
                        + "ON CONFLICT (Key) DO UPDATE SET Value = excluded.Value;";
                    await command.ExecuteNonQueryAsync();
                }

                await UnlockedConfigurationPageAsync();
                await ClickUntilAsync(Button("Restore backup"), Overlay);
                SqliteConnection.ClearAllPools();
                await GiveTheRestorePasswordAndChooseAsync(uploadPath);
                await GiveTheBackupPasswordAsync("not the backup's password");
                await Assertions.Expect(Dialog.GetByText("That is not the backup's password.")).ToBeVisibleAsync();

                // Nothing on screen marks a click that is ignored, so it gets a round trip first.
                await Page.Mouse.ClickAsync(20, 20);
                await Page.WaitForTimeoutAsync(1000);
                await Assertions.Expect(BackupPassword).ToBeVisibleAsync();

                if (leavingBy == "Cancel")
                {
                    await Button(Dialog, "Cancel").ClickAsync();
                }
                else
                {
                    await BackupPassword.PressAsync("Escape");
                }

                await Assertions.Expect(Overlay).ToBeHiddenAsync();
                await Assertions.Expect(Page.Locator("#blazor-error-ui")).ToBeHiddenAsync();

                await ClickUntilAsync(Button("Download backup"), Overlay);
                await CurrentPassword.FillAsync(WebApp.Password);
                var download = await Page.RunAndWaitForDownloadAsync(() => Button(Dialog, "Download").ClickAsync());
                Assert.That(download.SuggestedFilename, Does.StartWith("hostpinger-backup-"));

                await using var check = new SqliteConnection($"Data Source={UiTestRun.DatabasePath};Mode=ReadOnly;Pooling=False");
                await check.OpenAsync();
                await using var query = check.CreateCommand();
                query.CommandText = "SELECT COUNT(*) FROM UserSettings WHERE Key = 'Pinger:RetryAttempts' AND Value = '77';";
                var uploadsSetting = Convert.ToInt64(await query.ExecuteScalarAsync());
                var uploads = Directory.EnumerateFiles(Path.GetDirectoryName(UiTestRun.DatabasePath)!, "hostpinger-restore-*");
                Assert.Multiple(() =>
                {
                    Assert.That(uploadsSetting, Is.Zero, "the application runs on the database it had");
                    Assert.That(uploads, Is.Empty, "nothing of the upload is kept");
                });
            }
            finally
            {
                File.Delete(uploadPath);
            }
        }

        /// <summary>
        /// Leaving the page is leaving the restore: closing the tab at the backup's password ends
        /// the circuit, which lets the upload go rather than keeping it and the turn for the
        /// ten minutes the restore would otherwise wait.
        /// </summary>
        [Test]
        public async Task Restore_LeftByLeavingThePageLetsTheUploadGo()
        {
            var uploadPath = await FaithfulCopyAsync();
            try
            {
                await UnlockedConfigurationPageAsync();
                await ClickUntilAsync(Button("Restore backup"), Overlay);
                await GiveTheRestorePasswordAndChooseAsync(uploadPath);
                await Assertions.Expect(BackupPassword).ToBeFocusedAsync();

                var directory = Path.GetDirectoryName(UiTestRun.DatabasePath)!;
                Assert.That(Directory.EnumerateFiles(directory, "hostpinger-restore-*.tmp"), Is.Not.Empty);

                await GoAsync("/");

                Assert.That(() => Directory.EnumerateFiles(directory, "hostpinger-restore-*"), Is.Empty.After(15_000, 100));
            }
            finally
            {
                File.Delete(uploadPath);
            }
        }

        /// <summary>
        /// A restore can be driven from the keyboard, which a label for the hidden input could not
        /// be: the step that offers the file takes the focus on a real button, which opens the
        /// picker, and Escape still leaves. With no way to reach the picker there is no restore at
        /// all, now that choosing the file is what starts one.
        /// </summary>
        [Test]
        public async Task Restore_ChoosesItsFileFromTheKeyboard()
        {
            var uploadPath = await FaithfulCopyAsync();
            try
            {
                await UnlockedConfigurationPageAsync();
                await ClickUntilAsync(Button("Restore backup"), Overlay);
                await CurrentPassword.FillAsync(WebApp.Password);
                await CurrentPassword.PressAsync("Enter");
                await Assertions.Expect(Button(Dialog, "Choose file")).ToBeFocusedAsync();

                var chooser = await Page.RunAndWaitForFileChooserAsync(() => Page.Keyboard.PressAsync("Enter"));
                await chooser.SetFilesAsync(uploadPath);
                await Assertions.Expect(BackupPassword).ToBeFocusedAsync();

                await BackupPassword.PressAsync("Escape");
                await Assertions.Expect(Overlay).ToBeHiddenAsync();
            }
            finally
            {
                File.Delete(uploadPath);
            }
        }

        /// <summary>
        /// The overlay does not hold the keyboard in, so Restore backup and Download backup can be
        /// pressed from behind it. While a restore waits for the backup's password they do nothing:
        /// either would replace the step, leaving nothing that can answer the restore or cancel it,
        /// and it would hold the turn and the upload for ten minutes with no way out.
        /// </summary>
        [Test]
        public async Task Restore_IsNotDisturbedFromBehindItsOverlay()
        {
            var uploadPath = await FaithfulCopyAsync();
            try
            {
                await UnlockedConfigurationPageAsync();
                await ClickUntilAsync(Button("Restore backup"), Overlay);
                await GiveTheRestorePasswordAndChooseAsync(uploadPath);
                await Assertions.Expect(BackupPassword).ToBeFocusedAsync();

                foreach (var behind in new[] { "Restore backup", "Download backup" })
                {
                    await Button(behind).FocusAsync();
                    await Page.Keyboard.PressAsync("Enter");
                }

                // Nothing on screen marks a press that is ignored, so they get a round trip first.
                await Page.WaitForTimeoutAsync(1000);
                await Assertions.Expect(BackupPassword).ToBeVisibleAsync();

                await BackupPassword.PressAsync("Escape");
                await Assertions.Expect(Overlay).ToBeHiddenAsync();
                var directory = Path.GetDirectoryName(UiTestRun.DatabasePath)!;
                Assert.That(() => Directory.EnumerateFiles(directory, "hostpinger-restore-*"), Is.Empty.After(5000, 50),
                    "the step was still the one that can cancel the restore");
            }
            finally
            {
                File.Delete(uploadPath);
            }
        }

        /// <summary>
        /// The step can stay open for minutes, and a password changed from elsewhere meanwhile used
        /// to lock this browser, whose answer then had to be turned away. Now the password cannot
        /// be changed while the restore waits: the other tab is refused, in so many words, and the
        /// answer given afterwards restores the backup, from a browser that was unlocked
        /// throughout.
        /// </summary>
        [Test]
        public async Task Restore_WaitingForItsPasswordCannotBeLockedFromElsewhere()
        {
            var uploadPath = await FaithfulCopyAsync();
            var otherTab = await Page.Context.NewPageAsync();
            try
            {
                await UnlockedConfigurationPageAsync();
                await ClickUntilAsync(Button("Restore backup"), Overlay);
                SqliteConnection.ClearAllPools();
                await GiveTheRestorePasswordAndChooseAsync(uploadPath);
                await Assertions.Expect(BackupPassword).ToBeFocusedAsync();
                await Assertions.Expect(Dialog.Locator(".step-left")).ToHaveTextAsync(new Regex(@"^4:\d\d$"));

                await otherTab.GotoAsync($"{BaseUrl}/password");
                await otherTab.Locator("#current-password").FillAsync(WebApp.Password);
                await otherTab.Locator("#new-password").FillAsync("a password changed from elsewhere");
                await otherTab.Locator("#confirm-password").FillAsync("a password changed from elsewhere");
                await otherTab.GetByRole(AriaRole.Button, new PageGetByRoleOptions { Name = "Change password", Exact = true }).ClickAsync();
                await Assertions.Expect(otherTab.Locator(".alert-danger"))
                    .ToHaveTextAsync("A restore is under way. Nothing can be changed until it has finished.");

                await GiveTheBackupPasswordAsync(WebApp.Password);

                await Assertions.Expect(Dialog.GetByText("Restored — the backup's hosts, history, settings and password now apply."))
                    .ToBeVisibleAsync();
            }
            finally
            {
                File.Delete(uploadPath);
            }
        }

        /// <summary>
        /// What reaches the application while a restore is at work is ignored. A second file put on
        /// the input, which only the browser's developer tools can do, does not start a second
        /// restore, which the first would turn away, and a Cancel right behind the answer to the
        /// backup's password, ahead of the render that disables it, as one can be over any distance,
        /// does not close the overlay on a restore that goes through anyway.
        /// </summary>
        [Test]
        public async Task Restore_IgnoresWhatArrivesWhileItIsAtWork()
        {
            // A faithful copy, as above, since it is restored; its password is the run's. The second
            // file has to be another one: Chromium raises no change for the file already chosen.
            var uploadPath = await FaithfulCopyAsync();
            var secondPath = await FaithfulCopyAsync();
            try
            {
                await UnlockedConfigurationPageAsync();
                await ClickUntilAsync(Button("Restore backup"), Overlay);
                await WatchTheOverlayAsync();
                SqliteConnection.ClearAllPools();
                await GiveTheRestorePasswordAndChooseAsync(uploadPath);
                await Assertions.Expect(BackupPassword).ToBeFocusedAsync();

                // Nothing on screen marks a file that is ignored, so it gets a round trip first.
                await Page.Locator("#restore-file").SetInputFilesAsync(secondPath);
                await Page.WaitForTimeoutAsync(1000);

                await BackupPassword.FillAsync(WebApp.Password);
                await PressInOneGoAsync("Restore", "Cancel");
                await Assertions.Expect(Dialog.GetByText(
                        "Restored — the backup's hosts, history, settings and password now apply."))
                    .ToBeVisibleAsync();

                var turnedAway = await Page.EvaluateAsync<bool>("() => window.overlaySeen.turnedAway");
                var closed = await Page.EvaluateAsync<bool>("() => window.overlaySeen.closed");
                Assert.Multiple(() =>
                {
                    Assert.That(turnedAway, Is.False, "the second file started nothing");
                    Assert.That(closed, Is.False, "the Cancel left the overlay as it was");
                });

                await Button(Dialog.Locator(".modal-footer"), "Close").ClickAsync();
                await Assertions.Expect(Overlay).ToBeHiddenAsync();
            }
            finally
            {
                File.Delete(uploadPath);
                File.Delete(secondPath);
            }
        }

        /// <summary>
        /// A backup whose size limit is more than this disk can safely hold is restored with the
        /// limit lowered, and the overlay says what it was and what it is now. The run's own limit
        /// is put back afterwards, so the fixtures after this one find the world as it was.
        /// </summary>
        [Test]
        public async Task Restore_SaysWhenItLoweredTheBackupsSizeLimit()
        {
            // A faithful copy, as above, with a limit no disk this runs on can hold.
            var uploadPath = Path.Combine(Path.GetTempPath(), $"hostpinger-ui-upload-{Guid.NewGuid():N}.db");
            try
            {
                await using (var connection = new SqliteConnection(
                    $"Data Source={UiTestRun.DatabasePath};Mode=ReadOnly;Pooling=False"))
                {
                    await connection.OpenAsync();
                    await using var command = connection.CreateCommand();
                    command.CommandText = "VACUUM INTO $path;";
                    command.Parameters.AddWithValue("$path", uploadPath);
                    await command.ExecuteNonQueryAsync();
                }

                await using (var connection = new SqliteConnection($"Data Source={uploadPath};Pooling=False"))
                {
                    await connection.OpenAsync();
                    await using var command = connection.CreateCommand();
                    command.CommandText = "INSERT INTO UserSettings (Key, Value) VALUES ('Pinger:MaxDatabaseSizeMb', '1000000') "
                        + "ON CONFLICT (Key) DO UPDATE SET Value = excluded.Value;";
                    await command.ExecuteNonQueryAsync();
                }

                await UnlockedConfigurationPageAsync();
                await Assertions.Expect(MaximumSize).ToBeEnabledAsync();
                var original = await MaximumSize.InputValueAsync();
                await ClickUntilAsync(Button("Restore backup"), Overlay);
                SqliteConnection.ClearAllPools();
                await GiveTheRestorePasswordAndChooseAsync(uploadPath);
                await GiveTheBackupPasswordAsync(WebApp.Password);

                await Assertions.Expect(Dialog.GetByText(
                        $"Its size limit, {1_000_000:N0} MB, is more than this disk can safely hold, so it is "))
                    .ToBeVisibleAsync();
                await Button(Dialog.Locator(".modal-footer"), "Close").ClickAsync();
                await Assertions.Expect(Overlay).ToBeHiddenAsync();

                // A restore that brings a password leaves every browser locked, this one included.
                await UnlockedConfigurationPageAsync();
                await MaximumSize.FillAsync(original);
                await SaveMaximumSize.ClickAsync();
                await Assertions.Expect(Page.GetByText("Saved — applied after the next ping round.")).ToBeVisibleAsync();
            }
            finally
            {
                File.Delete(uploadPath);
            }
        }

        /// <summary>
        /// A wrong current password typed in this page's overlay is a guess like any other. Once
        /// the schedule's free ones are spent, the next earns a wait there, and the overlay holds
        /// its button back. It is also counted on the same tally as the unlock overlay's, so the
        /// unlock overlay's next wrong answer is turned away with a wait too, where a tally of its
        /// own would have let it go free. That is what stops this being a way round the unlock
        /// overlay's wait, and it shows the page knows the address its clicks come from, which a
        /// circuit is not handed the way a request is.
        /// </summary>
        /// <remarks>
        /// The whole run reaches the application from one address, and nothing else runs while
        /// this fixture does, which is what makes earning a wait here safe. The test sits it out
        /// and unlocks afterwards, which clears the tally for whatever runs next.
        /// </remarks>
        [Test]
        public async Task CurrentPassword_WaitsOnTheSameTallyAsTheUnlockOverlay()
        {
            await UnlockedConfigurationPageAsync();
            await ClickUntilAsync(Button("Download backup"), Overlay);

            var free = 0;
            while (PasswordAttempts.WaitFor(free + 1) == TimeSpan.Zero)
            {
                free++;
            }

            var download = Button(Dialog, "Download");
            for (var attempt = 0; attempt < free; attempt++)
            {
                await CurrentPassword.FillAsync("not the password");
                await download.ClickAsync();

                // Emptied once the attempt has been looked at, which is the round trip to wait
                // for before the next one: the sentence above it reads the same each time.
                await Assertions.Expect(CurrentPassword).ToHaveValueAsync(string.Empty);
                await Assertions.Expect(Dialog.GetByText("That is not the current password.")).ToBeVisibleAsync();
            }

            await CurrentPassword.FillAsync("not the password");
            await download.ClickAsync();
            await Assertions.Expect(Dialog.GetByText("Too many wrong passwords")).ToBeVisibleAsync();
            await Assertions.Expect(download).ToBeDisabledAsync();

            await CurrentPassword.PressAsync("Escape");
            await Assertions.Expect(Overlay).ToBeHiddenAsync();
            await ClickUntilAsync(Button("Unlocked"), Overlay);
            await Button(Dialog, "Lock").ClickAsync();
            await OpenOverlayAsync();

            // Turned away whether it arrives inside the wait just earned or after it, which then
            // earns the next: a tally of its own would have let it go free, and said so instead.
            await SubmitPasswordAsync("not the password");
            await Assertions.Expect(Dialog.GetByText("Too many wrong passwords")).ToBeVisibleAsync();

            var timeout = new LocatorAssertionsToBeVisibleOptions { Timeout = 90_000 };
            await Assertions.Expect(Dialog.GetByText("You can try again now.")).ToBeVisibleAsync(timeout);
            await SubmitPasswordAsync(WebApp.Password);
            await Assertions.Expect(Button("Unlocked")).ToBeVisibleAsync();
        }

        /// <summary>
        /// Starts noting every label and every percentage the overlay's progress bar is drawn with.
        /// A step can come and go between two of Playwright's looks, so the page watches itself. It
        /// reads each list off what every change replaced as well as off the bar as it stands,
        /// because renders that land together reach an observer as a single call: going by the
        /// bar alone lost a short step's label under load. It still sees only what is drawn: a state
        /// that Blazor replaced before rendering it never gets here. Labels and percentages are kept
        /// apart because a render sets them one at a time, so a pair read between the two would be
        /// a state nobody was shown; the bar as it stands, read after a render, is a true pair, so
        /// that is what says which steps were drawn with a percentage at all.
        /// </summary>
        private Task WatchProgressAsync() => Page.EvaluateAsync("""
            () => {
                const seen = window.progressSeen = { labels: [], percents: [], measured: [], noticeOverBar: false };
                const note = (list, value) => {
                    if (value !== null && value !== list.at(-1)) {
                        list.push(value);
                    }
                };
                const noteBar = bar => {
                    note(seen.labels, bar.getAttribute('aria-label'));
                    note(seen.percents, bar.getAttribute('aria-valuenow'));
                };
                new MutationObserver(records => {
                    let changed = null;
                    for (const { type, target, attributeName, oldValue } of records) {
                        if (type === 'attributes' && target.matches('.progress')) {
                            note(attributeName === 'aria-label' ? seen.labels : seen.percents, oldValue);
                            changed = target;
                        }
                    }

                    // Taken out of the page by now, if the overlay moved on, but still as it was.
                    if (changed) {
                        noteBar(changed);
                    }

                    const bar = document.querySelector('.modal .progress');
                    if (bar) {
                        noteBar(bar);
                        if (bar.hasAttribute('aria-valuenow')) {
                            note(seen.measured, bar.getAttribute('aria-label'));
                        }

                        seen.noticeOverBar ||= document.querySelector('.modal .alert') !== null;
                    }
                }).observe(document.body, {
                    subtree: true,
                    childList: true,
                    attributeFilter: ['aria-label', 'aria-valuenow'],
                    attributeOldValue: true,
                });
            }
            """);

        /// <summary>
        /// Starts noting whether the overlay, open now, ever closes or says a restore was turned
        /// away, which can come and go between two of Playwright's looks.
        /// </summary>
        private Task WatchTheOverlayAsync() => Page.EvaluateAsync("""
            () => {
                window.overlaySeen = { closed: false, turnedAway: false };
                new MutationObserver(() => {
                    const overlay = document.querySelector('.modal');
                    window.overlaySeen.closed ||= !overlay;
                    window.overlaySeen.turnedAway ||= overlay?.textContent.includes('A restore is under way') ?? false;
                }).observe(document.body, { subtree: true, childList: true, characterData: true });
            }
            """);

        /// <summary>
        /// Presses the overlay's <paramref name="buttons"/> one after the other with no time for
        /// the application to answer in between, which Playwright's clicks would wait for.
        /// </summary>
        private Task PressInOneGoAsync(params string[] buttons) => Page.EvaluateAsync(
            """
            buttons => {
                const footer = [...document.querySelectorAll('.modal-footer button')];
                for (const name of buttons) {
                    footer.find(button => button.textContent.trim() === name).click();
                }
            }
            """,
            buttons);

        /// <summary>What <see cref="WatchProgressAsync"/> has seen so far, each list in order, repeats left out.</summary>
        private async Task<(string[] Labels, int[] Percents, string[] Measured)> ProgressSeenAsync()
        {
            var labels = await Page.EvaluateAsync<string[]>("() => window.progressSeen.labels");
            var percents = await Page.EvaluateAsync<string[]>("() => window.progressSeen.percents");
            var measured = await Page.EvaluateAsync<string[]>("() => window.progressSeen.measured");
            return (labels, percents.Select(int.Parse).ToArray(), measured);
        }

        /// <summary>
        /// That a small restore's bar went through its steps in order: the upload by percentage to
        /// 100, then the check, the password and the swap without one. A long upload cannot be asked
        /// for all of that; see Restore_ReportsABackupThatWillNotOpenAndKeepsTheDatabase.
        /// </summary>
        private async Task AssertRestoreProgressAsync()
        {
            var (labels, uploaded, measured) = await ProgressSeenAsync();
            Assert.Multiple(() =>
            {
                Assert.That(labels, Is.EqualTo(new[]
                {
                    "Uploading the backup…", "Checking the backup…", "Checking the password…", "Putting the backup in place…",
                }));
                Assert.That(uploaded, Is.Ordered.And.Not.Empty);
                Assert.That(uploaded[^1], Is.EqualTo(100));
                Assert.That(measured, Is.EqualTo(new[] { "Uploading the backup…" }));
            });
        }

        /// <summary>The password box in the overlay that confirms a download or a restore.</summary>
        private ILocator CurrentPassword => Page.Locator("#backup-current-password");

        /// <summary>The box for the backup's own password, in the step after the upload and its check.</summary>
        private ILocator BackupPassword => Page.Locator("#backup-password");

        /// <summary>
        /// Gives the right password to the restore overlay, open on its first step, then chooses
        /// <paramref name="path"/> from the step after it, which starts the restore. The overlay was
        /// opened over the circuit, so nothing here can run ahead of it.
        /// </summary>
        private async Task GiveTheRestorePasswordAndChooseAsync(string path)
        {
            await CurrentPassword.FillAsync(WebApp.Password);
            await Button(Dialog, "Continue").ClickAsync();
            await ChooseTheBackupAsync(path);
        }

        /// <summary>
        /// Chooses <paramref name="path"/> from the step that offers the file picker, which starts
        /// the restore, so whatever a test has to set up for the restore comes before this.
        /// </summary>
        private async Task ChooseTheBackupAsync(string path)
        {
            var chooser = await Page.RunAndWaitForFileChooserAsync(() => Button(Dialog, "Choose file").ClickAsync());
            await chooser.SetFilesAsync(path);
        }

        /// <summary>That the step offering the file picker says what choosing a file will do.</summary>
        private async Task AssertTheStepSaysWhatARestoreReplacesAsync()
        {
            await Assertions.Expect(Dialog.GetByText(
                    "Choose the backup to restore. It replaces everything — hosts, history, settings and the "
                    + "password — and no copy of the current database is kept, so download a backup first if "
                    + "you may want it back."))
                .ToBeVisibleAsync();
            await Assertions.Expect(Dialog.GetByText(
                    "The file is uploaded and checked first, and nothing is replaced unless it passes. If it "
                    + "has a password, you are asked for that next."))
                .ToBeVisibleAsync();
        }

        /// <summary>
        /// Sets the run's password again if a test that took it away stopped short of bringing it
        /// back, which would fail every fixture after it for a reason that has nothing to do with them.
        /// </summary>
        private async Task SetThePasswordIfItIsGoneAsync()
        {
            await Page.GotoAsync($"{BaseUrl}/password");
            var set = Button("Set password");
            if (await set.CountAsync() > 0)
            {
                await Page.Locator("#new-password").FillAsync(WebApp.Password);
                await Page.Locator("#confirm-password").FillAsync(WebApp.Password);
                await set.ClickAsync();
            }
        }

        /// <summary>
        /// Waits for the step that asks for the backup's password, which comes once the upload has
        /// arrived and passed its checks, and sends <paramref name="password"/> from it.
        /// </summary>
        private async Task GiveTheBackupPasswordAsync(string password)
        {
            await BackupPassword.FillAsync(password);
            await Button(Dialog, "Restore").ClickAsync();
        }

        /// <summary>Changes the password on the Password page, from <paramref name="tab"/>.</summary>
        private static async Task ChangePasswordAsync(IPage tab, string current, string changed)
        {
            await tab.GotoAsync($"{BaseUrl}/password");
            await tab.Locator("#current-password").FillAsync(current);
            await tab.Locator("#new-password").FillAsync(changed);
            await tab.Locator("#confirm-password").FillAsync(changed);
            await tab.GetByRole(AriaRole.Button, new PageGetByRoleOptions { Name = "Change password", Exact = true }).ClickAsync();
            await Assertions.Expect(tab).Not.ToHaveURLAsync($"{BaseUrl}/password");
        }

        /// <summary>
        /// A faithful copy of the running application's database, taken the way its own backup takes
        /// one, for a test that restores it, or might, to change nothing the other fixtures depend on.
        /// </summary>
        private static async Task<string> FaithfulCopyAsync()
        {
            var path = Path.Combine(Path.GetTempPath(), $"hostpinger-ui-upload-{Guid.NewGuid():N}.db");
            await using var connection = new SqliteConnection($"Data Source={UiTestRun.DatabasePath};Mode=ReadOnly;Pooling=False");
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "VACUUM INTO $path;";
            command.Parameters.AddWithValue("$path", path);
            await command.ExecuteNonQueryAsync();
            return path;
        }

        /// <summary>
        /// The configuration page, unlocked and with a live circuit. The unlock is a navigation,
        /// so the circuit the first <see cref="BrowserTest.GoAsync"/> waited for is gone by the
        /// time it lands; going to the page again is what waits for its replacement.
        /// </summary>
        private async Task UnlockedConfigurationPageAsync()
        {
            await GoAsync("/configuration");
            await OpenOverlayAsync();
            await SubmitPasswordAsync(WebApp.Password);
            await Assertions.Expect(Button("Unlocked")).ToBeVisibleAsync();
            await GoAsync("/configuration");
        }
    }
}
