import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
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

export function useSummary(hours: number) {
  return useQuery({
    queryKey: keys.stats("summary", hours),
    queryFn: () => call(api.GET("/api/stats/summary", { params: { query: { hours } } })),
    refetchInterval: REFRESH_MS,
  });
}

export function useTimeline(hours: number) {
  const bucketMinutes = hours <= 1 ? 1 : hours <= 24 ? 10 : 60;
  return useQuery({
    queryKey: keys.stats("timeline", hours),
    queryFn: () => call(api.GET("/api/stats/timeline", { params: { query: { hours, bucketMinutes } } })),
    refetchInterval: REFRESH_MS,
  });
}

export function useTop(kind: Schemas["TopKind"], hours: number, enabled = true, limit = 10) {
  return useQuery({
    enabled,
    queryKey: keys.stats(`top-${kind}-${limit}`, hours),
    queryFn: () => call(api.GET("/api/stats/top", { params: { query: { kind, hours, limit } } })),
    refetchInterval: REFRESH_MS,
  });
}

export function useQueryTypes(hours: number) {
  return useQuery({
    queryKey: keys.stats("types", hours),
    queryFn: () => call(api.GET("/api/stats/query-types", { params: { query: { hours } } })),
    refetchInterval: REFRESH_MS,
  });
}

export function useUpstreamStats(hours: number) {
  return useQuery({
    queryKey: keys.stats("upstreams", hours),
    queryFn: () => call(api.GET("/api/stats/upstreams", { params: { query: { hours } } })),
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
