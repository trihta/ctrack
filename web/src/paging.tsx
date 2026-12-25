import { Choose } from "./Choose";
import { keepPreviousData, useQuery, type Query, type QueryKey } from "@tanstack/react-query";
import { useRef, useState, useSyncExternalStore } from "react";
import { api } from "./api";
import { Icon } from "./icons";
import { t, tx } from "./t";

/** How many rows a page has: one choice for every list in this browser. */
const sizes = [25, 50, 100];
const stored = "ctrack.pageSize";
let size = 50;
try { const n = Number(localStorage.getItem(stored)); if (sizes.includes(n)) size = n; } catch { /* the usual one */ }
const listeners = new Set<() => void>();
function setSize(n: number) {
  size = n;
  try { localStorage.setItem(stored, String(n)); } catch { /* only for this visit then */ }
  listeners.forEach((f) => f());
}
const useSize = () => useSyncExternalStore((f) => { listeners.add(f); return () => { listeners.delete(f); }; }, () => size);

export interface Pages { from: number; to: number; total: number; size: number; page: number; go: (page: number) => void }

/** Which page is open. It starts again at the first one when `reset` changes: a search, a filter, another list. */
function usePage(reset: string) {
  const [at, setAt] = useState({ page: 0, reset });
  if (at.reset !== reset) setAt({ page: 0, reset });
  return [at.reset === reset ? at.page : 0, (page: number) => setAt({ page, reset })] as const;
}

/** One page of rows that are all here. Search, sums and selections are made from all of them, before this. */
export const usePages = <T,>(rows: T[], reset = "") => usePaging(reset)(rows);

/** The same for a page that knows its rows only after its hooks. */
export function usePaging(reset = "") {
  const size = useSize();
  const [asked, go] = usePage(reset);
  return <T,>(rows: T[]): { shown: T[]; pages: Pages } => {
    // Fewer rows than before, after deleting or with a larger page: the last page there is.
    const page = Math.max(0, Math.min(asked, Math.ceil(rows.length / size) - 1));
    const from = page * size;
    return { shown: rows.slice(from, from + size), pages: { from, to: Math.min(from + size, rows.length), total: rows.length, size, page, go } };
  };
}

/** One page at a time from the server, for lists too long to load as a whole. The server says how many there are in X-Total-Count. */
export function useServerPages<T>(key: QueryKey, url: string, refetchInterval?: (rows: T[] | undefined) => number | false) {
  const size = useSize();
  const [page, go] = usePage(url);
  const query = useQuery({
    queryKey: [...key, "page", page, size], queryFn: () => api.page<T>(`${url}?offset=${page * size}&limit=${size}`), placeholderData: keepPreviousData,
    refetchInterval: refetchInterval && ((q: Query<{ rows: T[]; total: number }>) => refetchInterval(q.state.data?.rows)),
  });
  const total = query.data?.total ?? 0;
  const last = Math.max(0, Math.ceil(total / size) - 1);
  // The last row of the last page was deleted.
  if (query.data && !query.isPlaceholderData && page > last) go(last);
  const from = page * size;
  return { query, rows: query.data?.rows ?? [], pages: { from, to: Math.min(from + size, total), total, size, page, go } as Pages };
}

/** "1-50 of 312" with the way to the others. Not there when everything fits. */
export function Pager({ pages: p, of }: { pages: Pages; /** What is listed, for screen readers. */ of: string }) {
  const nav = useRef<HTMLElement>(null);
  if (p.total <= p.size) return null;
  const go = (page: number) => {
    p.go(page);
    // Start reading at the top of the new page, when that is out of sight.
    const list = nav.current?.previousElementSibling;
    if (list && list.getBoundingClientRect().top < 0) list.scrollIntoView({ block: "start" });
  };
  return (
    <nav className="pager" aria-label={t("Pages of {0}", of)} ref={nav}>
      <span className="muted" role="status">{tx("{0}-{1} of {2}", p.from + 1, p.to, p.total)}</span>
      <button type="button" className="icon" aria-label={t("Previous page")} disabled={p.page === 0} onClick={() => go(p.page - 1)}><Icon name="left" size={18} /></button>
      <button type="button" className="icon" aria-label={t("Next page")} disabled={p.to >= p.total} onClick={() => go(p.page + 1)}><Icon name="right" size={18} /></button>
      <label className="muted">{tx("Rows {0}", <Choose value={p.size} onChange={(e) => { setSize(Number(e.target.value)); p.go(Math.floor(p.from / Number(e.target.value))); }}>{sizes.map((n) => <option key={n}>{n}</option>)}</Choose>)}</label>
    </nav>
  );
}
