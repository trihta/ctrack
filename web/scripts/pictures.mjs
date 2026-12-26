// Makes the pictures in docs/images again, from the sample data of a demo server (docs/demo.md). Never point it at a server with real data.
//   node scripts/pictures.mjs http://localhost:4173   (CHROMIUM=/path/to/chrome when Playwright has no browser of its own)
import { chromium } from "@playwright/test";

const address = process.argv[2];
if (!address) throw new Error("Usage: node scripts/pictures.mjs <address of a demo server>");
const to = (name) => new URL(`../../docs/images/${name}.png`, import.meta.url).pathname;
const browser = await chromium.launch({ executablePath: process.env.CHROMIUM });
const zone = { locale: "en-GB", timezoneId: "Europe/Ljubljana", serviceWorkers: "block" };
const start = await browser.newContext({ ...zone, viewport: { width: 1280, height: 800 } });
const page = await start.newPage();
await page.goto(address);
await page.getByRole("button", { name: "Open the demo" }).click(); // exists on a demo server only
await page.getByRole("heading", { name: "Overview" }).waitFor();
const storageState = await start.storageState();

/** One page in a window of its own, without the notice that it is a demo. */
async function shot(path, { width, height, scale, prepare, clip, name }) {
  const context = await browser.newContext({ ...zone, storageState, viewport: { width, height }, deviceScaleFactor: scale });
  const p = await context.newPage();
  await p.addInitScript(() => addEventListener("DOMContentLoaded", () => { const s = new CSSStyleSheet(); s.replaceSync(".demo { display: none !important }"); document.adoptedStyleSheets = [s]; }));
  await p.goto(address + path);
  await p.waitForLoadState("networkidle");
  await prepare?.(p);
  await p.waitForTimeout(800);
  const picture = await p.screenshot({ ...(name && { path: to(name) }), ...(clip && { clip: await clip(p) }) });
  await context.close();
  return picture;
}
const accounts = await page.evaluate(() => fetch("/api/accounts").then((r) => r.json()));
const household = accounts.find((a) => a.name === "Household account").id;
const project = (await page.evaluate(() => fetch("/api/projects").then((r) => r.json())))[0].id;

const wide = { width: 1280, height: 800, scale: 1.5 };
await shot("/", { ...wide, name: "overview" });
await shot(`/ledger?account=${household}`, { ...wide, name: "ledger" });
await shot(`/projects/${project}`, { ...wide, name: "project" });
await shot("/accounts", { width: 1440, height: 1000, scale: 1, name: "design-cards" });
await shot("/consumables", { width: 1440, height: 900, scale: 1, name: "design-list", prepare: (p) => p.locator("tbody button", { hasText: /^Use$/ }).nth(2).click() });

const phone = { width: 390, height: 844 };
await shot("/shopping", { ...phone, scale: 1, name: "design-phone" });
const phones = [];
for (const path of ["/", `/ledger?account=${household}`, "/shopping", `/projects/${project}`]) phones.push(await shot(path, { ...phone, scale: 1.5 }));

const review = (p) => p.locator("tbody tr", { hasText: "10.52" }).getByRole("button").click();
const paper = await shot("/receipts", { width: 1500, height: 2400, scale: 1.5, prepare: review, clip: async (p) => p.locator(".pdf-page").boundingBox() });
const form = await shot("/receipts", { width: 1500, height: 1700, scale: 1.5, prepare: review, clip: async (p) => {
  const panel = await p.locator(".panel, aside").filter({ hasText: "Merchant" }).last().boundingBox();
  const end = await p.getByRole("button", { name: "Add to ledger" }).boundingBox();
  return { ...panel, height: end.y + end.height + 16 - panel.y };
} });

/** Several pictures beside each other on the green of the app; heights is one for all, or one for each. */
async function together(name, pictures, heights, scale) {
  const height = Math.max(...[heights].flat());
  const context = await browser.newContext({ deviceScaleFactor: scale, viewport: { width: 1800, height: height + 48 } });
  const p = await context.newPage();
  await p.setContent(`<body style="margin:0"><div style="display:inline-flex;gap:24px;padding:24px;background:#e4f1ea;align-items:flex-start">${pictures.map((b, i) => `<img height="${Array.isArray(heights) ? heights[i] : heights}" src="data:image/png;base64,${b.toString("base64")}">`).join("")}</div>`);
  await p.locator("div").screenshot({ path: to(name) });
  await context.close();
}
await together("phone", phones, 844, 1.5);
await together("receipts", [paper, form], [520, 760], 1.5);
await browser.close();
