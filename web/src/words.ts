import { t } from "./t";

/** Words that are stored or sent as they are, in the language of whoever reads them. */
const words: Record<string, string> = {
  owner: t("owner"), admin: t("admin"), manager: t("manager"), contributor: t("contributor"), member: t("member"), viewer: t("viewer"),
  checking: t("checking"), savings: t("savings"), cash: t("cash"), credit: t("credit"), investment: t("investment"), loan: t("loan"),
  pending: t("pending"), reading: t("reading"), read: t("read"), failed: t("failed"), applied: t("applied"),
  sold: t("sold"), disposed: t("disposed"), lost: t("lost"), active: t("active"), pcs: t("pcs"),
  bank: t("bank"), receipt: t("receipt"), import: t("import"),
};
export const word = (stored: string | null | undefined): string => (stored ? words[stored] ?? stored : "");
