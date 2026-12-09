import { AlertTriangle, Plus, RefreshCw, Trash2 } from "lucide-react";
import { useState } from "react";
import { api, call, type Schemas } from "@/api/client";
import { useAction, useAdlists } from "@/api/hooks";
import { ConfirmButton } from "@/components/ConfirmButton";
import { PageHeader } from "@/components/Layout";
import { Button } from "@/components/ui/button";
import {
  Dialog,
  DialogContent,
  DialogDescription,
  DialogFooter,
  DialogHeader,
  DialogTitle,
  DialogTrigger,
} from "@/components/ui/dialog";
import { Input } from "@/components/ui/input";
import { Label } from "@/components/ui/label";
import { Select, SelectContent, SelectItem, SelectTrigger, SelectValue } from "@/components/ui/select";
import { Switch } from "@/components/ui/switch";
import { Table, TableBody, TableCell, TableHead, TableHeader, TableRow } from "@/components/ui/table";
import { formatNumber, formatRelative } from "@/lib/format";

/** Well-known lists people commonly start with. */
const SUGGESTIONS = [
  {
    name: "StevenBlack Unified hosts",
    url: "https://raw.githubusercontent.com/StevenBlack/hosts/master/hosts",
    note: "Pi-hole's default. Ads and malware, conservative.",
  },
  {
    name: "HaGeZi Pro",
    url: "https://raw.githubusercontent.com/hagezi/dns-blocklists/main/adblock/pro.txt",
    note: "Broader: ads, tracking, telemetry. Rarely breaks things.",
  },
  {
    name: "OISD big",
    url: "https://big.oisd.nl",
    note: "Large combined list in Adblock format.",
  },
];

export function ListsPage() {
  const { data: adlists } = useAdlists();
  const updateAll = useAction(
    () => call(api.POST("/api/adlists/update", { params: { query: { wait: true } } })),
    "Lists updated",
  );

  return (
    <>
      <PageHeader
        title="Lists"
        description="Blocklists and allowlists that Skjold downloads and keeps up to date. Hosts files, plain domain lists and Adblock-style lists all work, just like in Pi-hole."
      >
        <Button variant="outline" onClick={() => updateAll.mutate(undefined)} disabled={updateAll.isPending}>
          <RefreshCw className={updateAll.isPending ? "animate-spin" : undefined} />
          {updateAll.isPending ? "Updating…" : "Update all lists"}
        </Button>
        <AddListDialog existing={adlists?.map((a) => a.url) ?? []} />
      </PageHeader>

      <div className="rounded-md border bg-card">
        <Table>
          <TableHeader>
            <TableRow>
              <TableHead className="w-16">On</TableHead>
              <TableHead>List</TableHead>
              <TableHead>Kind</TableHead>
              <TableHead className="text-right">Domains</TableHead>
              <TableHead>Last download</TableHead>
              <TableHead className="w-12" />
            </TableRow>
          </TableHeader>
          <TableBody>
            {adlists?.map((list) => (
              <ListRow key={list.id} list={list} />
            ))}
            {adlists?.length === 0 && (
              <TableRow>
                <TableCell colSpan={6} className="py-10 text-center text-muted-foreground">
                  No lists yet. Add one to start blocking; StevenBlack is a good first choice.
                </TableCell>
              </TableRow>
            )}
          </TableBody>
        </Table>
      </div>
    </>
  );
}

function ListRow({ list }: { list: Schemas["AdlistResponse"] }) {
  const update = useAction((body: Schemas["AdlistInput"]) =>
    call(api.PUT("/api/adlists/{id}", { params: { path: { id: list.id } }, body })),
  );
  const remove = useAction(
    () => call(api.DELETE("/api/adlists/{id}", { params: { path: { id: list.id } } })),
    `Removed ${list.name ?? list.url}`,
  );
  const state = list.state;

  return (
    <TableRow>
      <TableCell>
        <Switch
          checked={list.enabled}
          disabled={update.isPending}
          aria-label={list.enabled ? "Turn list off" : "Turn list on"}
          onCheckedChange={(enabled) =>
            update.mutate({ url: list.url, name: list.name ?? null, type: list.type, enabled })
          }
        />
      </TableCell>
      <TableCell className="max-w-96">
        <div className="truncate font-medium">{list.name ?? list.url}</div>
        {list.name && (
          <a
            href={list.url}
            target="_blank"
            rel="noreferrer"
            className="block truncate text-xs text-muted-foreground hover:underline"
          >
            {list.url}
          </a>
        )}
      </TableCell>
      <TableCell>{list.type === "Block" ? "Blocks" : <span className="text-allowed">Allows</span>}</TableCell>
      <TableCell className="text-right">
        {state ? formatNumber(state.entries) : "–"}
        {state && state.invalidLines > 0 && (
          <div className="text-xs text-muted-foreground" title="Lines Skjold couldn't use, such as browser-only rules">
            {formatNumber(state.invalidLines)} skipped
          </div>
        )}
      </TableCell>
      <TableCell>
        {!state || state.status === "Pending" ? (
          <span className="text-muted-foreground">Waiting for first download</span>
        ) : state.status === "Error" ? (
          <span className="flex items-start gap-1.5 text-destructive">
            <AlertTriangle className="mt-0.5 size-4 shrink-0" />
            <span>
              Failed {formatRelative(state.lastAttempt)}
              <span className="block text-xs">{state.message}</span>
            </span>
          </span>
        ) : (
          <span title={state.lastSuccess ?? undefined}>
            {formatRelative(state.lastSuccess)}
            {state.status === "NotModified" && <span className="block text-xs text-muted-foreground">unchanged</span>}
          </span>
        )}
      </TableCell>
      <TableCell>
        <ConfirmButton
          variant="ghost"
          size="icon"
          aria-label="Remove list"
          title={`Remove ${list.name ?? list.url}?`}
          description="Domains from this list stop being blocked right away. You can add it again later."
          confirmLabel="Remove list"
          onConfirm={() => remove.mutate(undefined)}
        >
          <Trash2 />
        </ConfirmButton>
      </TableCell>
    </TableRow>
  );
}

function AddListDialog({ existing }: { existing: string[] }) {
  const [open, setOpen] = useState(false);
  const [url, setUrl] = useState("");
  const [name, setName] = useState("");
  const [type, setType] = useState<Schemas["ListType"]>("Block");
  const add = useAction(
    (body: Schemas["AdlistInput"]) => call(api.POST("/api/adlists", { body })),
    (list) => `Added ${list.name ?? list.url}. Downloading now.`,
  );

  const submit = (e: React.FormEvent) => {
    e.preventDefault();
    add.mutate(
      { url: url.trim(), name: name.trim() || null, type, enabled: true },
      {
        onSuccess: () => {
          setOpen(false);
          setUrl("");
          setName("");
          setType("Block");
        },
      },
    );
  };

  const suggestions = SUGGESTIONS.filter((s) => !existing.includes(s.url));

  return (
    <Dialog open={open} onOpenChange={setOpen}>
      <DialogTrigger asChild>
        <Button>
          <Plus />
          Add list
        </Button>
      </DialogTrigger>
      <DialogContent className="sm:max-w-lg">
        <form onSubmit={submit} className="space-y-4">
          <DialogHeader>
            <DialogTitle>Add a list</DialogTitle>
            <DialogDescription>Paste the address of any list that works with Pi-hole.</DialogDescription>
          </DialogHeader>

          <div className="space-y-2">
            <Label htmlFor="list-url">Address</Label>
            <Input
              id="list-url"
              type="url"
              required
              placeholder="https://…"
              value={url}
              onChange={(e) => setUrl(e.target.value)}
            />
          </div>
          <div className="grid gap-4 sm:grid-cols-[1fr_10rem]">
            <div className="space-y-2">
              <Label htmlFor="list-name">Name (optional)</Label>
              <Input id="list-name" value={name} onChange={(e) => setName(e.target.value)} />
            </div>
            <div className="space-y-2">
              <Label htmlFor="list-type">Kind</Label>
              <Select value={type} onValueChange={(v) => setType(v as Schemas["ListType"])}>
                <SelectTrigger id="list-type" className="w-full">
                  <SelectValue />
                </SelectTrigger>
                <SelectContent>
                  <SelectItem value="Block">Blocks domains</SelectItem>
                  <SelectItem value="Allow">Allows domains</SelectItem>
                </SelectContent>
              </Select>
            </div>
          </div>

          {suggestions.length > 0 && (
            <div className="space-y-2">
              <p className="text-sm text-muted-foreground">Or start from a popular list:</p>
              <ul className="space-y-1">
                {suggestions.map((s) => (
                  <li key={s.url}>
                    <button
                      type="button"
                      className="w-full rounded-md px-3 py-2 text-left hover:bg-accent focus-visible:ring-2 focus-visible:ring-ring focus-visible:outline-none"
                      onClick={() => {
                        setUrl(s.url);
                        setName(s.name);
                        setType("Block");
                      }}
                    >
                      <span className="block text-sm font-medium">{s.name}</span>
                      <span className="block text-xs text-muted-foreground">{s.note}</span>
                    </button>
                  </li>
                ))}
              </ul>
            </div>
          )}

          <DialogFooter>
            <Button type="submit" disabled={add.isPending}>
              {add.isPending ? "Adding…" : "Add list"}
            </Button>
          </DialogFooter>
        </form>
      </DialogContent>
    </Dialog>
  );
}
