import { Choose } from "../Choose";
import { useQuery } from "@tanstack/react-query";
import { useState } from "react";
import { api, type Account } from "../api";
import { CurrencySelect } from "../CurrencySelect";
import { languages } from "../languages";
import { PageHead } from "../panel";
import { ErrorText, Loading, useAction, useCommunities, useDefaults } from "../ui";
import { t } from "../t";

const formats: [string, string][] = [["sl-SI", t("Slovenian")], ["de-DE", t("German")], ["hr-HR", t("Croatian")], ["it-IT", t("Italian")], ["en-GB", t("English (UK)")], ["en-US", t("English (US)")]];

const sample = (locale?: string) => {
  const number = new Intl.NumberFormat(locale, { minimumFractionDigits: 2, useGrouping: "always" }).format(1234.5);
  return `${number}, ${new Date(2026, 11, 31).toLocaleDateString(locale)}`;
};

/** What new records start with. Each form still lets you choose something else. */
export function Defaults() {
  const accounts = useQuery({ queryKey: ["accounts"], queryFn: () => api.get<Account[]>("/api/accounts") });
  const communities = useCommunities();
  if (accounts.isLoading || communities.isLoading) return <main className="page"><Loading /></main>;
  return <DefaultsForm accounts={accounts.data ?? []} communities={(communities.data ?? []).filter((c) => c.myRole !== "viewer")} />;
}

const visibilities: Record<string, string> = { by_account: t("Set per account"), account: t("All members of the account"), amount_only: t("Amount only") };
const ledgers: Record<string, string> = { one: t("Default account"), all: t("All accounts") };
const languageName = (id: string) => (id === "browser" ? t("Browser setting") : languages[id] ?? id);
const formatName = (id: string) => (id === "browser" ? t("Browser setting") : formats.find(([f]) => f === id)?.[1] ?? id);

function DefaultsForm({ accounts, communities }: { accounts: Account[]; communities: { id: string; name: string }[] }) {
  const { own, system, defaultAccountId, defaultCommunityId, keepReceipts } = useDefaults();
  const [keep, setKeep] = useState(keepReceipts);
  const [currency, setCurrency] = useState(own.defaultCurrency ?? "");
  const [visibility, setVisibility] = useState<string>(own.defaultVisibility ?? "");
  const [account, setAccount] = useState(defaultAccountId ?? "");
  const [community, setCommunity] = useState(defaultCommunityId ?? "");
  const [ledger, setLedger] = useState(own.ledgerShowsAll === null ? "" : own.ledgerShowsAll ? "all" : "one");
  const [locale, setLocale] = useState(own.locale ?? "");
  const [lang, setLang] = useState(own.language ?? "");
  const save = useAction((b: object) => api.put("/api/preferences/defaults", b), [["preferences"], ["networth"], ["cashflow"]]);
  // "Saved" disappears with the next change.
  const change = (set: (v: string) => void) => (v: string) => { save.reset(); set(v); };
  const follow = (what: string | null | undefined) => t("System default ({0})", what);
  const effective = locale || system.locale;

  return (
    <main className="page">
      <PageHead title={t("Default settings")} />
      <p className="muted">{t("These settings apply to your user account only and take precedence over the system defaults defined by the administrator.")}</p>
      <form className="settings" aria-label={t("Default settings")} onSubmit={(e) => {
        e.preventDefault();
        save.mutate({
          defaultCurrency: currency || null, defaultVisibility: visibility || null, defaultAccountId: account || null, defaultCommunityId: community || null,
          ledgerShowsAll: ledger ? ledger === "all" : null, locale: locale || null, keepReceipts: keep, language: lang || null,
        });
      }}>
        <Row id="d-account" title={t("Default account")} text={t("Preselected when recording entries, receipts and bills.")}>
          <Choose id="d-account" value={account} onChange={(e) => change(setAccount)(e.target.value)}>
            <option value="">{t("First available account")}</option>
            {accounts.filter((a) => a.role !== "viewer").map((a) => <option key={a.id} value={a.id}>{a.name}</option>)}
          </Choose>
        </Row>
        <Row id="d-ledger" title={t("Ledger view")} text={t("Accounts displayed when the ledger is opened.")}>
          <Choose id="d-ledger" value={ledger} onChange={(e) => change(setLedger)(e.target.value)}>
            <option value="">{follow(ledgers[system.ledgerShowsAll ? "all" : "one"])}</option>
            {Object.entries(ledgers).map(([k, v]) => <option key={k} value={k}>{v}</option>)}
          </Choose>
        </Row>
        <Row id="d-visibility" title={t("Visibility of entry details")} text={t("Who can view the contact, category and note of new entries in shared accounts.")}>
          <Choose id="d-visibility" value={visibility} onChange={(e) => change(setVisibility)(e.target.value)}>
            <option value="">{follow(visibilities[system.defaultVisibility ?? "by_account"])}</option>
            {Object.entries(visibilities).map(([k, v]) => <option key={k} value={k}>{v}</option>)}
          </Choose>
        </Row>
        <Row id="d-community" title={t("Default ownership")} text={t("Applied to new accounts, planned costs, lists and assets.")}>
          <Choose id="d-community" value={community} onChange={(e) => change(setCommunity)(e.target.value)}>
            <option value="">{t("Private")}</option>
            {communities.map((c) => <option key={c.id} value={c.id}>{t("Shared with {0}", c.name)}</option>)}
          </Choose>
        </Row>
        <Row id="d-keep" title={t("Receipt photos")} text={t("Photos of receipts are deleted 30 days after they were added to the ledger, unless they are kept as documents.")}>
          <select id="d-keep" value={keep ? "keep" : ""} onChange={(e) => { save.reset(); setKeep(e.target.value === "keep"); }}>
            <option value="">{t("Delete after 30 days")}</option>
            <option value="keep">{t("Keep in Documents")}</option>
          </select>
        </Row>
        <Row id="d-currency" title={t("Default currency")} text={t("Applied to new accounts and to totals in the overview. Existing accounts are not affected.")}>
          <CurrencySelect id="d-currency" value={currency} onChange={change(setCurrency)} follow={follow(system.defaultCurrency)} />
        </Row>
        <Row id="d-language" title={t("Language")} text={system.languageForced ? t("The administrator has set one language for all users.") : t("Application language.")}>
          <Choose id="d-language" value={system.languageForced ? "" : lang} disabled={system.languageForced} onChange={(e) => change(setLang)(e.target.value)}>
            <option value="">{follow(languageName(system.language ?? "en"))}</option>
            <option value="browser">{t("Browser setting")}</option>
            {Object.entries(languages).map(([id, name]) => <option key={id} value={id}>{name}</option>)}
          </Choose>
        </Row>
        <Row id="d-format" title={t("Regional format")} text={t("Format of numbers, amounts and dates. Example: {0}", sample(!effective || effective === "browser" ? undefined : effective))}>
          <Choose id="d-format" value={locale} onChange={(e) => change(setLocale)(e.target.value)}>
            <option value="">{follow(formatName(system.locale ?? "browser"))}</option>
            <option value="browser">{t("Browser setting")}</option>
            {formats.map(([id, name]) => <option key={id} value={id}>{name}</option>)}
          </Choose>
        </Row>
        <div className="row">
          <button className="primary" disabled={save.isPending}>{t("Save")}</button>
          {save.isSuccess && <span className="pos" role="status">{t("The settings have been saved.")}</span>}
        </div>
        <ErrorText error={save.error} />
      </form>
    </main>
  );
}

function Row({ id, title, text, children }: { id: string; title: string; text: string; children: React.ReactNode }) {
  return (
    <div className="setting">
      <div><label htmlFor={id}><b>{title}</b></label><div className="muted small">{text}</div></div>
      <div>{children}</div>
    </div>
  );
}
