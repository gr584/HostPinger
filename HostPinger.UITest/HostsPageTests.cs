using System.Text.RegularExpressions;
using HostPinger.Core.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Playwright;

namespace HostPinger.UITest
{
    /// <summary>
    /// Sorting the hosts table, driven the way a person drives it. What order
    /// <see cref="HostSort"/> puts rows in is settled in HostSortTests; what only a browser can
    /// settle is that a heading is something a click lands on at all, that the order it produces
    /// rides in the address rather than in the circuit, and that the address it leaves behind
    /// brings the same table back.
    /// </summary>
    [Parallelizable(ParallelScope.Self)]
    public class HostsPageTests : BrowserTest
    {
        /// <summary>
        /// A prefix of this fixture's own, so that the rows another test seeds — and any the
        /// application itself has — can be told apart from these three and left out of the order
        /// being asserted on.
        /// </summary>
        private const string Prefix = "sort-";

        /// <summary>
        /// Three hosts whose names and round trips disagree, so that an assertion about one column
        /// cannot pass on the ordering of another: by name they read alpha, bravo, charlie, and by
        /// round trip bravo, charlie, alpha.
        /// </summary>
        private static readonly (string Name, int RoundtripMs)[] Seeded =
        [
            ($"{Prefix}alpha", 5),
            ($"{Prefix}bravo", 500),
            ($"{Prefix}charlie", 50),
        ];

        /// <summary>This fixture's rows, in the order the page has them.</summary>
        private ILocator Names =>
            Page.Locator(".host-row", new PageLocatorOptions { HasText = Prefix }).Locator("td:first-child");

        [Test]
        public async Task Headings_SortTheTableAndCarryTheOrderInTheAddress()
        {
            await SeedAsync();
            await GoAsync();
            await Assertions.Expect(Names).ToHaveTextAsync([$"{Prefix}alpha", $"{Prefix}bravo", $"{Prefix}charlie"]);

            await ClickUntilAsync(Button("Name"), Page.Locator("th[aria-sort='descending']"));

            Assert.Multiple(async () =>
            {
                await Assertions.Expect(Names).ToHaveTextAsync(
                    [$"{Prefix}charlie", $"{Prefix}bravo", $"{Prefix}alpha"]);
                await Assertions.Expect(Page).ToHaveURLAsync(new Regex(@"\?sort=name&dir=desc$"));
            });
        }

        /// <summary>
        /// The hint's sentences are drawn by separate blocks, and the space between two of them
        /// was dropped by the compiler: the tests run locked, so the hint ends with its Unlock
        /// button, which read "outage.Unlock". The whole text is compared, so a lost space fails.
        /// </summary>
        [Test]
        public async Task Hint_SpacesTheUnlockButtonFromTheSentenceBeforeIt()
        {
            await SeedAsync();
            await GoAsync();

            await Assertions.Expect(Page.Locator(".hosts-hint")).ToHaveTextAsync(
                "Click a host to open its ping graph, or its last downtime to open the graph on that outage."
                + " Unlock to add, edit or pause hosts.");
        }

        /// <summary>
        /// A locked page greys its Edit buttons out rather than leaving them out, and one pressed
        /// anyway neither looks pressed nor goes anywhere: Bootstrap takes the pointer away from a disabled button, so without
        /// the page giving it back the click fell through to the row and opened the graph. The
        /// circuit is live first, or nothing would have answered the click either way, and the
        /// page is given a round trip before it is checked, as nothing on screen marks a click
        /// that did nothing.
        /// </summary>
        [Test]
        public async Task Locked_GreysEditOutAndAPressOnItStaysOnThePage()
        {
            await SeedAsync();
            await GoAsync();
            await LiveAsync();
            await PasswordBox.PressAsync("Escape");
            await Assertions.Expect(Overlay).ToBeHiddenAsync();

            var edit = Page.Locator(".host-row", new PageLocatorOptions { HasText = Seeded[0].Name })
                .GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = "Edit", Exact = true });
            await Assertions.Expect(edit).ToBeDisabledAsync();
            await Assertions.Expect(edit).ToHaveClassAsync(new Regex(@"\bbtn-outline-secondary\b"));
            await Assertions.Expect(edit).ToHaveAttributeAsync("title", "Unlock to edit hosts");

            // Held down past Bootstrap's 0.15s transition, it still looks as it does at rest:
            // its pressed style outranks the disabled one, and filled the button in.
            await edit.HoverAsync(new LocatorHoverOptions { Force = true });
            await Page.Mouse.DownAsync();
            await Page.WaitForTimeoutAsync(300);
            Assert.That(await edit.EvaluateAsync<string>("e => getComputedStyle(e).backgroundColor"),
                Is.EqualTo("rgba(0, 0, 0, 0)"), "a press fills the greyed-out button in");
            await Page.Mouse.UpAsync();

            await edit.ClickAsync(new LocatorClickOptions { Force = true });
            await Page.WaitForTimeoutAsync(1000);

            await Assertions.Expect(Page).ToHaveURLAsync($"{BaseUrl}/");
            await Assertions.Expect(Dialog).ToHaveCountAsync(0);
        }

        /// <summary>
        /// The pause switch is greyed out the same way: grey rather than a faded blue while it is
        /// on, and taking the pointer, so that its title, which says what would free it, shows. A
        /// switch that does not take the pointer leaves the cell under it as what the pointer
        /// finds there, which is how the test tells. A press on it moves nothing.
        /// </summary>
        [Test]
        public async Task Locked_GreysThePauseSwitchOutAndAPressOnItMovesNothing()
        {
            await SeedAsync();
            await GoAsync();
            await LiveAsync();
            await PasswordBox.PressAsync("Escape");
            await Assertions.Expect(Overlay).ToBeHiddenAsync();

            var toggle = Page.Locator(".host-row", new PageLocatorOptions { HasText = Seeded[0].Name })
                .GetByRole(AriaRole.Switch);
            await Assertions.Expect(toggle).ToBeDisabledAsync();
            await Assertions.Expect(toggle).ToBeCheckedAsync();
            await Assertions.Expect(toggle).ToHaveAttributeAsync("title", "Unlock to pause or resume monitoring");
            await Assertions.Expect(toggle).ToHaveCSSAsync("background-color", "rgb(108, 117, 125)");
            Assert.That(await toggle.EvaluateAsync<bool>(
                @"e => { const r = e.getBoundingClientRect();
                         return document.elementFromPoint(r.x + r.width / 2, r.y + r.height / 2) === e; }"),
                Is.True, "the switch does not take the pointer, so its title never shows");

            await toggle.ClickAsync(new LocatorClickOptions { Force = true });
            await Page.WaitForTimeoutAsync(1000);

            await Assertions.Expect(toggle).ToBeCheckedAsync();
            await Assertions.Expect(Page).ToHaveURLAsync($"{BaseUrl}/");
        }

        /// <summary>
        /// A click on a heading sorts the rows the page already has and rewrites the address, rather
        /// than navigating to it: a navigation had the server render the whole page again, a
        /// round trip and a prerender for a re-sort. No request carrying the order goes out.
        /// </summary>
        [Test]
        public async Task Headings_SortWithoutAskingTheServer()
        {
            await SeedAsync();
            await GoAsync();
            var requests = new List<string>();
            Page.Request += (_, request) => requests.Add(request.Url);

            await ClickUntilAsync(Button("Name"), Page.Locator("th[aria-sort='descending']"));
            await Assertions.Expect(Page).ToHaveURLAsync(new Regex(@"\?sort=name&dir=desc$"));

            Assert.That(requests.Where(url => url.Contains("sort=", StringComparison.Ordinal)), Is.Empty);
        }

        /// <summary>
        /// The address a sorted table leaves behind is the whole of what it takes to bring that
        /// table back — which is what lets a row be opened and returned from with the sort intact,
        /// and what makes the table worth sending to someone.
        /// </summary>
        [Test]
        public async Task Address_BringsBackTheTableItWasTakenFrom()
        {
            await SeedAsync();

            await GoAsync("/?sort=last-ping&dir=desc");

            // The slowest first, and by round trip rather than by name.
            await Assertions.Expect(Names).ToHaveTextAsync(
                [$"{Prefix}bravo", $"{Prefix}charlie", $"{Prefix}alpha"]);
        }

        /// <summary>
        /// Sorting back to where the page starts takes the query string off again rather than
        /// spelling the default out, so the reader is not left carrying one that says nothing.
        /// </summary>
        [Test]
        public async Task Headings_LeaveThePlainAddressBehindWhenTheOrderIsBackToTheDefault()
        {
            await SeedAsync();
            await GoAsync();

            await ClickUntilAsync(Button("Name"), Page.Locator("th[aria-sort='descending']"));
            await ClickUntilAsync(Button("Name"), Page.Locator("th[aria-sort='ascending']"));

            await Assertions.Expect(Page).ToHaveURLAsync($"{BaseUrl}/");
        }

        /// <summary>
        /// The menu's Hosts link carries no order, so it is the browser that has to remember one:
        /// a table sorted, left for the graph and come back to through the menu is the table that
        /// was left, in the address as well as on screen.
        /// </summary>
        /// <remarks>
        /// Asserted on the live page, not the prerendered one. The navigation is an enhanced one
        /// into the circuit the graph page was using, and the first way of remembering the order —
        /// a redirect from the bare address — had the prerender right and the live page, attached a
        /// beat later, redraw the table in the default order. Asserting before it attached passed.
        /// </remarks>
        [Test]
        public async Task Menu_BringsBackTheOrderLastChosen()
        {
            await SeedAsync();
            await GoAsync();
            await ClickUntilAsync(Button("Last ping"), Page.Locator("th[aria-sort='descending']"));
            await Assertions.Expect(Page).ToHaveURLAsync(new Regex(@"\?sort=last-ping&dir=desc$"));

            // The graph page itself, not only its address: Blazor changes the address before it
            // fetches the page, and a click on Hosts in between cancels the fetch and leaves the
            // live Hosts page as it was, sorted, without ever having gone.
            await MenuLink("Graph").ClickAsync();
            await Assertions.Expect(Page.Locator("h1")).ToHaveTextAsync("Graph");
            await Assertions.Expect(Names).ToHaveCountAsync(0);
            await MenuLink("Hosts").ClickAsync();
            await LiveAsync();

            Assert.Multiple(async () =>
            {
                await Assertions.Expect(Page).ToHaveURLAsync(new Regex(@"\?sort=last-ping&dir=desc$"));
                await Assertions.Expect(Names).ToHaveTextAsync(
                    [$"{Prefix}bravo", $"{Prefix}charlie", $"{Prefix}alpha"]);
            });
        }

        /// <summary>
        /// The bare address opened afresh — typed, bookmarked, a new tab — comes back in the order
        /// last chosen too, by way of a redirect, and the address says so.
        /// </summary>
        [Test]
        public async Task BareAddress_OpensInTheOrderLastChosen()
        {
            await SeedAsync();
            await GoAsync();
            await ClickUntilAsync(Button("Last ping"), Page.Locator("th[aria-sort='descending']"));
            await Assertions.Expect(Page).ToHaveURLAsync(new Regex(@"\?sort=last-ping&dir=desc$"));

            await GoAsync();
            await LiveAsync();

            Assert.Multiple(async () =>
            {
                await Assertions.Expect(Page).ToHaveURLAsync(new Regex(@"\?sort=last-ping&dir=desc$"));
                await Assertions.Expect(Names).ToHaveTextAsync(
                    [$"{Prefix}bravo", $"{Prefix}charlie", $"{Prefix}alpha"]);
            });
        }

        /// <summary>
        /// Sorting back to the default order forgets the one before it, so the bare address is
        /// the default table again rather than a redirect to an order the reader has moved off.
        /// </summary>
        [Test]
        public async Task Headings_ForgetTheRememberedOrderWhenItIsBackToTheDefault()
        {
            await SeedAsync();
            await GoAsync();
            await ClickUntilAsync(Button("Name"), Page.Locator("th[aria-sort='descending']"));
            await ClickUntilAsync(Button("Name"), Page.Locator("th[aria-sort='ascending']"));
            await Assertions.Expect(Page).ToHaveURLAsync($"{BaseUrl}/");

            await GoAsync();
            await LiveAsync();

            Assert.Multiple(async () =>
            {
                await Assertions.Expect(Page).ToHaveURLAsync($"{BaseUrl}/");
                await Assertions.Expect(Names).ToHaveTextAsync(
                    [$"{Prefix}alpha", $"{Prefix}bravo", $"{Prefix}charlie"]);
            });
        }

        /// <summary>
        /// The remembered order stands in only for an address that names none: a link that names
        /// one, sent by someone else or kept from before, is followed as it is.
        /// </summary>
        [Test]
        public async Task Address_WinsOverTheRememberedOrder()
        {
            await SeedAsync();
            await GoAsync();
            await ClickUntilAsync(Button("Last ping"), Page.Locator("th[aria-sort='descending']"));
            await Assertions.Expect(Page).ToHaveURLAsync(new Regex(@"\?sort=last-ping&dir=desc$"));

            await GoAsync("/?sort=name&dir=desc");
            await LiveAsync();

            Assert.Multiple(async () =>
            {
                await Assertions.Expect(Page).ToHaveURLAsync(new Regex(@"\?sort=name&dir=desc$"));
                await Assertions.Expect(Names).ToHaveTextAsync(
                    [$"{Prefix}charlie", $"{Prefix}bravo", $"{Prefix}alpha"]);
            });
        }

        /// <summary>
        /// A row opens its graph by an enhanced navigation, and Blazor tells the circuit the graph's
        /// address before it fetches the graph page, so the Hosts page stays live, and on screen,
        /// under an address that names no order until that page arrives. It used to take the missing
        /// order as the default one and redraw the table in it for as long as the server took over
        /// the graph: a moment usually, but long enough to see on a cold cache.
        /// </summary>
        /// <remarks>
        /// The graph page's request is held, so the moment lasts as long as the test needs it to.
        /// The redraw is the circuit's answer to the new address, which nothing on screen marks
        /// the arrival of, so it is given a round trip before the rows are looked at.
        /// </remarks>
        [Test]
        public async Task Row_KeepsTheOrderOnScreenWhileItsGraphIsFetched()
        {
            await SeedAsync();
            await GoAsync("/?sort=last-ping&dir=desc");
            await LiveAsync();
            await Button(Dialog, "Cancel").ClickAsync();
            await Assertions.Expect(Overlay).ToBeHiddenAsync();
            await Assertions.Expect(Names).ToHaveTextAsync(
                [$"{Prefix}bravo", $"{Prefix}charlie", $"{Prefix}alpha"]);

            var fetched = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await Page.RouteAsync("**/graph/**", async route =>
            {
                fetched.TrySetResult();
                await release.Task;
                await route.ContinueAsync();
            });

            try
            {
                await Names.First.ClickAsync();
                await fetched.Task.WaitAsync(TimeSpan.FromSeconds(10));
                await Page.WaitForTimeoutAsync(1000);

                await Assertions.Expect(Names).ToHaveTextAsync(
                    [$"{Prefix}bravo", $"{Prefix}charlie", $"{Prefix}alpha"]);
            }
            finally
            {
                release.TrySetResult();
            }

            await Assertions.Expect(Page.Locator("h1")).ToHaveTextAsync("Graph");
        }

        /// <summary>
        /// Waits until the page on screen is attached to its circuit, without touching its order:
        /// the hint's Unlock button only opens the overlay once it is. The tests run locked, so the
        /// button is there. The page draws itself as it is the moment it attaches, so the rows are
        /// the live page's by the time the overlay is open.
        /// </summary>
        private Task LiveAsync() => ClickUntilAsync(Button("Unlock"), Overlay);

        private ILocator MenuLink(string name) =>
            Page.Locator("nav").GetByRole(AriaRole.Link, new LocatorGetByRoleOptions { Name = name, Exact = true });

        /// <summary>
        /// Writes to the running application's own database, the way ResolverErrorsPageTests does.
        /// The attempts are what give the hosts a round trip to be sorted on; the addresses do not
        /// resolve, so the rounds running alongside this record their failure to look them up and
        /// never add an attempt of their own to argue with these.
        /// </summary>
        private static async Task SeedAsync()
        {
            var options = new DbContextOptionsBuilder<HostPingerDbContext>()
                .UseSqlite($"Data Source={UiTestRun.DatabasePath}")
                .Options;

            await using var db = new HostPingerDbContext(options);
            foreach (var (name, roundtripMs) in Seeded)
            {
                var address = $"{name}.example";
                if (await db.Hosts.AnyAsync(h => h.Address == address))
                {
                    continue;
                }

                var host = new MonitoredHost { Name = name, Address = address, CreatedUtc = DateTime.UtcNow };
                db.Hosts.Add(host);
                await UiTestRun.SaveAsync(db);
                db.PingAttempts.Add(new PingAttempt
                {
                    HostId = host.Id,
                    TimestampUtc = DateTime.UtcNow,
                    RoundtripMs = roundtripMs,
                });
                await UiTestRun.SaveAsync(db);
            }
        }
    }
}
