import { expect, type Browser, type Page } from "@playwright/test";

// The attack suite talks to the API from inside a real browser page (fetch), so cookies, CORS and
// the CSRF header behave exactly as they would for a real site or a real attacker's script.

export type Res = { status: number; text: string; json: any; contentType: string | null };

export type Actor = { page: Page; email: string; id: string; name: string };

const run = Date.now().toString(36);
export const marker = (what: string) => `SECRET-${what}-${run}`;

/** A user signed in through the development sign-in. Each call creates a fresh user. */
export async function actor(browser: Browser, name: string): Promise<Actor> {
  const context = await browser.newContext();
  const page = await context.newPage();
  const email = `${name}-${run}-${Math.random().toString(36).slice(2, 7)}@attack.test`;
  await page.goto(`/auth/dev?email=${encodeURIComponent(email)}&returnUrl=/`);
  await expect(page.getByRole("navigation", { name: "Main" })).toBeVisible();
  const me = await call(page, "GET", "/api/me");
  expect(me.status).toBe(200);
  return { page, email, id: me.json.id, name };
}

/** A page with no session at all. */
export async function anonymous(browser: Browser): Promise<Page> {
  const page = await (await browser.newContext()).newPage();
  await page.goto("/");
  return page;
}

export async function call(
  page: Page,
  method: string,
  url: string,
  body?: unknown,
  opts: { csrf?: boolean; headers?: Record<string, string>; raw?: string } = {},
): Promise<Res> {
  return page.evaluate(
    async ({ method, url, body, csrf, headers, raw }) => {
      const h: Record<string, string> = { ...headers };
      if (csrf !== false && method !== "GET") h["X-Ctrack-Csrf"] = "1";
      let payload: BodyInit | undefined;
      if (raw !== undefined) { payload = raw; h["Content-Type"] = "application/json"; }
      else if (body !== undefined) { payload = JSON.stringify(body); h["Content-Type"] = "application/json"; }
      const send = () => fetch(url, { method, headers: h, body: payload, credentials: "same-origin", redirect: "manual" });
      let r = await send();
      // Only for bodies the API refuses for their size: it answers before all has arrived, and now and then the test's web server
      // (vite) then says 502 in place of the API's own answer. The API itself never says 502.
      for (let again = 0; r.status === 502 && typeof payload === "string" && payload.length > 1_000_000 && again < 10; again++) r = await send();
      const text = await r.text();
      let json: unknown = null;
      try { json = JSON.parse(text); } catch { /* not JSON */ }
      return { status: r.status, text, json, contentType: r.headers.get("content-type") };
    },
    { method, url, body, csrf: opts.csrf, headers: opts.headers, raw: opts.raw },
  );
}

export async function upload(page: Page, url: string, bytes: number[], filename: string, type: string): Promise<Res> {
  return page.evaluate(
    async ({ url, bytes, filename, type }) => {
      const form = new FormData();
      form.append("file", new Blob([new Uint8Array(bytes)], { type }), filename);
      const r = await fetch(url, { method: "POST", headers: { "X-Ctrack-Csrf": "1" }, body: form, credentials: "same-origin" });
      const text = await r.text();
      let json: unknown = null;
      try { json = JSON.parse(text); } catch { /* not JSON */ }
      return { status: r.status, text, json, contentType: r.headers.get("content-type") };
    },
    { url, bytes, filename, type },
  );
}

/** Setup steps must succeed; a failure here means the suite is broken, not that the app is safe. */
export async function ok(page: Page, method: string, url: string, body?: unknown): Promise<any> {
  const r = await call(page, method, url, body);
  expect(r.status, `${method} ${url} -> ${r.status} ${r.text.slice(0, 200)}`).toBeLessThan(300);
  return r.json;
}

/** An attack is refused when the server says no (401/403/404/400/409/422/429) and leaks nothing. */
export function refused(r: Res, what: string, secrets: string[] = []) {
  expect(r.status, `${what}: expected refusal, got ${r.status} ${r.text.slice(0, 200)}`).toBeGreaterThanOrEqual(400);
  expect(r.status, `${what}: server error ${r.status}`).toBeLessThan(500);
  for (const s of secrets) expect(r.text, `${what}: leaked ${s}`).not.toContain(s);
}

/** A response may be 200 with an empty list (RLS filters rows) but must not contain any secret. */
export function leaksNothing(r: Res, what: string, secrets: string[]) {
  expect(r.status, `${what}: server error ${r.status}`).toBeLessThan(500);
  for (const s of secrets) expect(r.text, `${what}: leaked ${s}`).not.toContain(s);
}

// 1x1 PNG
export const PNG = Array.from(Buffer.from(
  "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg==", "base64"));

export const today = () => new Date().toISOString().slice(0, 10);

/** Every read endpoint a signed-in user can call without an id. */
export const READ_ENDPOINTS = [
  "/api/analytics/names", "/api/analytics/views",
  "/api/imports", "/api/me", "/api/accounts", "/api/entries/recent?limit=200", "/api/networth", "/api/reports/cashflow?months=12",
  "/api/categories", "/api/payees", "/api/items", "/api/recurring", "/api/planned", "/api/locations", "/api/location-types", "/api/products", "/api/stock",
  "/api/stock/expiring?days=365", "/api/projects", "/api/shopping", "/api/shopping-lists", "/api/receipts/scans", "/api/communities", "/api/invitations",
  "/api/agents", "/api/backups", "/api/version", "/api/preferences", "/api/currencies", "/api/contacts/names", "/api/reports/basket", "/api/reports/stores", "/api/reports/food-spending",
  "/api/reports/waste",
];
