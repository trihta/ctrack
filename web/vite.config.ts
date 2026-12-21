import { defineConfig } from "vite";
import react from "@vitejs/plugin-react";

// In development and for end-to-end tests the API runs separately (default http://localhost:5080);
// in production Caddy serves the built files and proxies /api, /auth, /agent/ and /health to the API on the same origin.
const api = process.env.CTRACK_API ?? "http://localhost:5080";
// "^/agent/" is a pattern so the app page /agents is not proxied.
const proxy = { "/api": api, "/auth": api, "^/agent/": api, "/health": api };

export default defineConfig({
  plugins: [react()],
  server: { port: 5173, proxy },
  preview: { port: 4173, proxy },
  build: { outDir: "dist", sourcemap: false },
});
