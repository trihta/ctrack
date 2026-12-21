import { defineConfig, devices } from "@playwright/test";

// Runs against `vite preview`, which proxies /api and /auth to a real API (CTRACK_API, default http://localhost:5080)
// started in Development with Auth__DevSignIn=true. CI starts both; see .github/workflows/ci.yml (job e2e).
export default defineConfig({
  timeout: 60_000,
  retries: process.env.CI ? 1 : 0,
  reporter: process.env.CI ? [["list"], ["html", { open: "never" }]] : "list",
  use: {
    baseURL: "http://localhost:4173",
    trace: "retain-on-failure",
    screenshot: "only-on-failure",
  },
  projects: [
    { name: "desktop", testDir: "e2e", use: { ...devices["Desktop Chrome"], viewport: { width: 1280, height: 900 } } },
    { name: "phone", testDir: "e2e", use: { ...devices["Pixel 7"] } },
    // The attacker: tries to reach other people's data through the API (attack/). Any success fails the build.
    { name: "attack", testDir: "attack", retries: 0, use: { ...devices["Desktop Chrome"] } },
  ],
  webServer: {
    command: "npm run preview -- --strictPort",
    url: "http://localhost:4173",
    reuseExistingServer: !process.env.CI,
  },
});
