import { loadSettings, request, SkjoldError } from "./skjold.js";

const $ = (id) => document.getElementById(id);
const number = new Intl.NumberFormat();
let settings;
let countdown;

$("settings").addEventListener("click", () => browser.runtime.openOptionsPage());

function show(message, isError = false) {
  $("message").textContent = message;
  $("message").className = isError ? "error" : "muted";
  $("message").hidden = !message;
}

function showError(error) {
  if (error instanceof SkjoldError && error.message === "setup") {
    $("message").hidden = false;
    $("message").className = "muted";
    const link = document.createElement("a");
    link.href = "#";
    link.textContent = "Add your SkjoldDNS address and an API key";
    link.addEventListener("click", (e) => {
      e.preventDefault();
      browser.runtime.openOptionsPage();
    });
    $("message").replaceChildren(link, " to get started.");
    return;
  }
  show(error instanceof SkjoldError ? error.message : `Something went wrong: ${error.message}`, true);
}

/** "4 min", "1 h 12 min", "35 s" */
function left(ms) {
  const seconds = Math.max(0, Math.round(ms / 1000));
  if (seconds < 60) return `${seconds} s`;
  const minutes = Math.ceil(seconds / 60);
  if (minutes < 60) return `${minutes} min`;
  return `${Math.floor(minutes / 60)} h ${minutes % 60} min`;
}

function showBlocking(blocking) {
  clearInterval(countdown);
  $("blocking").hidden = false;
  $("blocking").classList.toggle("paused", !blocking.active);
  $("on").hidden = !blocking.active;
  $("off").hidden = blocking.active;
  if (blocking.active) {
    $("state-label").textContent = "Blocking is on";
    return;
  }
  const until = blocking.disabledUntil ? new Date(blocking.disabledUntil) : null;
  const update = () => {
    if (until && until <= new Date()) return refresh();
    $("state-label").textContent = until ? `Paused, ${left(until - new Date())} left` : "Paused until turned back on";
  };
  update();
  if (until) countdown = setInterval(update, 1000);
}

async function refresh() {
  try {
    const { server, body: status } = await request(settings, "/api/status");
    show("");
    showBlocking(status.blocking);
    $("server").textContent = `${status.instance.name} · ${new URL(server).host}`;
  } catch (error) {
    $("blocking").hidden = true;
    showError(error);
    return;
  }

  try {
    const { body } = await request(settings, "/api/stats/overview?instance=all&hours=24&limit=1");
    const { totalQueries, blockedQueries, blockedPercent } = body.summary;
    $("percent").textContent = `${blockedPercent.toFixed(blockedPercent >= 10 || blockedPercent === 0 ? 0 : 1)}%`;
    $("counts").textContent = `${number.format(blockedQueries)} of ${number.format(totalQueries)} questions stopped in the last 24 hours`;
    $("stats").hidden = false;
  } catch {
    $("stats").hidden = true; // the pause control matters more; leave the numbers out
  }
}

async function setBlocking(enabled, durationSeconds) {
  const buttons = document.querySelectorAll("button");
  buttons.forEach((b) => (b.disabled = true));
  try {
    await request(settings, "/api/blocking", { method: "POST", body: JSON.stringify({ enabled, durationSeconds }) });
    await refresh();
  } catch (error) {
    showError(error);
  } finally {
    buttons.forEach((b) => (b.disabled = false));
  }
}

for (const button of document.querySelectorAll(".pauses button")) {
  button.addEventListener("click", () => setBlocking(false, button.dataset.seconds ? Number(button.dataset.seconds) : null));
}
$("resume").addEventListener("click", () => setBlocking(true, null));

settings = await loadSettings();
await refresh();
