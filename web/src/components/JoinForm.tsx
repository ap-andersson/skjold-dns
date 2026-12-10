import { useState } from "react";
import { api, call, type Schemas } from "@/api/client";
import { Field } from "@/components/Field";
import { Fingerprint } from "@/components/Fingerprint";
import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";

/**
 * Join another instance's group with a code made there. Used on the first-run screen and on the
 * Instances page of a standalone instance. Two steps: first Skjold looks at the primary's certificate and shows its
 * fingerprint, to compare with the one the primary shows next to the code; then it joins, trusting only that one.
 */
export function JoinForm({
  defaultName,
  submitLabel = "Join",
  onJoined,
}: {
  defaultName: string;
  submitLabel?: string;
  onJoined: (instance: Schemas["InstanceResponse"]) => void;
}) {
  const [address, setAddress] = useState("");
  const [code, setCode] = useState("");
  const [name, setName] = useState(defaultName);
  const [error, setError] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  /** The primary as found in step one; null until checked, cleared when the address changes. */
  const [checked, setChecked] = useState<Schemas["JoinCheckResponse"] | null>(null);

  const ready = address.trim().length > 0 && code.replace(/[^0-9a-z]/gi, "").length === 12 && name.trim().length > 0;

  async function join(primary: Schemas["JoinCheckResponse"]) {
    const instance = await call(
      api.POST("/api/join", {
        body: {
          primaryAddress: primary.primaryAddress,
          code: code.trim(),
          name: name.trim(),
          ownAddress: window.location.origin,
          fingerprint: primary.fingerprint ?? null,
        },
      }),
    );
    onJoined(instance);
  }

  return (
    <form
      className="space-y-5"
      onSubmit={async (e) => {
        e.preventDefault();
        if (!ready) return;
        setBusy(true);
        setError(null);
        try {
          if (checked) await join(checked);
          else setChecked(await call(api.POST("/api/join/check", { body: { primaryAddress: address.trim() } })));
        } catch (err) {
          setError(err instanceof Error ? err.message : String(err));
        } finally {
          setBusy(false);
        }
      }}
    >
      <Field
        id="join-address"
        label="Primary's address"
        hint="As shown next to the join code, for example https://192.168.1.2:9443."
      >
        <Input
          id="join-address"
          placeholder="https://192.168.1.2:9443"
          value={address}
          onChange={(e) => {
            setAddress(e.target.value);
            setChecked(null);
          }}
          autoComplete="off"
          spellCheck={false}
        />
      </Field>
      <Field id="join-code" label="Join code" hint="On the primary: Instances, then Add an instance.">
        <Input
          id="join-code"
          placeholder="XXXX-XXXX-XXXX"
          value={code}
          onChange={(e) => setCode(e.target.value.toUpperCase())}
          autoComplete="off"
          spellCheck={false}
          className="font-mono tracking-wider"
        />
      </Field>
      <Field id="join-name" label="Name of this instance" hint="How the other instances list it.">
        <Input id="join-name" value={name} onChange={(e) => setName(e.target.value)} autoComplete="off" />
      </Field>
      {checked &&
        (checked.fingerprint ? (
          <div className="space-y-2 text-sm">
            <p>
              <span className="font-medium">{checked.primaryAddress}</span> shows this certificate. Check that it's the same
              as the one next to the join code on the primary:
            </p>
            <Fingerprint value={checked.fingerprint} />
            <p className="text-muted-foreground">
              If it differs, something else answered at that address: don't join. If it matches, this instance will only
              ever trust that certificate.
            </p>
          </div>
        ) : (
          <p className="text-sm text-muted-foreground">
            {checked.primaryAddress} is plain HTTP: what the instances send each other isn't encrypted, and there's no
            certificate to check. Use the https address shown next to the join code if there is one.
          </p>
        ))}
      {error && (
        <p className="text-sm text-destructive" role="alert">
          {error}
        </p>
      )}
      <Button type="submit" className="w-full" disabled={!ready || busy}>
        {busy ? (checked ? "Joining…" : "Checking…") : checked ? (checked.fingerprint ? `They match: ${submitLabel.toLowerCase()}` : submitLabel) : "Next"}
      </Button>
    </form>
  );
}
