import { useQueryClient } from "@tanstack/react-query";
import { useEffect } from "react";
import { authEvents } from "@/api/client";
import { keys, useAuthState } from "@/api/hooks";
import { Logo } from "@/components/Logo";
import { LoginScreen, SetupScreen } from "@/pages/AuthScreens";

/** Shows the first-run or login screen until there is a session, then the app. */
export function AuthGate({ children }: { children: React.ReactNode }) {
  const client = useQueryClient();
  const { data: state, error, refetch } = useAuthState();

  useEffect(() => {
    const onUnauthorized = () => {
      client.removeQueries({ predicate: (q) => q.queryKey[0] !== keys.auth[0] });
      void client.invalidateQueries({ queryKey: keys.auth });
    };
    authEvents.addEventListener("unauthorized", onUnauthorized);
    return () => authEvents.removeEventListener("unauthorized", onUnauthorized);
  }, [client]);

  if (error) {
    return (
      <Centered>
        <p className="font-display text-2xl">Can't reach SkjoldDNS</p>
        <p className="mt-2 text-muted-foreground">{error.message}</p>
        <button type="button" className="mt-4 text-sm underline underline-offset-4" onClick={() => void refetch()}>
          Try again
        </button>
      </Centered>
    );
  }
  if (!state) return null;
  if (state.setupRequired) return <SetupScreen instanceName={state.instanceName} />;
  if (!state.authenticated) return <LoginScreen instanceName={state.instanceName} />;
  return <>{children}</>;
}

export function Centered({ children }: { children: React.ReactNode }) {
  return (
    <main className="grid min-h-dvh place-items-center px-4 py-10">
      <div className="w-full max-w-sm">
        <Logo className="mx-auto mb-8 aspect-[1113/1274] h-36" />
        {children}
      </div>
    </main>
  );
}
