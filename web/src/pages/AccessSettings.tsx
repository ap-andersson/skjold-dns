import { Trash2 } from "lucide-react";
import { useState } from "react";
import { toast } from "sonner";
import { api, call, type Schemas } from "@/api/client";
import { useAction, useApiKeys } from "@/api/hooks";
import { ConfirmButton } from "@/components/ConfirmButton";
import { Field } from "@/components/Field";
import { Button } from "@/components/ui/button";
import {
  Dialog,
  DialogContent,
  DialogDescription,
  DialogFooter,
  DialogHeader,
  DialogTitle,
} from "@/components/ui/dialog";
import { Input } from "@/components/ui/input";
import { Label } from "@/components/ui/label";
import { Select, SelectContent, SelectItem, SelectTrigger, SelectValue } from "@/components/ui/select";
import { Table, TableBody, TableCell, TableHead, TableHeader, TableRow } from "@/components/ui/table";
import { copyText } from "@/lib/clipboard";
import { formatRelative } from "@/lib/format";

const ACCESS_LABEL: Record<Schemas["ApiKeyAccess"], string> = {
  Read: "Read only",
  Full: "Full access",
};

/** Password and API keys. They belong to the group: a change made here reaches every instance. */
export function AccessSettings() {
  return (
    <div className="mt-12 max-w-2xl space-y-12">
      <ChangePassword />
      <ApiKeys />
    </div>
  );
}

function ChangePassword() {
  const [current, setCurrent] = useState("");
  const [next, setNext] = useState("");
  const change = useAction(
    () =>
      call(
        api.PUT("/api/auth/password", {
          body: { currentPassword: current, newPassword: next },
        }),
      ),
    "Password changed. Other browsers are logged out.",
  );
  const ready = current.length > 0 && next.length >= 8;

  return (
    <section className="space-y-5">
      <div>
        <h2 className="font-wide font-semibold">Admin password</h2>
        <p className="text-sm text-muted-foreground">
          Changing it logs out every other browser. This one stays logged in.
        </p>
      </div>
      <form
        className="grid gap-4 sm:grid-cols-[1fr_1fr_auto] sm:items-end"
        onSubmit={(e) => {
          e.preventDefault();
          if (!ready) return;
          change.mutate(undefined, {
            onSuccess: () => {
              setCurrent("");
              setNext("");
            },
          });
        }}
      >
        <Field id="pw-current" label="Current password">
          <Input
            id="pw-current"
            type="password"
            autoComplete="current-password"
            value={current}
            onChange={(e) => setCurrent(e.target.value)}
          />
        </Field>
        <Field id="pw-new" label="New password">
          <Input
            id="pw-new"
            type="password"
            autoComplete="new-password"
            value={next}
            onChange={(e) => setNext(e.target.value)}
          />
        </Field>
        <Button type="submit" variant="outline" disabled={!ready || change.isPending}>
          Change password
        </Button>
      </form>
      {next.length > 0 && next.length < 8 && (
        <p className="text-sm text-muted-foreground">The new password needs at least 8 characters.</p>
      )}
    </section>
  );
}

function ApiKeys() {
  const { data: apiKeys } = useApiKeys();
  const [name, setName] = useState("");
  const [access, setAccess] = useState<Schemas["ApiKeyAccess"]>("Read");
  const [created, setCreated] = useState<Schemas["CreatedApiKey"] | null>(null);
  const create = useAction((body: Schemas["ApiKeyInput"]) => call(api.POST("/api/auth/keys", { body })));

  return (
    <section className="space-y-5">
      <div>
        <h2 className="font-wide font-semibold">API keys</h2>
        <p className="text-sm text-muted-foreground">
          For scripts, dashboards and home automation. Send a key as{" "}
          <code className="text-foreground">Authorization: Bearer …</code>. Read-only keys can see stats, the query log
          and settings; full access can also change things. Keys can't change the password or manage keys.
        </p>
      </div>

      <form
        className="grid gap-4 sm:grid-cols-[1fr_11rem_auto] sm:items-end"
        onSubmit={(e) => {
          e.preventDefault();
          if (!name.trim()) return;
          create.mutate(
            { name: name.trim(), access },
            {
              onSuccess: (key) => {
                setName("");
                setCreated(key);
              },
            },
          );
        }}
      >
        <Field id="key-name" label="Name">
          <Input
            id="key-name"
            placeholder="Home Assistant"
            value={name}
            onChange={(e) => setName(e.target.value)}
            autoComplete="off"
          />
        </Field>
        <div className="flex flex-col gap-2">
          <Label htmlFor="key-access">Access</Label>
          <Select value={access} onValueChange={(v) => setAccess(v as Schemas["ApiKeyAccess"])}>
            <SelectTrigger id="key-access" className="w-full">
              <SelectValue />
            </SelectTrigger>
            <SelectContent>
              <SelectItem value="Read">{ACCESS_LABEL.Read}</SelectItem>
              <SelectItem value="Full">{ACCESS_LABEL.Full}</SelectItem>
            </SelectContent>
          </Select>
        </div>
        <Button type="submit" disabled={!name.trim() || create.isPending}>
          Create key
        </Button>
      </form>

      <div className="rounded-md border bg-card">
        <Table>
          <TableHeader>
            <TableRow>
              <TableHead>Name</TableHead>
              <TableHead>Access</TableHead>
              <TableHead className="hidden sm:table-cell">Created</TableHead>
              <TableHead>Last used</TableHead>
              <TableHead className="w-12" />
            </TableRow>
          </TableHeader>
          <TableBody>
            {apiKeys?.map((key) => (
              <KeyRow key={key.id} apiKey={key} />
            ))}
            {apiKeys?.length === 0 && (
              <TableRow>
                <TableCell colSpan={5} className="py-6 text-center text-muted-foreground">
                  No API keys yet.
                </TableCell>
              </TableRow>
            )}
          </TableBody>
        </Table>
      </div>

      <NewKeyDialog created={created} onClose={() => setCreated(null)} />
    </section>
  );
}

function KeyRow({ apiKey }: { apiKey: Schemas["ApiKeyInfo"] }) {
  const revoke = useAction(
    () =>
      call(
        api.DELETE("/api/auth/keys/{id}", {
          params: { path: { id: apiKey.id } },
        }),
      ),
    `Revoked ${apiKey.name}`,
  );
  return (
    <TableRow>
      <TableCell className="max-w-56 truncate font-medium">{apiKey.name}</TableCell>
      <TableCell className="whitespace-nowrap">{ACCESS_LABEL[apiKey.access]}</TableCell>
      <TableCell className="hidden whitespace-nowrap text-muted-foreground sm:table-cell">
        {formatRelative(apiKey.createdAt)}
      </TableCell>
      <TableCell className="whitespace-nowrap text-muted-foreground">
        {apiKey.lastUsedAt ? formatRelative(apiKey.lastUsedAt) : "Never"}
      </TableCell>
      <TableCell>
        <ConfirmButton
          variant="ghost"
          size="icon"
          aria-label={`Revoke ${apiKey.name}`}
          title={`Revoke ${apiKey.name}?`}
          description="Anything using this key stops working right away."
          confirmLabel="Revoke"
          onConfirm={() => revoke.mutate(undefined)}
        >
          <Trash2 />
        </ConfirmButton>
      </TableCell>
    </TableRow>
  );
}

function NewKeyDialog({ created, onClose }: { created: Schemas["CreatedApiKey"] | null; onClose: () => void }) {
  return (
    <Dialog open={created !== null} onOpenChange={(open) => !open && onClose()}>
      <DialogContent>
        <DialogHeader>
          <DialogTitle>Key for {created?.info.name}</DialogTitle>
          <DialogDescription>
            Copy it now. Skjold only keeps a fingerprint of the key, so it can't show it again.
          </DialogDescription>
        </DialogHeader>
        <Input
          readOnly
          value={created?.key ?? ""}
          aria-label="New API key"
          className="font-mono text-sm"
          onFocus={(e) => e.currentTarget.select()}
        />
        <DialogFooter>
          <Button
            variant="outline"
            onClick={async () => {
              if (created && (await copyText(created.key))) toast.success("Key copied");
              else toast.error("Couldn't copy. Select the key and copy it by hand.");
            }}
          >
            Copy key
          </Button>
          <Button onClick={onClose}>I've saved it</Button>
        </DialogFooter>
      </DialogContent>
    </Dialog>
  );
}
