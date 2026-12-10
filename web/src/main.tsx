import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { StrictMode } from "react";
import { createRoot } from "react-dom/client";
import { createBrowserRouter, RouterProvider } from "react-router";
import { AuthGate } from "@/components/AuthGate";
import { Layout } from "@/components/Layout";
import { Toaster } from "@/components/ui/sonner";
import { TooltipProvider } from "@/components/ui/tooltip";
import { LocalDnsPage } from "@/pages/LocalDnsPage";
import { DomainsPage } from "@/pages/DomainsPage";
import { InstancesPage } from "@/pages/InstancesPage";
import { ListsPage } from "@/pages/ListsPage";
import { LogPage } from "@/pages/LogPage";
import { OverviewPage } from "@/pages/OverviewPage";
import { QueriesPage } from "@/pages/QueriesPage";
import { SettingsPage } from "@/pages/SettingsPage";
import "./index.css";

const queryClient = new QueryClient({
  defaultOptions: { queries: { staleTime: 2_000, retry: 1 } },
});

const router = createBrowserRouter([
  {
    element: (
      <AuthGate>
        <Layout />
      </AuthGate>
    ),
    children: [
      { index: true, element: <OverviewPage /> },
      { path: "queries", element: <QueriesPage /> },
      { path: "lists", element: <ListsPage /> },
      { path: "domains", element: <DomainsPage /> },
      { path: "local-dns", element: <LocalDnsPage /> },
      { path: "instances", element: <InstancesPage /> },
      { path: "log", element: <LogPage /> },
      { path: "settings", element: <SettingsPage /> },
    ],
  },
]);

createRoot(document.getElementById("root")!).render(
  <StrictMode>
    <QueryClientProvider client={queryClient}>
      <TooltipProvider>
        <RouterProvider router={router} />
        <Toaster position="bottom-right" />
      </TooltipProvider>
    </QueryClientProvider>
  </StrictMode>,
);
