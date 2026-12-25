import { ApiError, api } from "./api";
import { findBill, type Bill } from "./bill";
import { t } from "./t";

/** One photo or PDF on its way to the reader. */
export interface Upload { name: string; state: "waiting" | "sending" | "sent" | "bill" | "failed"; error?: string }

/** Sends one receipt; the answer says who reads it. */
export async function sendReceipt(file: File): Promise<{ id: string; reader: string }> {
  const form = new FormData();
  form.append("file", file);
  return api.post<{ id: string; reader: string }>("/api/receipts/scans", form);
}

/**
 * Sends several receipts one after another, so a phone doesn't push them all at once, and reports after each step.
 * One bad file doesn't stop the rest. Full storage or too many uploads does: the others would fail the same way.
 * Payment slips are read on this device and not sent: they come back as bills.
 */
export async function sendReceipts(files: File[], report: (uploads: Upload[]) => void): Promise<{ sent: { id: string; reader: string }[]; bills: Bill[] }> {
  const uploads: Upload[] = files.map((f) => ({ name: f.name, state: "waiting" }));
  const sent: { id: string; reader: string }[] = [];
  const bills: Bill[] = [];
  const set = (i: number, u: Partial<Upload>) => { uploads[i] = { ...uploads[i], ...u }; report([...uploads]); };
  for (let i = 0; i < files.length; i++) {
    set(i, { state: "sending" });
    try {
      const bill = await findBill(files[i]);
      if (bill) {
        bills.push(bill);
        set(i, { state: "bill" });
        continue;
      }
      sent.push(await sendReceipt(files[i]));
      set(i, { state: "sent" });
    } catch (e) {
      const status = e instanceof ApiError ? e.status : 0;
      const error = status === 429 ? t("Too many uploads in the last hour. Try again later.") : e instanceof Error ? e.message : String(e);
      set(i, { state: "failed", error });
      if (status === 413 || status === 429) {
        for (let j = i + 1; j < files.length; j++) set(j, { state: "failed", error: t("Not sent") });
        break;
      }
    }
  }
  return { sent, bills };
}
