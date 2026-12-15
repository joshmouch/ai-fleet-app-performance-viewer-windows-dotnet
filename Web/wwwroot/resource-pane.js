let paneDrag;

function resizeResourcePane(dock, height) {
    const cards = dock.previousElementSibling;
    const available = dock.offsetHeight + (cards?.classList.contains("resource-children") ? cards.offsetHeight : 0);
    const minimum = Math.min(115, available);
    const maximum = Math.max(minimum, available - 45);
    dock.style.setProperty("--resource-pane-height", `${Math.min(maximum, Math.max(minimum, height))}px`);
    dock.dataset.resized = "true";
}

function resourceDock(target) {
    return target.closest("[data-resource-splitter]")?.closest(".resource-dock");
}

document.addEventListener("pointerdown", event => {
    const dock = resourceDock(event.target);
    if (!dock || event.button !== 0) return;
    paneDrag = { dock, y: event.clientY, height: dock.offsetHeight };
    event.target.setPointerCapture(event.pointerId);
});

document.addEventListener("pointermove", event => {
    if (paneDrag) resizeResourcePane(paneDrag.dock, paneDrag.height + paneDrag.y - event.clientY);
});

document.addEventListener("lostpointercapture", () => { paneDrag = undefined; });

document.addEventListener("keydown", event => {
    const dock = resourceDock(event.target);
    if (!dock || (event.key !== "ArrowUp" && event.key !== "ArrowDown")) return;
    event.preventDefault();
    resizeResourcePane(dock, dock.offsetHeight + (event.key === "ArrowUp" ? 12 : -12));
});

window.focusResourceScope = (section, cardId) => {
    const card = cardId ? section.querySelector(`[data-resource-node="${CSS.escape(cardId)}"]:not(.resource-overview)`) : null;
    (card?.querySelector(".resource-name") ?? section.querySelector(".resource-overview h2.resource-name"))?.focus();
};

const pathDialog = document.createElement("dialog");
pathDialog.className = "resource-path-dialog";
pathDialog.setAttribute("aria-labelledby", "resource-path-title");
pathDialog.innerHTML = `
    <h2 id="resource-path-title">Full file path</h2>
    <code></code>
    <form method="dialog"><button autofocus>Close</button></form>`;
document.body.append(pathDialog);

document.addEventListener("click", event => {
    const file = event.target.closest("[data-full-path]");
    if (!file) return;
    pathDialog.querySelector("code").textContent = file.dataset.fullPath;
    pathDialog.showModal();
});

const rowMenu = document.createElement("div");
rowMenu.className = "resource-row-menu";
rowMenu.hidden = true;
rowMenu.innerHTML = '<button type="button">Copy row</button><span role="status"></span>';
document.body.append(rowMenu);
const copyRowButton = rowMenu.querySelector("button");
const copyStatus = rowMenu.querySelector("[role=status]");
let copyText, copyReturnFocus;

function closeRowMenu(restoreFocus) {
    if (rowMenu.hidden) return;
    rowMenu.hidden = true;
    if (restoreFocus) copyReturnFocus?.focus();
}

function openRowMenu(row, x, y, trigger) {
    const headers = Array.from(row.closest("table").querySelectorAll("thead th"), cell => cell.dataset.copyLabel);
    copyText = Array.from(row.cells, (cell, i) => `${headers[i]}: ${cell.title || cell.textContent.trim() || "—"}`).join("\n");
    copyReturnFocus = trigger;
    copyStatus.textContent = "";
    rowMenu.hidden = false;
    rowMenu.style.left = `${Math.max(0, Math.min(x, innerWidth - rowMenu.offsetWidth))}px`;
    rowMenu.style.top = `${Math.max(0, Math.min(y, innerHeight - rowMenu.offsetHeight))}px`;
    copyRowButton.focus();
}

document.addEventListener("contextmenu", event => {
    const row = event.target.closest("[data-copy-row]");
    if (!row) return;
    event.preventDefault();
    openRowMenu(row, event.clientX, event.clientY, row.querySelector("[data-full-path]") ?? row);
});

document.addEventListener("keydown", event => {
    if (!rowMenu.hidden && event.key === "Escape") {
        event.preventDefault();
        closeRowMenu(true);
        return;
    }
    if (event.key !== "ContextMenu" && !(event.shiftKey && event.key === "F10")) return;
    const row = event.target.closest("[data-copy-row]");
    if (!row) return;
    event.preventDefault();
    const anchor = event.target.getBoundingClientRect();
    openRowMenu(row, anchor.left, anchor.bottom, event.target);
});

document.addEventListener("pointerdown", event => {
    if (!rowMenu.contains(event.target)) closeRowMenu(false);
});
rowMenu.addEventListener("focusout", event => {
    if (!rowMenu.contains(event.relatedTarget)) closeRowMenu(false);
});
copyRowButton.addEventListener("click", async () => {
    try {
        await navigator.clipboard.writeText(copyText);
        closeRowMenu(true);
    } catch {
        copyStatus.textContent = "Clipboard access is unavailable.";
    }
});

// One set of handlers for every live rankings table.
let rankingDrag;
const rankingWidths = new WeakMap();
function rankingWidthKey(surface) {
    return `ai-fleet-performance-viewer.columns.${surface.dataset.rankingLayout}.widths`;
}

window.loadRankingWidths = function (surface) {
    let saved = {};
    try { saved = JSON.parse(localStorage.getItem(rankingWidthKey(surface))) ?? {}; } catch {}
    const entries = new Map(Object.entries(saved).filter(([key, width]) =>
        /^[a-z\d-]+$/i.test(key) && typeof width === "number" && Number.isFinite(width) && width >= 44 && width <= 960));
    rankingWidths.set(surface, entries);
    for (const [key, width] of entries) surface.style.setProperty(`--ranking-column-${key}`, `${width}px`);
};

window.resetRankingWidths = function (surface) {
    for (const key of rankingWidths.get(surface)?.keys() ?? []) surface.style.removeProperty(`--ranking-column-${key}`);
    rankingWidths.set(surface, new Map());
    try { localStorage.removeItem(rankingWidthKey(surface)); } catch {}
};

function rankingGrip(target) {
    const grip = target.closest("[data-column-resize]");
    const header = grip?.closest("th[data-column]");
    const surface = header?.closest("[data-ranking-layout]");
    return surface && { grip, header, surface, key: header.dataset.column };
}

function applyRankingWidth({ surface, key }, width, save = false) {
    const value = Math.min(960, Math.max(44, Math.round(width)));
    if (!rankingWidths.has(surface)) window.loadRankingWidths(surface);
    const widths = rankingWidths.get(surface);
    widths.set(key, value);
    surface.style.setProperty(`--ranking-column-${key}`, `${value}px`);
    if (save) {
        try { localStorage.setItem(rankingWidthKey(surface), JSON.stringify(Object.fromEntries(widths))); } catch {}
    }
}

document.addEventListener("pointerdown", event => {
    const entry = rankingGrip(event.target);
    if (!entry || event.button !== 0) return;
    rankingDrag = { ...entry, x: event.clientX, width: entry.header.offsetWidth, id: event.pointerId };
    entry.grip.setPointerCapture(event.pointerId);
    event.preventDefault();
});

document.addEventListener("pointermove", event => {
    if (rankingDrag?.id !== event.pointerId) return;
    applyRankingWidth(rankingDrag, rankingDrag.width + event.clientX - rankingDrag.x);
});

function finishRankingResize(event) {
    if (rankingDrag?.id !== event.pointerId) return;
    applyRankingWidth(rankingDrag, rankingWidths.get(rankingDrag.surface)?.get(rankingDrag.key) ?? rankingDrag.width, true);
    rankingDrag = null;
}
document.addEventListener("pointerup", finishRankingResize);
document.addEventListener("pointercancel", finishRankingResize);

document.addEventListener("keydown", event => {
    const entry = rankingGrip(event.target);
    if (!entry || !["ArrowLeft", "ArrowRight"].includes(event.key)) return;
    event.preventDefault();
    applyRankingWidth(entry, entry.header.offsetWidth + (event.key === "ArrowRight" ? 12 : -12), true);
});
