import type { IconName } from "./icons";

export interface Module { name: string; icon: IconName; sections: [path: string, label: string][] }

/** The left menu holds the modules; the top menu holds the sections of the open one. */
export const modules: Module[] = [
  { name: "Overview", icon: "overview", sections: [["/", "Overview"]] },
  { name: "Finance", icon: "money", sections: [["/ledger", "Ledger"], ["/planned", "Planned"], ["/forecasts", "Forecasts"], ["/accounts", "Accounts"]] },
  { name: "Receipts", icon: "receipts", sections: [["/receipts", "Receipts"]] },
  { name: "Inventory", icon: "inventory", sections: [["/inventory", "Assets"], ["/consumables", "Consumables"], ["/shopping", "Purchase lists"]] },
  { name: "Projects", icon: "projects", sections: [["/projects", "Projects"]] },
  { name: "Documents", icon: "documents", sections: [["/documents", "All documents"], ["/documents/expiring", "Expiring"], ["/documents/receipts", "Receipts"], ["/documents/bin", "Bin"]] },
  { name: "Communities", icon: "communities", sections: [["/communities", "Communities"]] },
  { name: "Settings", icon: "settings", sections: [["/settings/defaults", "Defaults"], ["/settings/lists", "Lists"], ["/settings/ui", "UI customization"], ["/settings/receipts", "Agent - OCR"], ["/settings/backups", "Agent - Backup"]] },
];

/** The pages one can put into the bar at the bottom on a phone, with a name that fits there. A page left out here can't be chosen. */
export interface Place { path: string; name: string; short: string; icon: IconName }
export const places: Place[] = [
  { path: "/", name: "Overview", short: "Overview", icon: "overview" },
  { path: "/ledger", name: "Ledger", short: "Ledger", icon: "money" },
  { path: "/planned", name: "Planned", short: "Planned", icon: "calendar" },
  { path: "/forecasts", name: "Forecasts", short: "Forecasts", icon: "trend" },
  { path: "/accounts", name: "Accounts", short: "Accounts", icon: "wallet" },
  { path: "/receipts", name: "Receipts", short: "Receipts", icon: "receipts" },
  { path: "/shopping", name: "Purchase lists", short: "Lists", icon: "list" },
  { path: "/consumables", name: "Consumables", short: "Stock", icon: "food" },
  { path: "/inventory", name: "Assets", short: "Assets", icon: "inventory" },
  { path: "/projects", name: "Projects", short: "Projects", icon: "projects" },
  { path: "/documents", name: "Documents", short: "Documents", icon: "documents" },
  { path: "/communities", name: "Communities", short: "Community", icon: "communities" },
];
export const usualBar = ["/", "/ledger", "/receipts", "/inventory"];

export const placeOf = (path: string) => places.find((p) => p.path === path);
/** Four places: the person's, or the usual ones if something about them isn't right, like a page that is gone. */
export const barOf = (own: string[] | null | undefined): string[] => (own?.length === 4 && new Set(own).size === 4 && own.every(placeOf) ? own : usualBar);

const leadsTo = (path: string, pathname: string) => (path === "/" ? pathname === "/" : pathname === path || pathname.startsWith(`${path}/`));
export const moduleOf = (pathname: string) => modules.find((m) => m.sections.some(([path]) => leadsTo(path, pathname)));
/** The most exact page the address belongs to. */
export const sectionOf = (pathname: string) => modules.flatMap((m) => m.sections.map(([path]) => path)).filter((p) => leadsTo(p, pathname)).sort((a, b) => b.length - a.length)[0];
