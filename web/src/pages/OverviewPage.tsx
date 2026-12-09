import { useState } from "react";
import { useSearchParams } from "react-router";
import { Bar, BarChart, CartesianGrid, XAxis, YAxis } from "recharts";
import { useInstances, useOverview, useSettings, useStatus } from "@/api/hooks";
import { PageHeader } from "@/components/Layout";
import { Panel } from "@/components/Panel";
import { RankedList } from "@/components/RankedList";
import { Alert, AlertDescription } from "@/components/ui/alert";
import { Select, SelectContent, SelectItem, SelectTrigger, SelectValue } from "@/components/ui/select";
import { ChartContainer, ChartTooltip, ChartTooltipContent, type ChartConfig } from "@/components/ui/chart";
import { Skeleton } from "@/components/ui/skeleton";
import { formatNumber, formatPercent } from "@/lib/format";
import { cn } from "@/lib/utils";

const RANGES = [
  { hours: 1, label: "Last hour" },
  { hours: 24, label: "24 hours" },
  { hours: 24 * 7, label: "7 days" },
];

const chartConfig = {
  allowed: { label: "Let through", color: "var(--allowed)" },
  blocked: { label: "Stopped", color: "var(--blocked)" },
} satisfies ChartConfig;

const UPSTREAM_NAMES: Record<string, string> = {
  blocked: "Skjold (stopped)",
  none: "No answer",
  cache: "Skjold's cache",
  local: "Your local DNS",
};

export function OverviewPage() {
  const [hours, setHours] = useState(24);
  const range = RANGES.find((r) => r.hours === hours)!;
  const { data: status } = useStatus();
  // Which instance's numbers: this one (the default), another one, or all added up. Kept in the URL.
  const [params, setParams] = useSearchParams();
  const { data: instances } = useInstances();
  const others = instances?.members ?? [];
  const requested = params.get("instance") ?? "self";
  const instance = requested === "all" || others.some((m) => m.instanceId === requested) ? requested : "self";
  const setInstance = (value: string) =>
    setParams(
      (p) => {
        if (value === "self") p.delete("instance");
        else p.set("instance", value);
        return p;
      },
      { replace: true },
    );
  const { data: overview } = useOverview(hours, instance);
  const summary = overview?.summary;
  const timeline = overview?.timeline;
  const missing = overview?.sources.filter((s) => !s.included) ?? [];
  // Lists the privacy setting keeps empty aren't shown (Settings → Privacy).
  const { data: settings } = useSettings();
  const privacy = settings?.queryLogPrivacy ?? "Everything";
  const showDomains = privacy === "Everything";
  const showClients = privacy !== "HideDomainsAndClients";

  const answered = summary ? summary.cachedQueries + summary.forwardedQueries : 0;
  const cachePercent = summary && answered > 0 ? Math.round((1000 * summary.cachedQueries) / answered) / 10 : 0;

  const tickFormat = (iso: string) => {
    const d = new Date(iso);
    return hours > 24
      ? d.toLocaleDateString(undefined, { weekday: "short", hour: "2-digit" })
      : d.toLocaleTimeString(undefined, { hour: "2-digit", minute: "2-digit" });
  };

  return (
    <div className="space-y-5">
      <section>
        <PageHeader title="Overview">
          {others.length > 0 && (
            <Select value={instance} onValueChange={setInstance}>
              <SelectTrigger aria-label="Instance" className="min-w-44 bg-card">
                <SelectValue />
              </SelectTrigger>
              <SelectContent>
                <SelectItem value="self">{instances?.self.name ?? "This instance"} (this one)</SelectItem>
                {others.map((m) => (
                  <SelectItem key={m.instanceId} value={m.instanceId}>
                    {m.name}
                  </SelectItem>
                ))}
                <SelectItem value="all">All instances</SelectItem>
              </SelectContent>
            </Select>
          )}
          <div role="group" aria-label="Time range" className="flex rounded-md border bg-card p-0.5">
            {RANGES.map((r) => (
              <button
                key={r.hours}
                type="button"
                onClick={() => setHours(r.hours)}
                aria-pressed={r.hours === hours}
                className={cn(
                  "rounded-sm px-3 py-1 text-sm transition-colors focus-visible:ring-2 focus-visible:ring-ring focus-visible:outline-none",
                  r.hours === hours
                    ? "bg-primary text-primary-foreground"
                    : "text-muted-foreground hover:text-foreground",
                )}
              >
                {r.label}
              </button>
            ))}
          </div>
        </PageHeader>

        {missing.length > 0 && (
          <Alert className="mb-5">
            <AlertDescription>
              {missing.map((s) => (
                <span key={s.id} className="block">
                  <span className="font-medium text-foreground">{s.name}</span> isn't included: {s.error}.
                </span>
              ))}
            </AlertDescription>
          </Alert>
        )}

        <div className="mb-5 grid grid-cols-2 gap-3 sm:grid-cols-3 lg:grid-cols-5 lg:gap-5">
          <Stat
            label="Queries"
            value={summary && formatNumber(summary.totalQueries)}
            detail={
              showClients && summary && summary.uniqueClients > 0
                ? `from ${formatNumber(summary.uniqueClients)} ${summary.uniqueClients === 1 ? "device" : "devices"}`
                : range.label.toLowerCase()
            }
          />
          <Stat
            label="Stopped"
            tone="blocked"
            value={summary && formatNumber(summary.blockedQueries)}
            detail={summary && `${formatPercent(summary.blockedPercent)} of all queries`}
          />
          <Stat
            label="Domains on block lists"
            value={status && formatNumber(status.filter.blockedDomains)}
            detail={
              status &&
              `${status.filter.enabledLists} ${status.filter.enabledLists === 1 ? "list" : "lists"}, ${status.filter.enabledRules} ${status.filter.enabledRules === 1 ? "rule" : "rules"}`
            }
          />
          <Stat
            label="Answered from cache"
            value={summary && (answered > 0 ? formatPercent(cachePercent) : "–")}
            detail={summary && `${formatNumber(summary.cachedQueries)} answers`}
          />
          <Stat
            label="Upstream response"
            className="col-span-2 sm:col-span-1"
            value={summary && (summary.averageUpstreamMs > 0 ? summary.averageUpstreamMs : "–")}
            unit={summary && summary.averageUpstreamMs > 0 ? "ms" : undefined}
            detail="on average"
          />
        </div>

        <Panel
          title="Questions over time"
          actions={
            <div className="flex gap-5 text-sm text-muted-foreground">
              <span className="flex items-center gap-1.5">
                <span className="size-2.5 rounded-sm bg-allowed" /> Let through
              </span>
              <span className="flex items-center gap-1.5">
                <span className="size-2.5 rounded-sm bg-blocked" /> Stopped
              </span>
            </div>
          }
        >
          <ChartContainer config={chartConfig} className="aspect-auto h-64 w-full">
            <BarChart data={timeline ?? []} barCategoryGap="12%" margin={{ left: 0, right: 0 }}>
              <CartesianGrid vertical={false} />
              <XAxis dataKey="start" tickFormatter={tickFormat} tickLine={false} axisLine={false} minTickGap={48} />
              <YAxis width={40} tickLine={false} axisLine={false} allowDecimals={false} />
              <ChartTooltip
                cursor={{ fill: "var(--muted)" }}
                content={
                  <ChartTooltipContent
                    labelFormatter={(_, payload) => payload?.[0] && tickFormat(payload[0].payload.start)}
                  />
                }
              />
              <Bar dataKey="allowed" stackId="q" fill="var(--color-allowed)" isAnimationActive={false} />
              <Bar dataKey="blocked" stackId="q" fill="var(--color-blocked)" isAnimationActive={false} />
            </BarChart>
          </ChartContainer>
        </Panel>
      </section>

      {/* One grid, so the lists close ranks when the privacy setting hides some. */}
      <div className="grid gap-5 md:grid-cols-3">
        {showDomains && (
          <>
            <RankedList title="Most stopped" tone="blocked" items={overview?.topBlocked} empty="Nothing stopped yet." />
            <RankedList title="Most asked for" items={overview?.topDomains} empty="No queries yet." />
          </>
        )}
        {showClients && (
          <RankedList
            title="Busiest devices"
            tone="neutral"
            items={overview?.topClients}
            empty="No devices have asked anything yet."
          />
        )}
        <RankedList title="Record types" tone="neutral" items={overview?.queryTypes} empty="No queries yet." />
        <RankedList
          title="Answered by"
          tone="neutral"
          items={overview?.upstreams.map((u) => ({
            ...u,
            name: UPSTREAM_NAMES[u.name] ?? u.name,
          }))}
          empty="No queries yet."
        />
      </div>
    </div>
  );
}

/** One number in the row at the top: a label, the value, and a short line under it. */
function Stat({
  label,
  value,
  unit,
  detail,
  tone,
  className,
}: {
  label: string;
  value: React.ReactNode;
  unit?: string;
  detail?: React.ReactNode;
  tone?: "blocked";
  className?: string;
}) {
  return (
    <div className={cn("rounded-md border bg-card px-4 py-3.5", className)}>
      <div className="text-sm text-muted-foreground">{label}</div>
      {value === undefined ? (
        <Skeleton className="my-1.5 h-7 w-20" />
      ) : (
        <div className={cn("mt-1 font-display text-3xl tabular-nums", tone === "blocked" && "text-blocked")}>
          {value}
          {unit && <span className="ml-1 text-base font-medium text-muted-foreground">{unit}</span>}
        </div>
      )}
      {detail && <div className="mt-1 truncate text-sm text-muted-foreground">{detail}</div>}
    </div>
  );
}
