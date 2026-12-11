import { loadSettings, normalizeServer, originPattern, request, saveSettings, SkjoldError } from "./skjold.js";

const $ = (id) => document.getElementById(id);

const saved = await loadSettings();
$("servers").value = saved.servers.join("\n");
$("key").value = saved.key;

function result(text, isError = false) {
  $("result").textContent = text;
  $("result").className = `small ${isError ? "error" : "muted"}`;
}

$("form").addEventListener("submit", (event) => {
  event.preventDefault();
  const lines = $("servers").value.split(/\s+/).filter(Boolean);
  const servers = lines.map(normalizeServer);
  const key = $("key").value.trim();
  if (servers.length === 0 || servers.includes(null)) return result("Enter addresses like https://10.10.43.11:9443.", true);
  if (!key.startsWith("skj_")) return result("Paste an API key; they start with skj_.", true);

  // Asked right away: Firefox only shows the question in direct response to a click.
  const asking = browser.permissions.request({ origins: servers.map(originPattern) });
  void (async () => {
    if (!(await asking)) return result("Without access to those addresses the extension can't reach SkjoldDNS.", true);
    await saveSettings({ servers, key });
    $("servers").value = servers.join("\n");
    result("Saved. Checking…");
    try {
      const { server, body } = await request({ servers, key }, "/api/status");
      result(`Saved. ${body.instance.name} at ${new URL(server).host} answers.`);
    } catch (error) {
      result(`Saved, but: ${error instanceof SkjoldError ? error.message : error.message}`, true);
    }
  })();
});
