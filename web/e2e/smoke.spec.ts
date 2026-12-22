import { expect, test, type Page } from "@playwright/test";
import { call, ok, PNG, upload } from "../attack/helpers";

// Every page runs under the production Content-Security-Policy (vite preview sends it); any violation fails the test.
let cspViolations: string[] = [];
test.beforeEach(({ page }) => {
  cspViolations = [];
  page.on("console", (m) => { if (/Content Security Policy/i.test(m.text())) cspViolations.push(m.text()); });
});
test.afterEach(() => {
  expect(cspViolations, cspViolations.join("\n")).toEqual([]);
});

// Each test signs in as a fresh user through the development-only sign-in, so runs never collide.
async function signIn(page: Page, who: string) {
  const email = `${who}-${test.info().project.name}-${Date.now()}@example.test`;
  await page.goto("/");
  await page.getByLabel("Email").fill(email);
  await page.getByRole("button", { name: "Continue" }).click();
  await expect(page.getByRole("navigation", { name: "Main" })).toBeVisible();
  return email;
}

async function shot(page: Page, name: string) {
  await page.screenshot({ path: `screenshots/${test.info().project.name}-${name}.png`, fullPage: true });
}

test("ledger: create an account, add income and an expense, see it on the dashboard", async ({ page }) => {
  await signIn(page, "alice");

  await page.goto("/accounts");
  const create = page.locator("section", { has: page.getByRole("heading", { name: "New account" }) });
  await create.getByLabel("Name").fill("Everyday");
  await create.getByLabel("Opening balance").fill("100,00");
  await create.getByRole("button", { name: "Create" }).click();
  await expect(page.getByText("Everyday").first()).toBeVisible();

  const categories = page.locator("section", { has: page.getByRole("heading", { name: "Categories" }) });
  await categories.getByLabel("Name").fill("Groceries");
  await categories.getByRole("button", { name: "Add" }).click();
  await expect(categories.getByText("Groceries")).toBeVisible();
  await shot(page, "accounts");

  await page.goto("/ledger");
  const entry = page.getByRole("form", { name: "New entry" });
  await entry.getByRole("button", { name: "Expense" }).click();
  await entry.getByLabel("Amount").fill("12,34");
  await entry.getByLabel("Payee").fill("Corner shop");
  await entry.getByLabel("Category").selectOption({ label: "Groceries" });
  await entry.getByRole("button", { name: "Save" }).click();
  await expect(page.getByRole("cell", { name: /Corner shop/ })).toBeVisible();
  await shot(page, "ledger");

  await page.goto("/");
  await expect(page.getByText("Corner shop")).toBeVisible();
  await shot(page, "dashboard");
});

test("pantry and shopping list", async ({ page }) => {
  await signIn(page, "bob");

  await page.goto("/pantry");
  await page.getByLabel("New place").fill("Fridge");
  await page.getByRole("button", { name: "Add place" }).click();
  const products = page.locator("section", { has: page.getByRole("heading", { name: "Products" }) });
  await products.getByLabel("Name").fill("Milk 1 l");
  await products.getByLabel("Minimum").fill("2");
  await products.getByRole("button", { name: "Add product" }).click();
  await expect(products.getByText("Milk 1 l")).toBeVisible();

  const add = page.locator("section", { has: page.getByRole("heading", { name: "Add stock" }) });
  await add.getByLabel("Product").selectOption({ label: "Milk 1 l" });
  await add.getByRole("button", { name: "Add", exact: true }).click();
  const stock = page.locator("section", { has: page.getByRole("heading", { name: "In stock" }) });
  await expect(stock.getByText("Milk 1 l")).toBeVisible();
  await shot(page, "pantry");

  // Using it up drops it below the minimum of two, so it goes on the shopping list by itself.
  await stock.getByRole("button", { name: "Used" }).click();
  await expect(stock.getByText("Milk 1 l")).toHaveCount(0);
  await page.goto("/shopping");
  await expect(page.getByText("Milk 1 l")).toBeVisible();
  await page.getByLabel("Add", { exact: true }).fill("Lemons");
  await page.getByRole("button", { name: "Add", exact: true }).click();
  await expect(page.getByText("Lemons")).toBeVisible();
  await shot(page, "shopping");
});

test("inventory, communities, receipts and receipt agents pages", async ({ page }) => {
  await signIn(page, "carol");

  await page.goto("/inventory");
  await page.getByText("Add an item").click();
  await page.getByLabel("Name").fill("Apartment");
  await page.getByLabel("Price").fill("150000");
  await page.getByRole("button", { name: "Add", exact: true }).click();
  await page.getByRole("cell", { name: /Apartment/ }).click();
  await expect(page.getByRole("heading", { name: "Attached costs" })).toBeVisible();
  await shot(page, "inventory");

  await page.goto("/communities");
  await page.getByLabel("Name").fill("Home");
  await page.getByRole("button", { name: "Create" }).click();
  await expect(page.getByRole("heading", { name: "Home" })).toBeVisible();
  await page.getByLabel("Invite by email").fill("dave@example.test");
  await page.getByRole("button", { name: "Invite" }).click();
  await expect(page.getByText(/Waiting: dave@example.test/)).toBeVisible();
  await shot(page, "communities");

  await page.goto("/receipts");
  await expect(page.getByText("No receipts scanned yet.")).toBeVisible();
  await shot(page, "receipts");

  await page.goto("/agents");
  await page.getByLabel("Name for this computer").fill("Home PC");
  await page.getByRole("button", { name: "Get pairing code" }).click();
  await expect(page.locator("pre.cmd")).toContainText("ctrack-agent pair");
  await shot(page, "agents");
});

test("a receipt with an older date is flagged and can be found in the ledger", async ({ page }) => {
  await signIn(page, "erin");
  const account = (await ok(page, "POST", "/api/accounts", { name: "Card" })).id;

  // Play the receipt agent: pair, upload a photo, take the job and answer with a date three months back.
  const { code } = await ok(page, "POST", "/api/agents/pairing", { name: "PC" });
  const agent = await ok(page, "POST", "/agent/pair", { code });
  await ok(page, "PUT", "/api/preferences", { receiptReader: "agent", receiptAgentId: agent.agentId });
  expect((await upload(page, "/api/receipts/scans", PNG, "receipt.png", "image/png")).status).toBeLessThan(300);
  const headers = { Authorization: `Bearer ${agent.token}` };
  const job = await call(page, "GET", "/agent/jobs/next", undefined, { headers });
  const d = new Date();
  const old = new Date(Date.UTC(d.getFullYear(), d.getMonth() - 3, 15)).toISOString().slice(0, 10);
  const sent = await call(page, "POST", `/agent/jobs/${job.json.scanId}/result`, {
    store: "Old shop", purchasedOn: old, totalMinor: 1662, currency: "EUR", lines: [{ text: "Coffee", qty: 1, totalMinor: 1662 }],
  }, { headers });
  expect(sent.status, sent.text).toBeLessThan(300);

  await page.goto("/receipts");
  await page.getByRole("cell", { name: "Old shop" }).click();
  await expect(page.getByText(/days ago, so the entry goes into/)).toBeVisible();
  await page.getByLabel("Pay from account").selectOption(account);
  await page.getByRole("button", { name: "Add to ledger" }).click();
  await page.getByRole("link", { name: /Show in ledger/ }).click();
  await expect(page.getByRole("cell", { name: /Old shop/ })).toBeVisible();

  // The current month doesn't list it, but says where it is.
  await page.goto("/ledger");
  await expect(page.getByText("No entries in this month.")).toBeVisible();
  await page.getByRole("button", { name: /\(1\)/ }).click();
  await expect(page.getByRole("cell", { name: /Old shop/ })).toBeVisible();

  // Correct the date: the entry moves to this month. Then delete it.
  await page.getByRole("button", { name: /Edit Old shop/ }).click();
  const edit = page.getByRole("form", { name: "Edit entry" });
  const now = await page.evaluate(() => new Date().toLocaleDateString("sv-SE"));
  await edit.getByLabel("Date").fill(now);
  await edit.getByRole("button", { name: "Save changes" }).click();
  await expect(edit).toHaveCount(0);
  await page.goto("/ledger");
  await expect(page.getByRole("cell", { name: /Old shop/ })).toBeVisible();
  await page.getByRole("button", { name: /Edit Old shop/ }).click();
  page.once("dialog", (dialog) => dialog.accept());
  await edit.getByRole("button", { name: "Delete" }).click();
  await expect(page.getByText("No entries in this month.")).toBeVisible();
});

test("signed out users see the sign-in page and cannot reach the API", async ({ page, request }) => {
  await page.goto("/ledger");
  await expect(page.getByRole("heading", { name: "ctrack" })).toBeVisible();
  const r = await request.get("/api/accounts");
  expect(r.status()).toBe(401);
});
