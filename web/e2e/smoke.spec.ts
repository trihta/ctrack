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

  await shot(page, "accounts");

  await page.goto("/settings/lists");
  await page.getByRole("button", { name: "New category" }).click();
  await page.getByRole("form", { name: "New category" }).getByLabel("Name").fill("Groceries");
  await page.getByRole("button", { name: "Save" }).click();
  await expect(page.getByRole("row", { name: /Groceries/ })).toBeVisible();

  await page.goto("/ledger");
  await page.getByRole("button", { name: "New entry" }).click();
  const entry = page.getByRole("form", { name: "New entry" });
  await entry.getByRole("button", { name: "Expense" }).click();
  await entry.getByLabel("Amount").fill("12,34");
  await entry.getByLabel("Payee").fill("Corner shop");
  await entry.getByLabel("Category").selectOption({ label: "Groceries" });
  await entry.getByRole("button", { name: "Save" }).click();
  await expect(page.getByRole("row", { name: /Corner shop/ })).toBeVisible();
  // 100,00 at the start, minus 12,34.
  await expect(page.locator(".stats > div", { hasText: "Balance at month end" })).toContainText(/87[.,]66/);
  await shot(page, "ledger");

  await page.goto("/");
  await expect(page.getByText("Corner shop")).toBeVisible();
  await shot(page, "dashboard");
});

test("consumables and shopping list", async ({ page }) => {
  await signIn(page, "bob");

  await page.goto("/settings/lists?list=places");
  await page.getByRole("button", { name: "New place" }).click();
  await page.getByRole("form", { name: "New place" }).getByLabel("Name").fill("Fridge");
  await page.getByRole("button", { name: "Save" }).click();
  await expect(page.getByRole("row", { name: /Fridge/ })).toBeVisible();
  await page.getByRole("group", { name: "List" }).getByRole("button", { name: "Items" }).click();
  await page.getByRole("button", { name: "New item" }).click();
  const item = page.getByRole("form", { name: "New item" });
  await item.getByLabel("Name").fill("Milk 1 l");
  await item.getByLabel("Minimum").fill("2");
  await item.getByRole("button", { name: "Save" }).click();
  await expect(page.getByRole("row", { name: /Milk 1 l/ })).toBeVisible();

  await page.goto("/pantry"); // the old address still works
  await expect(page).toHaveURL(/\/consumables$/);
  const add = page.locator("section", { has: page.getByRole("heading", { name: "Add stock" }) });
  await add.getByLabel("Item").selectOption({ label: "Milk 1 l" });
  await add.getByRole("button", { name: "Add", exact: true }).click();
  const stock = page.locator("section", { has: page.getByRole("heading", { name: "In stock" }) });
  await expect(stock.getByText("Milk 1 l")).toBeVisible();
  await shot(page, "consumables");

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
  await page.goto("/");
  await expect(page.getByRole("link", { name: /Home.*owner.*1 member, 0 shared accounts/ })).toBeVisible();
  await shot(page, "overview-community");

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
  await expect(page.getByRole("row", { name: /Old shop/ })).toBeVisible();

  // The current month doesn't list it, but says where it is.
  await page.goto("/ledger");
  await expect(page.getByText("No entries in this month.")).toBeVisible();
  await page.getByRole("button", { name: /\(1\)/ }).click();
  await expect(page.getByRole("row", { name: /Old shop/ })).toBeVisible();

  // Correct the date: the entry moves to this month. Then delete it.
  await page.getByRole("button", { name: /Edit Old shop/ }).click();
  const edit = page.getByRole("form", { name: "Edit entry" });
  const now = await page.evaluate(() => new Date().toLocaleDateString("sv-SE"));
  await edit.getByLabel("Date").fill(now);
  await edit.getByRole("button", { name: "Save changes" }).click();
  await expect(edit).toHaveCount(0);
  await page.goto("/ledger");
  await expect(page.getByRole("row", { name: /Old shop/ })).toBeVisible();
  await page.getByRole("button", { name: /Edit Old shop/ }).click();
  page.once("dialog", (dialog) => dialog.accept());
  await edit.getByRole("button", { name: "Delete" }).click();
  await expect(page.getByText("No entries in this month.")).toBeVisible();
});

test("lists can be renamed and archived; old entries keep the name", async ({ page }) => {
  await signIn(page, "frank");
  const account = (await ok(page, "POST", "/api/accounts", { name: "Card" })).id;
  const category = (await ok(page, "POST", "/api/categories", { name: "Fod" })).id;
  await ok(page, "POST", "/api/entries", { accountId: account, kind: "expense", occurredOn: await page.evaluate(() => new Date().toLocaleDateString("sv-SE")), amountMinor: 500, payee: "Bakery", categoryId: category });

  await page.goto("/settings/lists");
  await page.getByRole("button", { name: "Edit Fod" }).click();
  await page.getByRole("form", { name: "Edit category" }).getByLabel("Name").fill("Food");
  await page.getByRole("button", { name: "Save" }).click();
  await page.getByRole("button", { name: "Edit Food" }).click();
  await page.getByRole("button", { name: "Archive" }).click();
  await expect(page.getByRole("row", { name: /Food/ })).toHaveCount(0);
  await page.getByLabel(/Show archived/).check();
  await expect(page.getByRole("row", { name: /Food/ })).toBeVisible();
  await shot(page, "lists");

  await page.goto("/ledger");
  await expect(page.getByRole("row", { name: /Bakery/ })).toContainText("Food");
  await page.getByRole("button", { name: "New entry" }).click();
  await expect(page.getByRole("form", { name: "New entry" }).getByLabel("Category").locator("option")).toHaveText(["None"]);
});

test("the plus button on a phone opens a new entry from any page", async ({ page }) => {
  test.skip(test.info().project.name !== "phone", "phones only; desktops have New entry in the ledger");
  await signIn(page, "hana");
  await ok(page, "POST", "/api/accounts", { name: "Card" });
  const cash = (await ok(page, "POST", "/api/accounts", { name: "Wallet" })).id;
  await page.goto("/shopping");
  await page.locator(".addbox button").click();
  await page.getByRole("link", { name: "New entry" }).click();
  const form = page.getByRole("form", { name: "New entry" });
  await expect(form.getByLabel("Amount")).toBeFocused();
  await form.getByLabel("Amount").fill("3,20");
  await form.getByLabel("From account").selectOption(cash);
  await form.getByLabel("Payee").fill("Kiosk");
  await shot(page, "new-entry");
  await form.getByRole("button", { name: "Save" }).click();
  // The form closes and the ledger shows the account it went to.
  await expect(form).toHaveCount(0);
  await expect(page.getByRole("heading", { name: "Wallet" })).toBeVisible();
  await expect(page.getByRole("row", { name: /Kiosk/ })).toBeVisible();
});

test("the plus button on a phone scans one receipt from any page", async ({ page }) => {
  test.skip(test.info().project.name !== "phone", "phones only");
  await signIn(page, "ivan");
  await page.locator(".addbox button").click();
  await shot(page, "plus-menu");
  await page.getByLabel("Scan receipt").setInputFiles({ name: "receipt.png", mimeType: "image/png", buffer: Buffer.from(PNG) });
  // It is sent and opened for review at once.
  await expect(page).toHaveURL(/\/receipts$/);
  await expect(page.getByAltText("Receipt photo")).toBeVisible();
});

test("several receipts are sent in one go; a bad file does not stop the rest", async ({ page }) => {
  await signIn(page, "jana");
  await page.goto("/receipts");
  const png = (name: string) => ({ name, mimeType: "image/png", buffer: Buffer.from(PNG) });
  await page.getByLabel("Add files").setInputFiles([png("one.png"), { name: "note.png", mimeType: "image/png", buffer: Buffer.from("not a picture") }, png("two.png")]);
  await expect(page.getByText("2 of 3 sent.")).toBeVisible();
  await expect(page.getByText(/note\.png: Upload a JPEG/)).toBeVisible();
  await expect(page.locator("tbody tr")).toHaveCount(2);
  await shot(page, "receipts-batch");
});

test("the account menu holds the profile and sign out", async ({ page }) => {
  const email = await signIn(page, "gina");
  await page.getByRole("button", { name: "Your account" }).click();
  await expect(page.locator(".menu")).toContainText(email);
  await page.keyboard.press("Escape");
  await expect(page.locator(".menu")).toHaveCount(0);
  await page.getByRole("button", { name: "Your account" }).click();
  await page.getByRole("link", { name: "Profile" }).click();
  await expect(page.getByRole("heading", { name: "Profile" })).toBeVisible();
  await page.getByRole("button", { name: "Your account" }).click();
  await page.getByRole("button", { name: "Sign out" }).click();
  await expect(page.getByLabel("Email")).toBeVisible();
});

test("signed out users see the sign-in page and cannot reach the API", async ({ page, request }) => {
  await page.goto("/ledger");
  await expect(page.getByRole("heading", { name: "ctrack" })).toBeVisible();
  const r = await request.get("/api/accounts");
  expect(r.status()).toBe(401);
});
