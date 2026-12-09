import { useQueryClient } from "@tanstack/react-query";
import { useState } from "react";
import { api, call } from "@/api/client";
import { keys } from "@/api/hooks";
import { Centered } from "@/components/AuthGate";
import { Field } from "@/components/Field";
import { JoinForm } from "@/components/JoinForm";
import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";
import { cn } from "@/lib/utils";

const MIN_PASSWORD = 8;

type SetupMode = "new" | "join";

const MODES: { value: SetupMode; label: string }[] = [
  { value: "new", label: "Start a new setup" },
  { value: "join", label: "Join an existing setup" },
];

/** First run: either this becomes the first instance (choose a password), or it joins another instance's group. */
export function SetupScreen({ instanceName }: { instanceName: string }) {
  const client = useQueryClient();
  const [mode, setMode] = useState<SetupMode>("new");

  return (
    <Centered>
      <h1 className="font-display text-3xl leading-tight">Set up SkjoldDNS</h1>
      <p className="mt-2 text-muted-foreground">
        DNS is already running. Is this your first Skjold, or do you have one already?
      </p>
      <div role="radiogroup" aria-label="How to set up" className="mt-6 grid grid-cols-2 gap-1 rounded-lg bg-muted p-1">
        {MODES.map((m) => (
          <button
            key={m.value}
            type="button"
            role="radio"
            aria-checked={mode === m.value}
            onClick={() => setMode(m.value)}
            className={cn(
              "rounded-md px-3 py-2 text-sm font-medium transition-colors focus-visible:ring-2 focus-visible:ring-ring focus-visible:outline-none",
              mode === m.value
                ? "bg-background text-foreground shadow-sm"
                : "text-muted-foreground hover:text-foreground",
            )}
          >
            {m.label}
          </button>
        ))}
      </div>
      {mode === "new" ? (
        <NewSetupForm instanceName={instanceName} />
      ) : (
        <div className="mt-8">
          <p className="mb-6 text-sm text-muted-foreground">
            This instance copies the lists, rules, settings and password of the instance you already use, and follows
            its changes from then on.
          </p>
          <JoinForm
            defaultName={instanceName}
            onJoined={() => void client.invalidateQueries({ queryKey: keys.auth })}
          />
        </div>
      )}
    </Centered>
  );
}

function NewSetupForm({ instanceName }: { instanceName: string }) {
  const client = useQueryClient();
  const [name, setName] = useState(instanceName);
  const [password, setPassword] = useState("");
  const [repeat, setRepeat] = useState("");
  const [error, setError] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);

  const mismatch = repeat.length > 0 && repeat !== password;
  const ready = password.length >= MIN_PASSWORD && password === repeat && name.trim().length > 0;

  return (
    <>
      <p className="mt-8 text-sm text-muted-foreground">
        Choose a password to protect the settings, the query log and the API. Instances you add later use the same one.
      </p>
      <form
        className="mt-6 space-y-5"
        onSubmit={async (e) => {
          e.preventDefault();
          if (!ready) return;
          setBusy(true);
          setError(null);
          try {
            const state = await call(
              api.POST("/api/setup", {
                body: { password, instanceName: name.trim() },
              }),
            );
            client.setQueryData(keys.auth, state);
          } catch (err) {
            setError(err instanceof Error ? err.message : String(err));
          } finally {
            setBusy(false);
          }
        }}
      >
        <Field id="setup-name" label="Name of this instance" hint="Shown in the header and, later, to other instances.">
          <Input id="setup-name" value={name} onChange={(e) => setName(e.target.value)} autoComplete="off" />
        </Field>
        <Field id="setup-password" label="Admin password" hint={`At least ${MIN_PASSWORD} characters.`}>
          <Input
            id="setup-password"
            type="password"
            autoComplete="new-password"
            value={password}
            onChange={(e) => setPassword(e.target.value)}
            autoFocus
          />
        </Field>
        <Field
          id="setup-repeat"
          label="Same password again"
          hint={mismatch ? "The passwords don't match yet." : undefined}
        >
          <Input
            id="setup-repeat"
            type="password"
            autoComplete="new-password"
            value={repeat}
            onChange={(e) => setRepeat(e.target.value)}
            aria-invalid={mismatch}
          />
        </Field>
        {error && (
          <p className="text-sm text-destructive" role="alert">
            {error}
          </p>
        )}
        <Button type="submit" className="w-full" disabled={!ready || busy}>
          Save password and continue
        </Button>
      </form>
    </>
  );
}

export function LoginScreen({ instanceName }: { instanceName: string }) {
  const client = useQueryClient();
  const [password, setPassword] = useState("");
  const [error, setError] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);

  return (
    <Centered>
      <h1 className="font-display text-3xl leading-tight">SkjoldDNS on {instanceName}</h1>
      <form
        className="mt-8 space-y-5"
        onSubmit={async (e) => {
          e.preventDefault();
          if (!password) return;
          setBusy(true);
          setError(null);
          try {
            const state = await call(api.POST("/api/auth/login", { body: { password } }));
            client.setQueryData(keys.auth, state);
          } catch (err) {
            setError(err instanceof Error ? err.message : String(err));
            setPassword("");
          } finally {
            setBusy(false);
          }
        }}
      >
        <Field
          id="login-password"
          label="Admin password"
          hint="Forgot it? Restart Skjold once with Skjold__ResetAdminPassword=true to set a new one."
        >
          <Input
            id="login-password"
            type="password"
            autoComplete="current-password"
            value={password}
            onChange={(e) => setPassword(e.target.value)}
            autoFocus
            aria-invalid={error !== null}
          />
        </Field>
        {error && (
          <p className="text-sm text-destructive" role="alert">
            {error}
          </p>
        )}
        <Button type="submit" className="w-full" disabled={!password || busy}>
          Log in
        </Button>
      </form>
    </Centered>
  );
}
