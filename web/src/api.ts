import { t, told } from "./t";
// Thin client for the ctrack API. Same origin, cookie session; every write carries the CSRF header.

export class ApiError extends Error {
  constructor(public status: number, message: string) {
    super(message);
  }
}

/** For answers that say nothing themselves. The browser has no words for a status either: HTTP/2 doesn't send any. */
const plain: Record<number, string> = {
  401: t("You are signed out. Sign in again."), 403: t("You do not have permission for this action."), 404: t("Not found. The record may have been deleted."),
  413: t("The file is too large."), 429: t("Too many requests. Try again in one minute."),
};
const noText = (status: number) => plain[status] ?? (status >= 500 ? t("The server is temporarily unavailable. Try again shortly.") : t("The action failed ({0}).", status));

async function request<T>(method: string, url: string, body?: unknown, extra?: Record<string, string>, onHeaders?: (h: Headers) => void, blob?: boolean): Promise<T> {
  const headers: Record<string, string> = { ...extra };
  let payload: BodyInit | undefined;
  if (method !== "GET") headers["X-Ctrack-Csrf"] = "1";
  const zone = Intl.DateTimeFormat().resolvedOptions().timeZone; // what "today" is
  if (zone) headers["X-Time-Zone"] = zone;
  if (body instanceof FormData || body instanceof Blob) payload = body;
  else if (body !== undefined) {
    headers["Content-Type"] = "application/json";
    payload = JSON.stringify(body);
  }
  const res = await fetch(url, { method, headers, body: payload, credentials: "same-origin" });
  if (!res.ok) {
    let message = await res.text();
    try {
      const problem = JSON.parse(message);
      message = typeof problem === "string" ? problem : problem.detail ?? problem.title ?? message;
    } catch {
      /* plain text */
    }
    throw new ApiError(res.status, message ? told(message) : noText(res.status));
  }
  onHeaders?.(res.headers);
  if (blob) return (await res.blob()) as T;
  if (res.status === 204) return undefined as T;
  const type = res.headers.get("content-type") ?? "";
  return (type.includes("json") ? await res.json() : await res.text()) as T;
}

export const api = {
  get: <T>(url: string) => request<T>("GET", url),
  post: <T = unknown>(url: string, body: unknown = {}) => request<T>("POST", url, body),
  /** Words inside documents. Complete is false when there is more text than one search looks at. */
  searchDocuments: async (text: string) => {
    let complete = true;
    const found = await request<{ id: string; around: string }[]>("POST", "/api/documents/search", { text }, undefined, (h) => { complete = !h.has("X-Search-Incomplete"); });
    return { found, complete };
  },
  /** A part of a long list, and how many rows there are in all. */
  page: async <T>(url: string) => {
    let total: number | null = null;
    const rows = await request<T[]>("GET", url, undefined, undefined, (h) => { total = h.has("X-Total-Count") ? Number(h.get("X-Total-Count")) : null; });
    return { rows, total: total ?? rows.length };
  },
  put: <T = unknown>(url: string, body: unknown) => request<T>("PUT", url, body),
  /** One file as the whole body. Its name goes in a header, because addresses end up in logs. */
  upload: <T = unknown>(url: string, file: File, baseVersion?: string) =>
    request<T>("POST", url, file, { "X-File-Name": encodeURIComponent(file.name), ...(baseVersion && { "X-Base-Version": baseVersion }) }),
  /** A file to import, with what the person chose about it. Nothing is saved by this. */
  read: <T>(url: string, file: File, options: object) => request<T>("POST", url, file, { "X-Import": encodeURIComponent(JSON.stringify(options)) }),
  /** A file made by the server, handed to the browser's downloads. */
  download: async (url: string, body: unknown) => {
    let name = "ctrack";
    const file = await request<Blob>("POST", url, body, undefined, (h) => { name = /filename="?([^";]+)/.exec(h.get("Content-Disposition") ?? "")?.[1] ?? name; }, true);
    const link = Object.assign(document.createElement("a"), { href: URL.createObjectURL(file), download: name });
    link.click();
    setTimeout(() => URL.revokeObjectURL(link.href), 60_000);
  },
  del: <T = unknown>(url: string) => request<T>("DELETE", url),
};

// ---------- types (as the API returns them) ----------
export type Visibility = "account" | "amount_only" | "custom";

export interface Me { id: string; name: string; email: string; /** On a demo server: when this account is deleted. */ demoEndsAt: string | null }
export interface Account extends Home {
  id: string; name: string; kind: string; type: string; currency: string; parentId: string | null;
  role: string; defaultVisibility: Visibility; balanceMinor: number; communityRole: string; openingMinor: number;
  /** balanceMinor is today's; this one is with the entries dated ahead, null when there are none. */ laterMinor: number | null;
  /** Its payments come by themselves, such as from a bank, through one's own connection or somebody else's. */ source: "mine" | "other" | null; archived: boolean;
}
export interface EntryDetails { categoryId: string | null; payee: string | null; note: string | null; tags: string[]; cardId: string | null }
export interface Entry {
  id: string; kind: "expense" | "income" | "transfer"; occurredOn: string; amountMinor: number | null; currency: string;
  accountId: string; toAccountId: string | null; createdBy: string; visibility: Visibility; source: string;
  details: EntryDetails | null;
  /** Transfers between currencies: what arrived, in the other account's currency. */
  toAmountMinor: number | null;
  /** Income that lowers the spending. */ refund: boolean;
  /** Half of a loan's instalment: deleting it deletes the other half too. */ loanPart: boolean;
  /** Which state this is; an edit says it. Null: somebody else's. */ changedAt: string | null;
}
export interface RecentEntry {
  id: string; kind: string; occurredOn: string; amountMinor: number | null; currency: string; accountId: string;
  accountName: string; visibility: Visibility; source: string; createdByName: string; hasDetails: boolean;
  payee: string | null; category: string | null;
}
/** Whose a record is: mine, someone's who shares it, or the community's own. */
export interface Home { communityId: string | null; communityOwned: boolean; mine: boolean }
export interface Category extends Home { id: string; name: string; kind: "expense" | "income"; group: string; monthlyBudgetMinor: number | null; archived: boolean }
export interface Payee extends Home { id: string; name: string; defaultCategoryId: string | null; defaultItemId: string | null; sharedAccountId: string | null; }
export interface CashflowMonth { month: string; incomeMinor: number; expenseMinor: number; converted: boolean; leftOut: string[]; oldRates: string[] }
export interface Networth { currency: string; accountsMinor: number; liquidMinor: number; assetsMinor: number; netWorthMinor: number; others: { currency: string; netWorthMinor: number; liquidMinor: number; assetsMinor: number }[];
  /** Included in the totals, at the rate of that day. old: the currency has had no new rate for a while. */
  converted: { currency: string; netWorthMinor: number; rateOn: string; old: boolean }[] }

export interface Member { userId: string; name: string; email: string; role: string }
export interface Community { id: string; name: string; myRole: string; members: Member[] }
export interface Invitation { id: string; communityId: string; communityName: string; role: string; invitedBy: string; expiresAt: string }

export interface Item extends Home {
  id: string; name: string; category: string; status: string; parentId: string | null;
  purchasedOn: string | null; purchaseMinor: number | null; currency: string; warrantyUntil: string | null;
  valueMinor: number | null; monthlyCostMinor: number; totalCostMinor: number; leftOut: string[];
}
export interface ItemDetail {
  item: Item & { valuation: string; usefulLifeMonths: number | null; serial: string | null; notes: string | null; residualMinor: number; yearlyChange: number | null; currentValueMinor: number | null; valueAsOf: string | null;
    sharedAccountId: string | null; locationId: string | null; purchaseEntryId: string | null; loanAccountId: string | null; canEdit: boolean; canDelete: boolean; soldOn: string | null; soldMinor: number | null };
  costs: { purchaseMinor: number; attachedMinor: number; attached12mMinor: number; monthlyMinor: number; soldMinor: number; totalCostMinor: number; valueMinor: number | null; leftOut: string[]; oldRates: string[];
    /** monthlyMinor is these two together. */ lostMonthlyMinor: number; otherMonthlyMinor: number; gainedMinor: number };
  children: { id: string; name: string; status: string }[];
  recurring: Recurring[];
  loans: { accountId: string; name: string; currency: string; owedMinor: number; interestPaidMinor: number }[];
  /** The value less what is owed; null without a loan or a rate. */ yoursMinor: number | null;
}
/** What was paid for an asset or a part of it, as the person may see it. */
export interface AttachedCost { entryId: string; occurredOn: string; amountMinor: number; currency: string; payee: string | null; category: string | null; item: string; itemId: string;
    /** Already counted through the price, or the sale, typed on the asset. */ isPurchase: boolean; isSale: boolean; canBePurchase: boolean }
export interface LoanDetail {
  loan: { id: string; name: string; currency: string; owedMinor: number; canEdit: boolean; hasTerms: boolean; kind: "annuity" | "principal" | null; payAccountId: string | null; categoryId: string | null; itemId: string | null; itemName: string | null };
  plan: { dueOn: string; rate: number; interestMinor: number; principalMinor: number; instalmentMinor: number; leftMinor: number }[];
  rates: { from: string; rate: number }[];
  /** paidMinor and interestMinor in the currency of the account it was paid from. hidden: that account isn't shared with the person. */
  payments: { dueOn: string; paidOn: string; principalMinor: number | null; paidCurrency: string; paidMinor: number; interestMinor: number | null; interestInLoanMinor: number; hidden: boolean; mine: boolean }[];
}
export interface LoanPreview { months: number | null; instalmentMinor: number; lastDue: string | null; interestMinor: number; note: string | null }
export interface Recurring {
  id: string; name: string; kind: string; intervalUnit: string; intervalCount: number; nextDue: string;
  daysLeft?: number; expectedMinor: number | null; currency?: string; itemName?: string | null; productName?: string | null;
}
export interface Planned extends Home {
  id: string; name: string; nextDue: string; daysLeft: number; expectedMinor: number | null; currency: string; forProject: boolean;
  intervalUnit: "day" | "week" | "month" | "year" | null; intervalCount: number; categoryId: string | null;
  /** The day of the month it returns to after a shorter one. */ dueDay: number;
  /** What one of its currency is in the person's own, at the newest rate; null without one. */ rate: number | null; /** That rate is more than ten days old. */ oldRate: boolean;
  /** Only on a loan's instalment, whose amounts are not all the same: the next year's. */ series?: { on: string; minor: number }[]; interestMinor?: number;
  accountId: string | null; toAccountId: string | null;
  note: string | null; iban: string | null; reference: string | null; itemId: string | null; itemName: string | null; canEdit: boolean;
}
export interface Location extends Home { id: string; name: string; typeId: string | null; type: string | null; }
export interface LocationType extends Home { id: string; name: string; }
export interface Product extends Home {
  id: string; name: string; brand: string | null; category: string; isFood: boolean; unit: string; trackMode: "stock" | "spending";
  minQty: number | null; keepsOpenedDays: number | null; barcode: string | null; sharedAccountId: string | null;
  defaultLocationId: string | null; archived: boolean; onHand: number; low: boolean;
}
export interface Batch {
  id: string; productId: string; productName: string; unit: string; isFood: boolean; qtyLeft: number; bestBefore: string | null;
  daysLeft: number | null; openedOn: string | null; location: string | null; purchasedOn: string; store: string | null;
}
export interface Project extends Home {
  id: string; name: string; note: string | null; currency: string; budgetMinor: number | null; reservePercent: number; startsOn: string | null; endsOn: string | null;
  status: "planning" | "active" | "done"; canEdit: boolean; canDelete: boolean;
  chosenMinor: number; lowMinor: number; highMinor: number; decidedMinor: number; boughtMinor: number; withReserveMinor: number; /** Spent already, or decided on. */ committedMinor: number; /** Up to today; aheadMinor is dated ahead. */ spentMinor: number; aheadMinor: number; forecastMinor: number; lines: number; unpriced: number; /** Payments without an exchange rate, which no total contains. */ unrated: number;
}
export interface Offer { id: string; name: string; unitPriceMinor: number; currency: string; /** One unit in the project's currency, not rounded; null: no exchange rate. */ inProjectMinor: number | null; link: string | null; note: string | null; chosen: boolean }
export interface ProjectLine {
  id: string; sectionId: string; text: string; qty: number; unit: string | null; unitPriceMinor: number | null; /** Of its own price. */ currency: string; /** It has a price that can't be converted. */ noRate: boolean; contact: string | null; link: string | null; note: string | null;
  state: "idea" | "decided" | "bought"; totalMinor: number | null; lowMinor: number | null; highMinor: number | null; spentMinor: number; aheadMinor: number; unrated: number; offers: Offer[];
  planned: { id: string; nextDue: string; minor: number | null }[]; toBuy: { list: string; done: boolean }[];
}
export interface ProjectDetail { project: Project; sections: { id: string; name: string }[]; lines: ProjectLine[]; spending: ProjectSpending[];
  /** The purchase list a line of this project went to last. */ lastList: { id: string | null; name: string } | null }
/** Money spent on a project; what came back is negative. Others' details may be hidden. */
export interface ProjectSpending {
  entryId: string; lineId: string | null; occurredOn: string; /** In the project's currency; null: no exchange rate. */ minor: number | null; originalMinor: number; currency: string; recordedBy: string; mine: boolean;
  contact: string | null; category: string | null; account: string | null; detailsHidden: boolean;
}
export interface ShoppingList extends Home { id: string; name: string; canEdit: boolean; canDelete: boolean }
export interface ShoppingItem extends Home {
  id: string; listId: string | null; done: boolean; canEdit: boolean; text: string; note: string | null; qty: number | null; source: string; productId: string | null; addedBy: string | null;
  unit: string | null; cheapestStore: string | null; cheapestPricePerBaseMinor: number | null;
}
export interface ScanLine { text: string; qty: number; totalMinor: number }
export interface ScanResult { store: string | null; purchasedOn: string | null; totalMinor: number | null; currency: string | null; lines: ScanLine[] }
export interface Scan {
  id: string; status: "pending" | "reading" | "read" | "failed" | "applied"; reader?: string | null; result?: ScanResult | null;
  contentType?: string; error: string | null; entryId?: string | null; receiptId: string | null; createdAt: string; store?: string | null; totalMinor?: number | null; currency?: string | null;
  imagePurgedAt?: string | null; documentId?: string | null;
}
export interface AppliedLine { id: number; lineNo: number; text: string; qty: number; totalMinor: number; productId: string | null; productName: string | null; matched: boolean;
  unit: string | null; packQty: number | null; /** The size of a pack the text names, per unit. */ packs: Record<string, number | null> }

export interface AgentStatus {
  state: string; version: string; os: string; arch: string; cpuCount: number; memoryTotalMb: number; model: string;
  threads: number; contextSize: number; maxImageSide: number; uptimeSeconds: number; read: number; failed: number;
  lastSeconds: number | null; lastError: string | null;
}
export interface AgentSettings { pollSeconds?: number | null; maxImageSide?: number | null; threads?: number | null; contextSize?: number | null; paused?: boolean | null }
export interface Agent {
  id: string; name: string; mine: boolean; owner: string; communityId: string | null; createdAt: string; lastSeenAt: string | null;
  version: string | null; revokedAt: string | null; settings: AgentSettings; settingsVersion: number; status: AgentStatus | null;
  lastHeartbeatAt: string | null; online: boolean | null; fit: Fit | null;
  stats: { pending: number; reading: number; read24h: number; failed24h: number; read7d: number; failed7d: number; avgSeconds7d: number | null; lastReadAt: string | null };
}
/** Whether a program on someone's computer fits this server. hint says what to do, for "needed" and "available". */
export interface Fit { build: string; state: "ok" | "available" | "needed" | "unknown"; hint: string | null; link: string }
/** A program on the user's computer that saves copies of their data there. */
export interface Backup {
  id: string; name: string; createdAt: string; folder: string | null; every: "day" | "week" | "month"; weekday: number; monthDay: number; at: string;
  keepLast: number; keepMonths: number; paused: boolean; requestedAt: string | null; version: string | null; fit: Fit | null; lastHeartbeatAt: string | null; online: boolean;
  revokedAt: string | null; lastGoodAt: string | null; lastGoodBytes: number | null; missingFiles: number; copies: number | null; late: boolean;
  runs: { at: string; bytes: number | null; error: BackupError | null }[];
}
export type BackupError = "folder" | "space" | "network" | "checksum" | "server" | "other";
export type RecordLink = "account" | "entry" | "planned" | "item" | "project" | "project-line" | "offer";
export interface DocumentLink { id: string; kind: RecordLink; recordId: string; name: string; /** Of a project, its line or an offer. */ projectId: string | null; on: string | null }
/** A file with what is known about it; the version shown is its newest. */
export interface Doc extends Home {
  id: string; title: string; type: string | null; party: string | null; note: string | null; tags: string[];
  validFrom: string | null; validUntil: string | null; noticeDays: number | null; actBy: string | null;
  createdAt: string; changedAt: string; deletedAt: string | null; canEdit: boolean; canDelete: boolean;
  versionId: string; versionNo: number; fileName: string; contentType: string; bytes: number; links: DocumentLink[];
  /** receipt: the kept photo of a receipt; they have a list of their own. */
  source: "user" | "receipt";
  /** Nobody has looked for text in this file yet. */
  textMissing: boolean;
}
export interface DocVersion { id: string; no: number; fileName: string; contentType: string; bytes: number; createdAt: string; addedBy: string | null }
/** closed: why nothing can be stored now. "key": the server has no key for files; "backup": no backup holds them yet. */
export interface DocStatus { maxFileBytes: number; quotaBytes: number; usedBytes: number; closed: "key" | "backup" | null }
export type ForecastKind = "income" | "expense" | "saving";
/** A period split into parts of whole months, with an amount per part and row. */
/** What something costs, whoever paid. It holds no money. */
export interface CostCentre extends Home {
  id: string; name: string; note: string | null; currency: string; archived: boolean; canEdit: boolean; canDelete: boolean; /** Up to today; the year is this month and the 11 before. */ monthMinor: number; previousMinor: number; yearMinor: number;
}
export interface Forecast extends Home {
  id: string; name: string; note: string | null; currency: string; start: string; months: number; parts: number; canEdit: boolean; canDelete: boolean;
  incomeMinor: number; expenseMinor: number; savingMinor: number; rows: number;
}
export interface ForecastRow {
  id: string; kind: ForecastKind; categoryId: string | null; group: string | null; accountId: string | null; name: string | null; ofGroup: string | null; amounts: number[];
  /** Its category or account was deleted; the name is what it was called. */ gone: boolean;
  /** Per month, with fractions of a cent when converted: add up first, then round. */ actual: number[] | null;
  /** Savings: the balance before the period and after each month that has begun. */ balances?: number[];
}
export interface ForecastDetail {
  forecast: Forecast; rows: ForecastRow[]; other: { kind: "income" | "expense"; categoryId: string | null; name: string | null; actual: number[] }[];
  hidden: { kind: "income" | "expense"; actual: number[] }[]; accounts: { id: string; name: string }[]; hiddenAccounts: number; leftOut: string[]; oldRates: string[];
}
/** Default settings on one level; null in a user's own means "as the system is set". */
export interface DefaultSettings { defaultCurrency: string | null; defaultVisibility: "by_account" | "account" | "amount_only" | null; ledgerShowsAll: boolean | null; locale: string | null; language: string | null }
/** What applies to the user, and the two levels it comes from. */
export interface Preferences {
  receiptReader: "server" | "agent"; receiptAgentId: string | null; keepReceipts: boolean; defaultCurrency: string; defaultVisibility: "account" | "amount_only" | null;
  defaultAccountId: string | null; defaultCommunityId: string | null; ledgerShowsAll: boolean; locale: string | null; /** Whose choice it is doesn't show here: the server's, when it allows only one. */ language: string;
  own: DefaultSettings; system: DefaultSettings & { languageForced: boolean };
  /** Four pages for the bottom of the screen on a phone; null: the usual ones. */
  phoneBar: string[] | null;
}

// ---------- import and export ----------
export interface ImportField { key: string; title: string; type: "text" | "date" | "money" | "number" | "yesno" | "choice"; required: boolean; words: Record<string, string> | null }
export interface ImportChoice { columns: Record<string, number>; dates: string; decimal: string }
export interface ImportQuestion { kind: "dates" | "decimal"; example: string; answers: [string, string][] }
/** What a file would do. Lists have values by field; the ledger has rows of its own kind. */
export interface ImportPreview<Row> {
  format: string; fields: ImportField[] | null; headings: [string, string][] | null; choice: ImportChoice | null; questions: ImportQuestion[]; layout: string | null; rows: Row[];
  account?: string; guessed?: boolean; statement?: string | null; statements?: { account: string; currency: string | null; rows: number }[] | null;
  balance?: { on: string; statementMinor: number; oursMinor: number } | null;
}
export interface ListRow { n: number; status: "new" | "there" | "problem"; problem: string | null; hint: string | null; values: Record<string, string | number | boolean> }
export interface LedgerRow {
  n: number; status: "new" | "there" | "deleted" | "same" | "other-side" | "problem"; clear: boolean; problem: string | null; hint: string | null; account: string; ref: string; on: string; minor: number;
  payee: string | null; note: string | null; category: string | null; other: string | null; otherMinor: number | null; refund: boolean; tags: string[];
  entry: string | null; entryOn: string | null; entryName: string | null; entryAccount: string | null;
}
export interface PastImport { id: string; list: string; format: string; made: number; linked: number; createdAt: string; undoneAt: string | null; kept: number | null; account: string | null }
