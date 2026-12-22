import { useEffect, useRef, useState, type KeyboardEvent, type PointerEvent } from "react";

/**
 * Rearranging rows by a handle: drag it with a mouse or a finger, or focus it and press the up and down arrows.
 * Rows need `data-sort` with their id. `onOrder` gets the ids in their new order once the row is let go.
 */
export function useSortable<T extends { id: string }>(rows: T[], onOrder: (ids: string[]) => void) {
  const key = rows.map((r) => r.id).join();
  const [order, setOrder] = useState<string[] | null>(null); // the new order until the server has it too
  const [dragged, setDragged] = useState<string | null>(null);
  const stop = useRef<(() => void) | null>(null);
  useEffect(() => { stop.current?.(); setOrder(null); }, [key]);
  useEffect(() => () => stop.current?.(), []);

  const ids = order ?? rows.map((r) => r.id);
  const moved = (from: string[], id: string, to: number) => {
    const next = from.filter((x) => x !== id);
    next.splice(to, 0, id);
    return next;
  };

  const handle = (id: string) => ({
    onPointerDown: (e: PointerEvent<HTMLElement>) => {
      const box = e.currentTarget.closest("[data-sort]")?.parentElement;
      if (e.button !== 0 || !box) return;
      const start = ids;
      let now = ids;
      // On the window: the row itself moves in the page while it is dragged, which would end a capture on the handle.
      const move = (m: globalThis.PointerEvent) => {
        const at = [...box.querySelectorAll<HTMLElement>("[data-sort]")].map((el) => el.getBoundingClientRect());
        const to = m.clientY < at[0].top ? 0 : m.clientY >= at[at.length - 1].bottom ? at.length - 1 : at.findIndex((r) => m.clientY >= r.top && m.clientY < r.bottom);
        if (to < 0 || now[to] === id) return;
        now = moved(now, id, to);
        setOrder(now);
      };
      const end = () => { stop.current?.(); if (now !== start) onOrder(now); };
      const cancel = () => { stop.current?.(); setOrder(null); };
      window.addEventListener("pointermove", move);
      window.addEventListener("pointerup", end);
      window.addEventListener("pointercancel", cancel);
      setDragged(id);
      stop.current = () => {
        window.removeEventListener("pointermove", move);
        window.removeEventListener("pointerup", end);
        window.removeEventListener("pointercancel", cancel);
        setDragged(null);
        stop.current = null;
      };
    },
    onKeyDown: (e: KeyboardEvent) => {
      const to = ids.indexOf(id) + (e.key === "ArrowUp" ? -1 : e.key === "ArrowDown" ? 1 : NaN);
      if (Number.isNaN(to)) return;
      e.preventDefault();
      if (to < 0 || to >= ids.length) return;
      const next = moved(ids, id, to);
      setOrder(next);
      onOrder(next);
    },
  });
  return { rows: ids.map((id) => rows.find((r) => r.id === id)).filter((r): r is T => !!r), dragged, handle };
}
