using System.Text.RegularExpressions;
using HostPinger.Core.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Playwright;

namespace HostPinger.UITest
{
    /// <summary>
    /// The controls above the graph's time windows: Zoom and Move, which say what a drag across
    /// the chart does, Zoom out and Resume live. Where a move or a zoom lands is
    /// GraphOpeningTests' business; what only a browser can settle is that a drag reaches the page
    /// as the mode says, that the page takes it from what is on screen, and that it pins the chart
    /// or sets it following the clock as GraphOpening says.
    /// </summary>
    [Parallelizable(ParallelScope.Self)]
    public class GraphDragModeTests : BrowserTest
    {
        private const string HostName = "range-steps";

        /// <summary>The chart's left margin and, with one host, its right; see LineChart.</summary>
        private const float PlotLeft = 56;

        private const float PlotRightPad = 20;

        private ILocator Badge => Page.Locator(".live-state");

        private ILocator Width => Page.Locator(".range-width");

        private ILocator Times => Page.Locator(".range-times");

        private ILocator NoData => Page.Locator(".range-empty");

        /// <summary>
        /// A mouse press leaves no focus ring behind: it stayed round the button pressed, and read
        /// as a second way of showing which drag mode was chosen. Reached from the keyboard, the
        /// button still has one, or a keyboard user would not know where they were.
        /// </summary>
        [Test]
        public async Task DragMode_PressedWithTheMouseHasNoFocusRing()
        {
            var hostId = await SeedAsync();
            await GoLiveAsync($"/graph/{hostId}?window=3600");

            await Button("Move").ClickAsync();
            await Assertions.Expect(Button("Move")).ToHaveAttributeAsync("aria-pressed", "true");
            await Assertions.Expect(Button("Move")).ToBeFocusedAsync();
            await Page.Mouse.MoveAsync(0, 0);
            await Assertions.Expect(Button("Move")).ToHaveCSSAsync("box-shadow", "none");

            await Page.Keyboard.PressAsync("Shift+Tab");
            await Assertions.Expect(Button("Zoom")).ToBeFocusedAsync();
            await Assertions.Expect(Button("Zoom")).ToHaveCSSAsync("box-shadow", new Regex(@"rgb\(37, 140, 251\)"));
        }

        /// <summary>
        /// Zoom out doubles a live chart and leaves it live, and leaves the drag mode alone: a
        /// reader who chose Move is still moving afterwards.
        /// </summary>
        [Test]
        public async Task ZoomOut_DoublesTheWindowAndKeepsTheDragMode()
        {
            var hostId = await SeedAsync();
            await GoLiveAsync($"/graph/{hostId}?window=3600");

            await Button("Move").ClickAsync();
            await Assertions.Expect(Button("Move")).ToHaveAttributeAsync("aria-pressed", "true");

            await Button("Zoom out").ClickAsync();

            await Assertions.Expect(Width).ToHaveTextAsync("2 h:");
            await Assertions.Expect(Badge).ToHaveTextAsync("Live");
            await Assertions.Expect(Button("Move")).ToHaveAttributeAsync("aria-pressed", "true");
            await Assertions.Expect(Button("Zoom")).ToHaveAttributeAsync("aria-pressed", "false");
        }

        /// <summary>
        /// Zooming out on a period that ends near now would leave a chart pinned just behind the
        /// present, so it follows the clock instead, at the doubled width.
        /// </summary>
        [Test]
        public async Task ZoomOut_FollowsTheClockFromAPeriodNearNow()
        {
            var hostId = await SeedAsync();
            var end = WholeSeconds(DateTime.UtcNow).AddMinutes(-20);
            await GoLiveAsync($"/graph/{hostId}?{Query(end.AddHours(-1), end)}");
            await Assertions.Expect(Badge).ToHaveTextAsync("Paused");

            await Button("Zoom out").ClickAsync();

            await Assertions.Expect(Badge).ToHaveTextAsync("Live");
            await Assertions.Expect(Width).ToHaveTextAsync("2 h:");
        }

        /// <summary>
        /// In Move a drag slides the chart: dragging right by half the plot brings half a width of
        /// earlier time into view and leaves the chart pinned, at the width it had. The ends are
        /// matched to the minute, a drag being only as exact as the pixel it lands on, and are set
        /// on the half minute so that a few seconds either way cannot carry one across a minute.
        /// </summary>
        [Test]
        public async Task Move_DraggingRightShowsEarlierTime()
        {
            var hostId = await SeedAsync();
            var end = WholeSeconds(DateTime.UtcNow).AddDays(-1);
            end = end.AddSeconds(30 - end.Second);
            var start = end.AddHours(-1);
            await GoLiveAsync($"/graph/{hostId}?{Query(start, end)}");
            await Button("Move").ClickAsync();
            await Assertions.Expect(Button("Move")).ToHaveAttributeAsync("aria-pressed", "true");

            await DragAcrossPlotAsync(0.25f, 0.75f);

            await Assertions.Expect(Times).ToHaveTextAsync(TimesToTheMinute(start.AddMinutes(-30), end.AddMinutes(-30)));
            await Assertions.Expect(Badge).ToHaveTextAsync("Paused");
            await Assertions.Expect(Width).ToHaveTextAsync("1 h:");
            await Assertions.Expect(NoData).ToHaveCountAsync(0);
        }

        /// <summary>
        /// A range with no pings in it still draws the chart, so a move can carry on through it,
        /// and the bar above says there is nothing there. Five days back is two before the
        /// fixture's first ping.
        /// </summary>
        [Test]
        public async Task Move_CarriesOnThroughARangeWithNoData()
        {
            var hostId = await SeedAsync();
            var end = WholeSeconds(DateTime.UtcNow).AddDays(-5);
            end = end.AddSeconds(30 - end.Second);
            var start = end.AddHours(-1);
            await GoLiveAsync($"/graph/{hostId}?{Query(start, end)}");
            await Assertions.Expect(NoData).ToHaveTextAsync("No ping data in this range");
            await Button("Move").ClickAsync();
            await Assertions.Expect(Button("Move")).ToHaveAttributeAsync("aria-pressed", "true");

            await DragAcrossPlotAsync(0.25f, 0.75f);

            await Assertions.Expect(Times).ToHaveTextAsync(TimesToTheMinute(start.AddMinutes(-30), end.AddMinutes(-30)));
            await Assertions.Expect(NoData).ToHaveTextAsync("No ping data in this range");

            await DragAcrossPlotAsync(0.75f, 0.25f);

            await Assertions.Expect(Times).ToHaveTextAsync(TimesToTheMinute(start, end));
        }

        /// <summary>
        /// A live chart dragged right is pinned in the past; dragged left until its right-hand edge
        /// passes now, it follows the clock again at the same width.
        /// </summary>
        [Test]
        public async Task Move_PinsALiveChartAndDraggingPastNowFollowsTheClockAgain()
        {
            var hostId = await SeedAsync();
            await GoLiveAsync($"/graph/{hostId}?window=3600");
            await Button("Move").ClickAsync();
            await Assertions.Expect(Button("Move")).ToHaveAttributeAsync("aria-pressed", "true");

            await DragAcrossPlotAsync(0.25f, 0.5f);
            await Assertions.Expect(Badge).ToHaveTextAsync("Paused");
            await Assertions.Expect(Width).ToHaveTextAsync("1 h:");

            await DragAcrossPlotAsync(0.9f, 0.1f);
            await Assertions.Expect(Badge).ToHaveTextAsync("Live");
            await Assertions.Expect(Width).ToHaveTextAsync("1 h:");
        }

        /// <summary>
        /// Zoom is the mode the page opens in, and a drag in it still picks out a range to zoom
        /// into rather than moving the chart.
        /// </summary>
        [Test]
        public async Task Zoom_IsWhereThePageStartsAndADragPicksARange()
        {
            var hostId = await SeedAsync();
            var end = WholeSeconds(DateTime.UtcNow).AddDays(-1);
            await GoLiveAsync($"/graph/{hostId}?{Query(end.AddHours(-1), end)}");
            await Assertions.Expect(Button("Zoom")).ToHaveAttributeAsync("aria-pressed", "true");

            await DragAcrossPlotAsync(0.25f, 0.75f);

            await Assertions.Expect(Width).ToHaveTextAsync(new Regex(@"^(29\sm 5\d\ss|30\sm|30\sm [0-4]\ss):$"));
            await Assertions.Expect(Badge).ToHaveTextAsync("Paused");
        }

        /// <summary>
        /// Resume live and Zoom out are blue while they can be pressed and grey while they cannot:
        /// a live chart at the widest the graph draws has nothing to resume and nothing wider to
        /// show, and a paused two-hour period has both.
        /// </summary>
        [Test]
        public async Task ViewTools_AreBlueOnlyWhileTheyCanBePressed()
        {
            var hostId = await SeedAsync();
            var resume = Button("Resume live");
            var zoomOut = Button("Zoom out");
            var blue = new Regex(@"\bbtn-outline-primary\b");
            var grey = new Regex(@"\bbtn-outline-secondary\b");

            await GoLiveAsync($"/graph/{hostId}?window={(int)TimeSpan.FromDays(365).TotalSeconds}");
            await Assertions.Expect(Badge).ToHaveTextAsync("Live");
            await Assertions.Expect(resume).ToBeDisabledAsync();
            await Assertions.Expect(zoomOut).ToBeDisabledAsync();
            await Assertions.Expect(resume).ToHaveClassAsync(grey);
            await Assertions.Expect(zoomOut).ToHaveClassAsync(grey);

            var end = WholeSeconds(DateTime.UtcNow).AddDays(-1);
            await GoLiveAsync($"/graph/{hostId}?{Query(end.AddHours(-2), end)}");
            await Assertions.Expect(Badge).ToHaveTextAsync("Paused");
            await Assertions.Expect(resume).ToBeEnabledAsync();
            await Assertions.Expect(zoomOut).ToBeEnabledAsync();
            await Assertions.Expect(resume).ToHaveClassAsync(blue);
            await Assertions.Expect(zoomOut).ToHaveClassAsync(blue);
        }

        /// <summary>
        /// Resume live keeps the width of the range on screen: a two-hour period resumes as the
        /// last two hours, not as the hour the page would have opened on.
        /// </summary>
        [Test]
        public async Task ResumeLive_KeepsTheRangeOnScreen()
        {
            var hostId = await SeedAsync();
            var end = WholeSeconds(DateTime.UtcNow).AddDays(-1);
            await GoLiveAsync($"/graph/{hostId}?{Query(end.AddHours(-2), end)}");
            await Assertions.Expect(Badge).ToHaveTextAsync("Paused");
            await Assertions.Expect(Width).ToHaveTextAsync("2 h:");

            await Button("Resume live").ClickAsync();

            await Assertions.Expect(Badge).ToHaveTextAsync("Live");
            await Assertions.Expect(Width).ToHaveTextAsync("2 h:");
        }

        /// <summary>
        /// A time-window button on a paused chart changes the width about the middle of the range
        /// on screen and leaves the chart paused there, rather than taking it back to now; the
        /// button of the width on screen is lit, paused as well as live.
        /// </summary>
        [Test]
        public async Task TimeWindow_OnAPausedChartChangesOnlyTheWidth()
        {
            var hostId = await SeedAsync();
            var end = WholeSeconds(DateTime.UtcNow).AddDays(-1);
            end = end.AddSeconds(30 - end.Second);
            var start = end.AddHours(-2);
            await GoLiveAsync($"/graph/{hostId}?{Query(start, end)}");
            await Assertions.Expect(Badge).ToHaveTextAsync("Paused");

            await Button("1 h").ClickAsync();

            await Assertions.Expect(Times).ToHaveTextAsync(TimesToTheMinute(start.AddMinutes(30), end.AddMinutes(-30)));
            await Assertions.Expect(Width).ToHaveTextAsync("1 h:");
            await Assertions.Expect(Badge).ToHaveTextAsync("Paused");
            await Assertions.Expect(Button("1 h")).ToHaveClassAsync(new Regex(@"\bbtn-outline-primary\b"));
            // Its blue outline is whole: the group overlaps borders by a pixel, and 6 h's grey left
            // edge, drawn after it, lay over its right one until the chosen button was raised.
            // Bootstrap raises a hovered or focused button by itself, so the click's are taken away.
            await Page.Mouse.MoveAsync(0, 0);
            await Button("1 h").BlurAsync();
            Assert.That(await Button("1 h").EvaluateAsync<bool>(
                @"e => { const r = e.getBoundingClientRect();
                         return document.elementFromPoint(r.right - 0.5, r.top + r.height / 2) === e; }"),
                Is.True, "the next button covers the chosen one's right edge");
        }

        /// <summary>
        /// A time-window button that widens a paused chart far enough to reach now follows the clock
        /// at that width, as Zoom out does.
        /// </summary>
        [Test]
        public async Task TimeWindow_FollowsTheClockWhenTheWidthReachesNow()
        {
            var hostId = await SeedAsync();
            var end = WholeSeconds(DateTime.UtcNow).AddHours(-3);
            await GoLiveAsync($"/graph/{hostId}?{Query(end.AddHours(-1), end)}");
            await Assertions.Expect(Badge).ToHaveTextAsync("Paused");

            await Button("24 h").ClickAsync();

            await Assertions.Expect(Badge).ToHaveTextAsync("Live");
            await Assertions.Expect(Width).ToHaveTextAsync("24 h:");
        }

        /// <summary>
        /// Opens the page and waits until the live page answers, by opening and closing the host
        /// picker, which only the live page does. The controls cannot be retried the way
        /// <see cref="BrowserTest.ClickUntilAsync"/> retries a click, since a zoom or a move
        /// compounds.
        /// </summary>
        private async Task GoLiveAsync(string path)
        {
            await GoAsync(path);
            await ClickUntilAsync(Page.Locator(".host-picker > .dropdown-toggle"), Page.Locator(".picker-panel"));
            await Page.Locator(".picker-panel input[type=search]").PressAsync("Escape");
            await Assertions.Expect(Page.Locator(".picker-panel")).ToBeHiddenAsync();
        }

        /// <summary>
        /// Drags across the plot between two points given as shares of its width, half way down it,
        /// in steps so that the page sees the pointer move as a person's would.
        /// </summary>
        private async Task DragAcrossPlotAsync(float fromShare, float toShare)
        {
            var svg = Page.Locator(".chart-wrap svg");
            await Assertions.Expect(svg).ToBeVisibleAsync();
            var box = (await svg.BoundingBoxAsync())!;
            var plotWidth = box.Width - PlotLeft - PlotRightPad;
            var y = box.Y + box.Height / 2;

            await Page.Mouse.MoveAsync(box.X + PlotLeft + plotWidth * fromShare, y);
            await Page.Mouse.DownAsync();
            await Page.Mouse.MoveAsync(box.X + PlotLeft + plotWidth * toShare, y, new MouseMoveOptions { Steps = 10 });
            await Page.Mouse.UpAsync();
        }

        private static DateTime WholeSeconds(DateTime utc) =>
            new(utc.Ticks / TimeSpan.TicksPerSecond * TimeSpan.TicksPerSecond, DateTimeKind.Utc);

        private static string Query(DateTime startUtc, DateTime endUtc) =>
            $"from={startUtc:yyyy-MM-dd'T'HH:mm:ss'Z'}&to={endUtc:yyyy-MM-dd'T'HH:mm:ss'Z'}";

        /// <summary>
        /// The range as the page writes it, from the same machine's zone and culture, with the
        /// seconds left open.
        /// </summary>
        private static Regex TimesToTheMinute(DateTime startUtc, DateTime endUtc)
        {
            var start = startUtc.ToLocalTime();
            var end = endUtc.ToLocalTime();
            var endFormat = start.Date == end.Date ? "HH:mm" : "d MMM HH:mm";
            return new Regex($"^{Regex.Escape(start.ToString("d MMM HH:mm"))}:\\d\\d → {Regex.Escape(end.ToString(endFormat))}:\\d\\d$");
        }

        /// <summary>
        /// The fixture's host, with a ping every five minutes over the last three days.
        /// </summary>
        private static async Task<int> SeedAsync()
        {
            var options = new DbContextOptionsBuilder<HostPingerDbContext>()
                .UseSqlite($"Data Source={UiTestRun.DatabasePath}")
                .Options;

            var address = $"{HostName}.example";
            await using var db = new HostPingerDbContext(options);
            var host = await db.Hosts.FirstOrDefaultAsync(h => h.Address == address);
            if (host is not null)
            {
                return host.Id;
            }

            var now = DateTime.UtcNow;
            host = new MonitoredHost { Name = HostName, Address = address, CreatedUtc = now.AddDays(-3) };
            db.Hosts.Add(host);
            await UiTestRun.SaveAsync(db);

            for (var at = now.AddDays(-3); at <= now; at = at.AddMinutes(5))
            {
                db.PingAttempts.Add(new PingAttempt { HostId = host.Id, TimestampUtc = at, RoundtripMs = 10 });
            }

            await UiTestRun.SaveAsync(db);
            return host.Id;
        }
    }
}
