# 0009 Frontend in React with Vite
Date: 2026-12-21 · Status: accepted

Context: The UI needs many data-entry pages, must work on phones, must run under a strict CSP (same-origin scripts only), and phase 2 encryption will run in the browser (Web Crypto / libsodium).
Options: React + Vite; SvelteKit (static adapter); Blazor WebAssembly.
Decision: React 19 + TypeScript + Vite, with TanStack Query for server data and react-router. Built to static files served by Caddy; the API stays a separate JSON service.
Consequences: Browser crypto is plain JavaScript, no interop layer. The largest ecosystem for forms, charts and testing (Playwright). Two languages in the repo (C# and TypeScript); API types are written by hand in `web/src/api.ts` and checked by the end-to-end tests against the real API.
