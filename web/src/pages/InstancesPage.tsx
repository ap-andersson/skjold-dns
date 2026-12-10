import { Trash2 } from "lucide-react";
import { useEffect, useState } from "react";
import { toast } from "sonner";
import { api, call, type Schemas } from "@/api/client";
import { useAction, useInstances } from "@/api/hooks";
import { Panel, PanelTable } from "@/components/Panel";
import { ConfirmButton } from "@/components/ConfirmButton";
import { Field } from "@/components/Field";
import { Fingerprint } from "@/components/Fingerprint";
import { JoinForm } from "@/components/JoinForm";
import { PageHeader } from "@/components/Layout";
import { Alert, AlertDescription, AlertTitle } from "@/components/ui/alert";
import { Button } from "@/components/ui/button";
import {
  Dialog,
  DialogContent,
  DialogDescription,
  DialogFooter,
  DialogHeader,
  DialogTitle,
} from "@/components/ui/dialog";
import { Select, SelectContent, SelectItem, SelectTrigger, SelectValue } from "@/components/ui/select";
import { Input } from "@/components/ui/input";
import { Table, TableBody, TableCell, TableHead, TableHeader, TableRow } from "@/components/ui/table";
import { copyText } from "@/lib/clipboard";
import { formatRelative } from "@/lib/format";

export function InstancesPage() {
  const { data } = useInstances();
  if (!data) return null;
  const self = data.self;

  return (
    <>
      <PageHeader
        title="Instances"
        description="Run Skjold on two or more machines so DNS keeps working when one is down. One instance is the primary; the others copy its lists, rules, settings and password. You can make changes on any of them."
      />

      <div className="space-y-5">
        <Panel title="This instance">
          {/* Re-mount when the saved values change, so the form shows them. */}
          <InstanceForm key={JSON.stringify(toInput(self))} instance={self} />
        </Panel>

        {self.role === "Replica" ? (
          <ReplicaStatus instance={self} />
        ) : (
          <>
            {self.superseded ? (
              <Superseded instance={self} />
            ) : (
              <>
                <Members self={self} members={data.members} />
                {data.members.length === 0 && <JoinElsewhere self={self} />}
              </>
            )}
          </>
        )}
      </div>
    </>
  );
}

function Members({ self, members }: { self: Schemas["InstanceResponse"]; members: Schemas["MemberInfo"][] }) {
  const [code, setCode] = useState<Schemas["JoinCodeResponse"] | null>(null);
  const create = useAction(() =>
    call(
      api.POST("/api/instances/join-codes", {
        body: { ownAddress: window.location.origin },
      }),
    ),
  );
  const remove = useAction(
    (member: Schemas["MemberInfo"]) =>
      call(
        api.DELETE("/api/instances/{id}", {
          params: { path: { id: member.instanceId } },
        }),
      ),
    (_, member) => `${member.name} removed`,
  );

  return (
    <Panel
      title="Other instances"
      description="They copy everything from this instance, the primary. Changes reach them within a second."
      actions={
        <Button
          className="shrink-0"
          disabled={create.isPending}
          onClick={() =>
            create.mutate(undefined, {
              onSuccess: (created) => setCode(created),
            })
          }
        >
          Add an instance
        </Button>
      }
    >
      <PanelTable>
        <Table>
          <TableHeader>
            <TableRow>
              <TableHead>Name</TableHead>
              <TableHead>Status</TableHead>
              <TableHead>Last seen</TableHead>
              <TableHead className="w-10">
                <span className="sr-only">Remove</span>
              </TableHead>
            </TableRow>
          </TableHeader>
          <TableBody>
            {members.map((member) => (
              <TableRow key={member.instanceId}>
                <TableCell>
                  {member.url ? (
                    <a href={member.url} className="font-medium hover:underline">
                      {member.name}
                    </a>
                  ) : (
                    <span className="font-medium">{member.name}</span>
                  )}
                  <div className="text-xs text-muted-foreground">{member.url ?? member.remoteAddress}</div>
                </TableCell>
                <TableCell>
                  {!member.connected ? (
                    <Status tone="off">Offline</Status>
                  ) : member.appliedVersion === self.configVersion ? (
                    <Status tone="on">Connected, up to date</Status>
                  ) : (
                    <Status tone="on">Connected, catching up</Status>
                  )}
                  <ClockWarning offsetMs={member.clockOffsetMs} />
                </TableCell>
                <TableCell className="text-muted-foreground">
                  {member.lastSeen ? formatRelative(member.lastSeen) : `joined ${formatRelative(member.joinedAt)}`}
                </TableCell>
                <TableCell>
                  <ConfirmButton
                    variant="ghost"
                    size="icon"
                    aria-label={`Remove ${member.name}`}
                    title={`Remove ${member.name}?`}
                    description="It stops getting changes from this instance. DNS on it keeps running with the settings it has, until you make it join again or leave the group there."
                    confirmLabel="Remove"
                    onConfirm={() => remove.mutate(member)}
                  >
                    <Trash2 />
                  </ConfirmButton>
                </TableCell>
              </TableRow>
            ))}
            {members.length === 0 && (
              <TableRow>
                <TableCell colSpan={4} className="py-8 text-center text-muted-foreground">
                  None yet. Add one to keep DNS working when this machine is down.
                </TableCell>
              </TableRow>
            )}
          </TableBody>
        </Table>
      </PanelTable>
      {/* Re-mount per code so the countdown starts fresh. */}
      <JoinCodeDialog key={code?.code ?? "none"} code={code} onClose={() => setCode(null)} />
    </Panel>
  );
}

function JoinCodeDialog({ code, onClose }: { code: Schemas["JoinCodeResponse"] | null; onClose: () => void }) {
  const remaining = useCountdown(code?.expiresAt);
  const expired = code !== null && remaining <= 0;
  const address = code?.primaryAddress ?? window.location.origin;

  return (
    <Dialog open={code !== null} onOpenChange={(open) => !open && onClose()}>
      <DialogContent>
        <DialogHeader>
          <DialogTitle>Add an instance</DialogTitle>
          <DialogDescription>
            Start Skjold on the other machine with the same compose file, open its web page, choose{" "}
            <span className="text-foreground">Join an existing setup</span>, and enter the address and code. It then
            shows the certificate it found: it should be this one.
          </DialogDescription>
        </DialogHeader>
        <dl className="space-y-4">
          <div>
            <dt className="text-sm text-muted-foreground">Primary's address</dt>
            <dd className="mt-1 text-lg font-medium break-all select-all">{address}</dd>
          </div>
          <div>
            <dt className="text-sm text-muted-foreground">Join code</dt>
            <dd
              className={`mt-1 font-mono text-2xl font-semibold tracking-wider whitespace-nowrap select-all ${expired ? "text-muted-foreground line-through" : ""}`}
            >
              {code?.code}
            </dd>
          </div>
          {code && (
            <div>
              <dt className="text-sm text-muted-foreground">Certificate, for comparing</dt>
              <dd className="mt-1">
                <Fingerprint value={code.fingerprint} />
              </dd>
            </div>
          )}
        </dl>
        <p className="text-sm text-muted-foreground" aria-live="polite">
          {expired
            ? "This code has expired. Close this and make a new one."
            : `Works once, for ${formatCountdown(remaining)} more.`}
        </p>
        <DialogFooter>
          <Button
            variant="outline"
            disabled={expired}
            onClick={async () => {
              if (code && (await copyText(code.code))) toast.success("Code copied");
              else toast.error("Couldn't copy. Select the code and copy it by hand.");
            }}
          >
            Copy code
          </Button>
          <Button onClick={onClose}>Done</Button>
        </DialogFooter>
      </DialogContent>
    </Dialog>
  );
}

/** A primary that was away while another instance was made the primary: the user decides. */
export function Superseded({ instance }: { instance: Schemas["InstanceResponse"] }) {
  const superseded = instance.superseded!;
  const rejoin = useAction(
    () => call(api.POST("/api/instance/rejoin")),
    `Rejoined. ${superseded.name} is the primary.`,
  );
  const leave = useAction(
    () => call(api.POST("/api/instance/leave")),
    "Left the group. This instance now stands on its own.",
  );
  return (
    <Panel title={`${superseded.name} is now the primary`}>
      <div className="space-y-4">
        <p>
          {superseded.name} was made the primary while this instance was away. This instance still answers DNS with its
          own settings, but refuses changes until you decide.
        </p>
        <p className="text-sm text-muted-foreground">
          Rejoining replaces this instance's lists, rules, settings and password with {superseded.name}'s. Anything
          changed here while the two were apart is dropped.
        </p>
        <div className="flex flex-wrap gap-2">
          <Button onClick={() => rejoin.mutate(undefined)} disabled={rejoin.isPending}>
            Rejoin as a replica
          </Button>
          <ConfirmButton
            variant="outline"
            title="Leave the group?"
            description={`This instance keeps its own settings and stands on its own. ${superseded.name} and the others carry on without it; remove it there.`}
            confirmLabel="Leave the group"
            onConfirm={() => leave.mutate(undefined)}
          >
            Leave the group
          </ConfirmButton>
        </div>
      </div>
    </Panel>
  );
}

/** A standalone primary can instead join another group (its config is replaced). */
function JoinElsewhere({ self }: { self: Schemas["InstanceResponse"] }) {
  const [open, setOpen] = useState(false);
  return (
    <Panel
      title="Join another instance instead"
      description="If you already run Skjold elsewhere, this instance can copy that one. Its own lists, rules, local DNS, settings, password and API keys are replaced. The query history stays."
    >
      {open ? (
        <div className="max-w-sm">
          <JoinForm
            defaultName={self.name}
            submitLabel="Replace this setup and join"
            onJoined={(instance) => toast.success(`Joined ${instance.sync.primaryName ?? "the primary"}`)}
          />
        </div>
      ) : (
        <Button variant="outline" onClick={() => setOpen(true)}>
          Join another instance
        </Button>
      )}
    </Panel>
  );
}

function ReplicaStatus({ instance }: { instance: Schemas["InstanceResponse"] }) {
  const sync = instance.sync;
  const syncNow = useAction(() => call(api.POST("/api/instance/sync")), "Synced with the primary");
  const leave = useAction(
    () => call(api.POST("/api/instance/leave")),
    (result) =>
      result.primaryNotified
        ? "Left the group. This instance now stands on its own."
        : "Left the group. The primary couldn't be reached, so remove this instance there too.",
  );
  const primaryName = sync.primaryName ?? "The primary";
  const promote = useAction(
    () =>
      call(
        api.POST("/api/instance/promote", {
          body: { ownAddress: window.location.origin },
        }),
      ),
    (result) =>
      result.handedOver
        ? `This instance is now the primary. ${result.oldPrimaryName ?? "The old primary"} is a replica now.`
        : `This instance is now the primary. ${result.oldPrimaryName ?? "The old primary"} couldn't be reached; it asks before rejoining when it's back.`,
  );

  return (
    <Panel title={`Copying from ${sync.primaryName ?? "the primary"}`}>
      <div className="space-y-4">
        {sync.removed ? (
          <Alert variant="destructive">
            <AlertTitle>Removed from the group</AlertTitle>
            <AlertDescription>
              The primary no longer accepts this instance. DNS keeps working with the last copied settings. Leave the
              group to manage this instance on its own, or leave and then join again with a new code.
            </AlertDescription>
          </Alert>
        ) : sync.connected ? (
          <p>
            <Status tone="on">Connected</Status>
            <br />
            Changes, wherever you make them, reach this instance within a second.
            {sync.lastChange && <> Last change {formatRelative(sync.lastChange)}.</>}
            <ClockWarning offsetMs={sync.clockOffsetMs} />
          </p>
        ) : sync.lastError ? (
          <Alert variant="destructive">
            <AlertTitle>Can't reach the primary</AlertTitle>
            <AlertDescription>
              {sync.lastError}. DNS keeps working with the last copied settings
              {sync.lastSuccess ? `, from ${formatRelative(sync.lastSuccess)}` : ""}. Changes can't be saved until it's
              back.
            </AlertDescription>
          </Alert>
        ) : (
          <p>Connecting to the primary…</p>
        )}
        <p className="text-sm text-muted-foreground">
          You can make changes on any instance; they are saved on the primary:{" "}
          {instance.primaryUrl ? (
            <a href={instance.primaryUrl} className="text-foreground hover:underline">
              {instance.primaryUrl.replace(/^http:\/\//, "")}
            </a>
          ) : null}
        </p>
        <div className="flex flex-wrap gap-2">
          <Button variant="outline" onClick={() => syncNow.mutate(undefined)} disabled={syncNow.isPending}>
            Sync now
          </Button>
          <ConfirmButton
            variant="outline"
            title="Make this instance the primary?"
            description={
              sync.connected
                ? `${primaryName} hands over and becomes a replica. The other instances follow this one within seconds, and changes are saved here from then on.`
                : `${primaryName} can't be reached, so this instance takes over with the settings it has. The other instances follow within seconds. When ${primaryName} comes back, it asks before rejoining.`
            }
            confirmLabel="Make primary"
            onConfirm={() => promote.mutate(undefined)}
          >
            Make this the primary
          </ConfirmButton>
          <ConfirmButton
            variant="outline"
            title="Leave the group?"
            description="This instance keeps the lists, rules, settings and password it copied last, and you manage it on its own from then on. The primary is told to drop it."
            confirmLabel="Leave the group"
            onConfirm={() => leave.mutate(undefined)}
          >
            Leave the group
          </ConfirmButton>
        </div>
      </div>
    </Panel>
  );
}

function InstanceForm({ instance }: { instance: Schemas["InstanceResponse"] }) {
  const [form, setForm] = useState<Schemas["InstanceInput"]>(() => toInput(instance));

  const save = useAction(
    (body: Schemas["InstanceInput"]) => call(api.PUT("/api/instance", { body })),
    "Instance saved",
  );
  const set = <K extends keyof Schemas["InstanceInput"]>(key: K, value: Schemas["InstanceInput"][K]) =>
    setForm((f) => ({ ...f, [key]: value }));

  return (
    <form
      className="space-y-5"
      onSubmit={(e) => {
        e.preventDefault();
        save.mutate({ ...form, publicUrl: form.publicUrl?.trim() || null });
      }}
    >
      <div className="grid items-start gap-5 md:grid-cols-[1fr_1.5fr_auto]">
        <Field id="name" label="Name" hint="Shown in the header and on the other instances.">
          <Input id="name" required value={form.name} onChange={(e) => set("name", e.target.value)} />
        </Field>
        <Field
          id="publicUrl"
          label="This instance's address"
          hint="How the other instances reach this one, such as https://192.168.1.2:9443. Filled in when instances join."
        >
          <Input
            id="publicUrl"
            type="url"
            value={form.publicUrl ?? ""}
            onChange={(e) => set("publicUrl", e.target.value)}
          />
        </Field>
        <Field id="retention" label="Keep query history (days)">
          <Input
            id="retention"
            type="number"
            min={1}
            max={365}
            value={form.queryLogRetentionDays}
            onChange={(e) => set("queryLogRetentionDays", Number(e.target.value))}
          />
        </Field>
      </div>
      <Field
        id="maxConcurrent"
        label="Questions handled at once"
        hint="Room for questions waiting for an upstream answer. Normally only a handful wait, because answers take milliseconds; this matters when an upstream stops answering and questions wait until they time out. One device may use a quarter of the room (see Settings → Rate limit). The memory is the most it can use."
      >
        <Select
          value={String(form.maxConcurrentQueries ?? 1024)}
          onValueChange={(v) => set("maxConcurrentQueries", Number(v))}
        >
          <SelectTrigger id="maxConcurrent" className="w-full max-w-md">
            <SelectValue />
          </SelectTrigger>
          <SelectContent>
            {CONCURRENCY_CHOICES.map((c) => (
              <SelectItem key={c.value} value={String(c.value)}>
                {c.label}
              </SelectItem>
            ))}
          </SelectContent>
        </Select>
      </Field>
      <div className="max-w-md space-y-1.5 text-sm">
        <p className="font-medium">This instance's certificate</p>
        <Fingerprint value={instance.certificateFingerprint} />
        <p className="text-muted-foreground">
          Made by Skjold for HTTPS (port 9443). Browsers warn about it once since no authority vouches for it; the
          fingerprint in the browser's certificate details should match this one.
        </p>
      </div>
      <Button type="submit" disabled={save.isPending}>
        Save instance
      </Button>
    </form>
  );
}

const CONCURRENCY_CHOICES = [
  { value: 512, label: "Small: 512 (128 per device, up to ~5 MB)" },
  { value: 1024, label: "Normal: 1024 (256 per device, up to ~10 MB)" },
  { value: 2048, label: "Large: 2048 (512 per device, up to ~20 MB)" },
  { value: 4096, label: "Very large: 4096 (1024 per device, up to ~40 MB)" },
];

function toInput(instance: Schemas["InstanceResponse"]): Schemas["InstanceInput"] {
  return {
    name: instance.name,
    publicUrl: instance.publicUrl ?? null,
    queryLogRetentionDays: instance.queryLogRetentionDays,
    maxConcurrentQueries: instance.maxConcurrentQueries,
  };
}

/** A connection state: a green dot and text when connected, a grey dot when not. */
function Status({ tone, children }: { tone: "on" | "off"; children: React.ReactNode }) {
  return (
    <span
      className={`inline-flex items-center gap-2 font-medium ${tone === "on" ? "text-online" : "text-muted-foreground"}`}
    >
      <span
        aria-hidden
        className={`size-2 rounded-full ${tone === "on" ? "bg-online shadow-[0_0_0_3px] shadow-online/20" : "bg-muted-foreground/50"}`}
      />
      {children}
    </span>
  );
}

/** Pauses ("block for 10 minutes") end at a clock time, so clocks that disagree make instances resume at different moments. */
function ClockWarning({ offsetMs }: { offsetMs: number | null | undefined }) {
  if (offsetMs == null || Math.abs(offsetMs) < 2000) return null;
  const seconds = (Math.abs(offsetMs) / 1000).toFixed(1);
  return (
    <span className="block text-xs text-blocked">
      Clock {seconds} s {offsetMs > 0 ? "ahead of" : "behind"} the primary. Check its time sync (NTP).
    </span>
  );
}

/** Seconds until the given time, updated every second. */
function useCountdown(until: string | undefined) {
  const [now, setNow] = useState(() => Date.now());
  useEffect(() => {
    if (!until) return;
    const timer = window.setInterval(() => setNow(Date.now()), 1000);
    return () => window.clearInterval(timer);
  }, [until]);
  return until ? Math.max(0, Math.round((new Date(until).getTime() - now) / 1000)) : 0;
}

function formatCountdown(seconds: number) {
  const m = Math.floor(seconds / 60);
  const s = seconds % 60;
  return `${m}:${s.toString().padStart(2, "0")}`;
}
