import { useState } from "react";
import { useSearchParams } from "react-router";
import { api, call, type Schemas } from "@/api/client";
import { useAction, useInstance, useSettings, useStatus, useUpstreamHealth } from "@/api/hooks";
import { ConfirmButton } from "@/components/ConfirmButton";
import { Field } from "@/components/Field";
import { PageHeader } from "@/components/Layout";
import { Panel } from "@/components/Panel";
import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";
import { Label } from "@/components/ui/label";
import { Select, SelectContent, SelectItem, SelectTrigger, SelectValue } from "@/components/ui/select";
import { Switch } from "@/components/ui/switch";
import { Tabs, TabsContent, TabsList, TabsTrigger } from "@/components/ui/tabs";
import { Textarea } from "@/components/ui/textarea";
import { formatNumber, formatPercent, formatRelative } from "@/lib/format";
import { cn } from "@/lib/utils";
import { AccessSettings } from "@/pages/AccessSettings";

type Settings = Schemas["SyncedSettings"];

const TABS = [
  { id: "dns", label: "Upstream DNS" },
  { id: "cache", label: "Cache" },
  { id: "blocking", label: "Blocking" },
  { id: "rate-limit", label: "Rate limit" },
  { id: "privacy", label: "Privacy" },
  { id: "access", label: "Password & API keys" },
] as const;

export function SettingsPage() {
  const { data: settings } = useSettings();
  const [params, setParams] = useSearchParams();
  const tab = TABS.some((t) => t.id === params.get("tab")) ? params.get("tab")! : "dns";

  return (
    <>
      <PageHeader title="Settings" description="Shared by every instance. Each tab saves on its own." />
      <Tabs value={tab} onValueChange={(value) => setParams(value === "dns" ? {} : { tab: value }, { replace: true })}>
        {/* One box: the tabs on top, the open tab's content growing down from them. */}
        <div className="rounded-md border bg-card">
          <div className="border-b p-2">
            <TabsList variant="line" className="flex-wrap justify-start group-data-horizontal/tabs:h-auto">
              {TABS.map((t) => (
                <TabsTrigger
                  key={t.id}
                  value={t.id}
                  className="h-9 flex-none rounded-md px-3 after:hidden hover:bg-muted/60 data-active:bg-muted! data-active:text-foreground"
                >
                  {t.label}
                </TabsTrigger>
              ))}
            </TabsList>
          </div>
          {settings && (
            <>
              {/* Re-mount a tab's form when the stored settings change (after saving, or a change from another instance). */}
              <TabsContent value="dns">
                <UpstreamTab key={JSON.stringify(settings)} settings={settings} />
              </TabsContent>
              <TabsContent value="cache">
                <CacheTab key={JSON.stringify(settings)} settings={settings} />
              </TabsContent>
              <TabsContent value="blocking">
                <BlockingTab key={JSON.stringify(settings)} settings={settings} />
              </TabsContent>
              <TabsContent value="rate-limit">
                <RateLimitTab key={JSON.stringify(settings)} settings={settings} />
              </TabsContent>
              <TabsContent value="privacy">
                <PrivacyTab key={JSON.stringify(settings)} settings={settings} />
              </TabsContent>
            </>
          )}
          <TabsContent value="access">
            <AccessSettings />
          </TabsContent>
        </div>
      </Tabs>
    </>
  );
}

/** One tab's fields: edited locally, saved together with the rest of the stored settings. */
function useSettingsForm<T extends object>(settings: Settings, initial: T) {
  const [form, setForm] = useState<T>(initial);
  const save = useAction((body: Settings) => call(api.PUT("/api/settings", { body })), "Settings saved");
  const set = <K extends keyof T>(key: K, value: T[K]) => setForm((f) => ({ ...f, [key]: value }));
  const submit = (e: React.FormEvent, transform: (f: T) => Partial<Settings> = (f) => f as Partial<Settings>) => {
    e.preventDefault();
    save.mutate({ ...settings, ...transform(form) });
  };
  return { form, set, submit, saving: save.isPending };
}

function SaveButton({ saving }: { saving: boolean }) {
  return (
    <Button type="submit" disabled={saving}>
      Save
    </Button>
  );
}

function UpstreamTab({ settings }: { settings: Settings }) {
  const { form, set, submit, saving } = useSettingsForm(settings, {
    upstreams: (settings.upstreams ?? []).join("\n"),
    upstreamTimeoutMs: settings.upstreamTimeoutMs ?? 2000,
    keepPrivateQuestionsLocal: settings.keepPrivateQuestionsLocal ?? true,
  });
  return (
    <Panel bare description="Where Skjold asks about domains it doesn't stop or know itself.">
      <form
        className="max-w-3xl space-y-5"
        onSubmit={(e) => submit(e, (f) => ({ ...f, upstreams: f.upstreams.split(/[\s,]+/).filter(Boolean) }))}
      >
        <Field
          id="upstreams"
          label="Upstream DNS servers"
          hint="One per line. Use IP or IP:port, for example your router (192.168.1.1) or 1.1.1.1. With several, Skjold sends most questions to the fastest, keeps checking the others, and skips one that stops answering until it answers again."
        >
          <Textarea
            id="upstreams"
            rows={4}
            spellCheck={false}
            value={form.upstreams}
            onChange={(e) => set("upstreams", e.target.value)}
          />
        </Field>
        <Field id="timeout" label="Wait for each upstream (milliseconds)" hint="After this, Skjold asks the next one, and skips the silent one for a while (30 seconds at first, up to 5 minutes).">
          <Input
            id="timeout"
            type="number"
            min={100}
            max={30000}
            className="max-w-40"
            value={form.upstreamTimeoutMs}
            onChange={(e) => set("upstreamTimeoutMs", Number(e.target.value))}
          />
        </Field>
        <SwitchField
          id="private"
          label="Keep questions about your own network private"
          checked={form.keepPrivateQuestionsLocal}
          onChange={(v) => set("keepPrivateQuestionsLocal", v)}
          hint={'Questions like "which device is 192.168.1.50?" and names without a dot, such as "nas", only make sense inside your network. Skjold sends them only to upstreams on your network, such as your router, which knows the names of your devices. If none of your upstreams is on your network, Skjold answers "doesn\'t exist" itself, instead of telling a public server like 1.1.1.1 about your addresses. Your local DNS records always answer first.'}
        />
        <SaveButton saving={saving} />
      </form>
      <UpstreamHealthList />
    </Panel>
  );
}

const UPSTREAM_STATE = {
  up: { label: "Answering", dot: "bg-allowed" },
  down: { label: "Not answering", dot: "bg-blocked" },
  unknown: { label: "Not asked yet", dot: "bg-muted-foreground" },
} as const;

/** Live: how each saved upstream answers the instance serving this page. */
function UpstreamHealthList() {
  const { data: status } = useStatus();
  const { data: upstreams } = useUpstreamHealth();
  if (!upstreams || upstreams.length === 0) return null;
  return (
    <div className="mt-8 max-w-3xl space-y-2 text-sm">
      <h3 className="font-medium">How they answer {status ? status.instance.name : "this instance"}</h3>
      <ul className="divide-y rounded-md border">
        {upstreams.map((u) => {
          const state = UPSTREAM_STATE[u.state.toLowerCase() as keyof typeof UPSTREAM_STATE] ?? UPSTREAM_STATE.unknown;
          return (
            <li key={u.server} className="flex flex-wrap items-baseline justify-between gap-x-4 gap-y-1 px-3 py-2">
              <span className="flex items-center gap-2 font-mono">
                <span className={cn("size-2 rounded-full", state.dot)} aria-hidden />
                {u.server}
              </span>
              <span className="text-muted-foreground">
                {state.label}
                {u.averageMs != null && ` · ${u.averageMs < 10 ? u.averageMs.toFixed(1) : Math.round(u.averageMs)} ms`}
                {` · ${formatNumber(u.answered)} answered`}
                {u.failed > 0 && `, ${formatNumber(u.failed)} failed`}
                {u.state.toLowerCase() === "down" && u.downUntil && `, tried again ${formatRelative(u.downUntil)}`}
                {u.state.toLowerCase() !== "down" && u.lastFailure && `, last failed ${formatRelative(u.lastFailure)}`}
              </span>
              {u.state.toLowerCase() === "down" && u.lastError && (
                <span className="w-full text-xs text-muted-foreground">{u.lastError}</span>
              )}
            </li>
          );
        })}
      </ul>
      <p className="text-xs text-muted-foreground">Since this instance started. Each instance measures for itself.</p>
    </div>
  );
}

function CacheTab({ settings }: { settings: Settings }) {
  const { form, set, submit, saving } = useSettingsForm(settings, {
    cacheEnabled: settings.cacheEnabled ?? true,
    cacheSize: settings.cacheSize ?? 10000,
    cacheMinTtl: settings.cacheMinTtl ?? 0,
    cacheMaxTtl: settings.cacheMaxTtl ?? 86400,
    cachePrefetch: settings.cachePrefetch ?? true,
  });
  return (
    <div className="divide-y">
      <Panel bare description="Remembered answers make repeat questions fast and spare the upstream servers.">
        <form className="max-w-3xl space-y-5" onSubmit={submit}>
          <SwitchField
            id="cache"
            label="Cache answers"
            checked={form.cacheEnabled}
            onChange={(v) => set("cacheEnabled", v)}
            hint="Answer repeat questions from memory instead of asking upstream again. Each instance keeps its own cache."
          />
          <div className="grid gap-5 sm:grid-cols-3">
            <Field id="cache-size" label="Answers to keep">
              <Input
                id="cache-size"
                type="number"
                min={0}
                max={1000000}
                disabled={!form.cacheEnabled}
                value={form.cacheSize}
                onChange={(e) => set("cacheSize", Number(e.target.value))}
              />
            </Field>
            <Field id="cache-min" label="Keep at least (seconds)">
              <Input
                id="cache-min"
                type="number"
                min={0}
                max={3600}
                disabled={!form.cacheEnabled}
                value={form.cacheMinTtl}
                onChange={(e) => set("cacheMinTtl", Number(e.target.value))}
              />
            </Field>
            <Field id="cache-max" label="Keep at most (seconds)">
              <Input
                id="cache-max"
                type="number"
                min={1}
                max={604800}
                disabled={!form.cacheEnabled}
                value={form.cacheMaxTtl}
                onChange={(e) => set("cacheMaxTtl", Number(e.target.value))}
              />
            </Field>
          </div>
          <p className="text-sm text-muted-foreground">
            Answers are normally kept as long as the domain's owner allows. A minimum above 0 means more answers from
            memory, but changes to a domain can take that long to reach your devices. Pi-hole uses 300.
          </p>
          <SwitchField
            id="prefetch"
            label="Refresh answers before they run out"
            checked={form.cachePrefetch}
            disabled={!form.cacheEnabled}
            onChange={(v) => set("cachePrefetch", v)}
            hint="When a device asks for a name shortly before its cached answer expires, Skjold answers from memory and fetches a fresh copy in the background. Popular names stay fast without being kept past their time."
          />
          <SaveButton saving={saving} />
        </form>
      </Panel>
      <CacheStats />
    </div>
  );
}

function BlockingTab({ settings }: { settings: Settings }) {
  const { form, set, submit, saving } = useSettingsForm(settings, {
    blockingMode: settings.blockingMode ?? "NullAddress",
    blockedTtl: settings.blockedTtl ?? 2,
    cnameInspection: settings.cnameInspection ?? true,
    stopFirefoxDoh: settings.stopFirefoxDoh ?? true,
    stopPrivateRelay: settings.stopPrivateRelay ?? true,
    adlistUpdateIntervalHours: settings.adlistUpdateIntervalHours ?? 24,
  });
  return (
    <Panel bare description="How stopped domains are answered, and how often lists are downloaded.">
      <form className="max-w-3xl space-y-5" onSubmit={submit}>
        <Field id="mode" label="When a domain is stopped, answer with">
          <Select value={form.blockingMode} onValueChange={(v) => set("blockingMode", v as Schemas["BlockingMode"])}>
            <SelectTrigger id="mode" className="w-full max-w-md">
              <SelectValue />
            </SelectTrigger>
            <SelectContent>
              <SelectItem value="NullAddress">The address 0.0.0.0 (and :: for IPv6), like Pi-hole</SelectItem>
              <SelectItem value="NxDomain">"This domain doesn't exist"</SelectItem>
            </SelectContent>
          </Select>
        </Field>
        <Field id="ttl" label="Devices may remember that answer for (seconds)">
          <Input
            id="ttl"
            type="number"
            min={0}
            max={86400}
            className="max-w-40"
            value={form.blockedTtl}
            onChange={(e) => set("blockedTtl", Number(e.target.value))}
          />
        </Field>
        <SwitchField
          id="cname"
          label="Look behind aliases"
          checked={form.cnameInspection}
          onChange={(v) => set("cnameInspection", v)}
          hint="Also stop a domain when its answer points (by CNAME) to a stopped domain. Catches trackers hidden behind a site's own subdomain."
        />
        <SwitchField
          id="firefox"
          label="Keep Firefox on this DNS"
          checked={form.stopFirefoxDoh}
          onChange={(v) => set("stopFirefoxDoh", v)}
          hint="Firefox may send its lookups over its own encrypted DNS (DNS over HTTPS), past SkjoldDNS and its blocking. It asks use-application-dns.net first; answering “doesn't exist” tells it not to. Someone who turns that on in Firefox's settings still gets it."
        />
        <SwitchField
          id="relay"
          label="Keep Apple devices off iCloud Private Relay"
          checked={form.stopPrivateRelay}
          onChange={(v) => set("stopPrivateRelay", v)}
          hint="iCloud Private Relay sends Safari's traffic and the device's DNS lookups past SkjoldDNS. Answering “doesn't exist” for mask.icloud.com turns it off on this network; the device tells its user so. Turn this off if you'd rather keep Private Relay."
        />
        <Field id="interval" label="Download lists again every (hours)">
          <Input
            id="interval"
            type="number"
            min={1}
            max={720}
            className="max-w-40"
            value={form.adlistUpdateIntervalHours}
            onChange={(e) => set("adlistUpdateIntervalHours", Number(e.target.value))}
          />
        </Field>
        <SaveButton saving={saving} />
      </form>
    </Panel>
  );
}

function RateLimitTab({ settings }: { settings: Settings }) {
  const { form, set, submit, saving } = useSettingsForm(settings, {
    rateLimitPerSecond: settings.rateLimitPerSecond ?? 1000,
  });
  return (
    <Panel
      bare
      description="Keeps one misbehaving device, such as a stuck smart TV or a broken app, from slowing DNS down for everyone else."
    >
      <form className="max-w-3xl space-y-5" onSubmit={submit}>
        <Field
          id="rate-limit"
          label="Questions per second from one device"
          hint="1000 is the default. 0 turns both rules below off."
        >
          <Input
            id="rate-limit"
            type="number"
            min={0}
            max={100000}
            className="max-w-40"
            value={form.rateLimitPerSecond}
            onChange={(e) => set("rateLimitPerSecond", Number(e.target.value))}
          />
        </Field>
        <div className="space-y-3 text-sm text-muted-foreground">
          <p>Each device follows two rules. A question that breaks one gets the answer "refused" right away.</p>
          <ul className="list-disc space-y-2 pl-5">
            <li>
              <span className="font-medium text-foreground">At most this many questions per second.</span> A normal
              phone or computer asks a few per second, a little more while a page loads, so it never gets near 1000.
              Short bursts are fine: a device may use a whole second's worth at once.
            </li>
            <li>
              <span className="font-medium text-foreground">At most a quarter of the room for waiting questions.</span>{" "}
              Questions that go to an upstream server wait for its answer, and each instance has room for a set number
              of them at a time: 1024 by default, chosen per instance on the Instances page. If an upstream stops
              answering, questions wait until they time out. This rule makes sure one device can only fill a quarter of
              that room (256 by default), so the others always get through, whatever the timeout.
            </li>
          </ul>
          <p>
            A device that breaks a rule shows up on the Queries page as "Rate limited", at most once a minute. If every
            question reaches Skjold through one device, for example a router that forwards for the whole network, all
            of them count as that device: raise the limit or set it to 0.
          </p>
        </div>
        <SaveButton saving={saving} />
      </form>
    </Panel>
  );
}

const PRIVACY_LEVELS: { value: Schemas["QueryLogPrivacy"]; label: string; description: string }[] = [
  {
    value: "Everything",
    label: "Show and record everything",
    description: "Each question with its domain and the device that asked.",
  },
  {
    value: "HideDomains",
    label: "Hide domains",
    description:
      "Which device asked, when, and what happened, but not the domain. The overview leaves out its top domain lists.",
  },
  {
    value: "HideDomainsAndClients",
    label: "Hide domains and clients",
    description:
      "Only when, and what happened. The overview still counts and charts the questions, without top lists of domains or devices.",
  },
];

function PrivacyTab({ settings }: { settings: Settings }) {
  const { form, set, submit, saving } = useSettingsForm(settings, {
    queryLogPrivacy: settings.queryLogPrivacy ?? "Everything",
  });
  const { data: instance } = useInstance();
  const cleanup = useAction(
    (kind: Schemas["LogCleanupKind"]) => call(api.POST("/api/querylog/cleanup", { body: { kind } })),
    (_, kind) =>
      kind === "ClearAll"
        ? "Query log cleared"
        : kind === "RemoveDomains"
          ? "Domains removed from the query log"
          : "Domains and clients removed from the query log",
  );
  const everywhere = "On every instance; one that's offline does it when it's back.";

  return (
    <div className="divide-y">
      <Panel bare title="What the query log records">
        <form className="max-w-3xl space-y-5" onSubmit={submit}>
          <fieldset className="space-y-3">
            <legend className="sr-only">What the query log records</legend>
            {PRIVACY_LEVELS.map((level) => (
              <label
                key={level.value}
                className={cn(
                  "flex cursor-pointer items-start gap-3 rounded-md border bg-card px-4 py-3 has-focus-visible:ring-[3px] has-focus-visible:ring-ring/50",
                  form.queryLogPrivacy === level.value && "border-primary",
                )}
              >
                <input
                  type="radio"
                  name="privacy"
                  value={level.value}
                  checked={form.queryLogPrivacy === level.value}
                  onChange={() => set("queryLogPrivacy", level.value)}
                  className="mt-1 size-4 accent-primary outline-none"
                />
                <span>
                  <span className="block font-medium">{level.label}</span>
                  <span className="block text-sm text-muted-foreground">{level.description}</span>
                </span>
              </label>
            ))}
          </fieldset>
          <p className="text-sm text-muted-foreground">
            Applies to new entries on every instance. What's already in the log stays until you remove it below.
            {instance &&
              ` This instance keeps ${instance.queryLogRetentionDays} days of history (set on the Instances page).`}
          </p>
          <SaveButton saving={saving} />
        </form>
      </Panel>

      <Panel
        bare
        title="Clean up the log"
        description={`Removing domains or clients keeps the entries, so the overview's numbers and charts stay. ${everywhere}`}
      >
        <div className="flex flex-wrap gap-2">
          <ConfirmButton
            variant="outline"
            title="Remove domain data?"
            description={`Every entry in the query log loses its domain. The counts and charts stay. ${everywhere}`}
            confirmLabel="Remove domain data"
            disabled={cleanup.isPending}
            onConfirm={() => cleanup.mutate("RemoveDomains")}
          >
            Remove domain data
          </ConfirmButton>
          <ConfirmButton
            variant="outline"
            title="Remove domain and client data?"
            description={`Every entry in the query log loses its domain and the device that asked. The counts and charts stay. ${everywhere}`}
            confirmLabel="Remove domain and client data"
            disabled={cleanup.isPending}
            onConfirm={() => cleanup.mutate("RemoveDomainsAndClients")}
          >
            Remove domain and client data
          </ConfirmButton>
          <ConfirmButton
            variant="destructive"
            title="Clear all logs?"
            description={`Every entry in the query log is deleted, so the overview's numbers and charts start over. Lists, rules and settings stay. ${everywhere}`}
            confirmLabel="Clear all logs"
            disabled={cleanup.isPending}
            onConfirm={() => cleanup.mutate("ClearAll")}
          >
            Clear all logs
          </ConfirmButton>
        </div>
      </Panel>
    </div>
  );
}

function SwitchField({
  id,
  label,
  hint,
  checked,
  disabled,
  onChange,
}: {
  id: string;
  label: string;
  hint: string;
  checked: boolean;
  disabled?: boolean;
  onChange: (value: boolean) => void;
}) {
  return (
    <div className="flex items-start gap-3">
      <Switch id={id} checked={checked} disabled={disabled} onCheckedChange={onChange} className="mt-0.5" />
      <div>
        <Label htmlFor={id}>{label}</Label>
        <p className="text-sm text-muted-foreground">{hint}</p>
      </div>
    </div>
  );
}

/** Live numbers for this instance's cache, with a way to empty it. */
function CacheStats() {
  const { data: status } = useStatus();
  const clear = useAction(() => call(api.DELETE("/api/cache")), "Cache emptied");
  const cache = status?.cache;
  if (!cache) return null;
  const asked = cache.hits + cache.misses;
  return (
    <Panel bare className="flex flex-wrap items-center justify-between gap-3 text-sm">
      <p className="text-muted-foreground">
        On {status.instance.name}: {formatNumber(cache.entries)} of {formatNumber(cache.maxEntries)} answers stored.
        {asked > 0 &&
          ` ${formatPercent(Math.round(cache.hitRate * 1000) / 10)} of ${formatNumber(asked)} lookups since start came from memory.`}
        {cache.prefetches > 0 && ` ${formatNumber(cache.prefetches)} answers were refreshed before they ran out.`}
      </p>
      <Button
        type="button"
        variant="outline"
        size="sm"
        disabled={clear.isPending}
        onClick={() => clear.mutate(undefined)}
      >
        Empty cache
      </Button>
    </Panel>
  );
}
