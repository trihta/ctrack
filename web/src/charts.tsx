import { useEffect, useRef, useState } from "react";

export interface Column { key: string; label: string; title: string; values: number[] }

/** How wide the place for a chart is, so that text in it keeps its size on a phone. */
function useWidth() {
  const ref = useRef<HTMLDivElement>(null);
  const [width, setWidth] = useState(0);
  useEffect(() => {
    const watch = new ResizeObserver(([e]) => setWidth(Math.floor(e.contentRect.width)));
    watch.observe(ref.current!);
    return () => watch.disconnect();
  }, []);
  return [ref, width] as const;
}

/** 0, and two or three round numbers up to the largest. */
function ticks(low: number, high: number): number[] {
  const span = Math.max(high - low, 100);
  const raw = span / 3;
  const ten = 10 ** Math.floor(Math.log10(raw));
  const by = [1, 2, 5, 10].map((x) => x * ten).find((x) => x >= raw)!;
  const all: number[] = [];
  for (let v = Math.ceil(low / by) * by; v <= high + by * 0.001; v += by) all.push(v);
  return all;
}

/** Columns side by side for each step. Each step is a button: with the mouse, a finger or the keyboard. */
export function Columns({ rows, names, short, onPick, pickLabel }: { rows: Column[]; /** One for each value, in their order. */ names: string[]; short: (v: number) => string; onPick: (key: string) => void; pickLabel: (title: string) => string }) {
  const [ref, width] = useWidth();
  const [on, setOn] = useState<string | null>(null);
  const all = rows.flatMap((r) => r.values);
  const [low, high] = [Math.min(0, ...all), Math.max(1, ...all)];
  const [height, left, bottom, top] = [220, 58, 24, 8];
  const room = Math.max(width - left, 10);
  const each = room / Math.max(rows.length, 1);
  const bar = Math.max(1, Math.min(22, (each * 0.72 - 2 * (names.length - 1)) / names.length));
  const y = (v: number) => top + (height - top - bottom) * (1 - (v - low) / (high - low));
  const every = Math.max(1, Math.ceil(56 / each));
  const seen = rows.find((r) => r.key === on);
  return (
    <div className="columns" ref={ref}>
      <p className="legend small" aria-hidden="true">
        {names.map((n, i) => <span key={n}><i className={`c${i}`} />{n}{seen && <b className="num"> {seen.title.split("\n")[i + 1]}</b>}</span>)}
        {seen && <span className="muted">{seen.title.split("\n")[0]}</span>}
      </p>
      {width > 0 && (
        <svg width={width} height={height} role="group" onMouseLeave={() => setOn(null)}>
          {ticks(low, high).map((v) => <g key={v}><line x1={left} x2={width} y1={y(v)} y2={y(v)} className={v === 0 ? "zero" : "grid"} /><text x={left - 8} y={y(v) + 4} textAnchor="end">{short(v)}</text></g>)}
          {rows.map((r, n) => {
            const x = left + n * each + (each - bar * names.length - 2 * (names.length - 1)) / 2;
            return (
              <g key={r.key} role="button" tabIndex={0} aria-label={pickLabel(r.title.replaceAll("\n", ", "))} className={on === r.key ? "on" : undefined} onMouseEnter={() => setOn(r.key)} onFocus={() => setOn(r.key)} onBlur={() => setOn(null)}
                onClick={() => onPick(r.key)} onKeyDown={(e) => { if (e.key === "Enter" || e.key === " ") { e.preventDefault(); onPick(r.key); } }}>
                <rect x={left + n * each} y={0} width={each} height={height} className="hit" />
                {r.values.map((v, i) => v !== 0 && <rect key={names[i]} x={x + i * (bar + 2)} y={Math.min(y(v), y(0))} width={bar} height={Math.max(1, Math.abs(y(v) - y(0)))} rx={Math.min(3, bar / 3)} className={`c${i}`} />)}
                {n % every === 0 && <text x={left + n * each + each / 2} y={height - 6} textAnchor="middle">{r.label}</text>}
              </g>
            );
          })}
        </svg>
      )}
    </div>
  );
}
