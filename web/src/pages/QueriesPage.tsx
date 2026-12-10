import { useInfiniteQuery } from "@tanstack/react-query";
import { useDeferredValue, useState } from "react";
import { api, call, type Schemas } from "@/api/client";
import { useAction } from "@/api/hooks";
import { PageHeader } from "@/components/Layout";
import { ClientLabel } from "@/components/ClientLabel";
import { StatusBadge } from "@/components/StatusBadge";
import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";
import { Label } from "@/components/ui/label";
import { Select, SelectContent, SelectItem, SelectTrigger, SelectValue } from "@/components/ui/select";
import { Switch } from "@/components/ui/switch";
import { Table, TableBody, TableCell, TableHead, TableHeader, TableRow } from "@/components/ui/table";
import { formatTime } from "@/lib/format";

const RESULT_FILTERS: { value: string; label: string; status?: string }[] = [
  { value: "all", label: "All results" },
  { value: "stopped", label: "Stopped", status: "Blocked,BlockedCname" },
  { value: "through", label: "Let through", status: "Forwarded,Allowed,Local,KeptPrivate" },
  { value: "failed", label: "No answer, invalid or rate limited", status: "Failed,Invalid,RateLimited" },
];

export function QueriesPage() {
  const [domain, setDomain] = useState("");
  const [client, setClient] = useState("");
  const [result, setResult] = useState("all");
  const [live, setLive] = useState(true);
  const filter = {
    domain: useDeferredValue(domain.trim()),
    client: useDeferredValue(client.trim()),
    status: RESULT_FILTERS.find((f) => f.value === result)?.status,
  };

  const log = useInfiniteQuery({
    queryKey: ["querylog", filter],
    initialPageParam: undefined as number | undefined,
    queryFn: ({ pageParam }) =>
      call(
        api.GET("/api/querylog", {
          params: {
            query: {
              limit: 100,
              before: pageParam,
              domain: filter.domain || undefined,
              client: filter.client || undefined,
              status: filter.status,
            },
          },
        }),
      ),
    getNextPageParam: (page) => page.nextBefore ?? undefined,
    refetchInterval: live ? 5_000 : false,
  });

  const items = log.data?.pages.flatMap((p) => p.items) ?? [];

  return (
    <>
      <PageHeader title="Queries" description="Every DNS question your devices asked, newest first.">
        <div className="flex items-center gap-2">
          <Switch id="live" checked={live} onCheckedChange={setLive} />
          <Label htmlFor="live">Update live</Label>
        </div>
      </PageHeader>

      <div className="mb-4 grid gap-3 sm:grid-cols-[2fr_1fr_1fr]">
        <Input
          placeholder="Search domains"
          value={domain}
          onChange={(e) => setDomain(e.target.value)}
          aria-label="Search domains"
        />
        <Input
          placeholder="Device IP or name"
          value={client}
          onChange={(e) => setClient(e.target.value)}
          aria-label="Device IP or name"
        />
        <Select value={result} onValueChange={setResult}>
          <SelectTrigger aria-label="Result" className="w-full">
            <SelectValue />
          </SelectTrigger>
          <SelectContent>
            {RESULT_FILTERS.map((f) => (
              <SelectItem key={f.value} value={f.value}>
                {f.label}
              </SelectItem>
            ))}
          </SelectContent>
        </Select>
      </div>

      <div className="rounded-md border bg-card">
        <Table>
          <TableHeader>
            <TableRow>
              <TableHead className="w-24">Time</TableHead>
              <TableHead className="hidden w-36 sm:table-cell">Device</TableHead>
              <TableHead>Domain</TableHead>
              <TableHead>Result</TableHead>
              <TableHead className="hidden text-right sm:table-cell">Took</TableHead>
              <TableHead className="w-24" />
            </TableRow>
          </TableHeader>
          <TableBody>
            {items.map((item) => (
              <QueryRow key={item.id} item={item} />
            ))}
            {!log.isLoading && items.length === 0 && (
              <TableRow>
                <TableCell colSpan={6} className="py-10 text-center text-muted-foreground">
                  No queries match. Point a device's DNS at this server, or clear the filters.
                </TableCell>
              </TableRow>
            )}
          </TableBody>
        </Table>
      </div>

      {log.hasNextPage && (
        <div className="mt-4 flex justify-center">
          <Button variant="outline" onClick={() => log.fetchNextPage()} disabled={log.isFetchingNextPage}>
            {log.isFetchingNextPage ? "Loading…" : "Load older queries"}
          </Button>
        </div>
      )}
    </>
  );
}

function QueryRow({ item }: { item: Schemas["QueryLogItem"] }) {
  const blocked = item.status === "Blocked" || item.status === "BlockedCname";
  const addRule = useAction(
    (type: Schemas["ListType"]) =>
      call(api.POST("/api/rules", { body: { type, match: "Exact", value: item.name, enabled: true, comment: null } })),
    (_, type) => (type === "Block" ? `Blocked ${item.name}` : `Allowed ${item.name}`),
  );

  let reason: string | null = null;
  if (item.status === "BlockedCname")
    reason = item.blockedCname ? `Alias of ${item.blockedCname}` : "Behind a stopped alias";
  else if (blocked || item.status === "Allowed")
    reason =
      item.blockSource === "Rule"
        ? item.blockSourceName
          ? `Your rule: ${item.blockSourceName}`
          : "One of your rules"
        : (item.blockSourceName ?? null);
  else if (item.status === "Local") reason = "Your local DNS";
  else if (item.status === "KeptPrivate") reason = "Not sent to public upstreams";
  else if (item.upstream === "cache") reason = "Skjold's cache";
  else if (item.upstream === "cache (stale)") reason = "An old answer from Skjold's cache (no upstream answered)";
  else if (item.upstream) reason = item.upstream;

  return (
    <TableRow className="group">
      <TableCell className="text-muted-foreground" title={item.timestamp}>
        {formatTime(item.timestamp)}
      </TableCell>
      <TableCell className="hidden max-w-56 sm:table-cell">
        {item.client ? <ClientLabel address={item.client} names={item.clientNames} /> : <Hidden />}
      </TableCell>
      <TableCell className="max-w-80">
        <div className="truncate" title={item.name}>
          {item.name || <Hidden />}
        </div>
        <div className="text-xs text-muted-foreground">
          {item.type}
          {item.rCode !== "NOERROR" && <span className="ml-2">{item.rCode}</span>}
          <span className="ml-2 sm:hidden">{item.client ? (item.clientNames?.[0] ?? item.client) : <Hidden />}</span>
        </div>
      </TableCell>
      <TableCell>
        <StatusBadge status={item.status} />
        {reason && (
          <div className="max-w-64 truncate text-xs text-muted-foreground" title={reason}>
            {reason}
          </div>
        )}
      </TableCell>
      <TableCell className="hidden text-right text-muted-foreground sm:table-cell">
        {item.durationMs.toFixed(1)} ms
      </TableCell>
      <TableCell className="text-right">
        {item.name && (
          <Button
            size="sm"
            variant="ghost"
            className="opacity-0 group-hover:opacity-100 focus-visible:opacity-100"
            disabled={addRule.isPending}
            onClick={() => addRule.mutate(blocked ? "Allow" : "Block")}
          >
            {blocked ? "Allow" : "Block"}
          </Button>
        )}
      </TableCell>
    </TableRow>
  );
}

/** A domain or client the query log was told not to keep (Settings → Privacy). */
function Hidden() {
  return <span className="text-muted-foreground italic">hidden</span>;
}
