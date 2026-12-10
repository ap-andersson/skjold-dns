import { useInfiniteQuery, useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { useSyncExternalStore } from "react";
import { toast } from "sonner";
import { api, call, describePropagation, takePropagation, type Schemas } from "./client";

const REFRESH_MS = 10_000;

export const keys = {
  auth: ["auth"] as const,
  apiKeys: ["auth", "keys"] as const,
  status: ["status"] as const,
  settings: ["settings"] as const,
  adlists: ["adlists"] as const,
  rules: ["rules"] as const,
  localRecords: ["local-records"] as const,
  instance: ["instance"] as const,
  instances: ["instances"] as const,
  stats: (name: string, hours: number) => ["stats", name, hours] as const,
  querylog: (filter: object) => ["querylog", filter] as const,
  check: (domain: string) => ["check", domain] as const,
};

export function useAuthState() {
  return useQuery({
    queryKey: keys.auth,
    queryFn: () => call(api.GET("/api/auth/state")),
    retry: 2,
    staleTime: 60_000,
  });
}

export function useApiKeys() {
  return useQuery({ queryKey: keys.apiKeys, queryFn: () => call(api.GET("/api/auth/keys")) });
}

export function useStatus() {
  return useQuery({
    queryKey: keys.status,
    queryFn: () => call(api.GET("/api/status")),
    refetchInterval: REFRESH_MS,
  });
}

/** Replicas copy their config from the primary, so editing is disabled there. */

/**
 * Everything the overview shows. instance is "self", "all", or another instance's id:
 * the instance serving the page asks the others and adds their numbers up.
 */
export function useOverview(hours: number, instance: string) {
  return useQuery({
    queryKey: [...keys.stats("overview", hours), instance] as const,
    queryFn: () => call(api.GET("/api/stats/overview", { params: { query: { hours, instance } } })),
    refetchInterval: REFRESH_MS,
    placeholderData: (previous) => previous,
  });
}

/** How each upstream answers the instance serving the page. */
export function useUpstreamHealth() {
  return useQuery({
    queryKey: ["upstreams"] as const,
    queryFn: () => call(api.GET("/api/upstreams")),
    refetchInterval: REFRESH_MS,
  });
}

export function useSettings() {
  return useQuery({ queryKey: keys.settings, queryFn: () => call(api.GET("/api/settings")) });
}

export function useAdlists() {
  return useQuery({
    queryKey: keys.adlists,
    queryFn: () => call(api.GET("/api/adlists")),
    refetchInterval: 5_000,
  });
}

export function useRules() {
  return useQuery({ queryKey: keys.rules, queryFn: () => call(api.GET("/api/rules")) });
}

export function useLocalRecords() {
  return useQuery({ queryKey: keys.localRecords, queryFn: () => call(api.GET("/api/local-records")) });
}

export function useInstance() {
  return useQuery({
    queryKey: keys.instance,
    queryFn: () => call(api.GET("/api/instance")),
    refetchInterval: REFRESH_MS,
  });
}

export function useInstances() {
  return useQuery({
    queryKey: keys.instances,
    queryFn: () => call(api.GET("/api/instances")),
    refetchInterval: REFRESH_MS,
  });
}

export function useCheck(domain: string) {
  return useQuery({
    queryKey: keys.check(domain),
    queryFn: () => call(api.GET("/api/check", { params: { query: { domain } } })),
    enabled: domain.length > 0,
    retry: false,
  });
}

/** A mutation that toasts errors (and optionally success) and refreshes everything afterwards. */
export function useAction<TInput, TResult>(
  action: (input: TInput) => Promise<TResult>,
  success?: string | ((result: TResult, input: TInput) => string),
) {
  const client = useQueryClient();
  return useMutation({
    mutationFn: action,
    onSuccess: (result, input) => {
      const propagation = describePropagation(takePropagation());
      if (!success) return;
      const message = typeof success === "string" ? success : success(result, input);
      if (propagation && !propagation.complete) toast.warning(message, { description: propagation.text });
      else toast.success(message, { description: propagation?.text });
    },
    onError: (error) => toast.error(error.message),
    onSettled: () => client.invalidateQueries(),
  });
}

const EVENTS_PAGE = 100;

/** The event log, newest first, a page at a time. instance: "self", "all", or another instance's id. */
export function useEvents(instance: string, level: Schemas["EventLevel"]) {
  return useInfiniteQuery({
    queryKey: ["events", instance, level] as const,
    queryFn: ({ pageParam }) =>
      call(api.GET("/api/events", { params: { query: { instance, level, before: pageParam, limit: EVENTS_PAGE } } })),
    initialPageParam: undefined as number | undefined,
    getNextPageParam: (last) =>
      last.items.length < EVENTS_PAGE ? undefined : new Date(last.items[last.items.length - 1].startedAt).getTime(),
    refetchInterval: REFRESH_MS,
  });
}

// When the Log page was last looked at, per browser. Newer warnings and errors put a dot on the menu.
const LOG_SEEN_KEY = "skjold:log-seen";
const logSeenListeners = new Set<() => void>();

export function markLogSeen() {
  localStorage.setItem(LOG_SEEN_KEY, String(Date.now()));
  logSeenListeners.forEach((listener) => listener());
}

function useLogSeen() {
  return useSyncExternalStore(
    (listener) => {
      logSeenListeners.add(listener);
      return () => logSeenListeners.delete(listener);
    },
    () => Number(localStorage.getItem(LOG_SEEN_KEY) ?? 0),
  );
}

/** True when any instance has a warning or error newer than the last look at the Log page. */
export function useLogNeedsAttention() {
  const seen = useLogSeen();
  const { data } = useQuery({
    queryKey: ["events", "attention"] as const,
    queryFn: () => call(api.GET("/api/events", { params: { query: { instance: "all", level: "Warning", limit: 1 } } })),
    refetchInterval: 30_000,
  });
  if (!data) return false;
  const newest = Math.max(0, ...[...data.items, ...data.ongoing].map((e) => new Date(e.startedAt).getTime()));
  return newest > seen;
}
