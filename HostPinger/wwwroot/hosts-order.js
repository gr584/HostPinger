// The Hosts page's order, remembered per browser, so that the page opened from the menu, or from
// any other link to it that names no order, comes back sorted the way it was left.
//
// The order lives in the page's address (?sort=…&dir=…), and the address stays the one place the
// page reads it from. What this adds is a cookie holding the last order chosen, and a link to the
// bare page given that order the moment it is clicked, before Blazor's own handler reads the link.
// The navigation then starts at the ordered address, and Blazor tells the circuit that address,
// as it does for the back button. A redirect from the bare address cannot do this: Blazor follows
// it inside the enhanced navigation's fetch and rewrites the address bar without telling the
// circuit, so the live page kept reading the bare address and redrew the table in the default
// order underneath the address that said otherwise. The server still redirects a full page load
// of the bare address — typed, bookmarked, opened in a new tab — where no circuit is running yet
// and the one that starts is given the final address; see TakeRememberedOrder on the Hosts page.
//
// A classic script rather than a module, like theme.js, because the listener has to be in place on
// every page, not only on the Hosts page.

(function () {
    const COOKIE = "hostpinger-hosts-order";

    // A year, renewed with every click on a heading. Lax and not Secure because the service is
    // normally reached over plain HTTP, where a secure cookie would never come back; see
    // UnlockCookie.
    const LIFETIME_SECONDS = 365 * 24 * 60 * 60;

    // The link's own href, kept the first time it is rewritten. The rewritten one names an order,
    // and a link that names an order is otherwise left alone, so without this the first order a
    // link was given would stick to it for as long as the page that drew it stayed open.
    const BARE_HREF = "data-hosts-bare-href";

    function remembered() {
        const prefix = `${COOKIE}=`;
        const entry = document.cookie.split("; ").find(function (cookie) {
            return cookie.startsWith(prefix);
        });
        return entry ? entry.substring(prefix.length) : "";
    }

    window.hostsOrder = {
        // Called by the Hosts page when a heading is clicked: the address gets the order without a
        // navigation, replacing the entry so that the back button still points at wherever the
        // reader came from, and the cookie gets it for next time. An empty query is the default
        // order, which is remembered by forgetting the cookie.
        keep(address, query) {
            history.replaceState(null, "", address);
            document.cookie = query
                ? `${COOKIE}=${query}; path=/; max-age=${LIFETIME_SECONDS}; samesite=lax`
                : `${COOKIE}=; path=/; max-age=0; samesite=lax`;
        },
    };

    // In the capture phase, so that it runs before Blazor's handler, which listens on the document
    // as the event bubbles. A click with a modifier is rewritten too, so a host list opened in a
    // new tab comes in order without a redirect.
    document.addEventListener("click", function (event) {
        const link = event.target instanceof Element ? event.target.closest("a[href]") : null;
        if (!link) {
            return;
        }

        const href = link.getAttribute(BARE_HREF) ?? link.getAttribute("href");
        const target = new URL(href, document.baseURI);
        const hostsPage = new URL(document.baseURI);
        if (target.origin !== hostsPage.origin || target.pathname !== hostsPage.pathname
            || target.search !== "") {
            return;
        }

        const query = remembered();
        if (!link.hasAttribute(BARE_HREF)) {
            link.setAttribute(BARE_HREF, href);
        }

        target.search = query;
        link.setAttribute("href", target.href);
    }, true);
})();
