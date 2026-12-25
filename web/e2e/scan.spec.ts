import { mkdtempSync, readFileSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { chromium, devices, expect, test, type Page } from "@playwright/test";

// The live camera, played from a made-up film, and files shared from another app.
test.skip(({ isMobile }) => !isMobile, "phones only");

const signIn = (page: Page, name: string) => page.goto(`/auth/dev?email=${name}-${Date.now()}@example.test&returnUrl=/`);

/** A film (motion JPEG) drawn in the browser: `draw` gets a 960 x 1280 canvas context and the number of the picture. */
async function film(page: Page, pictures: number, draw: string, image = ""): Promise<string> {
  const frames = await page.evaluate(async ({ pictures, draw, image }) => {
    const canvas = document.createElement("canvas");
    canvas.width = 960; canvas.height = 1280;
    const c = canvas.getContext("2d")!;
    const picture = new Image();
    if (image) { picture.src = image; await picture.decode(); }
    const paint = new Function("c", "n", "picture", draw);
    return Array.from({ length: pictures }, (_, n) => { c.save(); paint(c, n, picture); c.restore(); return canvas.toDataURL("image/jpeg", 0.9).split(",")[1]; });
  }, { pictures, draw, image });
  const path = join(mkdtempSync(join(tmpdir(), "film-")), "camera.mjpeg");
  writeFileSync(path, Buffer.concat(frames.map((f) => Buffer.from(f, "base64"))));
  return path;
}

async function withCamera(path: string, baseURL: string, work: (page: Page) => Promise<void>) {
  const browser = await chromium.launch({ args: ["--use-fake-ui-for-media-stream", "--use-fake-device-for-media-stream", `--use-file-for-fake-video-capture=${path}`] });
  try {
    await work(await (await browser.newContext({ ...devices["Pixel 7"], baseURL, permissions: ["camera"] })).newPage());
  } finally {
    await browser.close();
  }
}

test("the camera outlines a receipt, takes it when it lies still, cuts it out and sends it", async ({ page, baseURL }) => {
  await page.goto("about:blank");
  const path = await film(page, 40, `
    c.fillStyle = "#60462f"; c.fillRect(0, 0, 960, 1280);
    c.translate(480 + (n < 6 ? 40 * (6 - n) : 0), 640); c.rotate(0.12);
    c.fillStyle = "#f5f4f0"; c.fillRect(-165, -410, 330, 820);
    c.fillStyle = "#333"; for (let i = 0; i < 36; i++) c.fillRect(-140, -375 + i * 21, 90 + (i * 53) % 190, 10);`);
  await withCamera(path, baseURL!, async (p) => {
    await signIn(p, "kaja");
    await p.locator(".addbox button").click();
    await p.getByRole("link", { name: "Scan receipt or bill" }).click();
    await expect(p.locator(".scan polygon")).toBeVisible();
    const photo = p.getByAltText("The photo");
    await expect(photo).toBeVisible(); // nobody pressed anything
    const [w, h] = await photo.evaluate((i: HTMLImageElement) => [i.naturalWidth, i.naturalHeight]);
    expect(w).toBeGreaterThan(400); // the sheet is 425 x 853 as it lies, plus a margin; the picture 960 x 1280
    expect(w).toBeLessThan(620);
    expect(h).toBeGreaterThan(840);
    expect(h).toBeLessThan(1050);
    await p.getByRole("button", { name: "Send and scan next" }).click();
    await expect(p.getByText("1 sent")).toBeVisible();
    await expect(photo).toBeVisible();
    await p.getByRole("button", { name: "Send", exact: true }).click();
    await expect(p).toHaveURL(/\/receipts$/);
    await expect(p.locator("tbody tr")).toHaveCount(2);
  });
});

test("a payment slip in front of the camera opens as a bill, and no photo is sent", async ({ page, baseURL }) => {
  await page.goto("about:blank");
  const slip = `data:image/png;base64,${readFileSync(new URL("./fixtures/upn.png", import.meta.url)).toString("base64")}`;
  const path = await film(page, 10, `
    c.fillStyle = "#3c3c46"; c.fillRect(0, 0, 960, 1280);
    const k = 900 / picture.width; c.drawImage(picture, 30, 640 - picture.height * k / 2, 900, picture.height * k);`, slip);
  await withCamera(path, baseURL!, async (p) => {
    await signIn(p, "lara");
    const sent: string[] = [];
    p.on("request", (r) => { if (r.url().includes("/receipts/scans") && r.method() === "POST") sent.push(r.url()); });
    await p.goto("/scan");
    await p.getByLabel("Automatic").uncheck();
    await expect(p).toHaveURL(/\/planned$/, { timeout: 20_000 });
    await expect(p.getByRole("heading", { name: "Payment slip" })).toBeVisible();
    expect(sent).toEqual([]);
  });
});

/** What Android does when something is shared: a form with the files is posted to /share. */
const share = (page: Page, files: { name: string; type: string; size: number }[]) => page.evaluate((files) => {
  const form = Object.assign(document.createElement("form"), { method: "POST", action: "/share", enctype: "multipart/form-data" });
  const input = Object.assign(document.createElement("input"), { type: "file", name: "files", multiple: true });
  const data = new DataTransfer();
  for (const f of files) data.items.add(new File(["%PDF-1.4 made up".padEnd(f.size)], f.name, { type: f.type }));
  input.files = data.files;
  form.append(input);
  document.body.append(form);
  form.submit();
}, files);

test("files shared from another app are uploaded after asking, once; nothing else is kept on the device", async ({ page }) => {
  await signIn(page, "mojca");
  await page.waitForFunction(() => navigator.serviceWorker.controller !== null);
  await share(page, [{ name: "račun.pdf", type: "application/pdf", size: 20 }, { name: "page.html", type: "text/html", size: 20 }, { name: "huge.pdf", type: "application/pdf", size: 11 * 1024 * 1024 }]);
  const asked = page.getByRole("group", { name: "Received from another app" });
  await expect(asked).toContainText("račun.pdf");
  await expect(asked).not.toContainText("huge.pdf"); // too large, and the page is no receipt
  await expect(asked).not.toContainText("page.html");
  await expect(page).toHaveURL(/\/receipts$/);
  await expect(page.locator("tbody tr")).toHaveCount(0); // not without asking: another website could have sent it
  expect(await page.evaluate(() => caches.keys())).toEqual([]);
  await asked.getByRole("button", { name: "Add", exact: true }).click();
  await expect(page.locator("tbody tr")).toHaveCount(1);
  await page.reload();
  await expect(page.locator("tbody tr")).toHaveCount(1);
  await expect(asked).toHaveCount(0);
  expect(await page.evaluate(() => caches.keys())).toEqual([]); // no page and no answer of the server
});

test("a form from another website is refused", async ({ page, baseURL }) => {
  await signIn(page, "neza");
  await page.waitForFunction(() => navigator.serviceWorker.controller !== null);
  await page.route("http://evil.test/", (r) => r.fulfill({ contentType: "text/html", body: "<p>hello</p>" }));
  await page.goto("http://evil.test/");
  await page.evaluate((base) => {
    document.body.innerHTML = `<form method="post" enctype="multipart/form-data" action="${base}/share"><input type="file" name="files"></form>`;
    const data = new DataTransfer();
    data.items.add(new File(["%PDF-1.4 junk"], "junk.pdf", { type: "application/pdf" }));
    document.querySelector("input")!.files = data.files;
    document.querySelector("form")!.submit();
  }, baseURL!);
  await page.waitForURL((u) => u.href.startsWith(baseURL!));
  await expect(page.getByRole("group", { name: "Received from another app" })).toHaveCount(0);
  await expect(page.locator("tbody tr")).toHaveCount(0);
});
