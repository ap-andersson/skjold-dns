import { ClientLabel } from "@/components/ClientLabel";
import { Panel } from "@/components/Panel";
import { formatNumber } from "@/lib/format";
import { cn } from "@/lib/utils";

/** names: for devices, their names, shown with the address (name) underneath. */
export type RankedItem = { name: string; count: number; names?: string[] | null };

/** A ranked list with a thin proportional bar under each name. */
export function RankedList({
  title,
  items,
  tone = "allowed",
  empty,
  action,
}: {
  title: string;
  items: RankedItem[] | undefined;
  tone?: "allowed" | "blocked" | "neutral";
  empty: string;
  action?: (item: RankedItem) => React.ReactNode;
}) {
  const max = Math.max(1, ...(items ?? []).map((i) => i.count));
  const bar = tone === "blocked" ? "bg-blocked" : tone === "allowed" ? "bg-allowed" : "bg-chart-3";

  return (
    <Panel title={title}>
      {items && items.length === 0 && <p className="text-sm text-muted-foreground">{empty}</p>}
      <ol className="space-y-2.5">
        {items?.map((item) => (
          <li key={item.name} className="group">
            <div className="flex items-baseline justify-between gap-3 text-sm">
              {item.names?.length ? (
                <ClientLabel address={item.name} names={item.names} />
              ) : (
                <span className="min-w-0 truncate" title={item.name}>
                  {item.name}
                </span>
              )}
              <span className="flex shrink-0 items-center gap-2 text-muted-foreground">
                {action && (
                  <span className="opacity-0 transition-opacity group-hover:opacity-100 focus-within:opacity-100">
                    {action(item)}
                  </span>
                )}
                {formatNumber(item.count)}
              </span>
            </div>
            <div className="mt-1 h-1 rounded-full bg-muted">
              <div className={cn("h-1 rounded-full", bar)} style={{ width: `${(item.count / max) * 100}%` }} />
            </div>
          </li>
        ))}
      </ol>
    </Panel>
  );
}
