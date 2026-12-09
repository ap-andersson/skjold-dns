import createClient from "openapi-fetch";
import type { components, paths } from "./schema";

export type Schemas = components["schemas"];

/** Every request carries this header; the server refuses changes without it (blocks cross-site form posts). */
export const api = createClient<paths>({ baseUrl: "", headers: { "X-Skjold": "1" } });

/** Fires when the server says we're no longer logged in (expired session, password changed elsewhere). */
export const authEvents = new EventTarget();

/** Which instances run a change (the X-Skjold-Propagation header, sent when there is more than one instance). */
export type Propagation = {
  version: number;
  instances: { instanceId: string; name: string; state: "Applied" | "Pending" | "Offline"; self: boolean }[];
};

let lastPropagation: Propagation | null = null;

/** The propagation of the last change that reported one (read once). */
export function takePropagation(): Propagation | null {
  const result = lastPropagation;
  lastPropagation = null;
  return result;
}

api.use({
  onRequest({ request }) {
    if (request.method !== "GET") lastPropagation = null;
    return request;
  },
  onResponse({ response, request }) {
    if (response.status === 401 && !new URL(request.url).pathname.startsWith("/api/auth/")) {
      authEvents.dispatchEvent(new Event("unauthorized"));
    }
    const propagation = response.headers.get("X-Skjold-Propagation");
    if (propagation) {
      try {
        lastPropagation = JSON.parse(propagation) as Propagation;
      } catch {
        lastPropagation = null;
      }
    }
    return response;
  },
});

/** "On all 3 instances." or "On 2 of 3 instances. skjold-2 is offline and catches up when it's back." */
export function describePropagation(p: Propagation | null): { text: string; complete: boolean } | null {
  if (!p || p.instances.length < 2) return null;
  const total = p.instances.length;
  const applied = p.instances.filter((i) => i.state === "Applied").length;
  if (applied === total)
    return { text: total === 2 ? "On both instances." : `On all ${total} instances.`, complete: true };

  const names = (state: string) => p.instances.filter((i) => i.state === state).map((i) => i.name);
  const join = (list: string[]) => (list.length > 1 ? `${list.slice(0, -1).join(", ")} and ${list.at(-1)}` : list[0]);
  const offline = names("Offline");
  const pending = names("Pending");
  const parts = [`On ${applied} of ${total} instances.`];
  if (offline.length)
    parts.push(
      `${join(offline)} ${offline.length === 1 ? "is" : "are"} offline and catch${offline.length === 1 ? "es" : ""} up when back.`,
    );
  if (pending.length) parts.push(`${join(pending)} ${pending.length === 1 ? "hasn't" : "haven't"} confirmed yet.`);
  return { text: parts.join(" "), complete: false };
}

export class ApiError extends Error {
  readonly status: number;
  constructor(status: number, message: string) {
    super(message);
    this.status = status;
  }
}

type ProblemDetails = {
  title?: string | null;
  detail?: string | null;
  errors?: Record<string, string[]>;
};

function problemMessage(error: unknown, status: number): string {
  if (error && typeof error === "object") {
    const problem = error as ProblemDetails;
    if (problem.errors) {
      const messages = Object.values(problem.errors).flat();
      if (messages.length > 0) return messages.join(" ");
    }
    if (problem.detail) return problem.detail;
    if (problem.title) return problem.title;
  }
  return `Request failed (${status})`;
}

/** Unwraps an openapi-fetch result, throwing ApiError with the server's explanation on failure. */
export async function call<T>(request: Promise<{ data?: T; error?: unknown; response: Response }>): Promise<T> {
  const { data, error, response } = await request;
  if (!response.ok) throw new ApiError(response.status, problemMessage(error, response.status));
  return data as T;
}
