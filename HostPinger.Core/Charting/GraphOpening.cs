using System.Globalization;

namespace HostPinger.Core.Charting
{
    /// <summary>
    /// What an address asks the graph to open on, and the form it travels in one. The chart has two
    /// states and this has a case for each: a <see cref="Period"/> is a fixed stretch of the past,
    /// which it holds still on the way it does on one dragged out of it, and a
    /// <see cref="Window"/> is a width ending at now, which it goes on following the clock over.
    /// </summary>
    public abstract record GraphOpening
    {
        /// <summary>
        /// The address's names for the two ends of a period, and for the width of a window. Held
        /// here rather than on the page that reads them because the page that writes them is a
        /// different one, and a link only works while the two agree.
        /// </summary>
        public const string StartQuery = "from";

        /// <summary>The far end of a period; see <see cref="StartQuery"/>.</summary>
        public const string EndQuery = "to";

        /// <summary>The width of a window, in whole seconds; see <see cref="StartQuery"/>.</summary>
        public const string WindowQuery = "window";

        /// <summary>
        /// How each end of a period is written: UTC, to the second, in the shape ISO 8601 gives it.
        /// Absolute rather than relative so that a link goes on meaning the same stretch of time
        /// however long it is kept, and UTC so that it means the same one wherever it is opened.
        /// Seconds are as fine as it gets — what a link carries is a window on a chart, not a
        /// measurement — and every character it can produce is one a query string carries as it
        /// stands, so the address stays readable.
        /// </summary>
        private const string InstantFormat = "yyyy-MM-dd'T'HH:mm:ss'Z'";

        /// <summary>
        /// The narrowest opening this will build. A stretch of a few seconds scaled up is still a
        /// few seconds, which is a window with barely a ping in it; this is the point below which
        /// the reader is better served by a little more time than by the exact proportions. It also
        /// covers a stretch that measures as nothing, or as less than nothing where a clock stepped
        /// backwards over it, which would otherwise ask the chart to draw a range with no width.
        /// </summary>
        private static readonly TimeSpan MinimumWidth = TimeSpan.FromMinutes(1);

        /// <summary>
        /// The widest. Past a year the chart is a line with a year of history averaged into it,
        /// which is not something anyone is reading; the cap is also what keeps "now minus the
        /// width" an instant the calendar has, whatever an address asks for.
        /// </summary>
        private static readonly TimeSpan MaximumWidth = TimeSpan.FromDays(365);

        /// <summary>Closes the hierarchy to the two cases below.</summary>
        private GraphOpening()
        {
        }

        /// <summary>The opening as a query string, ready to hang off a graph address.</summary>
        public abstract string QueryString { get; }

        /// <summary>
        /// The opening for a stretch of downtime, one rule for every stretch: a range twice as
        /// wide as it with it in the middle, so that it fills the middle half of the chart and a
        /// quarter of the width stands either side of it as what led up to it and what followed.
        /// </summary>
        /// <remarks>
        /// The trailing quarter can reach past now — always, for a stretch still running and so
        /// measured to now, and briefly for one that only just ended — and the time past now has
        /// nothing in it to draw. Rather than pin the chart with blank time to come on it, the
        /// range is cut off at now and handed back as a <see cref="Window"/>, so the chart follows
        /// the clock and what follows the stretch arrives on screen as it happens. That leaves a
        /// stretch measured to now filling the last two thirds of the window and its lead-up the
        /// first third, as the running case of this rule rather than a rule of its own; only a
        /// stretch whose range is wholly past opens centred and held still, as a
        /// <see cref="Period"/>.
        /// </remarks>
        /// <param name="startUtc">The start of the stretch.</param>
        /// <param name="endUtc">Its end: when it recovered, or now for one still running.</param>
        /// <param name="nowUtc">The present, which is as far as the chart has anything to draw.</param>
        public static GraphOpening Around(DateTime startUtc, DateTime endUtc, DateTime nowUtc)
        {
            var width = endUtc - startUtc;
            var context = width > TimeSpan.Zero ? width / 2 : TimeSpan.Zero;
            var rangeStart = startUtc - context;
            var rangeEnd = endUtc + context;

            var shortfall = MinimumWidth - (rangeEnd - rangeStart);
            if (shortfall > TimeSpan.Zero)
            {
                rangeStart -= shortfall / 2;
                rangeEnd += shortfall / 2;
            }

            return rangeEnd > nowUtc
                ? new Window(Clamp(nowUtc - rangeStart))
                : new Period(rangeStart, rangeEnd);
        }

        /// <summary>
        /// The same chart <paramref name="factor"/> times as wide, so a half zooms in and a two zooms
        /// out. A window is scaled about the one end it has, now, so the newest pings stay on screen
        /// and it goes on following the clock either way. A period keeps its middle where it was,
        /// unless scaling it out brings it near enough to now (see <see cref="NearNow"/>); it is
        /// then slid to end at now and handed back as a window, because the time past now has
        /// nothing to draw and a chart held still at the present would only fall behind it.
        /// </summary>
        /// <remarks>
        /// The result stays between the widths the chart will draw, and never goes the wrong way:
        /// zooming in on a range already narrower than the narrowest opening, which a drag across
        /// the chart can pick out, leaves it as it is rather than widening it, as zooming out on a
        /// period wider than the widest, which an address can ask for, does rather than narrowing
        /// it. So an opening that cannot go any further comes back equal to itself, which is how
        /// the page knows to disable the button that asked.
        /// </remarks>
        /// <param name="factor">How many times as wide; above zero.</param>
        /// <param name="nowUtc">The present, which is where a window ends.</param>
        public GraphOpening Zoom(double factor, DateTime nowUtc)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(factor);

            var width = RangeWidth;
            var scaled = Clamp(width * factor);
            return ScaledTo(factor < 1 ? Min(scaled, width) : Max(scaled, width), nowUtc);
        }

        /// <summary>
        /// The same chart at <paramref name="width"/>, by the rule <see cref="Zoom"/> follows: what
        /// a time-window button puts it on. A window takes the width and goes on following the
        /// clock; a period takes it about its middle, and follows the clock only where that brings
        /// it near enough to now (see <see cref="NearNow"/>), so a button pressed on a stretch of the
        /// past changes how much of it is on screen and leaves the chart held still on it.
        /// </summary>
        /// <param name="width">How much time the chart is to cover, kept within the widths it draws.</param>
        /// <param name="nowUtc">The present, which is where a window ends.</param>
        public GraphOpening Resize(TimeSpan width, DateTime nowUtc) => ScaledTo(Clamp(width), nowUtc);

        private GraphOpening ScaledTo(TimeSpan scaled, DateTime nowUtc)
        {
            switch (this)
            {
                case Window:
                    return new Window(scaled);

                case Period period:
                    // Measured against now and the calendar's ends rather than by working out the
                    // new ends first, which an address's period at either end of the calendar would
                    // take past it.
                    var middle = period.StartUtc + RangeWidth / 2;
                    if (NearNow(nowUtc - middle - (scaled - scaled / 2), scaled))
                    {
                        return new Window(scaled);
                    }

                    if (middle - DateTime.MinValue < scaled / 2)
                    {
                        return this;
                    }

                    var start = middle - scaled / 2;
                    return new Period(start, start + scaled);

                default:
                    throw new InvalidOperationException($"Unknown opening {this}.");
            }
        }

        /// <summary>
        /// The same width of chart slid along the time axis by <paramref name="shift"/>: back into
        /// the past for a negative one, on towards now for a positive one. Sliding a window back
        /// pins it, since what it then shows is a stretch of the past; sliding a period on near
        /// enough to now (see <see cref="NearNow"/>) picks the clock up again, as a window of its
        /// width.
        /// </summary>
        /// <remarks>
        /// <para>
        /// Only a slide on towards now is taken as far as now when it stops near it. A slide back
        /// pins the chart wherever it stops, however close to now that is: a live chart already
        /// ends at now, so were a short slide back taken the rest of the way, it would land where
        /// it started, and a small drag into the past would do nothing at all.
        /// </para>
        /// <para>
        /// A window cannot go on past now, and a period cannot go back past the start of the
        /// calendar; either comes back equal to itself, as <see cref="Zoom"/> does where it cannot
        /// go any further. The width is kept as it is rather than clamped, so that sliding a narrow
        /// range dragged out of the chart moves it without also widening it.
        /// </para>
        /// </remarks>
        /// <param name="shift">How far, and which way.</param>
        /// <param name="nowUtc">The present, which is where a window ends.</param>
        public GraphOpening Pan(TimeSpan shift, DateTime nowUtc)
        {
            var width = RangeWidth;
            var start = Start(nowUtc);
            var end = start + width;
            if (shift < TimeSpan.Zero && start - DateTime.MinValue < -shift)
            {
                return this;
            }

            // Compared before it is added for the same reason as in Zoom: a period from an address
            // can end close enough to the calendar's end that sliding it on would run off it.
            var gap = nowUtc - end - shift;
            var followsTheClock = shift > TimeSpan.Zero ? NearNow(gap, width) : gap <= TimeSpan.Zero;
            return followsTheClock
                ? this as Window ?? new Window(width)
                : new Period(start + shift, end + shift);
        }

        /// <summary>
        /// The chart at the width it is, following the clock: what Resume live puts it on, so that
        /// leaving a period keeps the range the reader picked and only brings it up to now. A
        /// window already is one. A period keeps its width as it is, however narrow a drag picked
        /// it out, except that one wider than the widest the chart draws, which only an address
        /// can ask for, is cut back to it, since "now minus the width" has to be on the calendar.
        /// </summary>
        public Window FollowingTheClock => this as Window ?? new Window(Min(RangeWidth, MaximumWidth));

        /// <summary>
        /// Whether a range <paramref name="width"/> wide that a zoom out or a slide on towards now
        /// left ending <paramref name="gap"/> before now (or after it, for a negative gap) is near
        /// enough to the present to follow the clock instead: within a tenth of its width, the
        /// same for both. Exactly reaching now would not do, because the clock moves on while the
        /// reader looks at the chart: a drag back and a drag on by the same distance a minute
        /// later, or a zoom out from a range just behind the present, would leave the chart pinned
        /// that far behind it, with no way to close the gap but Resume live or a drag past the
        /// edge. A tenth covers that and still leaves a range ending a little further back, which
        /// the reader can see they stopped short of now, pinned where they put it.
        /// </summary>
        private static bool NearNow(TimeSpan gap, TimeSpan width) => gap <= width / 10;

        private TimeSpan RangeWidth => this switch
        {
            Period period => period.EndUtc - period.StartUtc,
            Window window => window.Width,
            _ => throw new InvalidOperationException($"Unknown opening {this}."),
        };

        private DateTime Start(DateTime nowUtc) => this switch
        {
            Period period => period.StartUtc,
            Window window => nowUtc - window.Width,
            _ => throw new InvalidOperationException($"Unknown opening {this}."),
        };

        private static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;

        private static TimeSpan Max(TimeSpan a, TimeSpan b) => a > b ? a : b;

        /// <summary>
        /// Reads an opening back out of an address, preferring a period where one is spelled out.
        /// Total on purpose, like <see cref="Data.HostSort.Parse"/> — a hand-typed or truncated
        /// query string leaves the reader looking at a chart rather than at an error page — so
        /// anything that is neither two readable instants in order nor a width the chart will draw
        /// comes back null, and the caller opens on whatever it would have opened on anyway. So does
        /// a period ending after <see cref="LatestEnd"/>, which no read could take.
        /// </summary>
        /// <param name="start">The <c>from</c> parameter.</param>
        /// <param name="end">The <c>to</c> parameter.</param>
        /// <param name="window">The <c>window</c> parameter.</param>
        /// <summary>
        /// The latest a period can end: the start of DateTime's last whole millisecond. The times
        /// are stored to the millisecond, and a read rounds a range's start up to one
        /// (<see cref="Data.StoredTime.Ceiling"/>); inside DateTime's last millisecond, which is not
        /// a whole one, that would be past <see cref="DateTime.MaxValue"/>, and the read would throw.
        /// </summary>
        public static readonly DateTime LatestEnd = Data.StoredTime.Truncate(DateTime.MaxValue);

        public static GraphOpening? Parse(string? start, string? end, string? window)
        {
            if (TryParseInstant(start, out var startUtc)
                && TryParseInstant(end, out var endUtc)
                && endUtc > startUtc
                && endUtc <= LatestEnd)
            {
                return new Period(startUtc, endUtc);
            }

            // Whole seconds and nothing else: a sign or a decimal point is not a width, and a
            // number of them past the cap above is not one this draws.
            return long.TryParse(window, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
                && seconds > 0
                && seconds <= (long)MaximumWidth.TotalSeconds
                    ? new Window(Clamp(TimeSpan.FromSeconds(seconds)))
                    : null;
        }

        private static TimeSpan Clamp(TimeSpan width) =>
            TimeSpan.FromTicks(Math.Clamp(width.Ticks, MinimumWidth.Ticks, MaximumWidth.Ticks));

        private static string Format(DateTime instantUtc) =>
            instantUtc.ToString(InstantFormat, CultureInfo.InvariantCulture);

        /// <summary>
        /// One end of a period, as UTC. An address written by <see cref="Period.QueryString"/> says
        /// so with its Z, and one typed by hand may not say anything at all; a time with no zone on
        /// it is read as UTC rather than as the server's local time, since UTC is the only reading
        /// that does not depend on which machine the link is opened against.
        /// </summary>
        private static bool TryParseInstant(string? value, out DateTime instantUtc) =>
            DateTime.TryParse(
                value,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out instantUtc);

        /// <summary>
        /// A fixed stretch of the past. Two absolute instants rather than a width, because the
        /// point of one is that it stays where it was put while the clock moves on.
        /// </summary>
        /// <param name="StartUtc">The oldest instant on the chart.</param>
        /// <param name="EndUtc">The newest.</param>
        public sealed record Period(DateTime StartUtc, DateTime EndUtc) : GraphOpening
        {
            /// <inheritdoc />
            public override string QueryString =>
                $"{StartQuery}={Format(StartUtc)}&{EndQuery}={Format(EndUtc)}";
        }

        /// <summary>
        /// A width ending at now. The width is all the address fixes: what is inside it moves on
        /// with the clock, which is what makes it worth opening on something that is still going.
        /// </summary>
        /// <param name="Width">How much time the chart covers.</param>
        public sealed record Window(TimeSpan Width) : GraphOpening
        {
            /// <inheritdoc />
            public override string QueryString => $"{WindowQuery}={(long)Width.TotalSeconds}";
        }
    }
}
