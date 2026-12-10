import { useQueryClient } from "@tanstack/react-query";
import { LogOut } from "lucide-react";
import { NavLink, Outlet } from "react-router";
import { api } from "@/api/client";
import { keys, useInstance, useLogNeedsAttention, useStatus } from "@/api/hooks";
import { Button } from "@/components/ui/button";
import { BlockingSwitch } from "@/components/BlockingSwitch";
import { Logo } from "@/components/Logo";
import { Alert, AlertDescription, AlertTitle } from "@/components/ui/alert";
import { cn } from "@/lib/utils";

const NAV = [
  { to: "/", label: "Overview", end: true },
  { to: "/queries", label: "Queries" },
  { to: "/lists", label: "Lists" },
  { to: "/domains", label: "Your domains" },
  { to: "/local-dns", label: "Local DNS" },
  { to: "/instances", label: "Instances" },
  { to: "/log", label: "Log" },
  { to: "/settings", label: "Settings" },
];

export function Layout() {
  const { data: status, error } = useStatus();
  const logNeedsAttention = useLogNeedsAttention();
  const isReplica = status?.instance.role === "Replica";

  return (
    <div className="min-h-dvh">
      <header className="border-b bg-card">
        <div className="mx-auto flex max-w-6xl flex-wrap items-center gap-x-6 gap-y-2 px-4 pt-6 pb-4 sm:px-6">
          <NavLink to="/" className="flex items-center gap-3 rounded-sm">
            <Logo className="aspect-[1113/1274] h-12" />
            <span className="font-display text-3xl">SkjoldDNS</span>
          </NavLink>
          {status && (
            <span className="text-sm text-muted-foreground" title={`Instance ${status.instance.id}`}>
              {status.instance.name}
              {isReplica && " (replica)"}
            </span>
          )}
          <div className="ml-auto flex items-center gap-1">
            <BlockingSwitch />
            <LogOutButton />
          </div>
          <nav className="mt-3 -mb-4 flex w-full gap-1 overflow-x-auto [scrollbar-width:none]" aria-label="Main">
            {NAV.map((item) => (
              <NavLink
                key={item.to}
                to={item.to}
                end={item.end}
                className={({ isActive }) =>
                  cn(
                    "border-b-2 px-3 pt-1 pb-2.5 text-sm whitespace-nowrap transition-colors",
                    isActive
                      ? "border-primary font-medium text-foreground"
                      : "border-transparent text-muted-foreground hover:text-foreground",
                  )
                }
              >
                {item.label}
                {item.to === "/log" && logNeedsAttention && (
                  <span
                    className="ml-1.5 inline-block size-2 rounded-full bg-blocked align-middle"
                    title="New warnings or errors"
                    aria-label="(new warnings or errors)"
                  />
                )}
              </NavLink>
            ))}
          </nav>
        </div>
      </header>

      <main className="mx-auto max-w-6xl px-4 py-8 sm:px-6">
        {error && (
          <Alert variant="destructive" className="mb-6">
            <AlertTitle>Can't reach the SkjoldDNS API</AlertTitle>
            <AlertDescription>{error.message}. The page keeps retrying.</AlertDescription>
          </Alert>
        )}
        <GroupProblem />
        <Outlet />
      </main>
    </div>
  );
}

function LogOutButton() {
  const client = useQueryClient();
  return (
    <Button
      variant="ghost"
      size="icon"
      aria-label="Log out"
      title="Log out"
      onClick={async () => {
        await api.POST("/api/auth/logout");
        // Tell the login gate first (clearing the cache alone leaves it showing its last answer), then drop
        // everything else the session loaded, and ask the server to confirm.
        client.setQueryData(keys.auth, (state) => (state ? { ...state, authenticated: false } : state));
        client.removeQueries({ predicate: (query) => query.queryKey.join("/") !== keys.auth.join("/") });
        void client.invalidateQueries({ queryKey: keys.auth, exact: true });
      }}
    >
      <LogOut />
    </Button>
  );
}

/**
 * Shown on every page when the group needs attention: a replica that lost its primary (changes go through it),
 * or a primary that was replaced while it was away.
 */
function GroupProblem() {
  const { data: instance } = useInstance();
  if (!instance) return null;

  if (instance.superseded) {
    const name = instance.superseded.name;
    return (
      <Alert variant="destructive" className="mb-6">
        <AlertTitle>{name} is now the primary</AlertTitle>
        <AlertDescription>
          <p>
            It took over while this instance was away. DNS keeps working here with this instance's own settings, but
            changes are refused until you rejoin. <InstancesLink>Decide on the Instances page.</InstancesLink>
          </p>
        </AlertDescription>
      </Alert>
    );
  }

  const sync = instance.sync;
  if (instance.role !== "Replica" || sync.connected || !(sync.lastError || sync.removed)) return null;
  const primary = sync.primaryName ?? "the primary";
  return (
    <Alert variant="destructive" className="mb-6">
      <AlertTitle>{sync.removed ? `${primary} no longer accepts this instance` : `Can't reach ${primary}`}</AlertTitle>
      <AlertDescription>
        <p>
          {sync.removed ? (
            <>
              DNS keeps working here with the current settings.{" "}
              <InstancesLink>Leave the group or join again on the Instances page.</InstancesLink>
            </>
          ) : (
            <>
              DNS keeps working here with the current settings. Changes are saved through the primary, so they can't be
              made until it's back. If it stays down, <InstancesLink>make this instance the primary</InstancesLink>.
            </>
          )}
        </p>
      </AlertDescription>
    </Alert>
  );
}

function InstancesLink({ children }: { children: React.ReactNode }) {
  return (
    <NavLink to="/instances" className="font-medium underline underline-offset-4">
      {children}
    </NavLink>
  );
}

/** Page title with optional description and actions on the right. */
export function PageHeader({
  title,
  description,
  children,
}: {
  title: string;
  description?: React.ReactNode;
  children?: React.ReactNode;
}) {
  return (
    <div className="mb-6 flex flex-wrap items-end justify-between gap-4">
      <div className="max-w-2xl">
        <h1 className="font-display text-2xl">{title}</h1>
        {description && <p className="mt-1 text-muted-foreground">{description}</p>}
      </div>
      {children && <div className="flex flex-wrap gap-2">{children}</div>}
    </div>
  );
}
