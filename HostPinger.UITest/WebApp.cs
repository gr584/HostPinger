using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using HostPinger.Core.Data;
using HostPinger.Core.Options;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace HostPinger.UITest
{
    /// <summary>
    /// A real instance of the application, started as its own process for the browser to drive.
    /// </summary>
    /// <remarks>
    /// Its own process rather than one hosted inside the test run: the application serves its
    /// static assets from a manifest built alongside them, so it has to run from its own output
    /// directory to be the thing users actually get. It is given a database in a temporary
    /// directory, so a test run never touches the development data or an installed service's.
    /// </remarks>
    public sealed class WebApp : IAsyncDisposable
    {
        /// <summary>The start of every run's temporary directory, which is how what a run left is found.</summary>
        private const string DataDirectoryPrefix = "hostpinger-ui-";

        /// <summary>The password every test unlocks with, seeded into the database before the start.</summary>
        public const string Password = "the-test-password";

        /// <summary>
        /// The framework script that starts a circuit. Nothing on any page becomes interactive
        /// without it, and the application can answer for it with an empty body rather than an
        /// error, so it is checked before a single test runs.
        /// </summary>
        private const string FrameworkScript = "_framework/blazor.web.js";

        /// <summary>
        /// A name in public DNS's shape that this instance is told to answer to, and the star under
        /// which it answers to more, so a test can tell a listed name from one that is not.
        /// </summary>
        public const string ListedHostName = "pinger.listed.example";

        /// <inheritdoc cref="ListedHostName"/>
        public const string ListedHostNames = $"{ListedHostName};*.starred.example";

        private readonly WebAppStart _how;
        private readonly string _directory;
        private readonly List<string> _output = [];
        private readonly string _dataDirectory;
        private Process _process = null!;

        private WebApp(WebAppStart how, string directory, string dataDirectory, string databasePath, string baseUrl)
        {
            _how = how;
            _directory = directory;
            _dataDirectory = dataDirectory;
            DatabasePath = databasePath;
            BaseUrl = baseUrl;
        }

        public string BaseUrl { get; }

        /// <summary>How many of the lines the application has written so far hold <paramref name="text"/>.</summary>
        public int LinesLogged(string text)
        {
            lock (_output)
            {
                return _output.Count(line => line.Contains(text, StringComparison.Ordinal));
            }
        }

        /// <summary>
        /// The database this instance is running on, so a test can put rows in front of a page that
        /// only reads them. Writing to it from outside is safe for the same reason two browsers on
        /// one service are: SQLite locks per write, and nothing else is writing — the ping interval
        /// below puts the next round a day away.
        /// </summary>
        public string DatabasePath { get; }

        /// <summary>The run's instance, after stopping whatever earlier runs left.</summary>
        public static Task<WebApp> StartAsync() => StartAsync(new WebAppStart(), sweepEarlierRuns: true);

        /// <summary>
        /// A further instance for one test, started <paramref name="how"/> says, alongside the run's.
        /// It leaves the earlier runs' leftovers alone, since sweeping them would take the run's own
        /// instance's directory with them.
        /// </summary>
        public static Task<WebApp> StartAsync(WebAppStart how) => StartAsync(how, sweepEarlierRuns: false);

        private static async Task<WebApp> StartAsync(WebAppStart how, bool sweepEarlierRuns)
        {
            var directory = Assembly.GetExecutingAssembly()
                .GetCustomAttributes<AssemblyMetadataAttribute>()
                .Single(a => a.Key == "WebAppDirectory").Value!;

            var assemblyPath = Path.Combine(directory, "HostPinger.dll");
            if (!File.Exists(assemblyPath))
            {
                throw new FileNotFoundException(
                    $"The application has not been built at {directory}. Build the solution rather "
                    + "than this project alone.", assemblyPath);
            }

            if (sweepEarlierRuns)
            {
                StopWhatEarlierRunsLeft();
            }
            var dataDirectory = Path.Combine(Path.GetTempPath(), $"{DataDirectoryPrefix}{Guid.NewGuid():N}");
            Directory.CreateDirectory(dataDirectory);
            var databasePath = Path.Combine(dataDirectory, PingerPaths.DatabaseFileName);
            if (how.PrepareDatabase is { } prepare)
            {
                prepare(databasePath);
            }
            else
            {
                SeedSettings(databasePath);
            }
            var app = new WebApp(how, directory, dataDirectory, databasePath, $"http://127.0.0.1:{FreePort()}");
            try
            {
                await app.LaunchAsync();
            }
            catch
            {
                await app.DisposeAsync();
                throw;
            }

            return app;
        }

        /// <summary>
        /// Stops this instance and starts it again on the same database, data protection keys and
        /// address, as a restart of the service would: whatever it held in memory is gone, and
        /// everything it keeps on disk is still there. Killed rather than asked to stop, which a
        /// test cannot do portably; nothing a restart is about lies between the two.
        /// </summary>
        public Task RestartAsync() => RestartAsync(replaceDatabase: null, _how.ReadyAt);

        /// <summary>
        /// Restarts this instance as an upgrade of the service would find it: stopped, then started
        /// on the database <paramref name="replaceDatabase"/> writes in place of the one it had, as
        /// an earlier release left it, with the same data protection keys and address. Ready once
        /// /health says <paramref name="readyAt"/>, the stage the test needs the start to have got to.
        /// A null <paramref name="replaceDatabase"/> keeps the database as it was, as
        /// <see cref="RestartAsync()"/> does. Down for <paramref name="stoppedFor"/> in between, as
        /// long as a package's upgrade or a database put in place by hand would keep it.
        /// </summary>
        public async Task RestartAsync(Action<string>? replaceDatabase, string readyAt, TimeSpan stoppedFor = default)
        {
            await StopAsync();
            _process.Dispose();
            await Task.Delay(stoppedFor);

            // So that a launch that fails before it has a process leaves DisposeAsync nothing to stop.
            _process = null!;
            if (replaceDatabase is not null)
            {
                // SeedSettings left a pooled connection open on the file, which must not outlive it.
                SqliteConnection.ClearAllPools();
                foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" })
                {
                    File.Delete(DatabasePath + suffix);
                }

                replaceDatabase(DatabasePath);
            }

            await LaunchAsync(readyAt);
        }

        private Task LaunchAsync() => LaunchAsync(_how.ReadyAt);

        private async Task LaunchAsync(string readyAt)
        {
            var assemblyPath = Path.Combine(_directory, "HostPinger.dll");
            var start = new ProcessStartInfo("dotnet")
            {
                ArgumentList = { assemblyPath, "--urls", BaseUrl },
                WorkingDirectory = _directory,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };

            // Development, and it has to be. This is a build rather than a publish, so its static
            // assets — including the framework script that starts the circuit — are resolved
            // through the manifest the SDK writes for a development run. Started as anything else
            // the application answers for that script with an empty two hundred, nothing becomes
            // interactive, and every click lands on a page with no handlers to hear it.
            // CheckItServesTheFrameworkScriptAsync is what keeps that from being silent.
            start.Environment["ASPNETCORE_ENVIRONMENT"] = "Development";

            // The development settings name a database inside the checkout; this is read after
            // them and is what keeps the run in its own temporary directory.
            start.Environment["Pinger__DatabasePath"] = DatabasePath;

            // As a deployment reached by a full name sets it; HostNameFilterTests asks under these.
            start.Environment["Security__AllowedHostNames"] = ListedHostNames;
            foreach (var (name, value) in _how.Environment)
            {
                start.Environment[name] = value;
            }

            _process = Process.Start(start)
                ?? throw new InvalidOperationException("Could not start the application.");

            // Drained so a full pipe cannot block the application; kept for the failure message,
            // and for a test that looks for what was logged. One list across a restart, so what the
            // instance before it logged can still be found.
            _process.OutputDataReceived += (_, e) => Capture(_output, e.Data);
            _process.ErrorDataReceived += (_, e) => Capture(_output, e.Data);
            _process.BeginOutputReadLine();
            _process.BeginErrorReadLine();

            await WaitUntilAnsweringAsync(_output, readyAt);
            await CheckItServesTheFrameworkScriptAsync();
        }

        /// <summary>
        /// Puts the password in place before the application reads its settings, so every test
        /// starts against one that is set without having to go through the pages that set it.
        /// Migrating here is a no-op for the application's own startup, which finds it done.
        /// </summary>
        /// <summary>
        /// The run's database, at the latest schema, with the test password and a ping interval of a
        /// day. Public for a test preparing a database of its own on top of it.
        /// </summary>
        public static void SeedSettings(string databasePath)
        {
            var options = new DbContextOptionsBuilder<HostPingerDbContext>()
                .UseSqlite($"Data Source={databasePath}")
                .Options;
            using var db = new HostPingerDbContext(options);
            db.Database.Migrate();
            db.UserSettings.AddRange(
                new UserSetting
                {
                    Key = UserSettingsStore.PasswordHashKey,
                    Value = PasswordHash.Hash(Password),
                },
                // Long enough that no ping round runs during a test: nothing here is about pinging,
                // and a round would only add noise and load.
                new UserSetting
                {
                    Key = $"{PingerOptions.SectionName}:{nameof(PingerOptions.IntervalSeconds)}",
                    Value = "86400",
                });
            db.SaveChanges();
        }

        private static void Capture(List<string> output, string? line)
        {
            if (line is null)
            {
                return;
            }

            lock (output)
            {
                output.Add(line);
            }
        }

        /// <summary>
        /// A port nothing is listening on. Asking for port zero and letting go of it leaves a gap
        /// before the application claims it, which is the usual bargain for a test that needs a
        /// port it can name in advance.
        /// </summary>
        private static int FreePort()
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            return ((IPEndPoint)listener.LocalEndpoint).Port;
        }

        private async Task WaitUntilAnsweringAsync(List<string> output, string readyAt)
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(60);
            while (DateTime.UtcNow < deadline)
            {
                if (_process.HasExited)
                {
                    throw new InvalidOperationException(
                        $"The application exited with code {_process.ExitCode}.{Environment.NewLine}{Log(output)}");
                }

                try
                {
                    // Up as soon as it answers; ready once its start has reached the stage asked
                    // for, which is the database open unless a test says otherwise.
                    using var response = await client.GetAsync($"{BaseUrl}/health");
                    if (response.IsSuccessStatusCode && (await response.Content.ReadAsStringAsync()).Contains(readyAt))
                    {
                        return;
                    }
                }
                catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
                {
                }

                await Task.Delay(200);
            }

            throw new TimeoutException($"The application never answered on {BaseUrl}.{Environment.NewLine}{Log(output)}");
        }

        /// <summary>
        /// Fails the run when the application answers for the framework script with nothing.
        /// </summary>
        /// <remarks>
        /// A missing script does not look like a failure from a test: the pages still arrive, the
        /// controls are all there, and every click on them is simply ignored — so what a run
        /// reports is a dozen timeouts on assertions that name something else entirely. One
        /// request here, before any test runs, turns that into a sentence.
        /// </remarks>
        private async Task CheckItServesTheFrameworkScriptAsync()
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            using var response = await client.GetAsync($"{BaseUrl}/{FrameworkScript}");
            var length = (await response.Content.ReadAsByteArrayAsync()).Length;
            if (response.IsSuccessStatusCode && length > 0)
            {
                return;
            }

            throw new InvalidOperationException(
                $"The application answered for {FrameworkScript} with {(int)response.StatusCode} and "
                + $"{length} bytes, so nothing on a page would become interactive and every browser "
                + "test would time out on a click that did nothing. The usual cause is the "
                + "application running outside Development from a build output, where its static "
                + "assets are not resolved; the other is a solution that has not been built.");
        }

        private static string Log(List<string> output)
        {
            lock (output)
            {
                return string.Join(Environment.NewLine, output.TakeLast(40));
            }
        }

        /// <summary>
        /// Stops any application an earlier run started and could not stop itself, and deletes the
        /// temporary directories such runs left. A cancelled run — Ctrl+C, a hang timeout — kills the
        /// test host without its teardown, and the application it started goes on running on its port.
        /// </summary>
        /// <remarks>
        /// Found through /proc, so on Linux only: a process whose database path lies in one of these
        /// runs' directories, and whose parent is no longer a test host, which is how a run still under
        /// way elsewhere is told apart and left alone. Directories and uploads go only once they are an
        /// hour old, so that another run's, made a moment before its application starts, is not taken.
        /// </remarks>
        private static void StopWhatEarlierRunsLeft()
        {
            var prefix = Path.Combine(Path.GetTempPath(), DataDirectoryPrefix);
            if (OperatingSystem.IsLinux())
            {
                var marker = $"Pinger__DatabasePath={prefix}";
                foreach (var entry in Directory.EnumerateDirectories("/proc"))
                {
                    if (!int.TryParse(Path.GetFileName(entry), out var pid) || pid == Environment.ProcessId)
                    {
                        continue;
                    }

                    try
                    {
                        if (!File.ReadAllText(Path.Combine(entry, "environ")).Split('\0').Any(v => v.StartsWith(marker, StringComparison.Ordinal)))
                        {
                            continue;
                        }

                        // "pid (name) state ppid …", where the name can hold spaces and parentheses.
                        var stat = File.ReadAllText(Path.Combine(entry, "stat"));
                        var parentId = int.Parse(stat[(stat.LastIndexOf(')') + 2)..].Split(' ')[1]);
                        var parent = Path.Combine("/proc", parentId.ToString(), "cmdline");
                        if (File.Exists(parent) && File.ReadAllText(parent).Contains("testhost", StringComparison.Ordinal))
                        {
                            continue;
                        }

                        using var orphan = Process.GetProcessById(pid);
                        orphan.Kill(entireProcessTree: true);
                        orphan.WaitForExit(TimeSpan.FromSeconds(10));
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                        or InvalidOperationException or FormatException)
                    {
                        // Gone meanwhile, or not ours to read: either way nothing to stop.
                    }
                }
            }

            // The uploads ConfigurationPageTests writes share the prefix, and a cancelled run leaves those too.
            foreach (var left in Directory.EnumerateFileSystemEntries(Path.GetTempPath(), $"{DataDirectoryPrefix}*"))
            {
                try
                {
                    if (File.GetLastWriteTimeUtc(left) >= DateTime.UtcNow.AddHours(-1))
                    {
                        continue;
                    }

                    if (Directory.Exists(left))
                    {
                        Directory.Delete(left, recursive: true);
                    }
                    else
                    {
                        File.Delete(left);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }
        }

        private async Task StopAsync()
        {
            if (!_process.HasExited)
            {
                _process.Kill(entireProcessTree: true);
                await _process.WaitForExitAsync();
            }
        }

        public async ValueTask DisposeAsync()
        {
            // Null when the process never started: Process.Start can throw.
            if (_process is not null)
            {
                await StopAsync();
                _process.Dispose();
            }

            try
            {
                Directory.Delete(_dataDirectory, recursive: true);
            }
            catch (IOException)
            {
                // A test run leaving a temporary directory behind is not worth failing over.
            }
        }
    }
}
