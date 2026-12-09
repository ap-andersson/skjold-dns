import { useState } from "react";
import { Bar, BarChart, CartesianGrid, XAxis, YAxis } from "recharts";
import { useQueryTypes, useSettings, useStatus, useSummary, useTimeline, useTop, useUpstreamStats } from "@/api/hooks";
import { Panel } from "@/components/Panel";
import { RankedList } from "@/components/RankedList";
import { ChartContainer, ChartTooltip, ChartTooltipContent, type ChartConfig } from "@/components/ui/chart";
import { Skeleton } from "@/components/ui/skeleton";
import { formatNumber, formatPercent } from "@/lib/format";
import { cn } from "@/lib/utils";

const RANGES = [
  { hours: 1, label: "Last hour", phrase: "in the last hour" },
  { hours: 24, label: "24 hours", phrase: "in the last 24 hours" },
  { hours: 24 * 7, label: "7 days", phrase: "in the last 7 days" },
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
  const { data: summary } = useSummary(hours);
  const { data: timeline } = useTimeline(hours);
  // Lists the privacy setting keeps empty aren't shown (Settings → Privacy).
  const { data: settings } = useSettings();
  const privacy = settings?.queryLogPrivacy ?? "Everything";
  const showDomains = privacy === "Everything";
  const showClients = privacy !== "HideDomainsAndClients";
  const topBlocked = useTop("BlockedDomains", hours, showDomains);
  const topAllowed = useTop("Domains", hours, showDomains);
  const topClients = useTop("Clients", hours, showClients);
  const types = useQueryTypes(hours);
  const upstreams = useUpstreamStats(hours);

  const tickFormat = (iso: string) => {
    const d = new Date(iso);
    return hours > 24
      ? d.toLocaleDateString(undefined, { weekday: "short", hour: "2-digit" })
      : d.toLocaleTimeString(undefined, { hour: "2-digit", minute: "2-digit" });
  };

  return (
    <div className="space-y-5">
      <section>
        <div className="mb-6 flex flex-wrap items-start justify-between gap-4">
          <div className="max-w-3xl">
            {summary ? (
              <h1 className="font-display text-3xl leading-tight text-balance sm:text-5xl">
                <span className="text-blocked">{formatNumber(summary.blockedQueries)}</span> of{" "}
                {formatNumber(summary.totalQueries)} queries stopped {range.phrase}.
              </h1>
            ) : (
              <Skeleton className="h-24 w-full max-w-2xl" />
            )}
            {summary && status && (
              <p className="mt-3 max-w-2xl text-muted-foreground">
                That is {formatPercent(summary.blockedPercent)} of everything asked
                {showClients &&
                  summary.uniqueClients > 0 &&
                  ` by ${formatNumber(summary.uniqueClients)} ${summary.uniqueClients === 1 ? "device" : "devices"}`}
                . Skjold is guarding with {formatNumber(status.filter.blockedDomains)} domains from{" "}
                {status.filter.enabledLists} {status.filter.enabledLists === 1 ? "list" : "lists"}
                {status.filter.enabledRules > 0 && ` and ${status.filter.enabledRules} of your own rules`}
                {summary.averageUpstreamMs > 0 &&
                  `, and upstream answers take ${summary.averageUpstreamMs} ms on average`}
                .
                {summary.cachedQueries > 0 &&
                  ` ${formatPercent(
                    Math.round((1000 * summary.cachedQueries) / (summary.cachedQueries + summary.forwardedQueries)) /
                      10,
                  )} of the answers came straight from Skjold's cache.`}
              </p>
            )}
          </div>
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
            <RankedList title="Most stopped" tone="blocked" items={topBlocked.data} empty="Nothing stopped yet." />
            <RankedList title="Most asked for" items={topAllowed.data} empty="No queries yet." />
          </>
        )}
        {showClients && (
          <RankedList
            title="Busiest devices"
            tone="neutral"
            items={topClients.data}
            empty="No devices have asked anything yet."
          />
        )}
        <RankedList title="Record types" tone="neutral" items={types.data} empty="No queries yet." />
        <RankedList
          title="Answered by"
          tone="neutral"
          items={upstreams.data?.map((u) => ({
            ...u,
            name: UPSTREAM_NAMES[u.name] ?? u.name,
          }))}
          empty="No queries yet."
        />
      </div>
    </div>
  );
}
