import { useState } from "react";
import { api, call, type Schemas } from "@/api/client";
import { Field } from "@/components/Field";
import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";

/**
 * Join another instance's group with a code made there. Used on the first-run screen and on the
 * Instances page of a standalone instance.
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

  const ready = address.trim().length > 0 && code.replace(/[^0-9a-z]/gi, "").length === 12 && name.trim().length > 0;

  return (
    <form
      className="space-y-5"
      onSubmit={async (e) => {
        e.preventDefault();
        if (!ready) return;
        setBusy(true);
        setError(null);
        try {
          const instance = await call(
            api.POST("/api/join", {
              body: {
                primaryAddress: address.trim(),
                code: code.trim(),
                name: name.trim(),
                ownAddress: window.location.origin,
              },
            }),
          );
          onJoined(instance);
        } catch (err) {
          setError(err instanceof Error ? err.message : String(err));
        } finally {
          setBusy(false);
        }
      }}
    >
      <Field id="join-address" label="Primary's address" hint="The address you open the primary's web page at.">
        <Input
          id="join-address"
          placeholder="192.168.1.2"
          value={address}
          onChange={(e) => setAddress(e.target.value)}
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
      {error && (
        <p className="text-sm text-destructive" role="alert">
          {error}
        </p>
      )}
      <Button type="submit" className="w-full" disabled={!ready || busy}>
        {busy ? "Joining…" : submitLabel}
      </Button>
    </form>
  );
}
