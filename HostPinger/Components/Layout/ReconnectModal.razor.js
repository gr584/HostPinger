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
    if (askingHealth) {
        return;
    }

    askingHealth = true;
    try {
        // Bounded, so that a request lost with the old process's connection does not hold up the ones after it.
        const response = await fetch(new URL("health", document.baseURI), {
            cache: "no-store",
            signal: AbortSignal.timeout(5000),
        });
        if (response.ok && await response.json() !== "Healthy") {
            location.reload();
        }
    } catch {
        // Not answering yet, not in time, or not with the stage: Blazor's own attempts carry on.
    } finally {
        askingHealth = false;
    }
}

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
