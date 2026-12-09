import { Trash2 } from "lucide-react";
import { useState } from "react";
import { api, call, type Schemas } from "@/api/client";
import { useAction, useLocalRecords } from "@/api/hooks";
import { ConfirmButton } from "@/components/ConfirmButton";
import { PageHeader } from "@/components/Layout";
import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";
import { Label } from "@/components/ui/label";
import { Switch } from "@/components/ui/switch";
import { Table, TableBody, TableCell, TableHead, TableHeader, TableRow } from "@/components/ui/table";
import { formatRelative } from "@/lib/format";

export function LocalDnsPage() {
  const { data: records } = useLocalRecords();

  return (
    <>
      <PageHeader
        title="Local DNS"
        description="Names on your own network. Skjold answers these itself, before any list or upstream, and also answers the reverse lookup (address to name)."
      />
      <AddRecordForm />
      <div className="mt-8 rounded-md border bg-card">
        <Table>
          <TableHeader>
            <TableRow>
              <TableHead className="w-16">On</TableHead>
              <TableHead>Name</TableHead>
              <TableHead>Address</TableHead>
              <TableHead className="hidden sm:table-cell">Note</TableHead>
              <TableHead className="hidden sm:table-cell">Added</TableHead>
              <TableHead className="w-12" />
            </TableRow>
          </TableHeader>
          <TableBody>
            {records?.map((record) => (
              <RecordRow key={record.id} record={record} />
            ))}
            {records?.length === 0 && (
              <TableRow>
                <TableCell colSpan={6} className="py-8 text-center text-muted-foreground">
                  No local names yet. Add one for a device that has a fixed address, like a NAS or a printer.
                </TableCell>
              </TableRow>
            )}
          </TableBody>
        </Table>
      </div>
    </>
  );
}

function AddRecordForm() {
  const [name, setName] = useState("");
  const [address, setAddress] = useState("");
  const [comment, setComment] = useState("");
  const add = useAction(
    (body: Schemas["LocalRecordInput"]) => call(api.POST("/api/local-records", { body })),
    (record) => `${record.name} now points to ${record.address}`,
  );
  const ready = name.trim() && address.trim();

  return (
    <form
      className="grid gap-3 sm:grid-cols-[1fr_14rem_1fr_auto] sm:items-end"
      onSubmit={(e) => {
        e.preventDefault();
        if (!ready) return;
        add.mutate(
          { name: name.trim(), address: address.trim(), enabled: true, comment: comment.trim() || null },
          {
            onSuccess: () => {
              setName("");
              setAddress("");
              setComment("");
            },
          },
        );
      }}
    >
      <div className="space-y-2">
        <Label htmlFor="record-name">Name</Label>
        <Input
          id="record-name"
          placeholder="nas.home.example"
          value={name}
          onChange={(e) => setName(e.target.value)}
          autoComplete="off"
          spellCheck={false}
        />
      </div>
      <div className="space-y-2">
        <Label htmlFor="record-address">Address</Label>
        <Input
          id="record-address"
          placeholder="192.168.1.20"
          value={address}
          onChange={(e) => setAddress(e.target.value)}
          autoComplete="off"
          spellCheck={false}
        />
      </div>
      <div className="space-y-2">
        <Label htmlFor="record-comment">Note (optional)</Label>
        <Input id="record-comment" value={comment} onChange={(e) => setComment(e.target.value)} />
      </div>
      <Button type="submit" disabled={add.isPending || !ready}>
        Add name
      </Button>
      <p className="text-sm text-muted-foreground sm:col-span-4">
        IPv4 or IPv6. Add the same name again to give it several addresses.
      </p>
    </form>
  );
}

function RecordRow({ record }: { record: Schemas["LocalDnsRecord"] }) {
  const update = useAction((enabled: boolean) =>
    call(
      api.PUT("/api/local-records/{id}", {
        params: { path: { id: record.id } },
        body: { name: record.name, address: record.address, enabled, comment: record.comment ?? null },
      }),
    ),
  );
  const remove = useAction(
    () => call(api.DELETE("/api/local-records/{id}", { params: { path: { id: record.id } } })),
    `Removed ${record.name} → ${record.address}`,
  );

  return (
    <TableRow>
      <TableCell>
        <Switch
          checked={record.enabled}
          disabled={update.isPending}
          aria-label={record.enabled ? `Turn ${record.name} off` : `Turn ${record.name} on`}
          onCheckedChange={(enabled) => update.mutate(enabled)}
        />
      </TableCell>
      <TableCell className="max-w-72 truncate font-medium" title={record.name}>
        {record.name}
      </TableCell>
      <TableCell className="whitespace-nowrap">
        {record.address} <span className="text-xs text-muted-foreground">{record.type}</span>
      </TableCell>
      <TableCell className="hidden max-w-64 truncate text-muted-foreground sm:table-cell">{record.comment}</TableCell>
      <TableCell className="hidden whitespace-nowrap text-muted-foreground sm:table-cell">
        {formatRelative(record.addedAt)}
      </TableCell>
      <TableCell>
        <ConfirmButton
          variant="ghost"
          size="icon"
          aria-label={`Remove ${record.name} → ${record.address}`}
          title={`Remove ${record.name} → ${record.address}?`}
          description="Devices may still remember the address for up to a minute."
          confirmLabel="Remove"
          onConfirm={() => remove.mutate(undefined)}
        >
          <Trash2 />
        </ConfirmButton>
      </TableCell>
    </TableRow>
  );
}
