import { keepPreviousData, useQuery } from "@tanstack/react-query";
import { useState } from "react";
import { Link, useNavigate, useParams, useSearchParams } from "react-router";
import { api, type CostCentre } from "../api";
import { useCostCentres } from "../costs";
import { date, minorToInput, money, monthYear, shiftMonth, thisMonth, today } from "../format";
import { Icon } from "../icons";
import { NewButton, PageHead, PanelForm, Split } from "../panel";
import { Pager, usePages } from "../paging";
import { Empty, ErrorText, Field, Loading, Section, useAction, useRemoval } from "../ui";
import { t, tx } from "../t";
import { CentreForm } from "./CostCentres";

interface Paid { entryId: string; occurredOn: string; minor: number; part: boolean; paidBy: string; mine: boolean; contact: string | null; category: string | null; account: string | null; detailsHidden: boolean; ahead: boolean }
interface Detail {
  centre: CostCentre; months: { month: string; minor: number }[]; categories: { name: string | null; hidden: boolean; minor: number }[]; people: { id: string; name: string; mine: boolean; minor: number }[];
  entries: Paid[]; totalMinor: number; more: boolean;
}
interface Candidate { id: string; occurredOn: string; kind: string; amountMinor: number; contact: string | null; category: string | null; account: string }
const keys = [["cost-centres"], ["entry-costs"]];

export function CostCentrePage() {
  const { id = "" } = useParams();
  const go = useNavigate();
  const [params, setParams] = useSearchParams();
  const month = params.get("month") ?? thisMonth();
  const year = params.get("show") === "year";
  const detail = useQuery({ queryKey: ["cost-centres", id, month, year], queryFn: () => api.get<Detail>(`/api/cost-centres/${id}?month=${month}-01&months=${year ? 12 : 1}`), placeholderData: keepPreviousData });
  const [open, setOpen] = useState<"edit" | "add" | null>(null);
  const archive = useAction((archived: boolean) => api.put(`/api/cost-centres/${id}/archived`, { archived }), keys);
  const remove = useRemoval(() => api.del(`/api/cost-centres/${id}`), "cost-centres", [["entries"]]);
  const all = useCostCentres();
  const close = () => setOpen(null);
  const set = (key: string, value: string) => { const next = new URLSearchParams(params); if (value) next.set(key, value); else next.delete(key); setParams(next, { replace: true }); };

  if (detail.isLoading) return <main className="page"><Loading /></main>;
  if (!detail.data) return <main className="page"><h1>{t("Cost centre not found")}</h1><p><Link to="/cost-centres">{t("All cost centres")}</Link></p></main>;
  const { centre: c, months, categories, people, entries, totalMinor, more } = detail.data;
  const full = months.filter((m) => m.month < thisMonth());
  const first = full.findIndex((m) => m.minor !== 0); // months before the first payment would only water it down
  const counted = first < 0 ? [] : full.slice(first);
  const m = (minor: number) => money(minor, c.currency);
  const period = year ? t("{0} to {1}", monthYear(shiftMonth(month, -11)), monthYear(month)) : monthYear(month);

  return (
    <main className="page">
      <p className="small"><Link to="/cost-centres">{t("Cost centres")}</Link></p>
      <PageHead title={<>{c.name}{c.archived && <> <span className="chip">{t("Inactive")}</span></>}</>}>
        <div className="stepper">
          <button type="button" aria-label={t("Previous month")} onClick={() => set("month", shiftMonth(month, -1))}><Icon name="left" size={16} /></button>
          <input type="month" aria-label={t("Month")} value={month} onChange={(e) => set("month", e.target.value)} />
          <button type="button" aria-label={t("Next month")} onClick={() => set("month", shiftMonth(month, 1))}><Icon name="right" size={16} /></button>
        </div>
        {c.canEdit && <button type="button" onClick={() => setOpen("edit")}>{t("Edit")}</button>}
        {c.canEdit && <button type="button" disabled={archive.isPending} onClick={() => archive.mutate(!c.archived)}>{c.archived ? t("Reactivate") : t("Deactivate")}</button>}
        {c.canEdit && !c.archived && <NewButton onClick={() => setOpen("add")}>{t("Add payments")}</NewButton>}
      </PageHead>
      <Split id={open ?? ""} onClose={close} panel={open === "edit" ? <CentreForm centre={all.data?.find((x) => x.id === c.id) ?? c} onClose={close} onSaved={close} /> : open === "add" && <AddPayments centre={c} onClose={close} />}>
        <p className="muted">{t("Tracks what something costs you. A cost centre does not hold money.")}{c.note && ` ${c.note}`}</p>
        {c.archived && <p className="muted">{t("This cost centre is inactive. Its history is kept, and new payments cannot be assigned to it.")}</p>}
        <ErrorText error={archive.error ?? remove.error} />
        <div className="seg" role="group" aria-label={t("Period")}>
          <button type="button" aria-pressed={!year} onClick={() => set("show", "")}>{t("One month")}</button>
          <button type="button" aria-pressed={year} onClick={() => set("show", "year")}>{t("12 months")}</button>
        </div>
        <div className="stats">
          <div><span>{period}</span><b>{m(totalMinor)}</b></div>
          <div><span>{t("Average per month")}</span><b>{counted.length ? m(Math.round(counted.reduce((s, x) => s + x.minor, 0) / counted.length)) : "—"}</b><span>{counted.length ? t("over {0} full months", counted.length) : t("after the first full month")}</span></div>
        </div>
        <Section title={t("By month")}>
          <Bars rows={months.map((x) => ({ key: x.month, name: <button type="button" className="linklike" aria-pressed={!year && x.month === month} onClick={() => { const next = new URLSearchParams(params); next.set("month", x.month); next.delete("show"); setParams(next, { replace: true }); }}>{monthYear(x.month)}</button>, minor: x.minor }))} money={m} />
        </Section>
        {people.length > 0 && <div className="cards wide-cards">
          <div className="card" role="group" aria-label={t("By category")}><h3>{t("By category")}</h3>
            <Bars rows={categories.map((x) => ({ key: `${x.hidden} ${x.name}`, name: x.hidden ? <i className="muted">{t("Not visible to you")}</i> : x.name ?? t("Without category"), minor: x.minor }))} money={m} /></div>
          <div className="card" role="group" aria-label={t("Who paid")}><h3>{t("Who paid")}</h3>
            <Bars rows={people.map((x) => ({ key: x.id, name: x.mine ? t("You") : x.name, minor: x.minor }))} money={m} /></div>
        </div>}
        <Payments centre={c} entries={entries} period={period} more={more} />
        <div className="row">
          {c.canDelete && <button type="button" className="small danger" disabled={remove.isPending} onClick={() => window.confirm(t("Delete {0}? The payments are kept in their accounts. This action cannot be undone.", c.name)) && remove.mutate(undefined, { onSuccess: () => go("/cost-centres") })}>{t("Delete")}</button>}
        </div>
      </Split>
    </main>
  );
}

function Bars({ rows, money: m }: { rows: { key: string; name: React.ReactNode; minor: number }[]; money: (minor: number) => string }) {
  const most = Math.max(...rows.map((r) => r.minor), 1);
  return <ul className="plugbars">{rows.map((r) => <li key={r.key}><span>{r.name}</span><i aria-hidden="true">{r.minor > 0 && <i style={{ width: `${(r.minor / most) * 100}%` }} />}</i><b className="num">{m(r.minor)}</b></li>)}</ul>;
}

function Payments({ centre: c, entries, period, more }: { centre: CostCentre; entries: Paid[]; period: string; more: boolean }) {
  const { shown, pages } = usePages(entries);
  const out = useAction((entry: string) => api.del(`/api/cost-centres/${c.id}/entries/${entry}`), keys);
  return (
    <Section title={t("Payments")}>
      {entries.length ? (
        <div className="scroll">
          <table>
            <thead><tr><th>{t("Date")}</th><th>{t("Contact")}</th><th className="hide-sm">{t("Category")}</th><th className="hide-sm">{t("Account")}</th><th>{t("Paid by")}</th><th className="num">{t("Amount")}</th><th aria-label={t("Actions")} /></tr></thead>
            <tbody>
              {shown.map((s) => (
                <tr key={s.entryId}>
                  <td className="nowrap">{date(s.occurredOn)}{s.ahead && <div className="warn small">{t("Dated ahead")}</div>}</td>
                  <td>{s.detailsHidden ? <i className="muted">{t("Private entry")}</i> : <b>{s.contact ?? "—"}</b>}</td>
                  <td className="hide-sm">{s.category ?? "—"}</td>
                  <td className="hide-sm">{s.account ?? "—"}</td>
                  <td>{s.mine ? t("You") : s.paidBy}</td>
                  <td className="num">{money(s.minor, c.currency)}{s.part && <div className="muted small">{t("partial")}</div>}</td>
                  <td>{(c.canEdit || s.mine) && <button type="button" className="icon" disabled={out.isPending} aria-label={t("Remove {0} of {1}", s.contact ?? t("the entry"), date(s.occurredOn))} title={t("Remove from this cost centre. The entry is kept in the ledger.")} onClick={() => out.mutate(s.entryId)}><Icon name="close" size={16} /></button>}</td>
                </tr>
              ))}
            </tbody>
          </table>
        </div>
      ) : <Empty>{t("No payments in {0}. Select Add payments, or select the cost centre when adding an entry or a receipt.", period)}</Empty>}
      <Pager pages={pages} of="payments" />
      {more && <p className="muted small">{t("Only the {0} most recent payments are listed. The totals include all payments.", entries.length)}</p>}
      <ErrorText error={out.error} />
    </Section>
  );
}

/** Several of one's own payments at once, such as what the bank brought in. */
function AddPayments({ centre: c, onClose }: { centre: CostCentre; onClose: () => void }) {
  const found = useQuery({ queryKey: ["cost-centres", c.id, "candidates"], queryFn: () => api.get<Candidate[]>(`/api/cost-centres/${c.id}/candidates`), staleTime: 0 });
  const [chosen, setChosen] = useState<string[]>([]);
  const [search, setSearch] = useState("");
  const [most, setMost] = useState(30);
  const add = useAction(() => api.post(`/api/cost-centres/${c.id}/entries`, { entryIds: chosen }), keys);
  const words = search.trim().toLowerCase().split(/\s+/).filter(Boolean);
  const signed = (x: Candidate) => (x.kind === "income" ? -x.amountMinor : x.amountMinor);
  const text = (x: Candidate) => [x.contact, x.category, x.account, date(x.occurredOn), minorToInput(x.amountMinor)].join(" ").toLowerCase();
  const fits = (found.data ?? []).filter((x) => words.every((w) => text(x).includes(w)));
  const total = (found.data ?? []).filter((x) => chosen.includes(x.id)).reduce((s, x) => s + signed(x), 0);
  return (
    <PanelForm title={t("Add payments")} submit={chosen.length ? t("Assign {0}", money(total, c.currency)) : t("Assign")} disabled={!chosen.length} onClose={onClose} pending={add.isPending} error={found.error ?? add.error} onSubmit={() => add.mutate(undefined, { onSuccess: onClose })}>
      <p className="muted small">{t("Your payments that are not assigned to a cost centre. To assign only a part of a payment, open it in the ledger.")}</p>
      <div className="fields"><Field label={t("Search your entries")} wide><input type="search" value={search} onChange={(e) => setSearch(e.target.value)} placeholder={t("Shop, category, amount or account")} /></Field></div>
      {found.isLoading ? <Loading /> : (
        <fieldset className="plain choices">
          <legend className="muted small">{t("Newest first")}</legend>
          {fits.slice(0, most).map((x) => (
            <label key={x.id} className="check">
              <input type="checkbox" checked={chosen.includes(x.id)} onChange={(e) => setChosen(e.target.checked ? [...chosen, x.id] : chosen.filter((i) => i !== x.id))} />
              <span className="what"><b>{x.contact ?? x.category ?? x.account}</b><span className="muted small">{date(x.occurredOn)} · {x.category && `${x.category} · `}{x.account}{x.occurredOn > today() && ` · ${t("Dated ahead")}`}</span></span>
              <b className="num">{money(signed(x), c.currency)}</b>
            </label>
          ))}
          {!fits.length && <p className="muted">{found.data?.length ? t("No results.") : tx("You have no payments in {0} that are not already assigned to a cost centre.", c.currency)}</p>}
        </fieldset>
      )}
      {fits.length > most && <div className="row"><button type="button" className="small" onClick={() => setMost(most + 100)}>{t("Show more")}</button></div>}
    </PanelForm>
  );
}
