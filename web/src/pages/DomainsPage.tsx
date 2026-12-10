import { Trash2 } from "lucide-react";
import { useState } from "react";
import { api, call, type Schemas } from "@/api/client";
import { useAction, useCheck, useRules } from "@/api/hooks";
import { ConfirmButton } from "@/components/ConfirmButton";
import { PageHeader } from "@/components/Layout";
import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";
import { Label } from "@/components/ui/label";
import { Select, SelectContent, SelectItem, SelectTrigger, SelectValue } from "@/components/ui/select";
import { Switch } from "@/components/ui/switch";
import { Table, TableBody, TableCell, TableHead, TableHeader, TableRow } from "@/components/ui/table";
import { Tabs, TabsContent, TabsList, TabsTrigger } from "@/components/ui/tabs";
import { formatRelative } from "@/lib/format";
import { cn } from "@/lib/utils";

const MATCH_LABELS: Record<Schemas["RuleMatch"], string> = {
  Exact: "Only this domain",
  Wildcard: "Domain and subdomains",
  Regex: "Regular expression",
};

export function DomainsPage() {
  const { data: rules } = useRules();
  const blocked = rules?.filter((r) => r.type === "Block") ?? [];
  const allowed = rules?.filter((r) => r.type === "Allow") ?? [];

  return (
    <>
      <PageHeader
        title="Your domains"
        description="Domains you block or allow yourself. Allowing always wins, over your own blocks and over every list."
      />

      <div className="grid gap-10 lg:grid-cols-[1fr_22rem]">
        <div className="min-w-0">
          <AddRuleForm />
          <Tabs defaultValue="Block" className="mt-8">
            <TabsList>
              <TabsTrigger value="Block">Blocked ({blocked.length})</TabsTrigger>
              <TabsTrigger value="Allow">Allowed ({allowed.length})</TabsTrigger>
            </TabsList>
            <TabsContent value="Block">
              <RuleTable rules={blocked} empty="You haven't blocked any domains yourself." />
            </TabsContent>
            <TabsContent value="Allow">
              <RuleTable
                rules={allowed}

                empty="Nothing allowed yet. Allow a domain when a list blocks something you need."
              />
            </TabsContent>
          </Tabs>
        </div>
        <CheckDomain />
      </div>
    </>
  );
}

function AddRuleForm() {
  const [value, setValue] = useState("");
  const [match, setMatch] = useState<Schemas["RuleMatch"]>("Exact");
  const [comment, setComment] = useState("");
  const add = useAction(
    (body: Schemas["RuleInput"]) => call(api.POST("/api/rules", { body })),
    (rule) => `${rule.type === "Block" ? "Blocked" : "Allowed"} ${rule.value}`,
  );

  const submit = (type: Schemas["ListType"]) => {
    if (!value.trim()) return;
    add.mutate(
      { type, match, value: value.trim(), enabled: true, comment: comment.trim() || null },
      {
        onSuccess: () => {
          setValue("");
          setComment("");
        },
      },
    );
  };

  return (
    <form
      onSubmit={(e) => {
        e.preventDefault();
        submit("Block");
      }}
      className="space-y-3"
    >
      <div className="grid gap-3 sm:grid-cols-[1fr_14rem]">
        <div className="space-y-2">
          <Label htmlFor="rule-value">{match === "Regex" ? "Pattern" : "Domain"}</Label>
          <Input
            id="rule-value"
            placeholder={match === "Regex" ? "(^|\\.)tracker\\.example$" : "ads.example.com"}
            value={value}
            onChange={(e) => setValue(e.target.value)}
            autoComplete="off"
            spellCheck={false}
          />
        </div>
        <div className="space-y-2">
          <Label htmlFor="rule-match">Applies to</Label>
          <Select value={match} onValueChange={(v) => setMatch(v as Schemas["RuleMatch"])}>
            <SelectTrigger id="rule-match" className="w-full">
              <SelectValue />
            </SelectTrigger>
            <SelectContent>
              {(Object.keys(MATCH_LABELS) as Schemas["RuleMatch"][]).map((m) => (
                <SelectItem key={m} value={m}>
                  {MATCH_LABELS[m]}
                </SelectItem>
              ))}
            </SelectContent>
          </Select>
        </div>
      </div>
      <div className="flex flex-wrap items-end gap-3">
        <div className="min-w-48 flex-1 space-y-2">
          <Label htmlFor="rule-comment">Note (optional)</Label>
          <Input
            id="rule-comment"
            placeholder="Why you added it"
            value={comment}
            onChange={(e) => setComment(e.target.value)}
          />
        </div>
        <Button type="submit" variant="destructive" disabled={add.isPending || !value.trim()}>
          Block
        </Button>
        <Button type="button" disabled={add.isPending || !value.trim()} onClick={() => submit("Allow")}>
          Allow
        </Button>
      </div>
    </form>
  );
}

function RuleTable({ rules, empty }: { rules: Schemas["Rule"][]; empty: string }) {
  return (
    <div className="rounded-md border bg-card">
      <Table>
        <TableHeader>
          <TableRow>
            <TableHead className="w-16">On</TableHead>
            <TableHead>Domain</TableHead>
            <TableHead>Note</TableHead>
            <TableHead>Added</TableHead>
            <TableHead className="w-12" />
          </TableRow>
        </TableHeader>
        <TableBody>
          {rules.map((rule) => (
            <RuleRow key={rule.id} rule={rule} />
          ))}
          {rules.length === 0 && (
            <TableRow>
              <TableCell colSpan={5} className="py-8 text-center text-muted-foreground">
                {empty}
              </TableCell>
            </TableRow>
          )}
        </TableBody>
      </Table>
    </div>
  );
}

function RuleRow({ rule }: { rule: Schemas["Rule"] }) {
  const update = useAction((body: Schemas["RuleInput"]) =>
    call(api.PUT("/api/rules/{id}", { params: { path: { id: rule.id } }, body })),
  );
  const remove = useAction(
    () => call(api.DELETE("/api/rules/{id}", { params: { path: { id: rule.id } } })),
    `Removed ${rule.value}`,
  );

  return (
    <TableRow>
      <TableCell>
        <Switch
          checked={rule.enabled}
          disabled={update.isPending}
          aria-label={rule.enabled ? "Turn rule off" : "Turn rule on"}
          onCheckedChange={(enabled) =>
            update.mutate({
              type: rule.type,
              match: rule.match,
              value: rule.value,
              enabled,
              comment: rule.comment ?? null,
            })
          }
        />
      </TableCell>
      <TableCell className="max-w-80">
        <div className="truncate font-medium" title={rule.value}>
          {rule.match === "Wildcard" && <span className="text-muted-foreground">*.</span>}
          {rule.value}
        </div>
        <div className="text-xs text-muted-foreground">{MATCH_LABELS[rule.match]}</div>
      </TableCell>
      <TableCell className="max-w-64 truncate text-muted-foreground">{rule.comment}</TableCell>
      <TableCell className="whitespace-nowrap text-muted-foreground">{formatRelative(rule.addedAt)}</TableCell>
      <TableCell>
        <ConfirmButton
          variant="ghost"
          size="icon"
          aria-label={`Remove ${rule.value}`}
          title={`Remove ${rule.value}?`}
          description="The change takes effect right away."
          confirmLabel="Remove"
          onConfirm={() => remove.mutate(undefined)}
        >
          <Trash2 />
        </ConfirmButton>
      </TableCell>
    </TableRow>
  );
}

const SOURCE_LABEL: Record<Schemas["FilterSource"], string> = {
  None: "",
  List: "List",
  Rule: "Your rule",
  LocalRecord: "Local DNS",
  BuiltIn: "Built in",
};

function CheckDomain() {
  const [input, setInput] = useState("");
  const [domain, setDomain] = useState("");
  const { data, error, isFetching } = useCheck(domain);

  return (
    <aside className="h-fit rounded-md border bg-card p-5">
      <h2 className="font-wide font-semibold">Check a domain</h2>
      <p className="mt-1 text-sm text-muted-foreground">
        See whether Skjold would stop it, and which lists or rules match.
      </p>
      <form
        className="mt-4 flex gap-2"
        onSubmit={(e) => {
          e.preventDefault();
          setDomain(input.trim());
        }}
      >
        <Input
          placeholder="example.com"
          value={input}
          onChange={(e) => setInput(e.target.value)}
          aria-label="Domain to check"
          spellCheck={false}
        />
        <Button type="submit" variant="outline" disabled={!input.trim() || isFetching}>
          Check
        </Button>
      </form>

      {error && <p className="mt-4 text-sm text-destructive">{error.message}</p>}
      {data && (
        <div className="mt-5" aria-live="polite">
          <p
            className={cn(
              "font-display text-lg",
              data.decision === "Blocked" && "text-blocked",
              data.decision === "Allowed" && "text-allowed",
            )}
          >
            {data.decision === "Blocked" ? "Stopped" : data.decision === "Allowed" ? "Allowed" : "Let through"}
          </p>
          <p className="text-sm text-muted-foreground">
            {data.domain}
            {!data.blockingActive && ". Blocking is paused right now, so it currently resolves anyway."}
          </p>
          {data.matches.length > 0 && (
            <ul className="mt-3 space-y-1.5 text-sm">
              {data.matches.map((m, i) => (
                <li key={i} className="flex gap-2">
                  <span className={cn("w-14 shrink-0", m.action === "Blocked" ? "text-blocked" : "text-allowed")}>
                    {m.action === "Blocked" ? "Blocks" : "Allows"}
                  </span>
                  <span className="min-w-0 truncate" title={m.sourceName ?? undefined}>
                    {SOURCE_LABEL[m.source]}: {m.sourceName}
                  </span>
                </li>
              ))}
            </ul>
          )}
          {data.matches.length === 0 && (
            <p className="mt-3 text-sm text-muted-foreground">No list or rule mentions it.</p>
          )}
        </div>
      )}
    </aside>
  );
}
