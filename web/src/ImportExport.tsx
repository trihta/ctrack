import { Choose } from "./Choose";
import { useQuery } from "@tanstack/react-query";
import { useEffect, useRef, useState, type ReactNode } from "react";
import { api, type Account, type Category, type ImportField, type ImportPreview, type LedgerRow, type ListRow, type PastImport } from "./api";
import { ContactInput } from "./ContactInput";
import { AddFiles } from "./documents";
import { date, dateTime, decimal, decimalComma, money } from "./format";
import { Icon } from "./icons";
import { Pager, usePages } from "./paging";
import { PanelCard, PanelForm } from "./panel";
import { ErrorText, Field, Loading, useAction, useCommunities, useDefaults } from "./ui";
import { t, told, tx } from "./t";

interface List {
  /** The server's name of the list (ListDefinitions.cs). */ list: string;
  /** The rows on the page, filtered and sorted, not only those of this page of it. */ ids: string[];
  /** The project or forecast the rows belong to. */ into?: string;
  /** False: looking only, so there is nothing to import into. */ canImport?: boolean;
  ledger?: { accounts: string[]; writable: Account[]; year: number };
}

/**
 * The button and the panel for a page's list. The page gives its own panel through `split`; whichever was opened last is shown.
 * `const io = useImportExport()({ list, ids })`, `{io.button}` in the head, `<Split {...io.split({ id, onClose, panel })}>`. In two steps, because some pages
 * know their rows only after their hooks.
 */
export function useImportExport() {
  const [open, setOpen] = useState(false);
  const closePage = useRef<() => void>(() => undefined);
  const others = useRef(false);
  useEffect(() => { if (open && others.current) setOpen(false); });
  return (list: List) => ({
    button: <button type="button" onClick={() => { closePage.current(); setOpen(true); }}>{list.canImport === false ? t("Export") : t("Export / Import")}</button>,
    split: (page: { id: string; onClose: () => void; panel: ReactNode }) => {
      closePage.current = page.onClose;
      others.current = !!page.panel;
      const close = () => setOpen(false);
      return open && !page.panel ? { id: "import-export", onClose: close, panel: <ImportExport {...list} onClose={close} /> } : page;
    },
  });
}

function ImportExport({ onClose, ...list }: List & { onClose: () => void }) {
  const [file, setFile] = useState<File | null>(null);
  const [said, setSaid] = useState<ReactNode>(null);
  const back = () => setFile(null);
  if (file) return list.ledger
    ? <ImportLedger file={file} writable={list.ledger.writable} first={list.ledger.accounts} onBack={back} onSaved={(s) => { setSaid(s); back(); }} />
    : <ImportList file={file} {...list} onBack={back} onSaved={(s) => { setSaid(s); back(); }} />;
  return (
    <PanelCard title={list.canImport === false ? t("Export") : t("Export / Import")} label={t("Export and import")} onClose={onClose}>
      {said && <p className="card" role="status">{said}</p>}
      <Export {...list} />
      {list.canImport !== false && (
        <>
          <section className="stack" aria-label={t("Import")}>
            <h4>{t("Import")}</h4>
            <p className="muted small">{tx("{0} You can review all data before it is saved.", list.ledger ? t("A statement from your bank (CAMT.053, MT940, OFX), Excel or CSV.") : t("Excel or CSV."))}</p>
            <div className="row">
              <AddFiles label={t("Select a file")} multiple={false} primary onFiles={(f) => { setSaid(null); if (f[0]) setFile(f[0]); }} />
              <Template {...list} />
            </div>
          </section>
          <Past list={list.list} onSaid={setSaid} />
        </>
      )}
    </PanelCard>
  );
}

function Export({ list, ids, into, ledger }: List) {
  const [year, setYear] = useState(false);
  const get = useAction((format: string) => api.download(`/api/export/${list}`, { ids: year ? null : ids, year: year ? ledger?.year : null, format, comma: decimalComma(), into, accounts: ledger?.accounts }), []);
  const nothing = !year && ids.length === 0;
  return (
    <section className="stack" aria-label={t("Export")}>
      <h4>{t("Export")}</h4>
      {ledger && <div className="fields"><Field label={t("Entries to export")} wide><select value={year ? "year" : ""} onChange={(e) => setYear(!!e.target.value)}><option value="">{t("As shown on the page ({0})", ids.length)}</option><option value="year">{t("The whole year {0}", ledger.year)}</option></select></Field></div>}
      {!ledger && <p className="muted small">{nothing ? t("No data to export.") : ids.length === 1 ? t("1 row, as shown on the page.") : t("{0} rows, as shown on the page.", ids.length)}</p>}
      <div className="row">
        <button type="button" disabled={get.isPending || nothing} onClick={() => get.mutate("xlsx")}>{t("Excel")}</button>
        <button type="button" disabled={get.isPending || nothing} onClick={() => get.mutate("csv")}>{t("CSV")}</button>
        {ledger && <button type="button" disabled={get.isPending || nothing} title={t("For other money programs")} onClick={() => get.mutate("ofx")}>{t("OFX")}</button>}
      </div>
      <ErrorText error={get.error} />
    </section>
  );
}

function Template({ list, into }: List) {
  const get = useAction(() => api.download(`/api/export/${list}`, { format: "xlsx", template: true, into }), []);
  return <><button type="button" className="linklike" disabled={get.isPending} onClick={() => get.mutate(undefined)}>{t("Download an empty table")}</button><ErrorText error={get.error} /></>;
}

/** What was imported before, with a way back. */
function Past({ list, onSaid }: { list: string; onSaid: (s: ReactNode) => void }) {
  const past = useQuery({ queryKey: ["imports", list], queryFn: () => api.get<PastImport[]>(`/api/imports?list=${list}`) });
  const undo = useAction((id: string) => api.post<{ removed: number; kept: number; names: string[] }>(`/api/imports/${id}/undo`), [[]]);
  if (!past.data?.length) return null;
  return (
    <details>
      <summary>{t("Past imports")}</summary>
      <ul className="lines">
        {past.data.map((i) => (
          <li key={i.id}>
            <span className="what"><b>{dateTime(i.createdAt)}</b><span className="muted small">{[i.format, i.account, made(i)].filter(Boolean).join(" · ")}</span></span>
            {i.undoneAt ? <span className="muted small">{i.kept ? t("Undone, {0} kept", i.kept) : t("Undone")}</span>
              : <button type="button" className="small" disabled={undo.isPending} aria-label={t("Undo the import of {0}", dateTime(i.createdAt))} onClick={() => window.confirm(t("Undo this import? Records that were changed afterwards are kept.")) && undo.mutate(i.id, {
                onSuccess: (r) => onSaid(<>{tx("{0} removed.{1}", r.removed, r.kept > 0 && <>{" "}{tx("{0} were kept because they have since been changed or used: {1}{2}.", r.kept, r.names.join(", "), r.kept > r.names.length && "…")}</>)}</>),
              })}>{t("Undo")}</button>}
          </li>
        ))}
      </ul>
      <ErrorText error={undo.error} />
    </details>
  );
}
const made = (i: { made: number; linked: number }) => [i.made > 0 && t("{0} added", i.made), i.linked > 0 && t("{0} linked to existing entries", i.linked)].filter(Boolean).join(", ") || t("Nothing added");

// ---------- what both previews have ----------
/** Reads the file again whenever something about it is chosen. The old answer stays on the screen meanwhile. */
function usePreview<Row>(url: string, file: File, options: object) {
  return useQuery({ queryKey: ["import-preview", url, file.name, file.size, file.lastModified, options], queryFn: () => api.read<ImportPreview<Row>>(url, file, options), placeholderData: (old) => old, gcTime: 0, retry: false, refetchOnWindowFocus: false, staleTime: Infinity });
}

/** What the file doesn't say, and which column is what. */
function AboutTable({ p, onChoice }: { p: ImportPreview<unknown>; onChoice: (c: ImportPreview<unknown>["choice"]) => void }) {
  if (!p.fields || !p.headings || !p.choice) return null;
  const choice = p.choice;
  const missing = p.fields.filter((f) => f.required && choice.columns[f.key] < 0);
  return (
    <>
      {p.questions.map((q) => (
        <fieldset key={q.kind} className="plain ask">
          <legend>{q.kind === "dates" ? <>{tx("Which date is {0}?", <b>{q.example}</b>)}</> : <>{tx("What is the value of {0}?", <b>{q.example}</b>)}</>}</legend>
          {q.answers.map(([value, text]) => <label key={value} className="check"><input type="radio" name={q.kind} checked={choice[q.kind] === value} onChange={() => onChoice({ ...choice, [q.kind]: value })} />{text}</label>)}
        </fieldset>
      ))}
      {missing.length > 0 && <p className="warn">{tx("Select the column for {0}.", missing.map((f) => f.title).join(" and "))}</p>}
      <details open={missing.length > 0 || undefined}>
        <summary>{t("Columns")}</summary>
        <div className="fields">
          {p.fields.map((f) => (
            <Field key={f.key} label={f.title}>
              <select value={choice.columns[f.key]} onChange={(e) => onChoice({ ...choice, columns: { ...choice.columns, [f.key]: Number(e.target.value) } })}>
                <option value={-1}>{t("Not in the file")}</option>
                {p.headings!.map(([name, example], i) => <option key={i} value={i}>{name}{example && ` (${example})`}</option>)}
              </select>
            </Field>
          ))}
        </div>
      </details>
    </>
  );
}

/** How many of which kind; pressing one shows only those. */
function Kinds({ kinds, on, onChange }: { kinds: [string, string, number][]; on: string; onChange: (k: string) => void }) {
  return (
    <div className="row kinds" role="group" aria-label={t("Rows to import")}>
      {kinds.filter(([, , n]) => n > 0).map(([key, name, n]) => <button key={key} type="button" className="small" aria-pressed={on === key} onClick={() => onChange(on === key ? "" : key)}>{name} <b>{n}</b></button>)}
    </div>
  );
}

function Reading({ file, error, onBack }: { file: File; error: unknown; onBack: () => void }) {
  return <PanelCard title={t("Import {0}", file.name)} label={t("Import")} onClose={onBack}>{error ? <><ErrorText error={error} /><div className="row"><button type="button" onClick={onBack}>{t("Select another file")}</button></div></> : <Loading what={t("Reading")} />}</PanelCard>;
}

// ---------- a list ----------
function shownValue(f: ImportField, v: string | number | boolean): string {
  switch (f.type) {
    case "money": return money(v as number).replace(/[^\d.,\s-]/g, "").trim();
    case "date": return date(v as string);
    case "number": return decimal(v as number);
    case "yesno": return v ? f.title : t("not {0}", f.title.toLowerCase());
    case "choice": return f.words?.[v as string] ?? String(v);
    default: return String(v);
  }
}

function ImportList({ file, list, into, onBack, onSaved }: List & { file: File; onBack: () => void; onSaved: (said: ReactNode) => void }) {
  const [table, setTable] = useState<ImportPreview<ListRow>["choice"]>(null);
  const preview = usePreview<ListRow>(`/api/import/${list}`, file, { into, table });
  const [ticked, setTicked] = useState<Record<number, boolean>>({});
  const [only, setOnly] = useState("");
  const defaults = useDefaults();
  const communities = useCommunities();
  const [community, setCommunity] = useState(defaults.defaultCommunityId ?? "");
  const save = useAction((b: object) => api.post<PastImport>(`/api/import/${list}/save`, b), [[]]);
  const p = preview.data;
  const rows = p?.rows.filter((r) => !only || r.status === only) ?? [];
  const { shown, pages } = usePages(rows, only);
  if (!p) return <Reading file={file} error={preview.error} onBack={onBack} />;
  const takes = (r: ListRow) => r.status !== "problem" && (ticked[r.n] ?? r.status === "new");
  const taken = p.rows.filter(takes);
  const count = (s: string) => p.rows.filter((r) => r.status === s).length;
  const [first, ...rest] = [...p.fields!].sort((a, b) => Number(b.required && b.type === "text") - Number(a.required && a.type === "text"));
  const mayShare = communities.data?.filter((c) => c.myRole !== "viewer") ?? [];
  return (
    <PanelForm title={t("Import {0}", file.name)} label={t("Import")} onClose={onBack} submit={taken.length ? taken.length === 1 ? t("Import 1 row") : t("Import {0} rows", taken.length) : t("Import")} pending={save.isPending || preview.isFetching} disabled={!taken.length}
      error={preview.error ?? save.error} onSubmit={() => save.mutate({ format: p.format, rows: taken.map((r) => ({ n: r.n, values: r.values })), community: into ? null : community || null, into, layout: p.layout, table: p.choice }, { onSuccess: (r) => onSaved(`${made(r)}.`) })}>
      <AboutTable p={p} onChoice={setTable} />
      {!into && mayShare.length > 0 && <Field label={t("Belongs to")}><select value={community} onChange={(e) => setCommunity(e.target.value)}><option value="">{t("Only me")}</option>{mayShare.map((c) => <option key={c.id} value={c.id}>{t("Me, shared with {0}", c.name)}</option>)}</select></Field>}
      <Kinds on={only} onChange={setOnly} kinds={[["new", t("New"), count("new")], ["there", t("Already exists"), count("there")], ["problem", t("Not readable"), count("problem")]]} />
      {count("there") > 0 && <p className="muted small">{t("Existing records are skipped. An import only adds records and does not change existing ones.")}</p>}
      <ul className="lines rows">
        {shown.map((r) => {
          const title = r.values[first.key] !== undefined ? shownValue(first, r.values[first.key]) : t("Row {0}", r.n);
          return (
            <li key={r.n}>
              <input type="checkbox" aria-label={t("Import {0}", title)} checked={takes(r)} disabled={r.status === "problem"} onChange={(e) => setTicked({ ...ticked, [r.n]: e.target.checked })} />
              <span className="what"><b>{title}</b>
                <span className="muted small">{rest.filter((f) => r.values[f.key] !== undefined).map((f) => shownValue(f, r.values[f.key])).join(" · ")}</span>
                {r.problem && <span className="small error">{tx("Row {0}: {1}", r.n, told(r.problem))}</span>}{!r.problem && r.hint && <span className="small warn">{told(r.hint)}</span>}</span>
              {r.status === "there" && <span className="chip">{t("Already exists")}</span>}
            </li>
          );
        })}
      </ul>
      <Pager pages={pages} of={t("rows in the file")} />
    </PanelForm>
  );
}

// ---------- the ledger ----------
type Doing = "new" | "link" | "join" | "out";
type Edit = { payee?: string; category?: string; other?: string; doing?: Doing };

function ImportLedger({ file, writable, first, onBack, onSaved }: { file: File; writable: Account[]; first: string[]; onBack: () => void; onSaved: (said: ReactNode) => void }) {
  const defaults = useDefaults();
  const proposed = writable.find((a) => first.length === 1 && a.id === first[0]) ?? writable.find((a) => a.id === defaults.defaultAccountId) ?? writable[0];
  const [options, setOptions] = useState<{ account: string; sure: boolean; statement?: string; table?: ImportPreview<LedgerRow>["choice"] }>({ account: proposed.id, sure: false });
  const preview = usePreview<LedgerRow>("/api/import/ledger", file, options);
  const categories = useQuery({ queryKey: ["categories", "all"], queryFn: () => api.get<Category[]>("/api/categories?archived=true") });
  const [edits, setEdits] = useState<Record<number, Edit>>({});
  const [open, setOpen] = useState<number | null>(null);
  const [only, setOnly] = useState("");
  const [visibility, setVisibility] = useState<string>(defaults.defaultVisibility ?? "");
  const save = useAction((b: object) => api.post<PastImport>("/api/import/ledger/save", b), [[]]);
  const p = preview.data;
  const kindOf = (r: LedgerRow) => (r.status === "same" || r.status === "other-side" ? (r.clear ? "same" : "check") : r.status);
  const rows = p?.rows.filter((r) => !only || kindOf(r) === only) ?? [];
  const { shown, pages } = usePages(rows, only);
  if (!p) return <Reading file={file} error={preview.error} onBack={onBack} />;

  // What is clear is proposed; what isn't waits for an answer and is left out until then.
  const doing = (r: LedgerRow): Doing => edits[r.n]?.doing ?? (r.status === "new" ? "new" : r.clear && r.status === "same" ? "link" : r.clear && r.status === "other-side" ? "join" : "out");
  const change = (n: number, e: Edit) => setEdits({ ...edits, [n]: { ...edits[n], ...e } });
  const taken = p.rows.filter((r) => r.status !== "problem" && r.status !== "there" && doing(r) !== "out");
  const adding = taken.filter((r) => doing(r) === "new").length;
  const undecided = p.rows.filter((r) => kindOf(r) === "check" && !edits[r.n]?.doing).length;
  const count = (k: string) => p.rows.filter((r) => kindOf(r) === k).length;
  const into = [...new Set(taken.map((r) => r.account))].map((id) => writable.find((a) => a.id === id)).filter((a) => !!a);
  const shared = into.filter((a) => a.communityId || a.role !== "owner");
  const currency = (id: string) => writable.find((a) => a.id === id)?.currency;
  const account = writable.find((a) => a.id === p.account);
  const after = p.balance && account ? p.balance.oursMinor + taken.filter((r) => doing(r) !== "link" && r.on <= p.balance!.on).reduce((t, r) => t + r.minor, 0) - p.balance.statementMinor : null;
  const read = (o: Partial<typeof options>) => { setEdits({}); setOptions({ ...options, account: p.account!, ...o }); };

  return (
    <PanelForm title={t("Import {0}", file.name)} label={t("Import")} onClose={onBack} pending={save.isPending || preview.isFetching} disabled={!taken.length} error={preview.error ?? save.error}
      submit={adding ? adding === 1 ? t("Import 1 entry") : t("Import {0} entries", adding) : taken.length ? t("Save") : t("Import")}
      onSubmit={() => save.mutate({
        format: p.format, account: p.account, statement: p.statement, visibility: visibility || null, layout: p.layout, table: p.choice,
        rows: taken.map((r) => {
          const e = edits[r.n] ?? {};
          const other = e.other !== undefined ? e.other || null : r.other;
          return { n: r.n, account: r.account, ref: r.ref, on: r.on, minor: r.minor, action: doing(r), entry: r.entry, other, otherMinor: r.otherMinor, payee: e.payee ?? r.payee, note: r.note, category: other ? null : e.category !== undefined ? e.category || null : r.category, refund: r.refund, tags: r.tags };
        }),
      }, { onSuccess: (r) => onSaved(`${made(r)}.`) })}>
      <div className="fields">
        <Field label={p.fields ? t("Target account when the file does not specify one") : t("Target account")} wide><select value={p.account} onChange={(e) => read({ account: e.target.value, sure: true })}>{writable.map((a) => <option key={a.id} value={a.id}>{a.name}</option>)}</select></Field>
        {(p.statements?.length ?? 0) > 1 && <Field label={t("Account in the file")} wide><select value={p.statement ?? ""} onChange={(e) => read({ statement: e.target.value })}>{p.statements!.map((s) => <option key={s.account} value={s.account}>{s.account || t("Without a number")} ({s.rows})</option>)}</select></Field>}
      </div>
      <AboutTable p={p} onChoice={(table) => read({ table })} />
      <Kinds on={only} onChange={setOnly} kinds={[["new", t("New"), count("new")], ["check", t("To review"), count("check")], ["same", t("Matches an entry"), count("same")], ["there", t("Previously imported"), count("there")], ["deleted", t("Previously deleted"), count("deleted")], ["problem", t("Skipped"), count("problem")]]} />
      {undecided > 0 && <p className="warn small">{undecided === 1 ? t("One row matches an existing entry. It is skipped until you decide.") : t("{0} rows match existing entries. They are skipped until you decide.", undecided)}</p>}
      <ul className="lines rows">
        {shown.map((r) => {
          const e = edits[r.n] ?? {};
          const name = e.payee ?? r.payee;
          const label = `${name || r.note || t("Row ") + r.n}, ${date(r.on)}`;
          const free = r.status === "new" || r.status === "deleted" || doing(r) === "new";
          const other = e.other !== undefined ? e.other : r.other;
          const category = e.category ?? r.category;
          return (
            <li key={r.n}>
              {(r.status === "new" || r.status === "deleted") && <input type="checkbox" aria-label={t("Import {0}", label)} checked={doing(r) === "new"} onChange={(x) => change(r.n, { doing: x.target.checked ? "new" : "out" })} />}
              <span className="what">
                <b>{name || r.note || "—"}</b>
                <span className="muted small">{[r.status !== "problem" || r.minor ? date(r.on) : null, name ? r.note : null, p.fields && r.account !== p.account ? writable.find((a) => a.id === r.account)?.name : null].filter(Boolean).join(" · ")}</span>
                {free && <span className="small">{other ? t(r.minor < 0 ? "Transfer to {0}" : "Transfer from {0}", writable.find((a) => a.id === other)?.name) : categories.data?.find((c) => c.id === category)?.name ?? <span className="muted">{t("No category")}</span>}</span>}
                {r.status === "same" && <span className="small">{tx("Existing entry with this amount: {0} of {1}.", r.entryName ?? t("an entry"), date(r.entryOn))}</span>}
                {r.status === "other-side" && <span className="small">{tx("{0} contains {1} of {2}. Together, they form a transfer.", r.entryAccount, r.entryName ?? t("an entry"), date(r.entryOn))}</span>}
                {r.status === "deleted" && <span className="small warn">{t("Previously imported and deleted.")}</span>}
                {r.problem && <span className="small error">{p.fields ? t("Row {0}: ", r.n) : ""}{told(r.problem)}</span>}{!r.problem && r.hint && <span className="small warn">{told(r.hint)}</span>}
              </span>
              <span className="num total"><b className={r.minor > 0 ? "pos" : undefined}>{r.status === "problem" && !r.minor ? "" : money(r.minor, currency(r.account))}</b></span>
              {r.status === "there" && <span className="chip">{t("Previously imported")}</span>}
              {(r.status === "same" || r.status === "other-side") && (
                <select className="answer" aria-label={t("Action for {0}", label)} value={doing(r)} onChange={(x) => change(r.n, { doing: x.target.value as Doing })}>
                  {r.status === "same" ? <option value="link">{t("Same entry")}</option> : <option value="join">{t("Combine into a transfer")}</option>}
                  <option value="new">{t("Add as a new entry")}</option><option value="out">{r.clear ? t("Skip") : t("Decide later")}</option>
                </select>
              )}
              {free && doing(r) === "new" && <button type="button" className="icon" aria-expanded={open === r.n} aria-label={t("Edit {0}", label)} title={t("Edit")} onClick={() => setOpen(open === r.n ? null : r.n)}><Icon name="edit" size={18} /></button>}
              {open === r.n && free && doing(r) === "new" && (
                <div className="fields inrow">
                  <Field label={r.minor < 0 ? t("Paid to") : t("Received from")}><ContactInput value={name ?? ""} onChange={(v) => change(r.n, { payee: v })} onPick={(c) => { const v = categories.data?.find((x) => x.id === c.defaultCategoryId && x.kind === (r.minor < 0 ? "expense" : "income")); change(r.n, { payee: c.name, ...(v && { category: v.id }) }); }} placeholder={t("Search or type a name")} /></Field>
                  <Field label={t("Category or transfer")}><Choose value={other ? `a:${other}` : category ?? ""} onChange={(x) => change(r.n, x.target.value.startsWith("a:") ? { other: x.target.value.slice(2) } : { other: "", category: x.target.value })}>
                    <option value="">{t("No category")}</option>
                    {categories.data?.filter((c) => !c.archived && c.kind === (r.minor < 0 ? "expense" : "income")).map((c) => <option key={c.id} value={c.id}>{c.group ? `${c.group} · ` : ""}{c.name}</option>)}
                    <optgroup label={r.minor < 0 ? t("Transfer to") : t("Transfer from")}>{writable.filter((a) => a.id !== r.account && a.currency === currency(r.account) || a.id === other).map((a) => <option key={a.id} value={`a:${a.id}`}>{a.name}</option>)}</optgroup>
                  </Choose></Field>
                </div>
              )}
            </li>
          );
        })}
      </ul>
      <Pager pages={pages} of={t("rows in the file")} />
      {p.balance && after !== null && (after === 0 ? <p className="ok small"><Icon name="check" size={16} />{" "}{tx("After the import, the balance in {app} matches the bank balance on {0}: {1}.", date(p.balance.on), money(p.balance.statementMinor, account!.currency))}</p>
        : <p className="warn small">{t(after > 0 ? "Bank balance on {0}: {1}. Balance in {app} after the import: {2}, which is {3} higher. An entry or the opening balance may be missing or incorrect." : "Bank balance on {0}: {1}. Balance in {app} after the import: {2}, which is {3} lower. An entry or the opening balance may be missing or incorrect.", date(p.balance.on), money(p.balance.statementMinor, account!.currency), money(p.balance.statementMinor + after, account!.currency), money(Math.abs(after), account!.currency))}</p>)}
      {shared.length > 0 && <Field label={t("Visible to others on {0}", shared.map((a) => a.name).join(" and "))}><select value={visibility} onChange={(e) => setVisibility(e.target.value)}><option value="">{t("As set for the account")}</option><option value="account">{t("Everything")}</option><option value="amount_only">{t("Amount only")}</option></select></Field>}
    </PanelForm>
  );
}
