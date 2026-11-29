// Set up event handlers
const reconnectModal = document.getElementById("components-reconnect-modal");
reconnectModal.addEventListener("components-reconnect-state-changed", handleReconnectStateChanged);

const retryButton = document.getElementById("components-reconnect-button");
retryButton.addEventListener("click", retry);

const resumeButton = document.getElementById("components-resume-button");
resumeButton.addEventListener("click", resume);

function handleReconnectStateChanged(event) {
    if (event.detail.state === "show") {
        reconnectModal.showModal();
    } else if (event.detail.state === "hide") {
        reconnectModal.close();
    } else if (event.detail.state === "retrying") {
        reloadIfDatabaseIsNotOpen();
    } else if (event.detail.state === "failed") {
        document.addEventListener("visibilitychange", retryWhenDocumentBecomesVisible);
        reloadIfDatabaseIsNotOpen();
    } else if (event.detail.state === "rejected") {
        location.reload();
    }
}

let askingHealth = false;

// A service that answers while its database is not open yet has just started, an upgrade perhaps
// under way, and takes no circuit until the database is open (Program.cs): Blazor reads that refusal
// as the server still being away, and would go on trying to rejoin until then. The circuit went
// with the process before it, so the page is loaded again instead, which draws what the start is
// waiting for and reloads itself into the page once it is open. Asked once at a time; "retrying"
// comes every second of the wait between attempts.
async function reloadIfDatabaseIsNotOpen() {
    const stage = await askHealth();
    if (stage !== null && stage !== "Healthy") {
        location.reload();
    }
}

// The stage /health says the start has got to, or null when the service does not answer in time,
// or the page is already asking. Bounded, so that a request lost with the old process's connection
// does not hold up the ones after it. By a timer of its own rather than AbortSignal.timeout, which
// Safari before 16, Chrome before 103 and Firefox before 100 lack: there it threw before asking, and
// with the meta refresh gone a page left on the banner never moved on.
async function askHealth() {
    if (askingHealth) {
        return null;
    }

    askingHealth = true;
    const abort = new AbortController();
    const timer = setTimeout(() => abort.abort(), 5000);
    try {
        const response = await fetch(new URL("health", document.baseURI), {
            cache: "no-store",
            signal: abort.signal,
        });
        return response.ok ? await response.json() : null;
    } catch {
        // Not answering yet, not in time, or not with the stage: asked again later.
        return null;
    } finally {
        clearTimeout(timer);
        askingHealth = false;
    }
}

// What MainLayout draws in place of the page until the database is open is loaded again every few
// seconds, as its marker says, so that it moves on and gives way to the page once the database is
// open. Loaded only when the service answers: a reload while it is down, as it is across a restart,
// would put the browser's own error page in its place, which nothing loads again. Looked for at
// every turn rather than once, since an enhanced navigation can bring the marker in.
async function followDatabaseOpening() {
    const marker = document.getElementById("database-not-open");
    if (marker && await askHealth() !== null) {
        location.reload();
        return;
    }

    setTimeout(followDatabaseOpening, reloadSeconds() * 1000);
}

function reloadSeconds() {
    return Number(document.getElementById("database-not-open")?.dataset.reloadSeconds) || 5;
}

setTimeout(followDatabaseOpening, reloadSeconds() * 1000);

async function retry() {
    document.removeEventListener("visibilitychange", retryWhenDocumentBecomesVisible);

    try {
        // Reconnect will asynchronously return:
        // - true to mean success
        // - false to mean we reached the server, but it rejected the connection (e.g., unknown circuit ID)
        // - exception to mean we didn't reach the server (this can be sync or async)
        const successful = await Blazor.reconnect();
        if (!successful) {
            // We have been able to reach the server, but the circuit is no longer available.
            // We'll reload the page so the user can continue using the app as quickly as possible.
            const resumeSuccessful = await Blazor.resumeCircuit();
            if (!resumeSuccessful) {
                location.reload();
            } else {
                reconnectModal.close();
            }
        }
    } catch (err) {
        // We got an exception, server is currently unavailable
        document.addEventListener("visibilitychange", retryWhenDocumentBecomesVisible);
        await reloadIfDatabaseIsNotOpen();
    }
}

async function resume() {
    try {
        const successful = await Blazor.resumeCircuit();
        if (!successful) {
            location.reload();
        }
    } catch {
        reconnectModal.classList.replace("components-reconnect-paused", "components-reconnect-resume-failed");
    }
}

async function retryWhenDocumentBecomesVisible() {
    if (document.visibilityState === "visible") {
        await retry();
    }
}
