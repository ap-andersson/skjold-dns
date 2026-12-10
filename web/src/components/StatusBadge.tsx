import type { Schemas } from "@/api/client";
import { cn } from "@/lib/utils";

const LABELS: Record<Schemas["QueryStatus"], string> = {
  Forwarded: "Let through",
  Allowed: "Allowed",
  Blocked: "Stopped",
  BlockedCname: "Stopped (CNAME)",
  Failed: "No answer",
  Invalid: "Invalid",
  Local: "Local name",
  RateLimited: "Rate limited",
  KeptPrivate: "Kept private",
};

export function StatusBadge({ status }: { status: Schemas["QueryStatus"] }) {
  const blocked = status === "Blocked" || status === "BlockedCname";
  const problem = status === "Failed" || status === "Invalid" || status === "RateLimited";
  return (
    <span
      className={cn(
        "inline-flex items-center gap-1.5 text-sm whitespace-nowrap",
        blocked && "font-medium text-blocked",
        problem && "text-muted-foreground italic",
      )}
    >
      <span
        aria-hidden
        className={cn("size-2 rounded-full", blocked ? "bg-blocked" : problem ? "bg-muted-foreground" : "bg-allowed")}
      />
      {LABELS[status]}
    </span>
  );
}
