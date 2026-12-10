import type { useInstanceChoice } from "@/lib/instanceChoice";
import { Select, SelectContent, SelectItem, SelectTrigger, SelectValue } from "@/components/ui/select";

/** The picker for useInstanceChoice. Shows nothing for an instance on its own. */
export function InstancePicker({ choice }: { choice: ReturnType<typeof useInstanceChoice> }) {
  const { instance, setInstance, instances, others } = choice;
  if (others.length === 0) return null;
  return (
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
  );
}
