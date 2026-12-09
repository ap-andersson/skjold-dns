import { useState } from "react";
import { api, call, type Schemas } from "@/api/client";
import { useAction, useSettings, useStatus } from "@/api/hooks";
import { Field } from "@/components/Field";
import { PageHeader } from "@/components/Layout";
import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";
import { Label } from "@/components/ui/label";
import { Select, SelectContent, SelectItem, SelectTrigger, SelectValue } from "@/components/ui/select";
import { Switch } from "@/components/ui/switch";
import { Textarea } from "@/components/ui/textarea";
import { formatNumber, formatPercent } from "@/lib/format";
import { AccessSettings } from "@/pages/AccessSettings";

type Form = {
  upstreams: string;
  upstreamTimeoutMs: number;
  blockingMode: Schemas["BlockingMode"];
  blockedTtl: number;
  cnameInspection: boolean;
  adlistUpdateIntervalHours: number;
  cacheEnabled: boolean;
  cacheSize: number;
  cacheMinTtl: number;
  cacheMaxTtl: number;
  cachePrefetch: boolean;
};

function toForm(s: Schemas["SyncedSettings"]): Form {
  return {
    upstreams: (s.upstreams ?? []).join("\n"),
    upstreamTimeoutMs: s.upstreamTimeoutMs ?? 2000,
    blockingMode: s.blockingMode ?? "NullAddress",
    blockedTtl: s.blockedTtl ?? 2,
    cnameInspection: s.cnameInspection ?? true,
    adlistUpdateIntervalHours: s.adlistUpdateIntervalHours ?? 24,
    cacheEnabled: s.cacheEnabled ?? true,
    cacheSize: s.cacheSize ?? 10000,
    cacheMinTtl: s.cacheMinTtl ?? 0,
    cacheMaxTtl: s.cacheMaxTtl ?? 86400,
    cachePrefetch: s.cachePrefetch ?? true,
  };
}

export function SettingsPage() {
  const { data: settings } = useSettings();
  if (!settings) return null;
  // Re-mount the form when the stored settings change (e.g. after saving or a sync).
  return <SettingsForm key={JSON.stringify(settings)} settings={settings} />;
}

function SettingsForm({ settings }: { settings: Schemas["SyncedSettings"] }) {
  const [form, setForm] = useState<Form>(() => toForm(settings));

  const save = useAction(
    (body: Schemas["SyncedSettings"]) => call(api.PUT("/api/settings", { body })),
    "Settings saved",
  );

  const set = <K extends keyof Form>(key: K, value: Form[K]) => setForm((f) => ({ ...f, [key]: value }));

  return (
    <>
      <PageHeader title="Settings" description="These settings are shared by every instance." />
      <form
        className="max-w-2xl space-y-8"
        onSubmit={(e) => {
          e.preventDefault();
          save.mutate({
            ...settings,
            upstreams: form.upstreams.split(/[\s,]+/).filter(Boolean),
            upstreamTimeoutMs: form.upstreamTimeoutMs,
            blockingMode: form.blockingMode,
            blockedTtl: form.blockedTtl,
            cnameInspection: form.cnameInspection,
            adlistUpdateIntervalHours: form.adlistUpdateIntervalHours,
            cacheEnabled: form.cacheEnabled,
            cacheSize: form.cacheSize,
            cacheMinTtl: form.cacheMinTtl,
            cacheMaxTtl: form.cacheMaxTtl,
            cachePrefetch: form.cachePrefetch,
          });
        }}
      >
        <fieldset className="space-y-8">
          <section className="space-y-5">
            <h2 className="font-wide font-semibold">Where questions go</h2>
            <Field
              id="upstreams"
              label="Upstream DNS servers"
              hint="One per line, tried in order. Use IP or IP:port, for example your router (192.168.1.1) or 1.1.1.1."
            >
              <Textarea
                id="upstreams"
                rows={4}
                spellCheck={false}
                value={form.upstreams}
                onChange={(e) => set("upstreams", e.target.value)}
              />
            </Field>
            <Field
              id="timeout"
              label="Wait for each upstream (milliseconds)"
              hint="After this, Skjold tries the next one."
            >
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
          </section>

          <section className="space-y-5">
            <h2 className="font-wide font-semibold">Remembering answers</h2>
            <div className="flex items-start gap-3">
              <Switch
                id="cache"
                checked={form.cacheEnabled}
                onCheckedChange={(v) => set("cacheEnabled", v)}
                className="mt-0.5"
              />
              <div>
                <Label htmlFor="cache">Cache answers</Label>
                <p className="text-sm text-muted-foreground">
                  Answer repeat questions from memory instead of asking upstream again. Each instance keeps its own
                  cache.
                </p>
              </div>
            </div>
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
            <div className="flex items-start gap-3">
              <Switch
                id="prefetch"
                checked={form.cachePrefetch}
                disabled={!form.cacheEnabled}
                onCheckedChange={(v) => set("cachePrefetch", v)}
                className="mt-0.5"
              />
              <div>
                <Label htmlFor="prefetch">Refresh answers before they run out</Label>
                <p className="text-sm text-muted-foreground">
                  When a device asks for a name shortly before its cached answer expires, Skjold answers from memory and
                  fetches a fresh copy in the background. Popular names stay fast without being kept past their time.
                </p>
              </div>
            </div>
          </section>

          <section className="space-y-5">
            <h2 className="font-wide font-semibold">When a domain is stopped</h2>
            <Field id="mode" label="Answer with">
              <Select
                value={form.blockingMode}
                onValueChange={(v) => set("blockingMode", v as Schemas["BlockingMode"])}
              >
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
            <div className="flex items-start gap-3">
              <Switch
                id="cname"
                checked={form.cnameInspection}
                onCheckedChange={(v) => set("cnameInspection", v)}
                className="mt-0.5"
              />
              <div>
                <Label htmlFor="cname">Look behind aliases</Label>
                <p className="text-sm text-muted-foreground">
                  Also stop a domain when its answer points (by CNAME) to a stopped domain. Catches trackers hidden
                  behind a site's own subdomain.
                </p>
              </div>
            </div>
          </section>

          <section className="space-y-5">
            <h2 className="font-wide font-semibold">Lists</h2>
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
          </section>

          <Button type="submit" disabled={save.isPending}>
            Save settings
          </Button>
        </fieldset>
      </form>
      <CacheStats />
      <AccessSettings />
    </>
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
    <section className="mt-10 flex max-w-2xl flex-wrap items-center justify-between gap-3 rounded-md border bg-card px-4 py-3 text-sm">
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
    </section>
  );
}
