import { useEffect, useState } from "react";
import type { Schemas } from "@/api/client";
import { markLogSeen, useEvents } from "@/api/hooks";
import { InstancePicker } from "@/components/InstancePicker";
import { PageHeader } from "@/components/Layout";
import { MissingSources } from "@/components/MissingSources";
import { Panel } from "@/components/Panel";
import { Button } from "@/components/ui/button";
import { Select, SelectContent, SelectItem, SelectTrigger, SelectValue } from "@/components/ui/select";
import { formatDateTime, formatDuration, formatNumber, formatRelative } from "@/lib/format";
import { useInstanceChoice } from "@/lib/instanceChoice";
import { cn } from "@/lib/utils";

type Event = Schemas["EventItem"];
type Level = Schemas["EventLevel"];

const LEVEL_FILTERS: { value: Level; label: string }[] = [
  { value: "Info", label: "Everything" },
  { value: "Warning", label: "Warnings and errors" },
  { value: "Error", label: "Errors only" },
];

/** What happened to the instances, in sentences: starts, changes, and problems with when they began and ended. */
export function LogPage() {
  const choice = useInstanceChoice();
  const [level, setLevel] = useState<Level>("Info");
  const events = useEvents(choice.instance, level);
  const pages = events.data?.pages ?? [];
  const items = pages.flatMap((p) => p.items);
  const first = pages[0];
  const showInstance = choice.instance === "all";

  // Seeing the log clears the dot in the menu.
  useEffect(() => {
    if (events.data) markLogSeen();
  }, [events.data]);

  return (
    <div className="space-y-5">
      <PageHeader
        title="Log"
        description="What happened: starts and stops, changes, and problems with when they began and ended. Kept for 30 days."
      >
        <InstancePicker choice={choice} />
        <Select value={level} onValueChange={(v) => setLevel(v as Level)}>
          <SelectTrigger aria-label="Level" className="min-w-48 bg-card">
            <SelectValue />
          </SelectTrigger>
          <SelectContent>
            {LEVEL_FILTERS.map((l) => (
              <SelectItem key={l.value} value={l.value}>
                {l.label}
              </SelectItem>
            ))}
          </SelectContent>
        </Select>
      </PageHeader>

      <MissingSources sources={first?.sources} />

      {first && first.ongoing.length > 0 && (
        <Panel title="Going on now" description="Problems that haven't ended yet. Each one ends by itself when it's over.">
          <ol className="divide-y">
            {first.ongoing.map((e) => (
              <EventRow key={`${e.instanceId}-${e.id}`} event={e} showInstance={showInstance} />
            ))}
          </ol>
        </Panel>
      )}

      <Panel>
        {events.isPending && <p className="text-sm text-muted-foreground">Loading…</p>}
        {events.error && <p className="text-sm text-destructive">{events.error.message}</p>}
        {events.data && items.length === 0 && (
          <p className="text-sm text-muted-foreground">
            {level === "Info" ? "Nothing logged yet." : "No warnings or errors. All is well."}
          </p>
        )}
        <ol className="-my-3 divide-y">
          {items.map((e) => (
            <EventRow key={`${e.instanceId}-${e.id}`} event={e} showInstance={showInstance} />
          ))}
        </ol>
        {events.hasNextPage && (
          <div className="mt-5 border-t pt-4">
            <Button variant="outline" onClick={() => events.fetchNextPage()} disabled={events.isFetchingNextPage}>
              {events.isFetchingNextPage ? "Loading…" : "Show older"}
            </Button>
          </div>
        )}
      </Panel>
    </div>
  );
}

const LEVEL_LOOK: Record<Level, { label: string; dot: string; text: string }> = {
  Error: { label: "Error", dot: "bg-blocked", text: "font-medium text-blocked" },
  Warning: { label: "Warning", dot: "bg-warning", text: "font-medium text-warning" },
  Info: { label: "Info", dot: "bg-muted-foreground/50", text: "text-muted-foreground" },
};

function EventRow({ event, showInstance }: { event: Event; showInstance: boolean }) {
  const look = LEVEL_LOOK[event.level];
  const started = new Date(event.startedAt);
  const details = [
    showInstance ? event.instanceName : null,
    event.category,
    event.ongoing
      ? `going on since ${formatRelative(event.startedAt).replace(/^in a moment$/, "just now")}`
      : event.endedAt && event.endedAt !== event.startedAt
        ? `lasted ${formatDuration(new Date(event.endedAt).getTime() - started.getTime())}`
        : null,
    event.count > 1 ? `${formatNumber(event.count)} times` : null,
  ].filter(Boolean);

  return (
    <li className="grid gap-x-5 gap-y-1 py-3 sm:grid-cols-[9rem_6rem_1fr]">
      <time dateTime={event.startedAt} title={started.toLocaleString()} className="text-sm text-muted-foreground tabular-nums">
        {formatDateTime(event.startedAt)}
      </time>
      <span className={cn("inline-flex items-center gap-1.5 text-sm", look.text)}>
        <span aria-hidden className={cn("size-2 rounded-full", look.dot)} />
        {look.label}
      </span>
      <div className="min-w-0">
        <p className="text-sm">{event.message}</p>
        <p className="mt-0.5 text-xs text-muted-foreground">{details.join(" · ")}</p>
      </div>
    </li>
  );
}
