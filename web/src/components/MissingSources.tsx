import type { Schemas } from "@/api/client";
import { Alert, AlertDescription } from "@/components/ui/alert";

/** Names the instances that were asked but didn't answer, and why (for pages that show several instances). */
export function MissingSources({ sources }: { sources: Schemas["OverviewSource"][] | undefined }) {
  const missing = sources?.filter((s) => !s.included) ?? [];
  if (missing.length === 0) return null;
  return (
    <Alert className="mb-5">
      <AlertDescription>
        {missing.map((s) => (
          <span key={s.id} className="block">
            <span className="font-medium text-foreground">{s.name}</span> isn't included: {s.error}.
          </span>
        ))}
      </AlertDescription>
    </Alert>
  );
}
