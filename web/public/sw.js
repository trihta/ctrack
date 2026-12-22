// The service worker does one thing: it takes the files that another app shares with cTrack ("Share > cTrack")
// and keeps them on the device until the app picks them up (src/shared.ts, same names there).
// It never stores pages or answers from the server: financial data must not stay behind in a browser cache.
const SHELF = "ctrack-shared";

self.addEventListener("install", () => self.skipWaiting());
self.addEventListener("activate", (e) => e.waitUntil(self.clients.claim()));

self.addEventListener("fetch", (e) => {
  if (e.request.method !== "POST" || new URL(e.request.url).pathname !== "/share") return; // everything else goes straight to the network
  e.respondWith((async () => {
    try {
      const files = (await e.request.formData()).getAll("files").filter((f) => f instanceof File).slice(0, 20);
      const shelf = await caches.open(SHELF);
      const now = Date.now();
      await Promise.all(files.map((f, i) => shelf.put(`/shared/${now}-${i}`, new Response(f, { headers: { "Content-Type": f.type, "X-Name": encodeURIComponent(f.name) } }))));
    } catch {
      return Response.redirect("/receipts?shared=failed", 303);
    }
    return Response.redirect("/receipts?shared=1", 303);
  })());
});
