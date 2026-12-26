import type { IconName } from "./icons";
import { t } from "./t";

export interface Module { /** As in a plugin's description (src/Ctrack.Plugins/Plugin.cs, Places). */ id: string; name: string; icon: IconName; sections: [path: string, label: string][] }

/** The left menu holds the modules; the top menu holds the sections of the open one. */
export const modules: Module[] = [
  { id: "overview", name: t("Overview"), icon: "overview", sections: [["/", t("Overview")], ["/analytics", t("Analytics")], ["/calendar", t("Calendar")]] },
  { id: "finance", name: t("Finance"), icon: "money", sections: [["/ledger", t("Ledger")], ["/planned", t("Planned")], ["/forecasts", t("Forecasts")], ["/cost-centres", t("Cost centres")], ["/accounts", t("Accounts")]] },
  { id: "receipts", name: t("Receipts"), icon: "receipts", sections: [["/receipts", t("Receipts")]] },
  { id: "inventory", name: t("Inventory"), icon: "inventory", sections: [["/inventory", t("Assets")], ["/consumables", t("Consumables")], ["/shopping", t("Purchase lists")]] },
  { id: "projects", name: t("Projects"), icon: "projects", sections: [["/projects", t("Projects")]] },
  { id: "documents", name: t("Documents"), icon: "documents", sections: [["/documents", t("All documents")], ["/documents/expiring", t("Expiring")], ["/documents/receipts", t("Receipts")], ["/documents/bin", t("Bin")]] },
  { id: "communities", name: t("Communities"), icon: "communities", sections: [["/communities", t("Communities")]] },
  { id: "settings", name: t("Settings"), icon: "settings", sections: [["/settings/defaults", t("Defaults")], ["/settings/lists", t("Lists")], ["/settings/plugins", t("Plugins")], ["/settings/ui", t("UI customization")], ["/settings/receipts", t("Agent - OCR")], ["/settings/backups", t("Agent - Backup")], ["/profile", t("Profile and data")]] },
];

/** The pages one can put into the bar at the bottom on a phone, with a name that fits there. A page left out here can't be chosen. */
export interface Place { path: string; name: string; short: string; icon: IconName }
export const places: Place[] = [
  { path: "/", name: t("Overview"), short: t("Overview"), icon: "overview" },
  { path: "/analytics", name: t("Analytics"), short: t("Analytics"), icon: "trend" },
  { path: "/calendar", name: t("Calendar"), short: t("Calendar"), icon: "calendar" },
  { path: "/ledger", name: t("Ledger"), short: t("Ledger"), icon: "money" },
  { path: "/planned", name: t("Planned"), short: t("Planned"), icon: "clock" },
  { path: "/forecasts", name: t("Forecasts"), short: t("Forecasts"), icon: "trend" },
  { path: "/cost-centres", name: t("Cost centres"), short: t("Costs"), icon: "trend" },
  { path: "/accounts", name: t("Accounts"), short: t("Accounts"), icon: "wallet" },
  { path: "/receipts", name: t("Receipts"), short: t("Receipts#short"), icon: "receipts" },
  { path: "/shopping", name: t("Purchase lists"), short: t("Lists"), icon: "list" },
  { path: "/consumables", name: t("Consumables"), short: t("Stock"), icon: "food" },
  { path: "/inventory", name: t("Assets"), short: t("Assets"), icon: "inventory" },
  { path: "/projects", name: t("Projects"), short: t("Projects"), icon: "projects" },
  { path: "/documents", name: t("Documents"), short: t("Documents"), icon: "documents" },
  { path: "/communities", name: t("Communities"), short: t("Community"), icon: "communities" },
];
export const usualBar = ["/", "/ledger", "/receipts", "/inventory"];

export const placeOf = (path: string) => places.find((p) => p.path === path);
/** Four places: the person's, or the usual ones if something about them isn't right, like a page that is gone. */
export const barOf = (own: string[] | null | undefined): string[] => (own?.length === 4 && new Set(own).size === 4 && own.every(placeOf) ? own : usualBar);

const leadsTo = (path: string, pathname: string) => (path === "/" ? pathname === "/" : pathname === path || pathname.startsWith(`${path}/`));
export const moduleOf = (pathname: string, all = modules) => all.find((m) => m.sections.some(([path]) => leadsTo(path, pathname)));
/** The most exact page the address belongs to. */
export const sectionOf = (pathname: string) => modules.flatMap((m) => m.sections.map(([path]) => path)).filter((p) => leadsTo(p, pathname)).sort((a, b) => b.length - a.length)[0];
