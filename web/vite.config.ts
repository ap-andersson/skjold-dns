import path from "node:path";
import tailwindcss from "@tailwindcss/vite";
import react from "@vitejs/plugin-react";
import { defineConfig } from "vite";

// In development, the .NET server runs on :5080 and Vite proxies the API to it.
export default defineConfig({
  plugins: [react(), tailwindcss()],
  resolve: {
    alias: { "@": path.resolve(__dirname, "./src") },
  },
  // One bundle of ~300 KB gzipped is fine for a LAN admin page.
  build: { chunkSizeWarningLimit: 1500 },
  server: {
    proxy: {
      "/api": "http://localhost:5080",
      "/openapi": "http://localhost:5080",
    },
  },
});
