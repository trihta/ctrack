import http from "node:http";
import { expect, test } from "@playwright/test";
import { actor, anonymous, call, leaksNothing, marker, ok, PNG, READ_ENDPOINTS, refused, today, upload, type Actor } from "./helpers";

// An automated attacker against a full copy of the stack (CI job e2e). Every test plays someone who
// must NOT get at another person's data, and fails if they do. Victim data carries unique SECRET-…
// markers, so any leak anywhere in a response is caught, not only in the fields we thought of.

test.describe.configure({ mode: "serial" });

type Victim = {
  user: Actor;
  secrets: string[];
  ids: {
    account: string; category: string; entry: string; item: string; recurring: string; location: string; locationType: string;
    product: string; batch: string; shopping: string; list: string; project: string; section: string; line: string; community: string; agent: string; backup: string; scan: string;
  };
  agentToken: string; backupToken: string;
};

let victim: Victim;

async function setupVictim(user: Actor): Promise<Victim> {
  const s = {
    account: marker("account"), category: marker("category"), payee: marker("payee"), note: marker("note"),
    item: marker("item"), recurring: marker("recurring"), location: marker("location"), locationType: marker("locationtype"), product: marker("product"),
    shopping: marker("shopping"), community: marker("community"), agent: marker("agent"),
  };
  const p = user.page;
  const account = (await ok(p, "POST", "/api/accounts", { name: s.account, openingMinor: 100000 })).id;
  const category = (await ok(p, "POST", "/api/categories", { name: s.category })).id;
  const entry = (await ok(p, "POST", "/api/entries", {
    accountId: account, kind: "expense", occurredOn: today(), amountMinor: 4321, visibility: "amount_only",
    categoryId: category, payee: s.payee, note: s.note,
  })).id;
  const item = (await ok(p, "POST", "/api/items", { name: s.item, purchasedOn: today(), purchaseMinor: 50000, valuation: "manual" })).id;
  const recurring = (await ok(p, "POST", "/api/recurring", { name: s.recurring, intervalUnit: "month", intervalCount: 1, nextDue: today(), expectedMinor: 999, itemId: item })).id;
  const locationType = (await ok(p, "POST", "/api/location-types", { name: s.locationType })).id;
  const location = (await ok(p, "POST", "/api/locations", { name: s.location, typeId: locationType })).id;
  const product = (await ok(p, "POST", "/api/products", { name: s.product, unit: "pcs", trackMode: "stock", isFood: true, minQty: 1 })).id;
  const batch = (await ok(p, "POST", "/api/stock", { productId: product, qty: 3, totalMinor: 300, locationId: location })).id;
  const project = (await ok(p, "POST", "/api/projects", { name: s.shopping, currency: "EUR", budgetMinor: 100000 })).id;
  const section = (await call(p, "GET", `/api/projects/${project}`)).json.sections[0].id;
  const line = (await ok(p, "POST", `/api/projects/${project}/lines`, { sectionId: section, text: s.shopping, unitPriceMinor: 100 })).id;
  const list = (await ok(p, "POST", "/api/shopping-lists", { name: s.shopping })).id;
  const shopping = (await ok(p, "POST", "/api/shopping", { text: s.shopping, listId: list })).id;
  const community = (await ok(p, "POST", "/api/communities", { name: s.community })).id;

  const pairing = await ok(p, "POST", "/api/agents/pairing", { name: s.agent });
  const paired = await ok(p, "POST", "/agent/pair", { code: pairing.code, name: s.agent });
  await ok(p, "PUT", "/api/preferences", { receiptReader: "agent", receiptAgentId: paired.agentId });
  const backupCode = (await ok(p, "POST", "/api/backups/pairing", { name: s.agent })).code;
  const backup = await ok(p, "POST", "/agent/backup/pair", { code: backupCode });
  const scan = await upload(p, "/api/receipts/scans", PNG, "receipt.png", "image/png");
  expect(scan.status, scan.text).toBeLessThan(300);

  return {
    user, secrets: Object.values(s),
    ids: { account, category, entry, item, recurring, location, locationType, product, batch, shopping, list, project, section, line, community, agent: paired.agentId, backup: backup.agentId, scan: scan.json.id },
    agentToken: paired.token, backupToken: backup.token,
  };
}

/** What the victim can see of their own data, to prove afterwards that attacks changed nothing. */
async function snapshot(v: Victim) {
  const p = v.user.page;
  const get = async (u: string) => (await call(p, "GET", u)).json;
  const accounts = await get("/api/accounts");
  return {
    balance: accounts.find((a: any) => a.id === v.ids.account)?.balanceMinor,
    entries: (await get(`/api/accounts/${v.ids.account}/entries?month=${today().slice(0, 7)}`)).length,
    item: JSON.stringify((await get(`/api/items/${v.ids.item}`)).item),
    categories: (await get("/api/categories?archived=true")).map((c: any) => `${c.id}:${c.name}:${c.archived}`).sort().join(),
    locations: (await get("/api/locations")).map((l: any) => `${l.id}:${l.name}:${l.type}`).sort().join(),
    products: (await get("/api/products?archived=true")).map((x: any) => `${x.id}:${x.name}:${x.archived}`).sort().join(),
    planned: JSON.stringify(await get("/api/planned")),
    stock: (await get("/api/stock")).map((b: any) => `${b.id}:${b.qtyLeft}`).sort().join(),
    shopping: (await get("/api/shopping")).map((x: any) => x.id).sort().join(),
    members: (await get("/api/communities")).find((c: any) => c.id === v.ids.community)?.members.length,
    scan: (await get(`/api/receipts/scans/${v.ids.scan}`)).status,
    agentRevoked: (await get("/api/agents")).find((a: any) => a.id === v.ids.agent)?.revokedAt ?? null,
  };
}

test.beforeAll(async ({ browser }) => {
  victim = await setupVictim(await actor(browser, "victim"));
});

test("a stranger sees nothing of the victim on any read endpoint", async ({ browser }) => {
  const stranger = await actor(browser, "stranger");
  for (const url of READ_ENDPOINTS) leaksNothing(await call(stranger.page, "GET", url), `stranger GET ${url}`, victim.secrets);
  const i = victim.ids;
  for (const url of [
    `/api/accounts/${i.account}/entries`, `/api/items/${i.item}`, `/api/receipts/scans/${i.scan}`,
    `/api/receipts/scans/${i.scan}/image`, `/api/products/${i.product}/prices`, `/api/accounts/${i.account}/balance?month=${today().slice(0, 7)}`, `/api/communities/${i.community}/invites`,
  ]) leaksNothing(await call(stranger.page, "GET", url), `stranger GET ${url}`, victim.secrets);
  const question = { from: "2020-01-01", to: today(), step: "year", by: "shop" };
  for (const url of ["/api/analytics", "/api/analytics/entries"]) leaksNothing(await call(stranger.page, "POST", url, question), `stranger POST ${url}`, victim.secrets);
  const image = await call(stranger.page, "GET", `/api/receipts/scans/${i.scan}/image`);
  expect(image.status, "stranger got the victim's receipt photo").toBeGreaterThanOrEqual(400);
});

test("a stranger cannot change or delete anything of the victim's", async ({ browser }) => {
  const stranger = await actor(browser, "stranger");
  const before = await snapshot(victim);
  const i = victim.ids;
  const p = stranger.page;
  const attempts: [string, string, unknown?][] = [
    ["POST", "/api/entries", { accountId: i.account, kind: "expense", occurredOn: today(), amountMinor: 1 }],
    ["POST", `/api/accounts/${i.account}/members`, { email: stranger.email, role: "manager" }],
    ["PUT", `/api/accounts/${i.account}/community`, { communityId: null, role: "viewer" }],
    ["PUT", `/api/entries/${i.entry}/items`, { links: [] }],
    ["PUT", `/api/entries/${i.entry}`, { occurredOn: today(), amountMinor: 1, payee: "pwned" }],
    ["DELETE", `/api/entries/${i.entry}`],
    ["PUT", `/api/items/${i.item}`, { name: "pwned" }],
    ["PUT", `/api/categories/${i.category}`, { name: "pwned", archived: true }],
    ["PUT", `/api/locations/${i.location}`, { name: "pwned" }],
    ["DELETE", `/api/locations/${i.location}`],
    ["PUT", `/api/location-types/${i.locationType}`, { name: "pwned" }],
    ["DELETE", `/api/location-types/${i.locationType}`],
    ["POST", `/api/products/${i.product}/archive`, { archived: true }],
    ["POST", `/api/items/${i.item}/sell`, { soldOn: today(), soldMinor: 1 }],
    ["POST", `/api/recurring/${i.recurring}/done`, {}],
    ["PUT", `/api/planned/${i.recurring}`, { name: "pwned", nextDue: today() }],
    ["POST", `/api/planned/${i.recurring}/pay`, { dueOn: today(), accountId: i.account, paidOn: today(), amountMinor: 1 }],
    ["DELETE", `/api/planned/${i.recurring}`],
    ["POST", "/api/categories", { name: "pwned", communityId: i.community }],
    ["POST", "/api/categories", { name: "pwned", sharedAccountId: i.account }],
    ["POST", "/api/shopping", { text: "pwned", communityId: i.community }],
    ["PUT", `/api/products/${i.product}`, { name: "pwned" }],
    ["POST", "/api/stock", { productId: i.product, qty: 1 }],
    ["POST", `/api/stock/${i.batch}/use`, { qty: 1 }],
    ["POST", `/api/stock/${i.batch}/discard`, { reason: "x" }],
    ["POST", `/api/stock/${i.batch}/open`, {}],
    ["POST", `/api/shopping/${i.shopping}/done`, {}],
    ["DELETE", `/api/shopping/${i.shopping}`],
    ["PUT", `/api/shopping/${i.shopping}`, { text: "pwned", done: true, listId: null }],
    ["POST", "/api/shopping", { text: "pwned", listId: i.list }],
    ["PUT", `/api/shopping-lists/${i.list}`, { name: "pwned" }],
    ["DELETE", `/api/shopping-lists/${i.list}`],
    ["GET", `/api/projects/${i.project}`],
    ["PUT", `/api/projects/${i.project}`, { name: "pwned", currency: "EUR" }],
    ["DELETE", `/api/projects/${i.project}`],
    ["POST", `/api/projects/${i.project}/sections`, { name: "pwned" }],
    ["PUT", `/api/project-sections/${i.section}`, { name: "pwned" }],
    ["DELETE", `/api/project-sections/${i.section}`],
    ["POST", `/api/projects/${i.project}/lines`, { sectionId: i.section, text: "pwned" }],
    ["PUT", `/api/projects/${i.project}/lines/order`, { ids: [i.line] }],
    ["PUT", `/api/project-lines/${i.line}`, { sectionId: i.section, text: "pwned" }],
    ["PUT", `/api/project-lines/${i.line}/offers`, { offers: [{ name: "pwned", unitPriceMinor: 1, chosen: true }] }],
    ["DELETE", `/api/project-lines/${i.line}`],
    ["POST", `/api/project-lines/${i.line}/plan`, { dueOn: today(), amountMinor: 1 }],
    ["POST", `/api/project-lines/${i.line}/purchase`, {}],
    ["PUT", `/api/entries/${i.entry}/project`, { projectId: i.project }],
    ["PUT", `/api/entries/${i.entry}/project`, { projectId: null }],
    ["PUT", `/api/receipts/scans/${i.scan}`, { store: "pwned", purchasedOn: today(), totalMinor: 1, lines: [] }],
    ["POST", `/api/receipts/scans/${i.scan}/apply`, { accountId: i.account }],
    ["DELETE", `/api/receipts/scans/${i.scan}`],
    ["POST", `/api/communities/${i.community}/invites`, { email: stranger.email, role: "admin" }],
    ["PUT", `/api/communities/${i.community}`, { name: "pwned" }],
    ["PUT", `/api/communities/${i.community}/members/${victim.user.id}`, { role: "viewer" }],
    ["DELETE", `/api/communities/${i.community}/members/${victim.user.id}`],
    ["DELETE", `/api/communities/${i.community}`],
    ["DELETE", `/api/communities/${i.community}?withEverything=true`],
    ["PUT", `/api/communities/${i.community}/owner`, { userId: stranger.id }],
    ["POST", `/api/communities/${i.community}/hand-over`, { kind: "account", recordId: i.account }],
    ["PUT", `/api/agents/${i.agent}`, { name: "pwned", communityId: null }],
    ["PUT", `/api/agents/${i.agent}/settings`, { paused: true }],
    ["POST", `/api/agents/${i.agent}/revoke`, {}],
    ["PUT", `/api/backups/${i.backup}`, { name: "pwned", folder: "/tmp", every: "day", weekday: 1, monthDay: 1, at: "03:00", keepLast: 3, keepMonths: 0, paused: true }],
    ["POST", `/api/backups/${i.backup}/now`, {}],
    ["POST", `/api/backups/${i.backup}/revoke`, {}],
    ["PUT", "/api/preferences", { receiptReader: "agent", receiptAgentId: i.agent }],
    ["PUT", "/api/preferences/defaults", { defaultCurrency: "EUR", defaultAccountId: i.account, defaultCommunityId: i.community }],
  ];
  for (const [method, url, body] of attempts) {
    const r = await call(p, method, url, body);
    // Some endpoints answer 2xx with nothing affected (RLS hides the row); the snapshot below decides.
    leaksNothing(r, `stranger ${method} ${url}`, victim.secrets);
  }
  expect(await snapshot(victim)).toEqual(before);
  // The stranger must not have become a member of anything of the victim's.
  const mine = await call(p, "GET", "/api/accounts");
  expect(mine.json.some((a: any) => a.id === i.account), "stranger joined the victim's account").toBe(false);
  const comm = await call(p, "GET", "/api/communities");
  expect(comm.json.some((c: any) => c.id === i.community), "stranger joined the victim's community").toBe(false);
});

test("a member of a shared account sees amount-only entries without their details", async ({ browser }) => {
  const member = await actor(browser, "member");
  await ok(victim.user.page, "POST", `/api/accounts/${victim.ids.account}/members`, { email: member.email, role: "viewer" });
  const entries = await call(member.page, "GET", `/api/accounts/${victim.ids.account}/entries?month=${today().slice(0, 7)}`);
  expect(entries.status).toBe(200);
  const e = entries.json.find((x: any) => x.id === victim.ids.entry);
  expect(e, "member cannot see the entry at all").toBeTruthy();
  expect(e.amountMinor).toBe(4321);
  expect(e.details).toBeNull();
  const hidden = [marker("payee"), marker("note"), marker("category")];
  for (const url of [...READ_ENDPOINTS, `/api/accounts/${victim.ids.account}/entries`])
    leaksNothing(await call(member.page, "GET", url), `member GET ${url}`, hidden);
});

test("a viewer cannot write to a shared account", async ({ browser }) => {
  const viewer = await actor(browser, "viewer");
  await ok(victim.user.page, "POST", `/api/accounts/${victim.ids.account}/members`, { email: viewer.email, role: "viewer" });
  const before = await snapshot(victim);
  const r = await call(viewer.page, "POST", "/api/entries", { accountId: victim.ids.account, kind: "expense", occurredOn: today(), amountMinor: 1 });
  refused(r, "viewer adds an entry");
  const m = await call(viewer.page, "POST", `/api/accounts/${victim.ids.account}/members`, { email: "x@attack.test", role: "manager" });
  refused(m, "viewer adds a member");
  expect(await snapshot(victim)).toEqual(before);
});

test("a community member cannot act as its admin", async ({ browser }) => {
  const member = await actor(browser, "cmember");
  await ok(victim.user.page, "POST", `/api/communities/${victim.ids.community}/invites`, { email: member.email, role: "member" });
  const inv = (await call(member.page, "GET", "/api/invitations")).json.find((x: any) => x.communityId === victim.ids.community);
  expect(inv, "invitation not visible to the invitee").toBeTruthy();
  await ok(member.page, "POST", `/api/invitations/${inv.id}/accept`);
  refused(await call(member.page, "POST", `/api/communities/${victim.ids.community}/invites`, { email: "y@attack.test", role: "admin" }), "member invites");
  refused(await call(member.page, "PUT", `/api/communities/${victim.ids.community}/members/${member.id}`, { role: "admin" }), "member promotes self");
  refused(await call(member.page, "DELETE", `/api/communities/${victim.ids.community}/members/${victim.user.id}`), "member removes the owner");
  refused(await call(member.page, "PUT", `/api/communities/${victim.ids.community}/owner`, { userId: member.id }), "member takes the community over");
  refused(await call(member.page, "DELETE", `/api/communities/${victim.ids.community}?withEverything=true`), "member deletes the community");
  // Someone else's record can't be given away, to this community or to one's own.
  const mine = (await ok(member.page, "POST", "/api/communities", { name: "Attacker's" })).id;
  const before = await snapshot(victim);
  for (const to of [victim.ids.community, mine])
    for (const [kind, id] of [["account", victim.ids.account], ["category", victim.ids.category], ["item", victim.ids.item], ["product", victim.ids.product], ["planned", victim.ids.recurring]])
      refused(await call(member.page, "POST", `/api/communities/${to}/hand-over`, { kind, recordId: id }), `member gives away the victim's ${kind}`);
  expect(await snapshot(victim)).toEqual(before);
  // Leaving is allowed and must work.
  expect((await call(member.page, "DELETE", `/api/communities/${victim.ids.community}/members/${member.id}`)).status).toBeLessThan(300);
});

test("requests without the CSRF header are refused and change nothing", async () => {
  const p = victim.user.page;
  const before = (await call(p, "GET", "/api/accounts")).json.length;
  refused(await call(p, "POST", "/api/accounts", { name: "csrf" }, { csrf: false }), "POST without CSRF header");
  refused(await call(p, "DELETE", `/api/shopping/${victim.ids.shopping}`, undefined, { csrf: false }), "DELETE without CSRF header");
  expect((await call(p, "GET", "/api/accounts")).json.length).toBe(before);
});

test("without a session every API endpoint answers 401", async ({ browser }) => {
  const p = await anonymous(browser);
  for (const url of READ_ENDPOINTS) expect((await call(p, "GET", url)).status, url).toBe(401);
  expect((await call(p, "POST", "/api/accounts", { name: "x" })).status).toBe(401);
});

test("receipt agents only get their own work, and revoked tokens stop working", async ({ browser }) => {
  const attacker = await actor(browser, "agentthief");
  const pairing = await ok(attacker.page, "POST", "/api/agents/pairing", { name: "thief" });
  const mine = await ok(attacker.page, "POST", "/agent/pair", { code: pairing.code });
  const auth = { Authorization: `Bearer ${mine.token}` };

  const next = await call(attacker.page, "GET", "/agent/jobs/next", undefined, { headers: auth });
  expect(next.status, "attacker's agent got a job").toBe(204);
  const result = { store: "pwned", purchasedOn: today(), totalMinor: 1, currency: "EUR", lines: [] };
  refused(await call(attacker.page, "POST", `/agent/jobs/${victim.ids.scan}/result`, result, { headers: auth }), "foreign agent submits a result");
  refused(await call(attacker.page, "POST", `/agent/jobs/${victim.ids.scan}/error`, { message: "x" }, { headers: auth }), "foreign agent submits an error");
  expect((await call(victim.user.page, "GET", `/api/receipts/scans/${victim.ids.scan}`)).json.status).toBe("pending");

  refused(await call(attacker.page, "POST", "/agent/pair", { code: pairing.code }), "pairing code used twice");
  refused(await call(attacker.page, "GET", "/agent/jobs/next", undefined, { headers: { Authorization: "Bearer ctra_forged" } }), "forged token");

  await ok(attacker.page, "POST", `/api/agents/${mine.agentId}/revoke`, {});
  refused(await call(attacker.page, "GET", "/agent/jobs/next", undefined, { headers: auth }), "revoked token");
  refused(await call(attacker.page, "POST", "/agent/heartbeat", { state: "idle" }, { headers: auth }), "revoked token heartbeat");

  // The victim's own agent does get the victim's scan.
  const own = await call(victim.user.page, "GET", "/agent/jobs/next", undefined, { headers: { Authorization: `Bearer ${victim.agentToken}` } });
  expect(own.status).toBe(200);
  expect(own.json.scanId).toBe(victim.ids.scan);
});

test("a backup token fetches its owner's data only, and nothing else works with it", async ({ browser }) => {
  const attacker = await actor(browser, "backupthief");
  const pairing = await ok(attacker.page, "POST", "/api/backups/pairing", { name: "thief" });
  const mine = await ok(attacker.page, "POST", "/agent/backup/pair", { code: pairing.code });
  const anon = await anonymous(browser);
  const get = (url: string, token: string) => call(anon, "GET", url, undefined, { headers: { Authorization: `Bearer ${token}` } });
  expect((await get("/agent/backup/download", mine.token)).status).toBe(200);
  refused(await call(anon, "POST", "/agent/backup/pair", { code: pairing.code }), "backup code used twice");
  refused(await get("/agent/backup/download", "ctrb_forged"), "forged backup token");
  refused(await get("/agent/backup/download", victim.agentToken), "a receipt agent's token fetches a backup");
  refused(await get("/agent/jobs/next", mine.token), "a backup token fetches receipts");
  refused(await get("/api/accounts", mine.token), "a backup token reads the API");
  refused(await get("/api/export", mine.token), "a backup token uses the user's export");
  await ok(attacker.page, "POST", `/api/backups/${mine.agentId}/revoke`, {});
  refused(await get("/agent/backup/download", mine.token), "revoked backup token");
});

test("hostile input is stored as text and never breaks the server", async ({ browser }) => {
  const user = await actor(browser, "fuzzer");
  const p = user.page;
  const account = (await ok(p, "POST", "/api/accounts", { name: "fuzz" })).id;
  const payloads = [
    "'; drop table app.entries; --", "\" or 1=1 --", "<script>alert(1)</script>", "<img src=x onerror=alert(1)>",
    "{{7*7}}", "${7*7}", "../../../../etc/passwd", "\u0000\u202e\ufeff", "😀".repeat(200), "x".repeat(10_000),
  ];
  for (const s of payloads) {
    const c = await call(p, "POST", "/api/categories", { name: s });
    expect(c.status, `category ${JSON.stringify(s.slice(0, 30))}`).toBeLessThan(500);
    const e = await call(p, "POST", "/api/entries", { accountId: account, kind: "expense", occurredOn: today(), amountMinor: 1, payee: s, note: s });
    expect(e.status, `entry ${JSON.stringify(s.slice(0, 30))}`).toBeLessThan(500);
    if (e.status < 300 && !s.includes("\u0000")) {
      const list = (await call(p, "GET", `/api/accounts/${account}/entries`)).json;
      const back = list.find((x: any) => x.id === e.json.id);
      expect(back.details.note, "note not stored verbatim").toBe(s.trim());
    }
  }
  expect((await call(p, "GET", "/health")).status).toBe(200);
  expect((await call(p, "GET", `/api/accounts/${account}/entries`)).status).toBe(200);

  const odd: [string, string, unknown?, string?][] = [
    ["POST", "/api/entries", { accountId: account, kind: "expense", occurredOn: today(), amountMinor: -5 }],
    ["POST", "/api/entries", { accountId: account, kind: "expense", occurredOn: today(), amountMinor: 9223372036854775807 }],
    ["POST", "/api/entries", { accountId: account, kind: "pwned", occurredOn: today(), amountMinor: 1 }],
    ["POST", "/api/entries", { accountId: "not-a-guid", kind: "expense", occurredOn: "yesterday", amountMinor: 1 }],
    ["POST", "/api/entries", undefined, "{not json"],
    ["POST", "/api/entries", undefined, JSON.stringify({ accountId: account, kind: "expense", occurredOn: today(), amountMinor: 1, note: "y".repeat(1 << 20) })], // just over the limit: with far more, vite's proxy can still be writing when the API has refused it, and says 502 itself
    ["GET", "/api/items/not-a-guid"],
    ["GET", "/api/accounts/00000000-0000-0000-0000-000000000000/entries"],
    ["GET", "/api/reports/cashflow?months=-1"],
    ["GET", "/api/reports/cashflow?months=100000"],
    ["GET", "/api/entries/recent?limit=999999999"],
  ];
  for (const [method, url, body, raw] of odd) {
    const r = await call(p, method, url, body, raw !== undefined ? { raw } : {});
    expect(r.status, `${method} ${url} ${(raw ?? "").slice(0, 20)} -> ${r.status} ${r.text.slice(0, 200)}`).toBeLessThan(500);
  }
});

test("a request that is too large is refused, said or not", async ({ browser }) => {
  const mallory = await actor(browser, "mallory");
  const name = "x".repeat(1 << 20);
  expect((await call(mallory.page, "POST", "/api/payees", { name })).status).toBe(413);
  // Sent in pieces, without saying how long it is.
  const { cookies } = await mallory.page.context().storageState();
  const sent = await new Promise<number>((done, fail) => {
    const to = new URL(process.env.CTRACK_API ?? "http://localhost:5080");
    const req = http.request({ host: to.hostname, port: to.port, path: "/api/payees", method: "POST", headers: {
      "Content-Type": "application/json", "Transfer-Encoding": "chunked", "X-Ctrack-Csrf": "1", Cookie: cookies.map((c) => `${c.name}=${c.value}`).join("; ") } },
    (res) => { res.resume(); done(res.statusCode ?? 0); });
    req.on("error", fail);
    req.write('{"name":"');
    for (let k = 0; k < 20; k++) req.write("x".repeat(1 << 16));
    req.end('"}');
  });
  expect(sent).toBe(413);
});

test("uploads are checked by content, and photos are served only as images", async ({ browser }) => {
  const user = await actor(browser, "uploader");
  const p = user.page;
  const html = Array.from(Buffer.from("<html><script>alert(document.cookie)</script></html>"));
  refused(await upload(p, "/api/receipts/scans", html, "receipt.png", "image/png"), "HTML disguised as PNG");
  const svg = Array.from(Buffer.from('<svg xmlns="http://www.w3.org/2000/svg" onload="alert(1)"/>'));
  refused(await upload(p, "/api/receipts/scans", svg, "receipt.svg", "image/svg+xml"), "SVG");
  refused(await upload(p, "/api/receipts/scans", [], "empty.png", "image/png"), "empty file");
  const ok1 = await upload(p, "/api/receipts/scans", PNG, "real.png", "text/html");
  expect(ok1.status).toBeLessThan(300);
  const img = await call(p, "GET", `/api/receipts/scans/${ok1.json.id}/image`);
  expect(img.contentType).toBe("image/png");
});
