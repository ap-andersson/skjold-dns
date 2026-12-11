// Talking to SkjoldDNS: the saved addresses and API key, and requests that try each address in turn.

const TIMEOUT_MS = 4000;

/** { servers: ["https://10.10.43.11:9443", ...], key: "skj_..." } */
export async function loadSettings() {
  const { servers = [], key = "" } = await browser.storage.local.get(["servers", "key"]);
  return { servers, key };
}

export async function saveSettings(settings) {
  await browser.storage.local.set(settings);
}

/** "10.10.43.11:9443/" → "https://10.10.43.11:9443" */
export function normalizeServer(text) {
  let value = text.trim();
  if (!value) return null;
  if (!/^https?:\/\//i.test(value)) value = `https://${value}`;
  try {
    return new URL(value).origin;
  } catch {
    return null;
  }
}

/**
 * The permission pattern for one address: "https://10.10.43.11:9443" → "https://10.10.43.11/*". Firefox's match
 * patterns don't take a port: one with a port is accepted but never matches, so requests then fail as
 * cross-site requests. Without a port it covers every port on that host.
 */
export const originPattern = (server) => {
  const url = new URL(server);
  return `${url.protocol}//${url.hostname}/*`;
};

export class SkjoldError extends Error {}

/**
 * Asks the first address that answers. Remembers which one did (it's asked first next time).
 * Throws SkjoldError with a sentence for the popup when none does.
 */
export async function request(settings, path, init = {}) {
  if (settings.servers.length === 0 || !settings.key) throw new SkjoldError("setup");
  const { lastGood } = await browser.storage.local.get("lastGood");
  const order = [...settings.servers].sort((a, b) => (b === lastGood) - (a === lastGood));
  const problems = [];
  for (const server of order) {
    try {
      const response = await fetch(`${server}${path}`, {
        ...init,
        headers: { Authorization: `Bearer ${settings.key}`, "Content-Type": "application/json", ...init.headers },
        signal: AbortSignal.timeout(TIMEOUT_MS),
      });
      if (response.status === 401) throw new SkjoldError("The API key isn't accepted (revoked?). Check the extension's settings.");
      if (response.status === 403) throw new SkjoldError("The API key is read only; pausing needs a full access key.");
      if (!response.ok) throw new Error(`${server} answered ${response.status}`);
      if (server !== lastGood) await browser.storage.local.set({ lastGood: server });
      return { server, body: response.status === 204 ? null : await response.json() };
    } catch (error) {
      if (error instanceof SkjoldError) throw error;
      problems.push(server);
    }
  }
  throw new SkjoldError(
    `Can't reach ${problems.join(" or ")}. If SkjoldDNS is running there, open the address in a Firefox tab once and accept its certificate.`,
  );
}
