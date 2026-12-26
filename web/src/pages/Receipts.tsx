import { Choose } from "../Choose";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { useEffect, useState } from "react";
import { Link, useSearchParams } from "react-router";
import { api, type Account, type AppliedLine, type Category, type Product, type Scan, type ScanLine } from "../api";
import { amountProblem, date, dateTime, decimal, minorToInput, money, monthYear, parseMoney, parseQuantity, receiptDateWarning, today } from "../format";
import type { Bill } from "../bill";
import { useSuggestion } from "../rates";
import { CurrencySelect } from "../CurrencySelect";
import { ContactInput } from "../ContactInput";
import { CostSelect, noCosts, readCosts, saveCosts, type CostPart, type Costs } from "../costs";
import { assign, noProject, ProjectSelect, type ProjectChoice } from "../ProjectSelect";
import { Icon } from "../icons";
import { Pager, useServerPages } from "../paging";
import { PageHead, PanelCard, Split } from "../panel";
import { takeShared } from "../shared";
import { sendReceipts, type Upload } from "../scans";
import { Empty, ErrorText, Field, FileButton, Loading, Section, useAction, useDefaults } from "../ui";
import { Preview } from "../Preview";
import { t, told, tx } from "../t";
import { word } from "../words";

const statusChip: Record<string, string> = { pending: "chip amber", reading: "chip amber", read: "chip green", failed: "chip red", applied: "chip solid" };

export function Receipts() {
  const { query: scans, rows, pages } = useServerPages<Scan>(["scans"], "/api/receipts/scans", (r) => (r?.some((s) => s.status === "pending" || s.status === "reading") ? 4000 : false));
  const qc = useQueryClient();
  const [selected, setSelected] = useState<string | null>(null);
  const [params, setParams] = useSearchParams();
  const [shareError, setShareError] = useState("");
  const [offered, setOffered] = useState<File[]>([]); // shared from another app, not uploaded before the user says so
  const [uploads, setUploads] = useState<Upload[]>([]);
  const uploading = uploads.some((u) => u.state === "waiting" || u.state === "sending");
  const [bills, setBills] = useState<Bill[]>([]);
  const [lastReader, setLastReader] = useState<string | null>(null);

  // Another app shared files with Talerino (public/sw.js put them aside).
  const shared = params.get("shared");
  useEffect(() => {
    if (!shared) return;
    setParams({}, { replace: true });
    if (shared === "failed") setShareError(t("The shared files could not be imported. Photos and PDFs of up to 10 MB each are supported. Add them here instead."));
    else void takeShared().then((files) => setOffered((o) => [...o, ...files]));
  }, [shared, setParams]);

  // The camera sends a photo and then opens it here as ?scan=<id>.
  useEffect(() => {
    const scan = params.get("scan");
    if (!scan) return;
    setSelected(scan);
    setParams({}, { replace: true });
  }, [params, setParams]);

  const close = () => setSelected(null);
  const upload = async (files: File[]) => {
    if (!files.length) return;
    const { sent, bills } = await sendReceipts(files, setUploads);
    setBills((b) => [...b, ...bills]);
    if (sent.length) setLastReader(sent[0].reader);
    // One is reviewed at once. With several the list and what became of each file come first.
    if (files.length === 1 && sent.length === 1) setSelected(sent[0].id);
    pages.go(0); // the newest are there
    await qc.invalidateQueries({ queryKey: ["scans"] });
  };

  return (
    <main className="page">
      <PageHead title={t("Receipts")}>
        <Link to="/scan" className="btn primary only-sm"><Icon name="camera" size={18} />{t("Scan")}</Link>
        <FileButton label={t("Add files")} primary disabled={uploading} onFiles={upload} />
      </PageHead>
      <Split id={selected ?? ""} onClose={close} panel={selected && <Review id={selected} onClose={close} />}>
      <div className="section">
        <p className="muted">{t("Select one or more files, each containing one receipt or payment slip: JPEG, PNG or PDF, up to 10 MB. Receipt agents from version 0.3.0 can read PDFs of up to 5 pages. Photos should be flat, well lit and show the complete receipt. They are deleted automatically 30 days after the receipt is added to the ledger, unless you keep them in Documents. Unused scans are deleted after 90 days. The server administrator can change these periods.")}</p>
        <ErrorText error={shareError} />
        {offered.length > 0 && (
          <div role="group" aria-label={t("Received files")} className="stack">
            <p><b>{t("Received from another app:")}</b> {offered.map((f) => f.name).join(", ")}</p>
            <div className="row">
              <button type="button" className="primary" disabled={uploading} onClick={() => { const files = offered; setOffered([]); void upload(files); }}>{offered.length === 1 ? t("Add") : t("Add all {0}", offered.length)}</button>
              <button type="button" onClick={() => setOffered([])}>{t("Discard")}</button>
            </div>
          </div>
        )}
        {uploads.length > 0 && (
          <div role="status">
            <p>{uploading ? t("Processing {0} of {1}…", uploads.filter((u) => u.state !== "waiting" && u.state !== "sending").length + 1, uploads.length) : uploads.every((u) => u.state === "bill") ? "" : t("{0} of {1} sent.", uploads.filter((u) => u.state === "sent").length, uploads.filter((u) => u.state !== "bill").length)}
              {!uploading && lastReader && uploads.some((u) => u.state === "sent") && <span className="muted">{" "}{lastReader === "agent" ? t("Your receipt agent processes them one at a time. The results appear below.") : t("The server processes them one at a time. The results appear below.")}</span>}</p>
            {bills.length > 0 && !uploading && (
              <p className="row"><span>{bills.length === 1 ? t("1 payment slip found.") : t("{0} payment slips found.", bills.length)}</span>
                <Link className="btn small" to="/planned" state={{ bills }}>{bills.length === 1 ? t("Review") : t("Review")}</Link></p>
            )}
            {uploads.filter((u) => u.state === "failed").map((u, i) => <p key={i} className="error">{u.name}: {u.error}</p>)}
          </div>
        )}
      </div>
      <Section title={t("Scans")}>
        {scans.isLoading ? <Loading /> : rows.length ? (
          <>
            <div className="scroll">
              <table>
                <thead><tr><th>{t("Merchant")}</th><th className="hide-sm">{t("Uploaded")}</th><th className="num">{t("Total")}</th><th>{t("Status")}</th></tr></thead>
                <tbody>
                  {rows.map((s) => (
                    <tr key={s.id} className={`clickable${selected === s.id ? " selected" : ""}`} onClick={() => setSelected(s.id)}>
                      <td><button type="button" className="linklike"><b>{s.store ?? t("Not read yet")}</b></button><div className="show-sm small muted">{dateTime(s.createdAt)}</div></td>
                      <td className="hide-sm muted nowrap">{dateTime(s.createdAt)}</td>
                      <td className="num">{money(s.totalMinor ?? null, s.currency ?? undefined)}</td>
                      <td><span className={statusChip[s.status]}>{word(s.status)}</span></td>
                    </tr>
                  ))}
                </tbody>
              </table>
            </div>
            <Pager pages={pages} of="scans" />
          </>
        ) : <Empty>{t("No receipts scanned yet.")}</Empty>}
        <ErrorText error={scans.error} />
      </Section>
      </Split>
    </main>
  );
}

function Review({ id, onClose }: { id: string; onClose: () => void }) {
  const scan = useQuery({
    queryKey: ["scan", id],
    queryFn: () => api.get<Scan>(`/api/receipts/scans/${id}`),
    refetchInterval: (q) => (q.state.data?.status === "pending" || q.state.data?.status === "reading" ? 3000 : false),
  });
  const accounts = useQuery({ queryKey: ["accounts"], queryFn: () => api.get<Account[]>("/api/accounts") });
  const categories = useQuery({ queryKey: ["categories"], queryFn: () => api.get<Category[]>("/api/categories") });

  const [store, setStore] = useState("");
  const [on, setOn] = useState(today());
  const [total, setTotal] = useState("");
  const [currency, setCurrency] = useState("");
  const [typed, setTyped] = useState<string | null>(null);
  const [lines, setLines] = useState<{ text: string; qty: string; total: string }[]>([]);
  const defaults = useDefaults();
  const [accountId, setAccountId] = useState(defaults.defaultAccountId ?? "");
  const [visibility, setVisibility] = useState<string>(defaults.defaultVisibility ?? "");
  const [categoryId, setCategoryId] = useState("");
  const [project, setProject] = useState<ProjectChoice>(noProject);
  const [costs, setCosts] = useState<Costs>(noCosts);
  const [keep, setKeep] = useState(defaults.keepReceipts);
  const [applied, setApplied] = useState<AppliedLine[] | null>(null);

  useEffect(() => {
    const r = scan.data?.result;
    if (!r) return;
    setStore(r.store ?? "");
    setOn(r.purchasedOn ?? today());
    setTotal(minorToInput(r.totalMinor));
    setCurrency(r.currency ?? "");
    setLines(r.lines.map((l: ScanLine) => ({ text: l.text, qty: String(Math.abs(l.qty)), total: minorToInput(l.totalMinor) })));
  }, [scan.data?.result]);

  const save = useAction((b: object) => api.put(`/api/receipts/scans/${id}`, b), [["scan", id], ["scans"]]);
  const remove = useAction(() => api.del(`/api/receipts/scans/${id}`), [["scans"]]);
  const keeping = useAction(() => api.post(`/api/receipts/scans/${id}/keep`), [["scan", id], ["documents"]]);
  const retry = useAction(() => api.post(`/api/receipts/scans/${id}/retry`), [["scan", id], ["scans"]]);
  const apply = useAction(
    async ({ parts, ...b }: { parts: CostPart[]; [key: string]: unknown }) => {
      const done = await api.post<{ entryId: string; lines: AppliedLine[] }>(`/api/receipts/scans/${id}/apply`, b);
      await assign(done.entryId, project);
      if (parts.length) await saveCosts(done.entryId, parts);
      return done;
    },
    [["scan", id], ["scans"], ["entries"], ["accounts"], ["recent"], ["stock"], ["products"], ["shopping"], ["projects"], ["cost-centres"]],
  );

  // A receipt from abroad: its lines stay in its currency, the ledger gets what left the account.
  const paying = accounts.data?.find((a) => a.id === accountId);
  const suggestion = useSuggestion(parseMoney(total), currency || undefined, paying?.currency, on);
  const left = typed ?? suggestion.text;
  const paid = suggestion.needed ? parseMoney(left) : parseMoney(total);
  const parts = readCosts(costs, paid);

  if (!scan.data) return <PanelCard title={t("Review")} label={t("Review")} onClose={onClose}>{scan.isLoading ? <Loading /> : <ErrorText error={scan.error} />}</PanelCard>;
  const s = scan.data;
  const named = lines.filter((l) => l.text.trim());
  const sum = named.reduce((t, l) => t + (parseMoney(l.total) ?? 0), 0);
  // Nothing that can't be read is saved as zero.
  const bad = named.find((l) => parseMoney(l.total) === null || parseQuantity(l.qty) === null);
  const unreadable = total.trim() && parseMoney(total) === null ? t("Total: {0}", amountProblem(total))
    : bad ? `${bad.text}: ${parseMoney(bad.total) === null ? amountProblem(bad.total) : t("enter a quantity greater than zero")}` : null;
  const result = () => ({
    store, purchasedOn: on, totalMinor: parseMoney(total), currency: currency || null,
    lines: named.map((l) => ({ text: l.text, qty: parseQuantity(l.qty)!, totalMinor: parseMoney(l.total)! })),
  });

  return (
    <PanelCard title={t("Review")} label={t("Review")} onClose={onClose}>
      <div className="row between">
        <span className={statusChip[s.status]}>{word(s.status)}</span>
        <button type="button" className="small danger" disabled={remove.isPending} onClick={() => {
          if (window.confirm(t("Delete this scan and its photo? An entry already added to the ledger is kept."))) remove.mutate(undefined, { onSuccess: onClose });
        }}>{t("Delete")}</button>
      </div>
      <ErrorText error={remove.error} />
      {(s.status === "pending" || s.status === "reading") && <p className="muted">{tx("Processing{0}… This page updates automatically.", s.reader === "agent" ? t(" by the receipt agent") : "")}</p>}
      {s.status === "failed" && <p className="error">{s.error && told(s.error)}</p>}
      {s.status === "failed" && !s.imagePurgedAt && <div className="row"><button type="button" className="small" disabled={retry.isPending} onClick={() => retry.mutate(undefined)}>{t("Read again")}</button></div>}
      <ErrorText error={retry.error} />
      {(s.status === "read" || s.status === "applied") && !applied && (
        <>
          <div className="fields">
            <Field label={t("Merchant")} wide><ContactInput value={store} onChange={setStore} disabled={s.status === "applied"} /></Field>
            <Field label={t("Date")}><input type="date" value={on} onChange={(e) => setOn(e.target.value)} disabled={s.status === "applied"} /></Field>
            <Field label={t("Total")}><input inputMode="decimal" value={total} onChange={(e) => setTotal(e.target.value)} disabled={s.status === "applied"} /></Field>
            {s.status === "read" && <Field label={t("Currency")}><CurrencySelect value={currency} onChange={(v) => { setCurrency(v); setTyped(null); }} follow={t("As set for the account")} /></Field>}
          </div>
          {s.status === "read" && receiptDateWarning(s.result?.purchasedOn, on) && <p className="warn">{receiptDateWarning(s.result?.purchasedOn, on)}</p>}
          <div className="scroll">
            <table>
              <thead><tr><th>{t("Item")}</th><th className="w80">{t("Qty")}</th><th className="num w110">{t("Amount")}</th><th /></tr></thead>
              <tbody>
                {lines.map((l, i) => (
                  <tr key={i}>
                    <td><input value={l.text} aria-label={t("Item {0} name", i + 1)} onChange={(e) => setLines(lines.map((x, j) => (j === i ? { ...x, text: e.target.value } : x)))} disabled={s.status === "applied"} /></td>
                    <td><input value={l.qty} inputMode="decimal" aria-label={t("Item {0} quantity", i + 1)} onChange={(e) => setLines(lines.map((x, j) => (j === i ? { ...x, qty: e.target.value } : x)))} disabled={s.status === "applied"} /></td>
                    <td><input value={l.total} inputMode="decimal" aria-label={t("Item {0} amount", i + 1)} onChange={(e) => setLines(lines.map((x, j) => (j === i ? { ...x, total: e.target.value } : x)))} disabled={s.status === "applied"} /></td>
                    <td>{s.status === "read" && <button className="small" type="button" aria-label={t("Remove item {0}", i + 1)} onClick={() => setLines(lines.filter((_, j) => j !== i))}>×</button>}</td>
                  </tr>
                ))}
              </tbody>
            </table>
          </div>
          {s.status === "read" && unreadable && <p className="error">{unreadable}</p>}
          <p className={parseMoney(total) === sum ? "muted" : "warn"}>{tx("Items add up to {0}{1}", money(sum, currency || undefined), parseMoney(total) !== sum ? t(" – check the total or the items") : "")}</p>
          {s.status === "read" && (
            <>
              <div className="row">
                <button type="button" onClick={() => setLines([...lines, { text: "", qty: "1", total: "" }])}>{t("Add item")}</button>
                <button type="button" onClick={() => save.mutate(result())} disabled={save.isPending || !!unreadable}>{t("Save corrections")}</button>
              </div>
              {suggestion.needed && <p className="muted small">{tx("The receipt is in {0}, {1} in {2}. {3} Enter the amount actually debited.", currency, paying?.name, paying?.currency, suggestion.hint)}</p>}
              <div className="fields">
                <Field label={t("Pay from account")}>
                  <Choose value={accountId} onChange={(e) => { setAccountId(e.target.value); setTyped(null); setCosts(noCosts); }}>
                    <option value="">{t("Select…")}</option>
                    {accounts.data?.filter((a) => a.role !== "viewer").map((a) => <option key={a.id} value={a.id}>{a.name}</option>)}
                  </Choose>
                </Field>
                {suggestion.needed && <Field label={t("Amount debited in {0}", paying?.currency)}><input inputMode="decimal" value={left} onChange={(e) => setTyped(e.target.value)} /></Field>}
                <Field label={t("Category")}>
                  <Choose value={categoryId} onChange={(e) => setCategoryId(e.target.value)}>
                    <option value="">{t("As set for the merchant")}</option>
                    {categories.data?.filter((c) => c.kind === "expense").map((c) => <option key={c.id} value={c.id}>{c.name}</option>)}
                  </Choose>
                </Field>
                {accounts.data?.some((a) => a.id === accountId) && <ProjectSelect value={project} onChange={setProject} currency={accounts.data.find((a) => a.id === accountId)!.currency} />}
                {paying && <CostSelect value={costs} onChange={setCosts} currency={paying.currency} totalMinor={paid} />}
                {typeof parts === "string" && <p className="error wide">{parts}</p>}
                <Field label={t("Visibility of details")}>
                  <select value={visibility} onChange={(e) => setVisibility(e.target.value)}>
                    <option value="">{t("Account default")}</option><option value="account">{t("Everyone on the account")}</option><option value="amount_only">{t("Amount only")}</option>
                  </select>
                </Field>
                <label className="check"><input type="checkbox" checked={keep} onChange={(e) => setKeep(e.target.checked)} />{t("Keep the photo in Documents")}</label>
                <button
                  className="primary"
                  disabled={!accountId || !!unreadable || typeof parts === "string" || apply.isPending || (suggestion.needed && !((parseMoney(left) ?? 0) > 0))}
                  onClick={async () => {
                    if (typeof parts === "string") return;
                    await save.mutateAsync(result());
                    const r = await apply.mutateAsync({ parts, accountId, visibility: visibility || null, categoryId: categoryId || null, paidMinor: suggestion.needed ? parseMoney(left) : null });
                    setApplied(r.lines);
                    if (keep) keeping.mutate(undefined);
                  }}
                >
                  {t("Add to ledger")}
                </button>
              </div>
            </>
          )}
          <ErrorText error={save.error ?? apply.error} />
        </>
      )}
      {(applied || s.status === "applied") && (
        <p>
          {tx("Booked on {0}.", date(on))}
          {accountId && <> <Link to={`/ledger?account=${accountId}&month=${on.slice(0, 7)}`}>{tx("Show in ledger ({0})", monthYear(on.slice(0, 7)))}</Link></>}
        </p>
      )}
      {applied && <Matched lines={applied} currency={currency} />}
      {s.status === "applied" && (s.documentId
        ? <p><Link to={`/documents/receipts?open=${s.documentId}`}>{t("The photo is kept in Documents")}</Link></p>
        : !s.imagePurgedAt && <p><button type="button" className="small" disabled={keeping.isPending} onClick={() => keeping.mutate(undefined)}>{t("Keep the photo in Documents")}</button></p>)}
      <ErrorText error={keeping.error} />
      {s.imagePurgedAt
        ? <p className="muted">{tx("The photo was deleted {0} after the receipt had been added. By default, photos are kept for 30 days.", date(s.imagePurgedAt))}</p>
        : s.contentType === "application/pdf"
          ? <><Preview file={{ versionId: id, contentType: s.contentType, title: t("Receipt photo"), url: `/api/receipts/scans/${id}/image` }} /><p><a href={`/api/receipts/scans/${id}/image`} target="_blank" rel="noopener">{t("Open the PDF")}</a></p></>
          : <img className="receipt-img" src={`/api/receipts/scans/${id}/image`} alt={t("Receipt photo")} />}
    </PanelCard>
  );
}

/** After applying: lines the app did not recognise can be matched to a product once; it learns them for this merchant. */
function Matched({ lines, currency }: { lines: AppliedLine[]; currency: string }) {
  const products = useQuery({ queryKey: ["products"], queryFn: () => api.get<Product[]>("/api/products") });
  const [state, setState] = useState(lines);
  // An item counted by weight or volume: one piece on the receipt can be 250 g of it.
  const [asked, setAsked] = useState<{ id: number; productId: string; unit: string; size: string } | null>(null);
  const [wrong, setWrong] = useState("");
  const match = useAction((b: { lineId: number; productId: string; packQty?: number }) => api.post(`/api/receipt-lines/${b.lineId}/match`, { productId: b.productId, learn: true, packQty: b.packQty ?? null }), [["stock"], ["products"], ["shopping"]]);
  const items = state.filter((l) => l.totalMinor > 0); // discounts and returned deposits aren't
  const save = (id: number, productId: string, packQty?: number) => match.mutate({ lineId: id, productId, packQty }, {
    onSuccess: () => {
      setAsked(null);
      const p = products.data?.find((x) => x.id === productId);
      setState(state.map((x) => (x.id === id ? { ...x, matched: true, productName: p?.name ?? "", unit: p?.unit ?? null, packQty: packQty ?? null } : x)));
    },
  });
  return (
    <div className="stack">
      <p className="pos">{tx("{0} {1} of {2} items recognised.", <b>{t("Added to the ledger.")}</b>, items.filter((l) => l.matched).length, items.length)}</p>
      <div className="list">
        {state.map((l) => (
          <div key={l.id}>
            <span>{l.text} <span className="muted">{money(l.totalMinor, currency || undefined)}</span></span>
            {l.matched ? <span className="chip green">{l.productName}{l.packQty !== null && l.packQty !== 1 && t(", {0} {1} per unit", decimal(l.packQty), word(l.unit))}</span>
              : l.totalMinor <= 0 ? <span className="muted small">{l.totalMinor < 0 ? t("Discount or return") : t("Free")}</span>
              : asked?.id === l.id ? (
              <form className="row" onSubmit={(e) => {
                e.preventDefault();
                const size = parseQuantity(asked.size);
                if (size === null) return setWrong(t("Enter the size of one unit in {0}", word(asked.unit)));
                setWrong("");
                save(l.id, asked.productId, size);
              }}>
                <label className="row small">{tx("One unit on the receipt is {0} {1}", <input className="w80" inputMode="decimal" value={asked.size} onChange={(e) => setAsked({ ...asked, size: e.target.value })} autoFocus required />, asked.unit)}</label>
                <button className="small primary" disabled={match.isPending}>{t("Save")}</button>
                <button type="button" className="small" onClick={() => setAsked(null)}>{t("Cancel")}</button>
              </form>
            ) : (
              <Choose aria-label={t("Product for {0}", l.text)} value="" className="fit"
                onChange={(e) => {
                  const productId = e.target.value;
                  if (!productId) return;
                  const unit = products.data?.find((p) => p.id === productId)?.unit ?? "pcs";
                  if (unit === "pcs") return save(l.id, productId);
                  setAsked({ id: l.id, productId, unit, size: decimal(l.packs[unit] ?? null) });
                }}>
                <option value="">{t("Match to item…")}</option>
                {products.data?.map((p) => <option key={p.id} value={p.id}>{p.name}</option>)}
              </Choose>
            )}
          </div>
        ))}
      </div>
      {wrong && <p className="error">{wrong}</p>}
      <ErrorText error={match.error} />
    </div>
  );
}
