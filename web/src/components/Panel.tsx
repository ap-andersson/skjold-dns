import { cn } from "@/lib/utils";

/**
 * A bordered box that groups one piece of content, with an optional title, description and actions.
 * `bare` drops the box, for sections inside a box that's already there (like the Settings tabs).
 */
export function Panel({
  title,
  description,
  actions,
  bare,
  className,
  children,
}: {
  title?: React.ReactNode;
  description?: React.ReactNode;
  actions?: React.ReactNode;
  bare?: boolean;
  className?: string;
  children: React.ReactNode;
}) {
  return (
    <section className={cn(bare ? "p-5" : "rounded-md border bg-card p-5", className)}>
      {(title || description || actions) && (
        <header className="mb-4 flex flex-wrap items-start justify-between gap-x-4 gap-y-3">
          <div className="min-w-0">
            {title && <h2 className="font-wide font-semibold">{title}</h2>}
            {description && (
              <p className={cn("max-w-3xl text-sm text-muted-foreground", title && "mt-1")}>{description}</p>
            )}
          </div>
          {actions}
        </header>
      )}
      {children}
    </section>
  );
}

/** A table that runs edge to edge at the bottom of a panel, under its header. */
export function PanelTable({ children }: { children: React.ReactNode }) {
  return (
    <div className="-mx-5 -mb-5 border-t [&_td:first-child]:pl-5 [&_td:last-child]:pr-5 [&_th:first-child]:pl-5 [&_th:last-child]:pr-5">
      {children}
    </div>
  );
}
