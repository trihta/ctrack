import { expect, test, type Page } from "@playwright/test";
import { suggest, toggle, toLook, toText } from "../src/analytics";
import { parseUpn } from "../src/bill";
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
  await page.getByRole("button", { name: "New account" }).click();
  const create = page.getByRole("form", { name: "New account" });
  await expect(create.getByLabel("Name")).toBeVisible();
  await create.getByLabel("Name").fill("Everyday");
  await create.getByLabel("Opening balance").fill("100,00");
  await create.getByRole("button", { name: "Save" }).click();
  await expect(create).toHaveCount(0);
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
  await entry.getByLabel("Paid to").fill("Corner shop");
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

test("cost centres: a part of one payment and all of another, with the money left in its account", async ({ page }) => {
  await signIn(page, "costs");
  await page.goto("/accounts");
  await page.getByRole("button", { name: "New account" }).click();
  const create = page.getByRole("form", { name: "New account" });
  await create.getByLabel("Name").fill("Mine");
  await create.getByRole("button", { name: "Save" }).click();
  await expect(create).toHaveCount(0);

  await page.goto("/cost-centres");
  await page.getByRole("button", { name: "New cost centre" }).click();
  await page.getByRole("form", { name: "New cost centre" }).getByLabel("Name").fill("Household");
  await page.getByRole("button", { name: "Save" }).click();
  await expect(page.getByRole("heading", { name: "Household" })).toBeVisible();
  const address = page.url();

  const pay = async (amount: string, shop: string, part?: string) => {
    await page.goto("/ledger?new=1");
    const entry = page.getByRole("form", { name: "New entry" });
    await entry.getByLabel("Amount", { exact: true }).fill(amount);
    await entry.getByLabel("Paid to").fill(shop);
    if (part) {
      await entry.getByLabel("Cost centre", { exact: true }).selectOption("split");
      await entry.getByLabel("Cost centre 1").selectOption({ label: "Household" });
      await entry.getByLabel("Amount 1").fill("90,00");
      await entry.getByRole("button", { name: "Save" }).click();
      await expect(entry.getByRole("alert")).toContainText("exceed the amount");
      await entry.getByLabel("Amount 1").fill(part);
    }
    await entry.getByRole("button", { name: "Save" }).click();
    await expect(page.getByRole("row", { name: new RegExp(shop) })).toBeVisible();
  };
  await pay("50,00", "Supermarket", "30,00");
  await pay("20,00", "Power company");

  await page.goto(address);
  await page.getByRole("button", { name: "Add payments" }).click();
  await page.getByRole("checkbox", { name: /Power company/ }).check();
  await page.getByRole("button", { name: /^Assign / }).click();
  await expect(page.getByRole("row", { name: /Power company/ })).toBeVisible();
  await expect(page.locator(".stats > div").first()).toContainText(/50[.,]00/); // 30 of the 50, and 20
  await shot(page, "cost-centre");
  // Opened again it shows its part.
  await page.goto("/ledger");
  await page.getByRole("row", { name: /Supermarket/ }).getByRole("button", { name: /Edit/ }).click();
  await expect(page.getByRole("form", { name: "Edit entry" }).getByLabel("Amount 1")).toHaveValue(/30/);
});

test("consumables and shopping list", async ({ page }) => {
  await signIn(page, "bob");

  await page.goto("/settings/lists?list=locations");
  await page.getByRole("button", { name: "New location", exact: true }).click();
  await page.getByRole("form", { name: "New location" }).getByLabel("Name").fill("Fridge");
  await page.getByRole("button", { name: "Save" }).click();
  await expect(page.getByRole("row", { name: /Fridge/ })).toBeVisible();
  await page.getByRole("group", { name: "List" }).getByRole("button", { name: "Items", exact: true }).click();
  await page.getByRole("button", { name: "New item" }).click();
  const item = page.getByRole("form", { name: "New item" });
  await item.getByLabel("Name").fill("Milk 1 l");
  await item.getByLabel("Minimum").fill("2");
  await item.getByRole("button", { name: "Save" }).click();
  await expect(page.getByRole("row", { name: /Milk 1 l/ })).toBeVisible();

  await page.goto("/pantry"); // the old address still works
  await expect(page).toHaveURL(/\/consumables$/);
  await page.getByRole("button", { name: "Add stock" }).click();
  const add = page.getByRole("form", { name: "Add stock" });
  await add.getByLabel("Item").selectOption({ label: "Milk 1 l" });
  await add.getByRole("button", { name: "Add", exact: true }).click();
  const stock = page.getByRole("row", { name: /Milk 1 l/ });
  await expect(add).toHaveCount(0);
  await expect(stock).toContainText("1 pcs");
  await shot(page, "consumables");

  // Using it up drops it below the minimum of two, so it goes on the shopping list by itself.
  await stock.getByRole("button", { name: "Use Milk 1 l" }).click();
  await page.getByRole("form", { name: "Milk 1 l" }).getByRole("button", { name: "Use", exact: true }).click();
  await expect(stock).toContainText("None left");
  await expect(stock).toContainText("On purchase list");
  await page.goto("/shopping");
  await expect(page.getByText("Milk 1 l")).toBeVisible();
  // A list of one's own: lines with quantities, ticked ones crossed out, any order, deleted one by one.
  await page.getByRole("button", { name: "New list" }).click();
  await page.getByRole("form", { name: "New list" }).getByLabel("Name").fill("Weekend");
  await page.getByRole("button", { name: "Save" }).click();
  await expect(page.getByRole("heading", { name: "Weekend" })).toBeVisible();
  for (const [what, qty] of [["Lemons", "6"], ["Bread", ""], ["Charcoal", "2,5"]]) {
    await page.getByLabel("Item", { exact: true }).fill(what);
    await page.getByLabel("Quantity", { exact: true }).fill(qty);
    await page.getByRole("button", { name: "Add", exact: true }).click();
    await expect(page.locator(".lines li", { hasText: what })).toBeVisible();
  }
  const lines = page.locator(".lines li b");
  await expect(lines).toHaveText(["Lemons", "Bread", "Charcoal"]);
  await expect(page.getByLabel("Quantity of Charcoal")).toHaveValue(/^2[.,]5$/);
  await page.getByLabel("Bought Bread").check();
  await expect(page.locator(".lines li.done")).toHaveCount(1);
  await expect(page.getByLabel("Bought Bread")).toBeChecked();
  const saved = page.waitForResponse((r) => r.url().endsWith("/api/shopping/order") && r.ok());
  await page.getByRole("button", { name: "Move Charcoal" }).focus();
  await page.keyboard.press("ArrowUp");
  await saved;
  await expect(lines).toHaveText(["Lemons", "Charcoal", "Bread"]);
  const from = (await page.getByRole("button", { name: "Move Lemons" }).boundingBox())!;
  const to = (await page.getByRole("button", { name: "Move Bread" }).boundingBox())!;
  const dropped = page.waitForResponse((r) => r.url().endsWith("/api/shopping/order") && r.ok());
  await page.mouse.move(from.x + 10, from.y + 10);
  await page.mouse.down();
  await page.mouse.move(to.x + 10, to.y + 5, { steps: 8 });
  await page.mouse.up();
  await dropped;
  await page.reload();
  await expect(lines).toHaveText(["Charcoal", "Bread", "Lemons"]);
  await expect(page.locator(".lines li.done b")).toHaveText("Bread"); // still there, crossed out
  await shot(page, "shopping");
  await page.getByRole("button", { name: "Delete Lemons" }).click();
  await expect(lines).toHaveText(["Charcoal", "Bread"]);
  await page.getByRole("button", { name: /^General/ }).click();
  await expect(page.getByText("Milk 1 l", { exact: true })).toBeVisible();
});

test("inventory, communities, receipts and receipt agents pages", async ({ page }) => {
  await signIn(page, "carol");

  await page.goto("/inventory");
  await page.getByRole("button", { name: "New asset" }).click();
  const asset = page.getByRole("form", { name: "New asset" });
  await asset.getByLabel("Name").fill("Apartment");
  await asset.getByLabel("Price").fill("150000");
  await asset.getByRole("button", { name: "Save" }).click();
  await expect(asset).toHaveCount(0);
  await page.getByRole("cell", { name: /Apartment/ }).click();
  await expect(page.getByRole("heading", { name: "Assigned costs" })).toBeVisible();
  await shot(page, "inventory");

  await page.goto("/communities");
  await page.getByRole("button", { name: "New community" }).click();
  await page.getByRole("form", { name: "New community" }).getByLabel("Name").fill("Home");
  await page.getByRole("button", { name: "Save" }).click();
  await page.getByRole("link", { name: "Open Home" }).click();
  await expect(page.getByRole("heading", { name: /^Home/ })).toBeVisible();
  await page.getByRole("button", { name: "Invite a member" }).click();
  await page.getByRole("form", { name: "Invite a member" }).getByLabel("Email").fill("dave@example.test");
  await page.getByRole("button", { name: "Invite", exact: true }).click();
  await expect(page.getByText(/Pending: dave@example.test/)).toBeVisible();
  await shot(page, "communities");

  // Give the apartment to the community; it then belongs to Home.
  page.once("dialog", (d) => d.accept());
  await page.goto("/inventory");
  await page.getByRole("cell", { name: /Apartment/ }).click();
  await page.getByLabel("Transfer to a community").selectOption({ label: "Home" });
  await expect(page.getByText("Belongs to: Home")).toBeVisible();
  await page.goto("/communities");
  await page.getByRole("link", { name: "Open Home" }).click();
  await expect(page.getByRole("row", { name: "Assets 1 0" })).toBeVisible();
  await page.getByRole("button", { name: "Delete Home" }).click();
  await expect(page.getByText("1 asset", { exact: true })).toBeVisible();
  await expect(page.getByRole("button", { name: "Delete permanently" })).toBeDisabled();
  await shot(page, "community-owned");
  await page.goto("/");
  await expect(page.getByRole("link", { name: "Open Home" })).toContainText(/owner.*1 member.*Accounts0/);
  await shot(page, "overview-community");

  await page.goto("/receipts");
  await expect(page.getByText("No receipts scanned yet.")).toBeVisible();
  await shot(page, "receipts");

  await page.goto("/agents");
  await expect(page.getByRole("heading", { name: "Agent - OCR" })).toBeVisible();
  await page.getByRole("button", { name: "New agent" }).click();
  await page.getByLabel("Name for this computer").fill("Home PC");
  await page.getByRole("button", { name: "Create pairing code" }).click();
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
  await expect(page.getByText(/days in the past; the entry will be recorded in/)).toBeVisible();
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
  await edit.getByRole("button", { name: "Save" }).click();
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
  await form.getByLabel("Paid to").fill("Kiosk");
  await shot(page, "new-entry");
  await form.getByRole("button", { name: "Save" }).click();
  // The form closes and the ledger shows the account it went to.
  await expect(form).toHaveCount(0);
  await expect(page.getByRole("heading", { name: "Wallet" })).toBeVisible();
  await expect(page.getByRole("row", { name: /Kiosk/ })).toBeVisible();

  // The name is offered the next time, found by a part of it and chosen with the keyboard.
  await page.locator(".addbox button").click();
  await page.getByRole("link", { name: "New entry" }).click();
  await form.getByLabel("Paid to").fill("osk");
  await expect(page.getByRole("option", { name: "Kiosk" })).toBeVisible();
  await form.getByLabel("Paid to").press("ArrowDown");
  await form.getByLabel("Paid to").press("Enter");
  await expect(form.getByLabel("Paid to")).toHaveValue("Kiosk");
  await expect(page.getByRole("listbox", { name: "Contacts" })).toHaveCount(0);
});

test("the bar on a phone has the buttons one chooses", async ({ page }) => {
  test.skip(test.info().project.name !== "phone", "phones only; desktops have the menu on the left");
  await signIn(page, "lucija");
  const bar = page.getByRole("navigation", { name: "Main" });
  await expect(bar.getByRole("link")).toHaveText(["Overview", "Ledger", "Receipts", "Assets"]);
  await page.getByRole("button", { name: "Your account" }).click();
  await page.getByRole("link", { name: "Change the bottom bar" }).click();
  await page.getByLabel("Position 2").click();
  await page.getByRole("option", { name: "Purchase lists" }).click();
  await expect(bar.getByRole("link")).toHaveText(["Overview", "Lists", "Receipts", "Assets"]);
  // One that is there already changes places.
  await page.getByLabel("Position 1").click();
  await page.getByRole("option", { name: "Assets" }).click();
  await expect(bar.getByRole("link")).toHaveText(["Assets", "Lists", "Receipts", "Overview"]);
  await page.reload();
  await bar.getByRole("link", { name: "Lists" }).click();
  await expect(page).toHaveURL(/\/shopping/);
  await expect(bar.getByRole("link", { name: "Lists" })).toHaveAttribute("aria-current", "page");
  // What the bar doesn't lead to any more is in the menu.
  await page.getByRole("button", { name: "Your account" }).click();
  await expect(page.getByRole("link", { name: "Finance" })).toBeVisible();
});

test("the plus button on a phone scans one receipt from any page", async ({ page }) => {
  test.skip(test.info().project.name !== "phone", "phones only");
  await signIn(page, "ivan");
  await page.locator(".addbox button").click();
  await shot(page, "plus-menu");
  await page.getByRole("link", { name: "Scan receipt or bill" }).click();
  // No camera on this machine: the phone's own camera app or a file does it (scan.spec.ts has the live camera).
  await page.getByLabel("Use the camera app").setInputFiles({ name: "receipt.png", mimeType: "image/png", buffer: Buffer.from(PNG) });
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

test("a PDF receipt has a link that opens it, not a broken picture", async ({ page }) => {
  await signIn(page, "petra");
  await page.goto("/receipts");
  await page.getByLabel("Add files").setInputFiles({ name: "invoice.pdf", mimeType: "application/pdf", buffer: Buffer.from("%PDF-1.4 made up") });
  const link = page.getByRole("link", { name: "Open the PDF" });
  await expect(link).toBeVisible();
  await expect(link).toHaveAttribute("target", "_blank");
  await expect(link).toHaveAttribute("rel", "noopener");
  await expect(page.getByAltText("Receipt photo")).toHaveCount(0);
  const file = await page.request.get((await link.getAttribute("href"))!);
  expect(file.headers()["content-type"]).toBe("application/pdf");
  expect(file.headers()["content-disposition"]).toBeUndefined(); // shown, not saved
  await shot(page, "receipts-pdf");
});

test("a payment slip is read from its QR code: to pay, then paid; a duplicate is noticed", async ({ page }) => {
  await signIn(page, "klara");
  await ok(page, "POST", "/api/accounts", { name: "Card" });
  const sentScans: string[] = [];
  page.on("request", (r) => { if (r.method() === "POST" && r.url().includes("/receipts/scans")) sentScans.push(r.url()); });

  await page.goto("/receipts");
  await page.getByLabel("Add files").setInputFiles("e2e/fixtures/upn.png");
  await expect(page.getByText("1 payment slip found.")).toBeVisible();
  await page.getByRole("link", { name: "Review", exact: true }).click();
  const slip = page.getByRole("form", { name: "Payment slip" });
  await expect(slip.getByLabel("To", { exact: true })).toHaveValue("Elektro Žarek d.o.o.");
  await expect(slip.getByLabel("Amount")).toHaveValue(/^86[.,]42$/);
  await expect(slip.getByLabel("Due")).toHaveValue("2027-01-15");
  await expect(slip.getByLabel("Purpose")).toHaveValue("Električna energija november");
  expect(new URL(page.url()).search).toBe(""); // nothing of the bill in the address
  await shot(page, "bill");
  await slip.getByRole("button", { name: "Add to planned" }).click();
  await expect(slip).toHaveCount(0);
  await expect(page.getByRole("row", { name: /Elektro Žarek/ })).toBeVisible();
  expect(sentScans, "a payment slip's photo must stay on the device").toEqual([]);
  await shot(page, "planned");

  // The same slip again.
  await page.goto("/receipts");
  await page.getByLabel("Add files").setInputFiles("e2e/fixtures/upn.png");
  await page.getByRole("link", { name: "Review", exact: true }).click();
  await slip.getByRole("button", { name: "Add to planned" }).click();
  await expect(slip.getByText("This bill is already in Planned.")).toBeVisible();
  await expect(slip.getByRole("button", { name: "Add anyway" })).toBeVisible();
  await slip.getByRole("button", { name: "Close" }).click();

  // Paying writes the expense and takes it off the list.
  await page.getByRole("button", { name: /^Pay Elektro/ }).click();
  await page.getByRole("button", { name: "Mark as paid" }).click();
  await expect(page.getByRole("row", { name: /Elektro Žarek/ })).toHaveCount(0);
  await page.goto("/ledger");
  await expect(page.getByRole("row", { name: /Elektro Žarek/ })).toBeVisible();
});

test("planned: a monthly cost moves to the next month when paid and shows on the overview", async ({ page }) => {
  await signIn(page, "leon");
  await ok(page, "POST", "/api/accounts", { name: "Card" });
  const now = await page.evaluate(() => new Date().toLocaleDateString("sv-SE"));
  await page.goto("/planned");
  await page.getByRole("button", { name: "New planned cost" }).click();
  const form = page.getByRole("form", { name: "New planned cost" });
  await form.getByLabel("What").fill("Internet");
  await form.getByLabel("Amount").fill("34,90");
  await form.getByLabel("Due").fill(now);
  await form.getByLabel("Repeats").selectOption("month");
  await form.getByRole("button", { name: "Save" }).click();
  const row = page.getByRole("row", { name: /Internet/ });
  await expect(row).toContainText("Today");
  await page.goto("/");
  await expect(page.getByRole("row", { name: /Internet/ }).first()).toBeVisible();
  await shot(page, "overview-coming-up");
  await page.goto("/planned");
  await page.getByRole("button", { name: "Pay Internet" }).click();
  await page.getByRole("button", { name: "Mark as paid" }).click();
  await expect(row).toBeVisible();
  await expect(row).not.toContainText("Today");
});

test("the UPN QR parser refuses anything that is not a whole, unchanged payment slip", () => {
  const fields = ["UPNQR", "", "", "", "", "Janez", "Ulica 1", "Ljubljana", "00000008642", "", "", "ENRG", "Račun", "31.02.2027", "SI56020360253863406", "SI99", "Žarek", "Cesta 9", "Ljubljana"];
  const latin2 = (s: string) => Uint8Array.from([...s].map((c) => ({ "č": 0xe8, "Ž": 0xae })[c] ?? c.charCodeAt(0)));
  const sum = fields.reduce((n, f) => n + f.length + 1, 0);
  const slip = (f: string[], s: number) => latin2([...f, String(s).padStart(3, "0"), ""].join("\n"));
  const bill = parseUpn(slip(fields, sum));
  expect(bill).toMatchObject({ recipient: "Žarek", purpose: "Račun", amountMinor: 8642, dueOn: null, iban: "SI56020360253863406" }); // 31 February is no date
  expect(parseUpn(slip(fields, sum + 1))).toBeNull();
  expect(parseUpn(slip(fields.slice(0, 18), sum))).toBeNull();
  expect(parseUpn(latin2("https://example.test/pay"))).toBeNull();
});

test("ledger: several accounts at once; a transfer between them is neither in nor out", async ({ page }) => {
  await signIn(page, "nejc");
  const card = (await ok(page, "POST", "/api/accounts", { name: "Card", openingMinor: 10000 })).id;
  const savings = (await ok(page, "POST", "/api/accounts", { name: "Savings", openingMinor: 5000 })).id;
  const cash = (await ok(page, "POST", "/api/accounts", { name: "Cash" })).id;
  const on = await page.evaluate(() => new Date().toLocaleDateString("sv-SE"));
  await ok(page, "POST", "/api/entries", { accountId: card, kind: "expense", occurredOn: on, amountMinor: 1234, payee: "Bakery" });
  await ok(page, "POST", "/api/entries", { accountId: card, toAccountId: savings, kind: "transfer", occurredOn: on, amountMinor: 3000 });
  await ok(page, "POST", "/api/entries", { accountId: cash, kind: "income", occurredOn: on, amountMinor: 700, payee: "Flea market" });
  const stat = (name: string) => page.locator(".stats > div", { hasText: name });

  await page.goto(`/ledger?account=${card}`);
  await expect(page.getByRole("heading", { name: "Card" })).toBeVisible();
  await expect(stat("Outgoing this month")).toContainText(/42[.,]34/); // 12,34 spent and 30,00 moved away
  await page.getByLabel("Account", { exact: true }).click();
  await page.getByLabel("Savings", { exact: true }).check();
  await expect(page.getByRole("heading", { name: "2 accounts" })).toBeVisible();
  await expect(page.locator("tbody tr")).toHaveCount(2); // the transfer once
  await expect(stat("Outgoing this month")).toContainText(/12[.,]34/);
  await expect(stat("Balance at month end")).toContainText(/137[.,]66/);

  await page.getByLabel("All accounts").check();
  await expect(page.getByRole("heading", { name: "All accounts" })).toBeVisible();
  await expect(page.getByRole("row", { name: /Flea market/ })).toBeVisible();
  await expect(stat("Balance at month end")).toContainText(/144[.,]66/);
  await shot(page, "ledger-all-accounts");
  await page.getByRole("button", { name: "Only Cash" }).click();
  await expect(page.getByRole("heading", { name: "Cash" })).toBeVisible();
  await expect(page.locator("tbody tr")).toHaveCount(1);
});

test("defaults are filled in and formats change", async ({ page }) => {
  await signIn(page, "olga");
  await ok(page, "POST", "/api/accounts", { name: "Card", openingMinor: 123456 });
  await ok(page, "POST", "/api/accounts", { name: "Wallet" });
  await page.goto("/settings/defaults");
  await page.getByLabel("Default account").selectOption({ label: "Wallet" });
  await page.getByLabel("Ledger view").selectOption("all");
  await page.getByLabel("Visibility of entry details").selectOption("amount_only");
  await expect(page.getByLabel("Default currency")).toHaveValue("System default (EUR)");
  await page.getByLabel("Default currency").click();
  await page.getByRole("option", { name: /^USD/ }).click();
  await page.getByLabel("Regional format").selectOption("de-DE");
  await page.getByRole("button", { name: "Save" }).click();
  await expect(page.getByText("The settings have been saved.")).toBeVisible();
  await shot(page, "defaults");

  await page.goto("/ledger");
  await expect(page.getByRole("heading", { name: "All accounts" })).toBeVisible();
  await expect(page.locator(".stats > div", { hasText: "Balance now" })).toContainText("1.234,56");
  await page.locator(".head").getByRole("button", { name: "New entry" }).click();
  const form = page.getByRole("form", { name: "New entry" });
  await expect(form.getByLabel("From account").locator("option:checked")).toHaveText("Wallet");
  await expect(form.getByLabel("Visibility of details")).toHaveValue("amount_only");
  await page.goto("/accounts");
  await page.getByRole("button", { name: "New account" }).click();
  await expect(page.getByLabel("Currency")).toHaveValue(/^USD/);
});

test("lists are filled from suggestions; location types are the user's own", async ({ page }) => {
  await signIn(page, "petra");
  await page.goto("/settings/lists");
  await page.getByRole("button", { name: "Add several" }).click();
  const fill = page.getByRole("form", { name: "Add several" });
  await fill.getByRole("button", { name: "Slovenščina" }).click();
  await fill.getByLabel("Živila", { exact: true }).check();
  await fill.getByLabel("Prihodki", { exact: true }).check(); // the whole group
  await fill.getByLabel(/enter your own/).fill("Robot\nrobot\n\nživila\n");
  await shot(page, "suggestions");
  await fill.getByRole("button", { name: "Add 7" }).click(); // Živila, five incomes, Robot once
  await expect(fill).toHaveCount(0);
  await expect(page.locator("tbody tr")).toHaveCount(7);
  await expect(page.getByRole("row", { name: /Plača.*Income/ })).toBeVisible();
  // What is there already is not offered again.
  await page.getByRole("button", { name: "Add several" }).click();
  await fill.getByRole("button", { name: "Slovenščina" }).click();
  await expect(fill.getByLabel("Plača", { exact: true })).toHaveCount(0);
  await fill.getByRole("button", { name: "Close" }).click();

  const list = page.getByRole("group", { name: "List", exact: true });
  await list.getByRole("button", { name: "Location types" }).click();
  await page.getByRole("button", { name: "New location type" }).click();
  await page.getByRole("form", { name: "New location type" }).getByLabel("Name").fill("Wine celar");
  await page.getByRole("button", { name: "Save" }).click();
  await list.getByRole("button", { name: "Locations", exact: true }).click();
  await page.getByRole("button", { name: "New location", exact: true }).click();
  const form = page.getByRole("form", { name: "New location" });
  await form.getByLabel("Name").fill("Downstairs");
  await form.getByLabel("Type").selectOption({ label: "Wine celar" });
  await form.getByRole("button", { name: "Save" }).click();
  await expect(page.getByRole("row", { name: /Downstairs.*Wine celar/ })).toBeVisible();
  // Renaming the type shows on the location.
  await list.getByRole("button", { name: "Location types" }).click();
  await page.getByRole("button", { name: "Edit Wine celar" }).click();
  await page.getByRole("form", { name: "Edit location type" }).getByLabel("Name").fill("Wine cellar");
  await page.getByRole("button", { name: "Save" }).click();
  await list.getByRole("button", { name: "Locations", exact: true }).click();
  await expect(page.getByRole("row", { name: /Downstairs.*Wine cellar/ })).toBeVisible();
});

test("being signed out in the middle of a form loses nothing", async ({ page }) => {
  await signIn(page, "vera");
  await page.goto("/settings/lists");
  await page.getByRole("button", { name: "New category" }).click();
  const form = page.getByRole("form", { name: "New category" });
  await form.getByLabel("Name").fill("Typed before");
  await page.route(/\/api\/(me|categories)/, (r) => r.fulfill({ status: 401, body: "" }));
  await form.getByRole("button", { name: "Save" }).click();
  await expect(page.getByText("Your session has ended.")).toBeVisible();
  await expect(form).toBeHidden();
  await shot(page, "signed-out");
  await page.unroute(/\/api\/(me|categories)/); // signed in again in another tab
  await expect(form).toBeVisible({ timeout: 15_000 });
  await form.getByRole("button", { name: "Save" }).click();
  await expect(page.getByRole("row", { name: /Typed before/ })).toBeVisible();
});

test("the panel: focus, Escape, its width, and lists with pages", async ({ page }) => {
  test.skip(test.info().project.name === "phone", "on phones the panel is the whole screen");
  await signIn(page, "rok");
  for (let i = 0; i < 28; i++) await ok(page, "POST", "/api/payees", { name: `Contact ${String(i).padStart(2, "0")}` });
  await page.goto("/settings/lists?list=payees");
  const open = page.getByRole("button", { name: "New contact" });
  const form = page.getByRole("form", { name: "New contact" });
  await open.click();
  await expect(form.getByLabel("Name")).toBeFocused();
  await page.keyboard.press("Escape");
  await expect(form).toHaveCount(0);
  await expect(open).toBeFocused();

  // What was typed is not lost by a stray key.
  await open.click();
  await form.getByLabel("Name").fill("Half typed");
  page.once("dialog", (d) => d.dismiss());
  await page.keyboard.press("Escape");
  await expect(form.getByLabel("Name")).toHaveValue("Half typed");

  // Wider with the arrow keys, and as wide on another page.
  const panel = page.locator(".panel");
  const width = async () => Math.round((await panel.boundingBox())!.width);
  const usual = await width();
  await page.getByRole("separator", { name: "Width of the panel" }).press("ArrowLeft");
  await page.getByRole("separator", { name: "Width of the panel" }).press("ArrowLeft");
  expect(await width()).toBe(usual + 40);
  await page.goto("/accounts");
  await page.getByRole("button", { name: "New account" }).click();
  expect(await width()).toBe(usual + 40);
  await page.getByRole("separator", { name: "Width of the panel" }).dblclick();
  expect(await width()).toBe(usual);

  // Pages: shown when there is more than one, kept while a row is edited.
  await page.goto("/settings/lists?list=payees");
  await expect(page.locator("tbody tr")).toHaveCount(28);
  const pages = page.getByRole("navigation", { name: "Pages of the list" });
  await expect(pages).toHaveCount(0);
  await page.evaluate(() => localStorage.setItem("ctrack.pageSize", "25"));
  await page.reload();
  await expect(pages).toContainText("1-25 of 28");
  await pages.getByRole("button", { name: "Next page" }).click();
  await expect(page.locator("tbody tr")).toHaveCount(3);
  await page.getByRole("button", { name: "Edit Contact 27" }).click();
  await page.getByRole("form", { name: "Edit contact" }).getByLabel("Name").fill("Contact 27, changed");
  await page.getByRole("button", { name: "Save" }).click();
  await expect(page.getByRole("row", { name: /Contact 27, changed/ })).toBeVisible();
  await expect(pages).toContainText("26-28 of 28");
});

test("agents and backup computers: paired, revoked, deleted", async ({ page }) => {
  await signIn(page, "tone");
  const agent = await ok(page, "POST", "/agent/pair", { code: (await ok(page, "POST", "/api/agents/pairing", { name: "Reader" })).code });
  await ok(page, "POST", "/agent/backup/pair", { code: (await ok(page, "POST", "/api/backups/pairing", { name: "Keeper" })).code });
  expect(agent.agentId).toBeTruthy();
  for (const [path, title, name] of [["/settings/receipts", "Agent - OCR", "Reader"], ["/settings/backups", "Agent - Backup", "Keeper"]]) {
    await page.goto(path);
    await expect(page.getByRole("heading", { name: title })).toBeVisible();
    const card = page.getByRole("group", { name });
    await card.getByRole("button", { name: "Settings" }).click();
    const form = page.getByRole("form", { name: `Settings, ${name}` });
    await form.getByLabel("Paused").check();
    await form.getByRole("button", { name: "Save" }).click();
    await expect(form).toHaveCount(0);
    await expect(card.getByRole("button", { name: "Delete" })).toHaveCount(0);
    page.on("dialog", (d) => void d.accept());
    await card.getByRole("button", { name: "Revoke" }).click();
    await expect(card).toContainText("revoked");
    await shot(page, `revoked-${name}`);
    await card.getByRole("button", { name: "Delete" }).click();
    await expect(card).toHaveCount(0);
    page.removeAllListeners("dialog");
  }
});

test("the menu names the modules", async ({ page }) => {
  await signIn(page, "mina");
  const menu = page.getByRole("navigation", { name: "Main" });
  await menu.getByRole("link", { name: test.info().project.name === "phone" ? "Assets" : "Inventory" }).click();
  await expect(page.getByRole("heading", { name: "Assets", exact: true })).toBeVisible();
  await menu.getByRole("link", { name: test.info().project.name === "phone" ? "Ledger" : "Finance" }).click();
  await expect(page).toHaveURL(/\/ledger$/);
  await shot(page, "menu");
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
  await expect(page.getByRole("heading", { name: "Talerino" })).toBeVisible();
  const r = await request.get("/api/accounts");
  expect(r.status()).toBe(401);
});

test("projects: estimate with sections and offers; the chosen offer decides the total", async ({ page }) => {
  await signIn(page, "pia");
  await page.goto("/projects");
  await page.getByRole("button", { name: "New project" }).click();
  const form = page.getByRole("form", { name: "New project" });
  await form.getByLabel("Name").fill("Kitchen");
  await form.getByLabel("Budget").fill("5000");
  await form.getByRole("button", { name: "Save" }).click();
  await expect(page.getByRole("heading", { name: /^Kitchen/ })).toBeVisible();

  const add = page.getByRole("form", { name: "Add to General" });
  await add.getByLabel("Description").fill("Tiles");
  await add.getByLabel("Quantity").fill("2,5");
  await add.getByLabel("Unit price").fill("40");
  await add.getByRole("button", { name: "Add" }).click();
  await expect(page.locator(".lines li", { hasText: "Tiles" })).toContainText(/100[.,]00/);
  await add.getByLabel("Description").fill("Windows");
  await add.getByRole("button", { name: "Add" }).click();
  await expect(page.getByText("One line has no price yet")).toBeVisible();

  // Offers are compared in the list itself.
  const edit = page.getByRole("form", { name: "Edit line" });
  await page.getByRole("button", { name: "Offers for Windows" }).click();
  const offers = page.getByRole("group", { name: "Offers for Windows" });
  for (const [name, price, note] of [["Local maker", "1500", "Fitting included"], ["Big store", "900", ""]] as const) {
    await offers.getByRole("button", { name: "Add offer" }).click();
    const offer = page.getByRole("form", { name: "New offer for Windows" });
    await offer.getByLabel("Supplier or product").fill(name);
    await offer.getByLabel(/^Unit price/).fill(price);
    await offer.getByLabel("Note").fill(note);
    await offer.getByRole("button", { name: "Save" }).click();
    await expect(offer).toHaveCount(0);
  }
  await expect(offers.getByText("Fitting included")).toBeVisible();
  await shot(page, "project-offers");
  const stat = (name: string) => page.locator(".stats > div", { hasText: name });
  await expect(stat("Estimate")).toContainText(/1[.,]?600[.,]00/);
  await page.getByText("More details").click();
  await expect(page.locator(".totals span", { hasText: "Lowest offers" })).toContainText(/1[.,]?000[.,]00/);
  await expect(stat("Expected total")).toContainText(/1[.,]?760[.,]00/);
  await offers.getByLabel("Select Big store").check();
  await expect(stat("Estimate")).toContainText(/1[.,]?000[.,]00/);
  await expect(stat("Remaining")).toContainText(/3[.,]?900[.,]00/);
  await page.getByRole("button", { name: "Windows: Idea. Change" }).click();
  await page.getByRole("group", { name: "State of Windows" }).getByRole("button", { name: "Decided" }).click();
  await expect(stat("Committed")).toContainText(/900[.,]00/);
  await expect(page.getByText("Within budget")).toBeVisible();
  await shot(page, "project");

  // From the estimate to real life: planned, paid, and the payment counts as spending.
  const card = await page.evaluate(async () => (await (await fetch("/api/accounts", { method: "POST", headers: { "Content-Type": "application/json", "X-Ctrack-Csrf": "1" }, body: JSON.stringify({ name: "Card" }) })).json()).id);
  await page.reload();
  await page.getByRole("button", { name: "Edit Windows" }).click();
  await edit.getByText("Plan a payment").click();
  await expect(edit.getByLabel("Amount to pay")).toHaveValue(/^900[.,]00$/); // what is still open
  await edit.getByLabel("Amount to pay").fill("400");
  await edit.getByRole("button", { name: "Add to planned costs" }).click();
  await expect(page.locator(".lines li", { hasText: "Windows" })).toContainText(/Planned .*400[.,]00/);
  await edit.getByRole("button", { name: "Close" }).click();
  await page.goto("/planned");
  await page.getByRole("button", { name: /^Pay Windows/ }).click();
  const pay = page.getByRole("form", { name: /^Pay Windows/ });
  await pay.getByLabel("From account").selectOption(card);
  await pay.getByRole("button", { name: "Mark as paid" }).click();
  await expect(pay).toHaveCount(0);
  await page.goto("/projects");
  await page.getByRole("link", { name: "Open Kitchen" }).click();
  await expect(stat("Committed")).toContainText(/400[.,]00\D*paid so far/);
  await expect(page.locator(".lines li", { hasText: "Windows" })).toContainText(/Paid .*400[.,]00/);

  // On a purchase list; ticked there, bought here.
  await page.getByRole("button", { name: "Add Tiles to a purchase list" }).click();
  await expect(page.getByText("On list: General")).toBeVisible();
  await page.goto("/shopping");
  await page.getByLabel("Bought Tiles").check();
  await expect(page.locator(".lines li.done")).toHaveCount(1);

  // An entry of its own, assigned while adding it.
  await page.goto("/ledger?new=1");
  const entry = page.getByRole("form", { name: "New entry" });
  await entry.getByLabel("Amount").fill("95");
  await entry.getByLabel("Paid to").fill("Tile shop");
  await entry.getByLabel("Project", { exact: true }).selectOption({ label: "Kitchen" });
  await entry.getByLabel("Project line").selectOption({ label: "Tiles" });
  await entry.getByRole("button", { name: "Save" }).click();
  await expect(entry).toHaveCount(0);
  await page.goto("/projects");
  await page.getByRole("link", { name: "Open Kitchen" }).click();
  await expect(page.getByRole("button", { name: "Tiles: Bought. Change" })).toBeVisible();
  await expect(stat("Committed")).toContainText(/495[.,]00\D*paid so far/);
  await expect(page.getByRole("row", { name: /Tile shop/ })).toBeVisible();
  // Tiles are bought for 95 instead of 100; windows are still expected at 900.
  await page.getByText("More details").click();
  await expect(page.locator(".totals span", { hasText: "Expected without reserve" })).toContainText(/995[.,]00/);
  await shot(page, "project-spending");

  // Bought, straight from the line: in the ledger, in the project and marked in one step.
  await add.getByLabel("Description").fill("Paint");
  await add.getByLabel("Unit price").fill("30");
  await add.getByRole("button", { name: "Add" }).click();
  await page.getByRole("button", { name: "Bought Paint" }).click();
  const buy = page.getByRole("form", { name: "Bought Paint" });
  await expect(buy.getByLabel("Amount")).toHaveValue(/^30[.,]00$/);
  await buy.getByLabel("Account").selectOption(card);
  await buy.getByLabel("Shop").fill("Paint shop");
  await shot(page, "project-bought");
  await buy.getByRole("button", { name: "Save" }).click();
  await expect(buy).toHaveCount(0);
  await expect(page.locator(".lines li", { hasText: "Paint" })).toContainText("In ledger:");
  await expect(page.getByRole("row", { name: /Paint shop/ })).toBeVisible();
  // One that is in the ledger already is found by its amount.
  await page.evaluate(async (account) => { await fetch("/api/entries", { method: "POST", headers: { "Content-Type": "application/json", "X-Ctrack-Csrf": "1" }, body: JSON.stringify({ accountId: account, kind: "expense", occurredOn: new Date().toISOString().slice(0, 10), amountMinor: 1200, payee: "Brush shop" }) }); }, card);
  await page.getByRole("button", { name: "Other spending" }).click();
  const other = page.getByRole("form", { name: "Other spending" });
  await other.getByRole("button", { name: "Select an existing entry" }).click();
  await other.getByLabel(/Brush shop/).check();
  await other.getByRole("button", { name: "Use this entry" }).click();
  await expect(other).toHaveCount(0);
  await expect(page.getByRole("row", { name: /Brush shop/ })).toBeVisible();

  // Finished: nothing can be changed until it is opened again.
  await page.getByRole("button", { name: "Start" }).click();
  await page.getByRole("button", { name: "Finish" }).click();
  await expect(page.getByRole("button", { name: "Reopen" })).toBeVisible();
  await expect(add).toHaveCount(0);
  await page.goto("/projects");
  await expect(page.getByRole("link", { name: "Open Kitchen" })).toContainText("Finished");
  await shot(page, "projects");
});

test("export and import: a bank statement once, a list there and back", async ({ page }) => {
  await signIn(page, "ida");
  await page.evaluate(async () => { await fetch("/api/accounts", { method: "POST", headers: { "Content-Type": "application/json", "X-Ctrack-Csrf": "1" }, body: JSON.stringify({ name: "Everyday" }) }); });
  const day = new Date().toISOString().slice(0, 10);
  const statement = `<?xml version="1.0"?><Document xmlns="urn:iso:std:iso:20022:tech:xsd:camt.053.001.08"><BkToCstmrStmt><Stmt><Acct><Id><IBAN>SI27020100012345678</IBAN></Id><Ccy>EUR</Ccy></Acct>
    <Bal><Tp><CdOrPrtry><Cd>CLBD</Cd></CdOrPrtry></Tp><Amt Ccy="EUR">12.50</Amt><CdtDbtInd>DBIT</CdtDbtInd><Dt><Dt>${day}</Dt></Dt></Bal>
    <Ntry><Amt Ccy="EUR">12.50</Amt><CdtDbtInd>DBIT</CdtDbtInd><Sts><Cd>BOOK</Cd></Sts><BookgDt><Dt>${day}</Dt></BookgDt><AcctSvcrRef>E2E1</AcctSvcrRef><NtryDtls><TxDtls><RltdPties><Cdtr><Pty><Nm>Trgovina Lipa</Nm></Pty></Cdtr></RltdPties></TxDtls></NtryDtls></Ntry></Stmt></BkToCstmrStmt></Document>`;
  await page.goto("/ledger");
  const side = page.locator(".panel");
  const choose = async (name: string, text: string) => side.locator("input[type=file]").setInputFiles({ name, mimeType: "text/plain", buffer: Buffer.from(text) });
  await page.getByRole("button", { name: "Export / Import" }).click();
  await choose("statement.xml", statement);
  await expect(side.getByText("After the import, the balance in Talerino matches")).toBeVisible();
  await shot(page, "import-bank");
  await side.getByRole("button", { name: "Import 1 entry" }).click();
  await expect(side.getByText("1 added.")).toBeVisible();
  await choose("statement.xml", statement);
  await expect(side.locator(".chip", { hasText: "Previously imported" })).toBeVisible();
  await expect(side.getByRole("button", { name: "Import", exact: true })).toBeDisabled();
  await side.getByRole("button", { name: "Cancel" }).click();
  const downloaded = page.waitForEvent("download");
  await side.getByRole("button", { name: "Excel" }).click();
  expect((await downloaded).suggestedFilename()).toMatch(/^ctrack-ledger-.*\.xlsx$/);
  page.once("dialog", (d) => d.accept());
  await side.getByText("Past imports").click();
  await side.getByRole("button", { name: /^Undo the import/ }).click();
  await expect(side.getByText("1 removed.")).toBeVisible();

  await page.goto("/settings/lists?list=payees");
  await page.getByRole("button", { name: "Export / Import" }).click();
  await choose("contacts.csv", "Naziv;Kategorija\nLipa;\nHrast;Nope\n");
  await expect(side.getByText('There is no category "Nope"')).toBeVisible();
  await side.getByRole("button", { name: "Import 2 rows" }).click();
  await expect(page.getByRole("cell", { name: "Hrast", exact: true })).toBeVisible();
});

test("language: one's own choice, also the next time and on the sign-in page", async ({ page }) => {
  await signIn(page, "jezik");
  await page.goto("/settings/defaults");
  await page.getByLabel("Language", { exact: true }).selectOption("sl");
  await page.getByRole("button", { name: "Save" }).click();
  await expect(page.getByRole("heading", { name: "Privzete nastavitve" })).toBeVisible();
  expect(await page.locator("html").getAttribute("lang")).toBe("sl");
  await page.goto("/accounts");
  await expect(page.getByRole("button", { name: "Nov račun" })).toBeVisible();
  await shot(page, "slovenian");
  await page.context().clearCookies();
  await page.goto("/");
  await expect(page.getByLabel("E-pošta")).toBeVisible();
});

test("calendar: a planned cost shows up, and other calendars can read it", async ({ page, playwright, baseURL }) => {
  await signIn(page, "koledar");
  await page.goto("/planned");
  await page.getByRole("button", { name: "New planned cost" }).click();
  const form = page.getByRole("form", { name: "New planned cost" });
  await form.getByLabel("What").fill("Chimney sweep");
  await form.getByRole("button", { name: "Save" }).click();
  await expect(form).toHaveCount(0);
  await page.goto("/calendar");
  await expect(page.getByText("Chimney sweep").filter({ visible: true }).first()).toBeVisible();
  await shot(page, "calendar");

  await page.getByRole("button", { name: "Add to phone calendar" }).click();
  await page.getByRole("button", { name: "Create address" }).click();
  const address = await page.getByLabel("Address").inputValue();
  const outside = await playwright.request.newContext({ baseURL });
  const feed = await outside.get(new URL(address).pathname);
  expect(feed.headers()["content-type"]).toContain("text/calendar");
  expect(await feed.text()).toContain("Chimney sweep");
  await outside.dispose();
});

test("plugins: switched on, its page is drawn, and its dates are in the calendar", async ({ page }) => {
  await signIn(page, "vticnik");
  await page.goto("/settings/plugins");
  const card = page.getByRole("group", { name: "Example" });
  await card.getByRole("button", { name: "Turn on" }).click();
  await expect(page.getByText("Show dates in your calendar")).toBeVisible();
  await page.getByRole("form", { name: "Example" }).getByRole("button", { name: "Turn on" }).click();
  await card.getByRole("link", { name: "Open" }).click();
  await page.getByRole("button", { name: "New item" }).click();
  const form = page.getByRole("form", { name: "Item" });
  await form.getByLabel("Name").fill("Swimming course");
  await form.getByLabel("Cost").fill("12,50");
  await form.getByRole("button", { name: "Save" }).click();
  await expect(page.getByText("Saved and added to your calendar.")).toBeVisible();
  await expect(page.getByRole("cell", { name: /Swimming course/ })).toBeVisible();
  await expect(page.getByText(/12[.,]50/).first()).toBeVisible();
  await shot(page, "plugin");
  await page.goto("/calendar");
  await expect(page.getByText("Swimming course").filter({ visible: true }).first()).toBeVisible();
});

test("analytics: the query line is read, written and completed, and refuses what it does not know", () => {
  const same = (text: string) => { const look = toLook(text); return "problem" in look ? look.problem : toText(look); };
  expect(same("category:Groceries  shop:\"Corner shop\" -account:Joint amount:>12,5 by:shop")).toBe('category:Groceries shop:"Corner shop" -account:Joint amount:>12.5 by:shop');
  expect(toLook("category:Food CATEGORY:Živila category:none")).toEqual({ filters: [{ field: "category", values: ["Food", "Živila"], none: true, not: undefined }].map((f) => expect.objectContaining({ field: f.field, values: f.values, none: true })), by: "category" });
  expect(toLook('category:"none"')).toMatchObject({ filters: [{ field: "category", values: ["none"] }] }); // a name after all
  expect(same("coffee -\"to go\"")).toBe('coffee -"to go"');
  expect(toLook("")).toEqual({ filters: [], by: "category" });
  for (const bad of ["foo:bar", "category:a OR category:b", "shop:[1 TO 3]", "shop:/a+/", "shop:>5", "type:x", "by:x", "amount:abc", "shop:O'Neil'; drop table x", 'shop:"open', "shop:"]) expect(toLook(bad), bad).toHaveProperty("problem");
  const on = toggle([], "shop", "Lipa");
  expect(on).toEqual([{ field: "shop", values: ["Lipa"] }]);
  expect(toggle(on, "shop", "lipa")).toEqual([]);
  expect(toggle(toggle([], "category", null), "category", null)).toEqual([]);
  const names = { category: ["Živila", "Zavarovanje"], shop: ["Corner shop"], account: [], person: [], centre: [], project: [] };
  expect(suggest("sh", names)).toMatchObject({ at: 0, list: [{ apply: "shop:", more: true }] });
  expect(suggest("by:shop category:ziv", names)).toMatchObject({ at: 8, list: [{ apply: "category:Živila " }] });
  expect(suggest('-shop:"cor', names)).toMatchObject({ at: 0, list: [{ apply: '-shop:"Corner shop" ' }] });
});

test("analytics: figures, a filter by typing and by clicking, and a saved view", async ({ page }) => {
  await signIn(page, "analitik");
  await ok(page, "POST", "/api/accounts", { name: "Everyday", currency: "EUR", openingMinor: 100000 });
  const [account] = (await call(page, "GET", "/api/accounts")).json as { id: string }[];
  const { id: food } = await ok(page, "POST", "/api/categories", { name: "Food and drink" });
  const day = new Date().toLocaleDateString("sv-SE");
  for (const [payee, amountMinor, categoryId] of [["Corner shop", 4000, food], ["Market", 2500, food], ["Cinema", 1200, null]]) await ok(page, "POST", "/api/entries", { accountId: account.id, kind: "expense", occurredOn: day, amountMinor, payee, categoryId });
  await page.goto("/");
  await page.getByRole("link", { name: "Analytics" }).filter({ visible: true }).first().click();
  await expect(page.getByRole("heading", { name: "Analytics" })).toBeVisible();
  const spent = page.locator(".analytics .stats > div", { hasText: "Expenses" });
  await expect(spent).toContainText(/77[.,]00/);
  await shot(page, "analytics");

  const line = page.getByRole("textbox", { name: "Query" });
  await line.click();
  await page.keyboard.type("cat");
  await page.getByRole("option", { name: /category:/ }).first().click();
  await page.keyboard.type("foo");
  await expect(page.getByRole("option", { name: "Food and drink" })).toBeVisible();
  await page.keyboard.press("Enter");
  await expect(spent).toContainText(/65[.,]00/);
  await expect(line).toContainText('category:"Food and drink"');
  await page.getByRole("combobox", { name: "Group by" }).selectOption({ label: "Shop" });
  await page.locator(".breakdown").getByRole("button", { name: /^Market/ }).click();
  await expect(spent).toContainText(/25[.,]00/);
  await expect(line).toContainText("shop:Market");
  expect(new URL(page.url()).search).toBe(""); // no names in the address

  await page.getByRole("button", { name: "Saved views" }).click();
  await page.getByLabel("Name of the current view").fill("At the market");
  await page.getByRole("button", { name: "Save", exact: true }).click();
  await expect(page.getByRole("button", { name: "At the market", exact: true })).toBeVisible();
  await page.getByRole("button", { name: "Close" }).click();
  await page.goBack();
  await expect(spent).toContainText(/65[.,]00/);
  await page.getByRole("button", { name: "Remove all" }).click();
  await expect(spent).toContainText(/77[.,]00/);
  await page.getByRole("button", { name: "Saved views" }).click();
  await page.getByRole("button", { name: "At the market", exact: true }).click();
  await expect(spent).toContainText(/25[.,]00/);

  // An entry opens in the ledger.
  await page.getByRole("link", { name: "Market" }).click();
  await expect(page.getByRole("form", { name: "Edit entry" })).toBeVisible();
});

test("what is out of use: an account and an asset put away and brought back, and a deleted forecast is gone at once", async ({ page }) => {
  await signIn(page, "rok");
  for (const name of ["Old account", "New account"]) await ok(page, "POST", "/api/accounts", { name });
  await page.goto("/accounts");
  await page.getByRole("button", { name: "Deactivate or delete Old account" }).click();
  await page.getByRole("group", { name: "Deactivate or delete" }).getByRole("button", { name: "Deactivate", exact: true }).click();
  await expect(page.getByRole("heading", { name: "Inactive accounts" })).toBeVisible();
  await page.getByRole("button", { name: "Reactivate Old account" }).click();
  await expect(page.getByRole("heading", { name: "Inactive accounts" })).toHaveCount(0);
  await expect(page.getByRole("button", { name: "Sharing of Old account" })).toBeVisible();
  await expect(page.getByRole("group", { name: "Deactivate or delete" })).toHaveCount(0); // the panel doesn't come back with it
  page.once("dialog", (d) => d.accept());
  await page.getByRole("button", { name: "Deactivate or delete Old account" }).click();
  await page.getByRole("group", { name: "Deactivate or delete" }).getByRole("button", { name: "Delete", exact: true }).click();
  await expect(page.getByText("Old account")).toHaveCount(0);

  await ok(page, "POST", "/api/items", { name: "Old bicycle", category: "Vehicles", currency: "EUR", purchaseMinor: 30000, valuation: "manual", currentValueMinor: 10000 });
  await page.goto("/inventory");
  await page.getByRole("button", { name: "Old bicycle" }).click();
  await page.getByRole("button", { name: "Retire", exact: true }).click();
  const retire = page.getByRole("form", { name: "Retire" });
  await retire.getByLabel(/Sale price/).fill("80");
  await retire.getByRole("button", { name: "Retire" }).click();
  await expect(page.getByText(/^Sold on/)).toBeVisible();
  await page.getByRole("button", { name: "Reactivate" }).click();
  await expect(page.getByRole("button", { name: "Retire", exact: true })).toBeVisible();

  // The list was loaded before; the deleted one must not be in it any more.
  const forecast = (await ok(page, "POST", "/api/forecasts", { name: "Plan to delete", from: "empty", start: "2027-01", months: 12, parts: 12, currency: "EUR", accountIds: [] }) as { id: string }).id;
  await page.goto("/forecasts");
  await expect(page.getByText("Plan to delete")).toBeVisible();
  await page.locator(`a[href="/forecasts/${forecast}"]`).first().click();
  page.once("dialog", (d) => d.accept());
  await page.getByRole("button", { name: "Delete", exact: true }).click();
  await expect(page).toHaveURL(/\/forecasts$/);
  await expect(page.getByText("Plan to delete")).toHaveCount(0);

  // A note on a purchase list, and buying puts the item into stock.
  await ok(page, "POST", "/api/products", { name: "Coffee", unit: "pcs", trackMode: "stock" });
  await page.goto("/shopping");
  await page.getByLabel("Item", { exact: true }).fill("cof");
  await page.getByRole("option", { name: /Coffee/ }).click();
  await page.getByRole("button", { name: "Add", exact: true }).click();
  await page.getByRole("button", { name: "Edit Coffee" }).click();
  await page.getByRole("form", { name: "Edit line" }).getByLabel("Note").fill("Whole beans");
  await page.getByRole("form", { name: "Edit line" }).getByRole("button", { name: "Save" }).click();
  await expect(page.getByText("Whole beans")).toBeVisible();
  await page.getByLabel("Bought Coffee").check();
  await page.getByRole("button", { name: "Add to stock" }).click();
  await page.goto("/consumables");
  await expect(page.getByRole("row", { name: /Coffee/ })).toContainText("1 pcs");
});

test("a cost that has been overdue for long doesn't push out what is still to come", async ({ page }) => {
  await signIn(page, "zamuda");
  const day = (by: number) => page.evaluate((n) => { const d = new Date(); d.setDate(d.getDate() + n); return d.toLocaleDateString("sv-SE"); }, by);
  await ok(page, "POST", "/api/planned", { name: "Lunch", nextDue: await day(-430), expectedMinor: 100, intervalUnit: "day", intervalCount: 1 });
  await page.goto("/planned");
  const stat = (name: string) => page.locator(".stats > div", { hasText: name }).locator("b");
  await expect(stat("Overdue")).toHaveText(/^\D*430[.,]00\D*$/); // every missed day, not only the first
  await expect(stat("Next 30 days")).toHaveText(/^\D*30[.,]00\D*$/);
  await expect(stat("Next 12 months")).toHaveText(/^\D*36[56][.,]00\D*$/);
});

test("a month with only a refund is visible in the cash flow", async ({ page }) => {
  await signIn(page, "vracilo");
  const account = (await ok(page, "POST", "/api/accounts", { name: "Card" })).id;
  await ok(page, "POST", "/api/entries", { accountId: account, kind: "income", refund: true, occurredOn: await page.evaluate(() => new Date().toLocaleDateString("sv-SE")), amountMinor: 1200, payee: "Shop" });
  await page.goto("/");
  const bar = page.locator(".bars .slot i.below");
  await expect(bar).toHaveCount(1);
  expect((await bar.boundingBox())!.height).toBeGreaterThan(20);
  await expect(page.getByRole("table", { name: "Income and spending for the last six months" }).getByRole("row").last()).toContainText(/12[.,]00/);
});

test("an entry changed on another device isn't overwritten by a form that was open", async ({ page }) => {
  await signIn(page, "naprava");
  const account = (await ok(page, "POST", "/api/accounts", { name: "Card" })).id;
  const on = await page.evaluate(() => new Date().toLocaleDateString("sv-SE"));
  const id = (await ok(page, "POST", "/api/entries", { accountId: account, kind: "expense", occurredOn: on, amountMinor: 101, payee: "Kiosk" })).id;
  await page.goto("/ledger");
  await page.getByRole("button", { name: /Edit Kiosk/ }).click();
  const edit = page.getByRole("form", { name: "Edit entry" });
  await edit.getByLabel("Note").fill("typed for a while");
  await ok(page, "PUT", `/api/entries/${id}`, { occurredOn: on, amountMinor: 200, payee: "Kiosk" }); // the other device
  await edit.getByRole("button", { name: "Save" }).click();
  await expect(edit.getByText(/changed in the meantime/)).toBeVisible();
  await expect(edit.getByLabel("Note")).toHaveValue("typed for a while"); // still there to copy
  await expect(page.getByRole("row", { name: /Kiosk/ })).toContainText(/2[.,]00/);
});

test("every page of the menu has its chapter in the guide", async ({ page }) => {
  await signIn(page, "navodila");
  for (const [path, title] of [["/", "First steps"], ["/ledger", "Accounts and the ledger"], ["/planned", "Bills, planned costs and loans"], ["/shopping", "Purchase lists and stock"], ["/settings/backups", "Settings and your data"]]) {
    await page.goto(path);
    await page.getByRole("link", { name: "Help for this page" }).click();
    await expect(page.getByRole("heading", { name: title, level: 2 })).toBeVisible();
    await expect(page.locator(".guide .markdown li").first()).toBeVisible();
  }
  await page.goto("/help/no-such-chapter");
  await expect(page.getByRole("heading", { name: "First steps" })).toBeVisible();
  await shot(page, "guide");
});
