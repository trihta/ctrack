const browserLocale = typeof navigator !== "undefined" ? navigator.language : "sl-SI";
let locale = browserLocale;
let defaultCurrency = "EUR";

/** The user's choices from Settings > Defaults. Called before anything is drawn. */
export function setFormats(chosenLocale: string | null | undefined, currency: string | undefined): void {
  locale = chosenLocale ?? browserLocale;
  defaultCurrency = currency ?? "EUR";
}

export function money(minor: number | null | undefined, currency = defaultCurrency): string {
  if (minor === null || minor === undefined) return "—";
  return new Intl.NumberFormat(locale, { style: "currency", currency, useGrouping: "always" }).format(minor / 100);
}

/** "12,34" or "12.34" or "1.234,56" → 1234 (minor units); null if not a number. */
export function parseMoney(text: string): number | null {
  let s = text.replace(/[€\s]/g, "").replace(/EUR/i, "");
  if (s.includes(",") && s.includes(".")) s = s.replace(/\./g, "");
  s = s.replace(",", ".");
  if (!/^-?\d+(\.\d{0,2})?$/.test(s)) return null;
  return Math.round(parseFloat(s) * 100);
}

export function minorToInput(minor: number | null | undefined): string {
  return minor === null || minor === undefined ? "" : (minor / 100).toFixed(2).replace(".", (1.5).toLocaleString(locale).includes(",") ? "," : ".");
}

/** A quantity for an input: "2,5" where that is how it is written. */
export function decimal(n: number | null): string {
  return n === null ? "" : n.toLocaleString(locale, { useGrouping: false, maximumFractionDigits: 3 });
}

export function date(iso: string | null | undefined): string {
  if (!iso) return "—";
  const d = new Date(iso.length === 10 ? iso + "T00:00:00" : iso);
  return d.toLocaleDateString(locale, { day: "numeric", month: "short", year: d.getFullYear() === new Date().getFullYear() ? undefined : "numeric" });
}

export function dateTime(iso: string | null | undefined): string {
  if (!iso) return "—";
  return new Date(iso).toLocaleString(locale, { day: "numeric", month: "short", hour: "2-digit", minute: "2-digit" });
}

export function ago(iso: string | null | undefined): string {
  if (!iso) return "never";
  const s = Math.round((Date.now() - new Date(iso).getTime()) / 1000);
  if (s < 60) return `${s}s ago`;
  if (s < 3600) return `${Math.round(s / 60)} min ago`;
  if (s < 86400) return `${Math.round(s / 3600)} h ago`;
  return `${Math.round(s / 86400)} days ago`;
}

export function today(): string {
  const d = new Date();
  return `${d.getFullYear()}-${String(d.getMonth() + 1).padStart(2, "0")}-${String(d.getDate()).padStart(2, "0")}`;
}

export function thisMonth(): string {
  return today().slice(0, 7);
}

const iso = (d: Date) => `${d.getFullYear()}-${String(d.getMonth() + 1).padStart(2, "0")}-${String(d.getDate()).padStart(2, "0")}`;

export function addDays(day: string, by: number): string {
  const [y, m, d] = day.split("-").map(Number);
  return iso(new Date(y, m - 1, d + by));
}

/** The same day some months later, or the month's last day when it is shorter. */
export function addMonths(day: string, by: number): string {
  const [y, m, d] = day.split("-").map(Number);
  return iso(new Date(y, m - 1 + by, Math.min(d, new Date(y, m + by, 0).getDate())));
}

/** "2026-12" moved by a number of months. */
export function shiftMonth(ym: string, by: number): string {
  const [y, m] = ym.split("-").map(Number);
  const d = new Date(y, m - 1 + by, 1);
  return `${d.getFullYear()}-${String(d.getMonth() + 1).padStart(2, "0")}`;
}

export function monthName(ym: string): string {
  const [y, m] = ym.split("-").map(Number);
  return new Date(y, m - 1, 1).toLocaleDateString(locale, { month: "short" });
}

export function monthYear(ym: string): string {
  const [y, m] = ym.split("-").map(Number);
  return new Date(y, m - 1, 1).toLocaleDateString(locale, { month: "long", year: "numeric" });
}

/** Why a date read from a receipt deserves a second look; null when it looks normal. */
export function receiptDateWarning(read: string | null | undefined, chosen: string): string | null {
  const days = Math.round((new Date(today() + "T00:00:00").getTime() - new Date(chosen + "T00:00:00").getTime()) / 86_400_000);
  if (days < 0) return "This date is in the future. Check it against the photo.";
  if (days > 31) return `This date is ${days} days ago, so the entry goes into ${monthYear(chosen.slice(0, 7))}. Check it against the photo.`;
  if (!read) return "No date could be read, so today is filled in. Check it against the photo.";
  return null;
}

export const visibilityLabel: Record<string, string> = {
  account: "Everyone on account",
  amount_only: "Amount only",
  custom: "Chosen people",
};
