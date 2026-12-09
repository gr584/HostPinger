using Microsoft.Playwright;

namespace HostPinger.UITest
{
    /// <summary>
    /// The top row's colour theme picker, which theme.js drives rather than a circuit.
    /// </summary>
    [Parallelizable(ParallelScope.Self)]
    public class ThemeToggleTests : BrowserTest
    {
        private const string Blue = "rgb(13, 110, 253)";
        private const string Grey = "rgb(108, 117, 125)";
        private const string Clear = "rgba(0, 0, 0, 0)";

        /// <summary>
        /// The chosen theme is a blue outline and the others grey ones, as the graph page's chosen
        /// drag mode is, rather than Bootstrap's grey fill; picking another moves the blue to it.
        /// </summary>
        [Test]
        public async Task ChosenTheme_IsOutlinedInBlue()
        {
            await GoAsync();
            var auto = Page.Locator("label[for='theme-auto']");
            var light = Page.Locator("label[for='theme-light']");

            await ExpectOutlineAsync(auto, Blue);
            await ExpectOutlineAsync(light, Grey);

            await light.ClickAsync();
            await Assertions.Expect(Page.Locator("#theme-light")).ToBeCheckedAsync();
            await Page.Mouse.MoveAsync(0, 0);

            await ExpectOutlineAsync(light, Blue);
            await ExpectOutlineAsync(auto, Grey);
        }

        /// <summary>
        /// Hovered, a theme fills in its own colour, as a drag mode button does: grey for one not
        /// chosen, blue for the one that is. Bootstrap leaves a radio's label unchanged under the
        /// pointer.
        /// </summary>
        [Test]
        public async Task Hover_FillsAsTheGraphsDragModesDo()
        {
            await GoAsync();
            var auto = Page.Locator("label[for='theme-auto']");
            var light = Page.Locator("label[for='theme-light']");

            await light.HoverAsync();
            await ExpectFillAsync(light, Grey);
            await auto.HoverAsync();
            await ExpectFillAsync(auto, Blue);
        }

        private static async Task ExpectFillAsync(ILocator label, string colour)
        {
            await Assertions.Expect(label).ToHaveCSSAsync("background-color", colour);
            await Assertions.Expect(label).ToHaveCSSAsync("border-top-color", colour);
            await Assertions.Expect(label).ToHaveCSSAsync("color", "rgb(255, 255, 255)");
        }

        private static async Task ExpectOutlineAsync(ILocator label, string colour)
        {
            await Assertions.Expect(label).ToHaveCSSAsync("border-top-color", colour);
            await Assertions.Expect(label).ToHaveCSSAsync("color", colour);
            await Assertions.Expect(label).ToHaveCSSAsync("background-color", Clear);
        }
    }
}
