using HostPinger.Core.Charting;

namespace HostPinger.Test
{
    public class GraphOpeningTests
    {
        private static readonly DateTime Start = new(2026, 7, 31, 12, 0, 0, DateTimeKind.Utc);

        /// <summary>
        /// A present far enough past the outages below that none of the chart they ask for is time
        /// the clock has not reached, which is what the tests taking it are about; the ones about
        /// an outage that only just ended name their own.
        /// </summary>
        private static readonly DateTime LongAfter = Start.AddDays(1);

        /// <summary>
        /// What the Hosts page's Last downtime column asks for once an outage is over: the outage
        /// in the middle half of the chart, with a quarter of the range either side of it as
        /// context.
        /// </summary>
        [Test]
        public void Around_PutsTheStretchInTheMiddleOfAPeriodTwiceAsWide()
        {
            var period = Around(Start, Start.AddMinutes(20));

            Assert.Multiple(() =>
            {
                Assert.That(period.StartUtc, Is.EqualTo(Start.AddMinutes(-10)));
                Assert.That(period.EndUtc, Is.EqualTo(Start.AddMinutes(30)));
            });
        }

        /// <summary>
        /// A blip of a few seconds doubled is still a few seconds. It is widened about its own
        /// middle instead, so it stays centred but arrives at a window with pings either side of it.
        /// </summary>
        [Test]
        public void Around_WidensAStretchTooShortToRead()
        {
            var period = Around(Start, Start.AddSeconds(2));

            Assert.Multiple(() =>
            {
                Assert.That(period.EndUtc - period.StartUtc, Is.EqualTo(TimeSpan.FromMinutes(1)));
                Assert.That(period.StartUtc, Is.EqualTo(Start.AddSeconds(-29)));
            });
        }

        /// <summary>
        /// A clock that stepped backwards over the outage measures it as ending before it began.
        /// The period still has to come out the right way round, or the chart is asked to draw
        /// something it cannot.
        /// </summary>
        [Test]
        public void Around_OrdersAPeriodBuiltFromABackwardsStretch()
        {
            var period = Around(Start, Start.AddSeconds(-10));

            Assert.Multiple(() =>
            {
                Assert.That(period.EndUtc, Is.GreaterThan(period.StartUtc));
                Assert.That(period.EndUtc - period.StartUtc, Is.EqualTo(TimeSpan.FromMinutes(1)));
            });
        }

        /// <summary>
        /// What the same column asks for while an outage is still running, which is the same rule
        /// with the outage measured to now: the trailing quarter of the range is all time to come,
        /// so the range is cut off at now and the chart left live. What that leaves is a window one
        /// and a half times as long as the outage so far — the outage in the last two thirds of the
        /// chart and what led up to it in the first third.
        /// </summary>
        [Test]
        public void Around_FollowsTheClockOverAStretchStillRunning()
        {
            var now = Start.AddHours(1);

            var opening = GraphOpening.Around(Start, now, now);

            Assert.That(opening, Is.EqualTo(new GraphOpening.Window(TimeSpan.FromMinutes(90))));
        }

        /// <summary>
        /// An outage that only just ended is the same case a little further on: a minute after a
        /// 20 minute outage, nine of the ten minutes held for what followed it are still to come,
        /// so the chart is cut off at now and left live rather than pinned with blank time to come
        /// drawn on it. What is left is the lead-in, the outage, and the minute since.
        /// </summary>
        [Test]
        public void Around_FollowsTheClockWhereWhatFollowedTheOutageIsStillToCome()
        {
            var opening = GraphOpening.Around(Start, Start.AddMinutes(20), Start.AddMinutes(21));

            Assert.That(opening, Is.EqualTo(new GraphOpening.Window(TimeSpan.FromMinutes(31))));
        }

        /// <summary>
        /// The boundary of the rule above: the moment the whole range is past, the chart holds
        /// still on it.
        /// </summary>
        [Test]
        public void Around_HoldsStillOnceWhatFollowedTheOutageHasAllHappened()
        {
            var opening = GraphOpening.Around(Start, Start.AddMinutes(20), Start.AddMinutes(30));

            Assert.That(
                opening,
                Is.EqualTo(new GraphOpening.Period(Start.AddMinutes(-10), Start.AddMinutes(30))));
        }

        /// <summary>
        /// A blip that just ended is cut back to almost nothing, and what is left still has to be
        /// wide enough to read — the same floor the period it would otherwise have been gets.
        /// </summary>
        [Test]
        public void Around_WidensAWindowCutBackTooNarrowToRead()
        {
            var opening = GraphOpening.Around(Start, Start.AddSeconds(2), Start.AddSeconds(2));

            Assert.That(opening, Is.EqualTo(new GraphOpening.Window(TimeSpan.FromMinutes(1))));
        }

        /// <summary>
        /// A host that has been down for years is not a reason to ask the chart for a window of
        /// years, and the width has to stay one that "now minus it" is an instant the calendar has.
        /// </summary>
        [Test]
        public void Around_CapsAStretchLongerThanTheChartWillDraw()
        {
            var now = Start.AddDays(4000);

            var opening = GraphOpening.Around(Start, now, now);

            Assert.That(opening, Is.EqualTo(new GraphOpening.Window(TimeSpan.FromDays(365))));
        }

        /// <summary>
        /// The address an opening is written into is the whole of what it takes to read it back,
        /// which is what makes a link to a particular outage worth sending to someone.
        /// </summary>
        [Test]
        public void QueryString_IsReadBackByParse()
        {
            var period = Around(Start, Start.AddMinutes(20));
            var window = GraphOpening.Around(Start, Start.AddHours(1), Start.AddHours(1));

            Assert.Multiple(() =>
            {
                Assert.That(period.QueryString, Is.EqualTo("from=2026-07-31T11:50:00Z&to=2026-07-31T12:30:00Z"));
                Assert.That(
                    GraphOpening.Parse("2026-07-31T11:50:00Z", "2026-07-31T12:30:00Z", null),
                    Is.EqualTo(period));

                Assert.That(window.QueryString, Is.EqualTo("window=5400"));
                Assert.That(GraphOpening.Parse(null, null, "5400"), Is.EqualTo(window));
            });
        }

        [Test]
        public void Parse_ReadsBothEndsOfAPeriodAsUtc()
        {
            var parsed = GraphOpening.Parse("2026-07-31T11:50:00Z", "2026-07-31T12:30:00", null);

            Assert.Multiple(() =>
            {
                // The second end carries no zone, and is read as UTC rather than as the local time
                // of whichever machine the link was opened against.
                Assert.That(
                    parsed,
                    Is.EqualTo(new GraphOpening.Period(Start.AddMinutes(-10), Start.AddMinutes(30))));
                Assert.That(((GraphOpening.Period)parsed!).StartUtc.Kind, Is.EqualTo(DateTimeKind.Utc));
                Assert.That(((GraphOpening.Period)parsed).EndUtc.Kind, Is.EqualTo(DateTimeKind.Utc));
            });
        }

        /// <summary>
        /// A period may end as late as <see cref="GraphOpening.LatestEnd"/>, the last whole
        /// millisecond there is, and no later.
        /// </summary>
        [Test]
        public void Parse_TakesAPeriodEndingAtTheLatestEnd()
        {
            var parsed = GraphOpening.Parse("9999-12-31T23:59:59.998Z", "9999-12-31T23:59:59.999Z", null);

            Assert.That(parsed, Is.EqualTo(new GraphOpening.Period(GraphOpening.LatestEnd.AddMilliseconds(-1), GraphOpening.LatestEnd)));
        }

        /// <summary>
        /// An address carrying both says two things at once, and the one with instants in it is the
        /// more particular of them.
        /// </summary>
        [Test]
        public void Parse_PrefersThePeriodWhereAnAddressCarriesBoth()
        {
            var parsed = GraphOpening.Parse("2026-07-31T11:50:00Z", "2026-07-31T12:30:00Z", "5400");

            Assert.That(parsed, Is.InstanceOf<GraphOpening.Period>());
        }

        /// <summary>
        /// A hand-typed or truncated address leaves the reader looking at a live chart rather than
        /// at an error page, so anything that is neither two readable instants in order nor a width
        /// the chart will draw is no opening at all.
        /// </summary>
        [TestCase(null, null, null, TestName = "Parse_IgnoresAnOpeningItCannotUse(nothing at all)")]
        [TestCase("2026-07-31T11:50:00Z", null, null, TestName = "Parse_IgnoresAnOpeningItCannotUse(one end only)")]
        [TestCase("yesterday", "2026-07-31T12:30:00Z", null, TestName = "Parse_IgnoresAnOpeningItCannotUse(not a time)")]
        [TestCase("2026-07-31T12:30:00Z", "2026-07-31T11:50:00Z", null, TestName = "Parse_IgnoresAnOpeningItCannotUse(backwards)")]
        [TestCase("2026-07-31T12:30:00Z", "2026-07-31T12:30:00Z", null, TestName = "Parse_IgnoresAnOpeningItCannotUse(no width)")]
        [TestCase("9999-12-31T23:59:59.9995Z", "9999-12-31T23:59:59.9999999Z", null, TestName = "Parse_IgnoresAnOpeningItCannotUse(inside the last millisecond there is)")]
        [TestCase("2026-07-31T11:50:00Z", "9999-12-31T23:59:59.9999999Z", null, TestName = "Parse_IgnoresAnOpeningItCannotUse(ending inside the last millisecond there is)")]
        [TestCase(null, null, "an hour", TestName = "Parse_IgnoresAnOpeningItCannotUse(not a width)")]
        [TestCase(null, null, "0", TestName = "Parse_IgnoresAnOpeningItCannotUse(no time at all)")]
        [TestCase(null, null, "-5400", TestName = "Parse_IgnoresAnOpeningItCannotUse(backwards width)")]
        [TestCase(null, null, "999999999999999999999", TestName = "Parse_IgnoresAnOpeningItCannotUse(more time than there is)")]
        [TestCase(null, null, "31536001", TestName = "Parse_IgnoresAnOpeningItCannotUse(wider than the cap)")]
        public void Parse_IgnoresAnOpeningItCannotUse(string? start, string? end, string? window)
        {
            Assert.That(GraphOpening.Parse(start, end, window), Is.Null);
        }

        /// <summary>
        /// The other end of the same guard: a width this narrow is read rather than refused, and
        /// comes back as the narrowest the chart draws.
        /// </summary>
        [Test]
        public void Parse_WidensAWindowTooNarrowToRead()
        {
            Assert.That(GraphOpening.Parse(null, null, "2"), Is.EqualTo(new GraphOpening.Window(TimeSpan.FromMinutes(1))));
        }

        /// <summary>
        /// Zooming a live chart keeps it live, about the end it has: the newest pings stay on
        /// screen whichever way it goes.
        /// </summary>
        [Test]
        public void Zoom_ScalesAWindowAndLeavesItFollowingTheClock()
        {
            var hour = new GraphOpening.Window(TimeSpan.FromHours(1));

            Assert.Multiple(() =>
            {
                Assert.That(hour.Zoom(0.5, LongAfter), Is.EqualTo(new GraphOpening.Window(TimeSpan.FromMinutes(30))));
                Assert.That(hour.Zoom(2, LongAfter), Is.EqualTo(new GraphOpening.Window(TimeSpan.FromHours(2))));
            });
        }

        /// <summary>A period is scaled about its middle, so what the reader was looking at stays put.</summary>
        [Test]
        public void Zoom_ScalesAPeriodAboutItsMiddle()
        {
            var period = new GraphOpening.Period(Start, Start.AddHours(1));

            Assert.Multiple(() =>
            {
                Assert.That(
                    period.Zoom(0.5, LongAfter),
                    Is.EqualTo(new GraphOpening.Period(Start.AddMinutes(15), Start.AddMinutes(45))));
                Assert.That(
                    period.Zoom(2, LongAfter),
                    Is.EqualTo(new GraphOpening.Period(Start.AddMinutes(-30), Start.AddMinutes(90))));
            });
        }

        /// <summary>
        /// Zooming out on a period near the present would reach past it, into time with nothing to
        /// draw, or stop just short of it. It slides to end at now instead, at the full new width,
        /// and follows the clock from there; just short is within a tenth of the new width.
        /// </summary>
        [Test]
        public void Zoom_FollowsTheClockOnceZoomingOutComesNearNow()
        {
            var period = new GraphOpening.Period(Start, Start.AddHours(1));

            Assert.Multiple(() =>
            {
                Assert.That(
                    period.Zoom(2, Start.AddMinutes(80)),
                    Is.EqualTo(new GraphOpening.Window(TimeSpan.FromHours(2))));

                // The boundary: the zoomed period would end at 90 minutes, and two hours wide, a
                // tenth of it is the twelve minutes to 102.
                Assert.That(
                    period.Zoom(2, Start.AddMinutes(102)),
                    Is.EqualTo(new GraphOpening.Window(TimeSpan.FromHours(2))));
                Assert.That(
                    period.Zoom(2, Start.AddMinutes(102).AddTicks(1)),
                    Is.EqualTo(new GraphOpening.Period(Start.AddMinutes(-30), Start.AddMinutes(90))));
            });
        }

        /// <summary>
        /// Zooming stops at the widths the chart draws, and an opening already at the limit comes
        /// back as it is, which is what disables the button.
        /// </summary>
        [Test]
        public void Zoom_StopsAtTheWidthsTheChartDraws()
        {
            var narrowest = new GraphOpening.Window(TimeSpan.FromMinutes(1));
            var widest = new GraphOpening.Window(TimeSpan.FromDays(365));

            Assert.Multiple(() =>
            {
                Assert.That(
                    new GraphOpening.Window(TimeSpan.FromSeconds(90)).Zoom(0.5, LongAfter),
                    Is.EqualTo(narrowest));
                Assert.That(narrowest.Zoom(0.5, LongAfter), Is.EqualTo(narrowest));
                Assert.That(
                    new GraphOpening.Window(TimeSpan.FromDays(300)).Zoom(2, LongAfter),
                    Is.EqualTo(widest));
                Assert.That(widest.Zoom(2, LongAfter), Is.EqualTo(widest));
            });
        }

        /// <summary>
        /// A range already outside those widths — a few seconds dragged out of the chart, or a
        /// period of years from an address — is never moved the wrong way: zooming in does not
        /// widen it, nor zooming out narrow it.
        /// </summary>
        [Test]
        public void Zoom_NeverGoesTheWrongWayFromOutsideTheWidthsTheChartDraws()
        {
            var seconds = new GraphOpening.Period(Start, Start.AddSeconds(20));
            var years = new GraphOpening.Period(Start.AddDays(-2000), Start.AddDays(-1200));

            Assert.Multiple(() =>
            {
                Assert.That(seconds.Zoom(0.5, LongAfter), Is.EqualTo(seconds));
                Assert.That(years.Zoom(2, LongAfter), Is.EqualTo(years));
            });
        }

        /// <summary>
        /// Periods an address can ask for at either end of the calendar, which working the new
        /// ends out before comparing them would take off it.
        /// </summary>
        [Test]
        public void Zoom_StaysOnTheCalendar()
        {
            var first = new GraphOpening.Period(DateTime.MinValue, DateTime.MinValue.AddMinutes(10));
            var last = new GraphOpening.Period(GraphOpening.LatestEnd.AddMinutes(-10), GraphOpening.LatestEnd);

            Assert.Multiple(() =>
            {
                Assert.That(first.Zoom(2, LongAfter), Is.EqualTo(first));
                Assert.That(last.Zoom(2, LongAfter), Is.EqualTo(new GraphOpening.Window(TimeSpan.FromMinutes(20))));
            });
        }

        /// <summary>
        /// A time-window button sets a live chart to that width, still following the clock.
        /// </summary>
        [Test]
        public void Resize_SetsAWindowsWidthAndLeavesItFollowingTheClock()
        {
            var hour = new GraphOpening.Window(TimeSpan.FromHours(1));

            Assert.Multiple(() =>
            {
                Assert.That(
                    hour.Resize(TimeSpan.FromMinutes(15), LongAfter),
                    Is.EqualTo(new GraphOpening.Window(TimeSpan.FromMinutes(15))));
                Assert.That(
                    hour.Resize(TimeSpan.FromDays(7), LongAfter),
                    Is.EqualTo(new GraphOpening.Window(TimeSpan.FromDays(7))));
            });
        }

        /// <summary>
        /// On a period well in the past a time-window button changes the width about its middle,
        /// narrower or wider, and leaves the chart held still there rather than taking it to now.
        /// </summary>
        [Test]
        public void Resize_ScalesAPeriodAboutItsMiddleAndKeepsItPinned()
        {
            var period = new GraphOpening.Period(Start, Start.AddHours(2));

            Assert.Multiple(() =>
            {
                Assert.That(
                    period.Resize(TimeSpan.FromMinutes(15), LongAfter),
                    Is.EqualTo(new GraphOpening.Period(Start.AddMinutes(52.5), Start.AddMinutes(67.5))));
                Assert.That(
                    period.Resize(TimeSpan.FromHours(6), LongAfter),
                    Is.EqualTo(new GraphOpening.Period(Start.AddHours(-2), Start.AddHours(4))));
            });
        }

        /// <summary>
        /// Where the new width brings a period near enough to now it follows the clock at that
        /// width, as zooming out does, by the same tenth of the new width.
        /// </summary>
        [Test]
        public void Resize_FollowsTheClockOnceTheWidthComesNearNow()
        {
            var period = new GraphOpening.Period(Start, Start.AddHours(2));

            Assert.Multiple(() =>
            {
                // Six hours about the middle would end at four; a tenth of six is 36 minutes.
                Assert.That(
                    period.Resize(TimeSpan.FromHours(6), Start.AddHours(4).AddMinutes(36)),
                    Is.EqualTo(new GraphOpening.Window(TimeSpan.FromHours(6))));
                Assert.That(
                    period.Resize(TimeSpan.FromHours(6), Start.AddHours(4).AddMinutes(36).AddTicks(1)),
                    Is.EqualTo(new GraphOpening.Period(Start.AddHours(-2), Start.AddHours(4))));
            });
        }

        /// <summary>
        /// Moving a live chart back pins it: what it shows is now a stretch of the past, the same
        /// width as before.
        /// </summary>
        [Test]
        public void Pan_BackPinsAWindow()
        {
            var opening = new GraphOpening.Window(TimeSpan.FromHours(1)).Pan(TimeSpan.FromMinutes(-10), LongAfter);

            Assert.That(
                opening,
                Is.EqualTo(new GraphOpening.Period(LongAfter.AddMinutes(-70), LongAfter.AddMinutes(-10))));
        }

        /// <summary>A live chart already ends at now, so there is no later to move it to.</summary>
        [Test]
        public void Pan_LeavesAWindowWhereItIsGoingLater()
        {
            var window = new GraphOpening.Window(TimeSpan.FromHours(1));

            Assert.That(window.Pan(TimeSpan.FromMinutes(10), LongAfter), Is.EqualTo(window));
        }

        /// <summary>
        /// A period moves either way at its own width, which is kept rather than clamped: a narrow
        /// range dragged out of the chart is moved, not widened.
        /// </summary>
        [Test]
        public void Pan_MovesAPeriodEitherWay()
        {
            var period = new GraphOpening.Period(Start, Start.AddSeconds(20));

            Assert.Multiple(() =>
            {
                Assert.That(
                    period.Pan(TimeSpan.FromSeconds(-10), LongAfter),
                    Is.EqualTo(new GraphOpening.Period(Start.AddSeconds(-10), Start.AddSeconds(10))));
                Assert.That(
                    period.Pan(TimeSpan.FromSeconds(10), LongAfter),
                    Is.EqualTo(new GraphOpening.Period(Start.AddSeconds(10), Start.AddSeconds(30))));
            });
        }

        /// <summary>
        /// Moving a period on to within a tenth of its width of now, or past it, picks the clock
        /// back up at the period's width, rather than pinning a chart with time still to come on
        /// it, or one just short of the present.
        /// </summary>
        [Test]
        public void Pan_FollowsTheClockOnceMovingLaterComesNearNow()
        {
            var period = new GraphOpening.Period(Start, Start.AddHours(1));
            var shift = TimeSpan.FromMinutes(30);

            Assert.Multiple(() =>
            {
                Assert.That(period.Pan(shift, Start.AddMinutes(80)), Is.EqualTo(new GraphOpening.Window(TimeSpan.FromHours(1))));

                // The boundary: the moved period would end at 90 minutes, and a tenth of its hour
                // is the six minutes to 96.
                Assert.That(period.Pan(shift, Start.AddMinutes(96)), Is.EqualTo(new GraphOpening.Window(TimeSpan.FromHours(1))));
                Assert.That(
                    period.Pan(shift, Start.AddMinutes(96).AddTicks(1)),
                    Is.EqualTo(new GraphOpening.Period(Start.AddMinutes(30), Start.AddMinutes(90))));
            });
        }

        /// <summary>
        /// A drag back and a drag on by the same distance a minute later, spent reading what the
        /// first showed. The clock has moved on by then, so the second falls a minute short of
        /// now; it has to land back on a live chart all the same, not on one pinned a minute
        /// behind it.
        /// </summary>
        [Test]
        public void Pan_ComesBackToAFollowingChartAfterAMinuteInThePast()
        {
            var window = new GraphOpening.Window(TimeSpan.FromMinutes(15));

            var back = window.Pan(TimeSpan.FromMinutes(-5), LongAfter);
            var forward = back.Pan(TimeSpan.FromMinutes(5), LongAfter.AddMinutes(1));

            Assert.Multiple(() =>
            {
                Assert.That(back, Is.InstanceOf<GraphOpening.Period>());
                Assert.That(forward, Is.EqualTo(window));
            });
        }

        /// <summary>
        /// Moving back is never taken the rest of the way to now, however near it stops: a live
        /// chart already ends at now, so a short drag into the past would otherwise do nothing.
        /// The same goes for a period just short of now moved a little further back.
        /// </summary>
        [Test]
        public void Pan_BackPinsTheChartHoweverNearNowItStops()
        {
            var window = new GraphOpening.Window(TimeSpan.FromHours(1));
            var nearNow = new GraphOpening.Period(LongAfter.AddMinutes(-61), LongAfter.AddMinutes(-1));

            Assert.Multiple(() =>
            {
                Assert.That(
                    window.Pan(TimeSpan.FromSeconds(-30), LongAfter),
                    Is.EqualTo(new GraphOpening.Period(LongAfter.AddMinutes(-60.5), LongAfter.AddSeconds(-30))));
                Assert.That(
                    nearNow.Pan(TimeSpan.FromMinutes(-1), LongAfter),
                    Is.EqualTo(new GraphOpening.Period(LongAfter.AddMinutes(-62), LongAfter.AddMinutes(-2))));
            });
        }

        /// <summary>
        /// What Resume live puts the chart on: the period's own width ending at now, however
        /// narrow a drag picked it out, and a window as it is.
        /// </summary>
        [Test]
        public void FollowingTheClock_KeepsTheWidthOnScreen()
        {
            var window = new GraphOpening.Window(TimeSpan.FromMinutes(15));

            Assert.Multiple(() =>
            {
                Assert.That(
                    new GraphOpening.Period(Start, Start.AddHours(2)).FollowingTheClock,
                    Is.EqualTo(new GraphOpening.Window(TimeSpan.FromHours(2))));
                Assert.That(
                    new GraphOpening.Period(Start, Start.AddSeconds(20)).FollowingTheClock,
                    Is.EqualTo(new GraphOpening.Window(TimeSpan.FromSeconds(20))));
                Assert.That(window.FollowingTheClock, Is.SameAs(window));
            });
        }

        /// <summary>
        /// A period wider than the chart draws, which an address can ask for, follows the clock at
        /// the widest it does, so that now minus the width is still on the calendar.
        /// </summary>
        [Test]
        public void FollowingTheClock_CapsAPeriodWiderThanTheChartDraws()
        {
            var ages = new GraphOpening.Period(DateTime.MinValue, Start);

            Assert.That(ages.FollowingTheClock, Is.EqualTo(new GraphOpening.Window(TimeSpan.FromDays(365))));
        }

        /// <summary>The calendar's ends, as for <see cref="Zoom_StaysOnTheCalendar"/>.</summary>
        [Test]
        public void Pan_StaysOnTheCalendar()
        {
            var first = new GraphOpening.Period(DateTime.MinValue.AddMinutes(1), DateTime.MinValue.AddMinutes(11));
            var last = new GraphOpening.Period(GraphOpening.LatestEnd.AddMinutes(-10), GraphOpening.LatestEnd);

            Assert.Multiple(() =>
            {
                Assert.That(first.Pan(TimeSpan.FromMinutes(-5), LongAfter), Is.EqualTo(first));
                Assert.That(last.Pan(TimeSpan.FromMinutes(5), LongAfter), Is.EqualTo(new GraphOpening.Window(TimeSpan.FromMinutes(10))));
            });
        }

        /// <summary>
        /// An outage read from <see cref="LongAfter"/>, which is late enough that the chart it asks
        /// for is all in the past and so comes back as a period every time.
        /// </summary>
        private static GraphOpening.Period Around(DateTime startUtc, DateTime endUtc) =>
            (GraphOpening.Period)GraphOpening.Around(startUtc, endUtc, LongAfter);
    }
}
