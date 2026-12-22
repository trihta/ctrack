// Slovenian payment slips (UPN QR): the QR code holds the whole order, so nothing has to be read by a model.
// Standard: "Tehnični standard UPN QR" of the Slovenian banks' association (ZBS), chapter 5.

export interface Bill {
  recipient: string; amountMinor: number | null; purpose: string;
  dueOn: string | null; payOn: string | null; iban: string; reference: string;
}

const isoDate = (s: string): string | null => {
  const m = /^(\d{2})\.(\d{2})\.(\d{4})$/.exec(s);
  if (!m) return null;
  const iso = `${m[3]}-${m[2]}-${m[1]}`;
  const d = new Date(iso + "T00:00:00Z");
  return !isNaN(d.getTime()) && d.toISOString().slice(0, 10) === iso ? iso : null;
};

/** The order in a UPN QR code, or null when it is something else or its control sum is wrong. */
export function parseUpn(bytes: Uint8Array): Bill | null {
  // Twenty fields, each ending with a line feed, in ISO 8859-2. The lengths in the control sum are bytes.
  const text = new TextDecoder("iso-8859-2").decode(bytes);
  const f = text.split("\n");
  if (f.length < 20 || f[0] !== "UPNQR") return null;
  const sum = f.slice(0, 19).reduce((n, field) => n + field.length + 1, 0); // one character is one byte here
  if (parseInt(f[19], 10) !== sum) return null;
  if (!f[16] || !/^[A-Z]{2}\d{2}[A-Z0-9]{8,30}$/.test(f[14]) || !/^\d{1,14}$/.test(f[8])) return null;
  return {
    recipient: f[16].trim(), amountMinor: parseInt(f[8], 10) || null, purpose: f[12].trim(),
    dueOn: isoDate(f[13]), payOn: isoDate(f[9]), iban: f[14], reference: f[15],
  };
}

/** Looks for a payment slip's QR code in a photo, on this device. Null when there is none (a receipt, a PDF). */
export async function findBill(file: File): Promise<Bill | null> {
  return /^image\/(jpeg|png)$/.test(file.type) ? findBillIn(file) : null;
}

/** The same for a picture from the camera. */
export async function findBillIn(picture: Blob | ImageData): Promise<Bill | null> {
  try {
    // Loaded only when a picture is looked at: the reader is about 1 MB.
    const [{ prepareZXingModule, readBarcodes }, wasm] = await Promise.all([import("zxing-wasm/reader"), import("zxing-wasm/reader/zxing_reader.wasm?url")]);
    prepareZXingModule({ overrides: { locateFile: () => wasm.default } }); // from this server, not from a CDN
    const codes = await readBarcodes(picture, { formats: ["QRCode"], tryHarder: true, maxNumberOfSymbols: 4 });
    for (const code of codes) {
      const bill = code.isValid ? parseUpn(code.bytes) : null;
      if (bill) return bill;
    }
  } catch {
    /* not readable here: treat it like any receipt */
  }
  return null;
}
