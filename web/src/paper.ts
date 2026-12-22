// Finds a receipt in a camera picture: a pale, colourless sheet on something darker or more colourful.
// Runs several times a second on a small copy of the picture, so it is plain arithmetic without a library.
// It may miss a sheet (white on white); then the whole picture is used, and the receipt agent looks again.

export interface Point { x: number; y: number }
/** Corners in order around the sheet, as fractions of the picture's width and height. */
export type Quad = [Point, Point, Point, Point];

/** The longest side of the small copy. */
export const LOOK = 240;

const cross = (o: Point, a: Point, b: Point) => (a.x - o.x) * (b.y - o.y) - (a.y - o.y) * (b.x - o.x);

function hull(points: Point[]): Point[] {
  const p = [...points].sort((a, b) => a.x - b.x || a.y - b.y);
  const half = (list: Point[]) => {
    const h: Point[] = [];
    for (const q of list) {
      while (h.length > 1 && cross(h[h.length - 2], h[h.length - 1], q) <= 0) h.pop();
      h.push(q);
    }
    h.pop();
    return h;
  };
  return [...half(p), ...half(p.reverse())];
}

export function area(q: Point[]): number {
  return Math.abs(q.reduce((s, a, i) => { const b = q[(i + 1) % q.length]; return s + a.x * b.y - b.x * a.y; }, 0)) / 2;
}

/** Otsu's method: the level that separates two groups of brightness best. */
function split(values: Uint8Array): number {
  const count = new Float64Array(256);
  for (const v of values) count[v]++;
  let sum = 0;
  for (let i = 0; i < 256; i++) sum += i * count[i];
  let below = 0, sumBelow = 0, best = 0, at = 128;
  for (let i = 0; i < 256; i++) {
    below += count[i];
    const above = values.length - below;
    if (!below || !above) continue;
    sumBelow += i * count[i];
    const d = sumBelow / below - (sum - sumBelow) / above;
    const between = below * above * d * d;
    if (between > best) { best = between; at = i; }
  }
  return at;
}

/** The sheet's corners, or null when nothing in the picture looks like one. */
export function findPaper({ data, width: w, height: h }: ImageData): Quad | null {
  // Paleness: bright, and the less colour the better. Averaged over 3 x 3 pixels, so print and grain count less.
  const raw = new Float32Array(w * h);
  for (let i = 0; i < raw.length; i++) {
    const r = data[4 * i], g = data[4 * i + 1], b = data[4 * i + 2];
    const max = Math.max(r, g, b);
    raw[i] = Math.max(0, max - 1.2 * (max - Math.min(r, g, b)));
  }
  const pale = new Uint8Array(w * h);
  for (let y = 0; y < h; y++) for (let x = 0; x < w; x++) {
    let s = 0, n = 0;
    for (let v = Math.max(0, y - 1); v <= Math.min(h - 1, y + 1); v++) for (let u = Math.max(0, x - 1); u <= Math.min(w - 1, x + 1); u++) { s += raw[v * w + u]; n++; }
    pale[y * w + x] = s / n;
  }

  // The largest connected pale patch.
  const level = split(pale);
  const seen = new Uint8Array(w * h);
  const stack = new Int32Array(w * h);
  let best: number[] = [];
  for (let start = 0; start < pale.length; start++) {
    if (seen[start] || pale[start] <= level) continue;
    const patch: number[] = [];
    let top = 0;
    stack[top++] = start;
    seen[start] = 1;
    while (top) {
      const i = stack[--top];
      patch.push(i);
      const x = i % w;
      for (const j of [x > 0 ? i - 1 : -1, x < w - 1 ? i + 1 : -1, i - w, i + w])
        if (j >= 0 && j < pale.length && !seen[j] && pale[j] > level) { seen[j] = 1; stack[top++] = j; }
    }
    if (patch.length > best.length) best = patch;
  }
  if (best.length < 0.05 * w * h || best.length > 0.92 * w * h) return null;

  // Its outline, reduced to four corners by dropping the corner that matters least, again and again.
  const corners = hull(best.map((i) => ({ x: i % w, y: Math.floor(i / w) })));
  while (corners.length > 4) {
    let least = Infinity, at = 0;
    corners.forEach((c, i) => {
      const a = Math.abs(cross(corners[(i + corners.length - 1) % corners.length], c, corners[(i + 1) % corners.length]));
      if (a < least) { least = a; at = i; }
    });
    corners.splice(at, 1);
  }
  // A sheet fills its four corners; a lamp's glow or a hand doesn't. Print leaves small holes.
  // Nearly the whole picture is a white table, or a sheet with nothing around it: there is nothing to cut.
  if (corners.length < 4 || best.length < 0.72 * area(corners) || area(corners) > 0.9 * w * h) return null;
  const side = (i: number) => Math.hypot(corners[i].x - corners[(i + 1) % 4].x, corners[i].y - corners[(i + 1) % 4].y);
  if (Math.min(side(0), side(1), side(2), side(3)) < 0.06 * Math.max(w, h)) return null;
  return corners.map((c) => ({ x: (c.x + 0.5) / w, y: (c.y + 0.5) / h })) as Quad;
}

/** How far the corners moved between two looks, as a share of the picture. */
export function moved(a: Quad, b: Quad): number {
  let least = Infinity;
  for (let turn = 0; turn < 4; turn++) least = Math.min(least, Math.max(...a.map((p, i) => Math.hypot(p.x - b[(i + turn) % 4].x, p.y - b[(i + turn) % 4].y))));
  return least;
}

/** The part of a picture to keep: the sheet with a margin, so a corner that was found a little off isn't cut. */
export function cut(quad: Quad | null, width: number, height: number): { x: number; y: number; width: number; height: number } {
  if (!quad) return { x: 0, y: 0, width, height };
  const margin = 0.03 * Math.max(width, height);
  const xs = quad.map((p) => p.x * width), ys = quad.map((p) => p.y * height);
  const x = Math.max(0, Math.floor(Math.min(...xs) - margin)), y = Math.max(0, Math.floor(Math.min(...ys) - margin));
  return { x, y, width: Math.min(width, Math.ceil(Math.max(...xs) + margin)) - x, height: Math.min(height, Math.ceil(Math.max(...ys) + margin)) - y };
}

/** Sharpness: how much neighbouring pixels differ (variance of the Laplacian). Compare only pictures of the same size. */
export function sharpness({ data, width: w, height: h }: ImageData): number {
  const g = (i: number) => data[4 * i + 1];
  let sum = 0, squares = 0, n = 0;
  for (let y = 1; y < h - 1; y++) for (let x = 1; x < w - 1; x++) {
    const i = y * w + x;
    const d = g(i - 1) + g(i + 1) + g(i - w) + g(i + w) - 4 * g(i);
    sum += d; squares += d * d; n++;
  }
  return n ? squares / n - (sum / n) ** 2 : 0;
}
