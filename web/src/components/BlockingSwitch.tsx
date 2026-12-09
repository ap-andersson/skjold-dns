import { ChevronDown, Pause, Play } from "lucide-react";
import { api, call } from "@/api/client";
import { useAction, useStatus } from "@/api/hooks";
import { Button } from "@/components/ui/button";
import {
  DropdownMenu,
  DropdownMenuContent,
  DropdownMenuItem,
  DropdownMenuLabel,
  DropdownMenuSeparator,
  DropdownMenuTrigger,
} from "@/components/ui/dropdown-menu";
import { formatRelative } from "@/lib/format";
import { cn } from "@/lib/utils";

const PAUSES = [
  { label: "1 minute", seconds: 60 },
  { label: "5 minutes", seconds: 5 * 60 },
  { label: "30 minutes", seconds: 30 * 60 },
  { label: "1 hour", seconds: 60 * 60 },
  { label: "Until I turn it back on", seconds: null },
];

/** The most important control: is the shield up? */
export function BlockingSwitch() {
  const { data: status } = useStatus();
  const setBlocking = useAction(
    (body: { enabled: boolean; durationSeconds: number | null }) => call(api.POST("/api/blocking", { body })),
    (_, input) => (input.enabled ? "Blocking resumed" : "Blocking paused"),
  );

  if (!status) return null;
  const active = status.blocking.active;
  const until = status.blocking.disabledUntil;

  if (!active) {
    return (
      <Button
        variant="outline"
        className="border-blocked text-blocked hover:bg-blocked-soft hover:text-blocked"
        disabled={setBlocking.isPending}
        onClick={() => setBlocking.mutate({ enabled: true, durationSeconds: null })}
      >
        <Play />
        Resume blocking
        {until && <span className="text-xs opacity-80">(auto {formatRelative(until)})</span>}
      </Button>
    );
  }

  return (
    <DropdownMenu>
      <DropdownMenuTrigger asChild>
        <Button variant="outline">
          <span className={cn("size-2 rounded-full bg-allowed")} aria-hidden />
          Blocking on
          <ChevronDown className="opacity-60" />
        </Button>
      </DropdownMenuTrigger>
      <DropdownMenuContent align="end">
        <DropdownMenuLabel className="flex items-center gap-2">
          <Pause className="size-4" /> Pause blocking for
        </DropdownMenuLabel>
        <DropdownMenuSeparator />
        {PAUSES.map((pause) => (
          <DropdownMenuItem
            key={pause.label}
            onSelect={() => setBlocking.mutate({ enabled: false, durationSeconds: pause.seconds })}
          >
            {pause.label}
          </DropdownMenuItem>
        ))}
      </DropdownMenuContent>
    </DropdownMenu>
  );
}
