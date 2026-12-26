import { useState } from "react";
import { Link, useNavigate } from "react-router";
import type { CostCentre } from "../api";
import { useCostCentres } from "../costs";
import { CurrencySelect } from "../CurrencySelect";
import { money } from "../format";
import { createIn, saveIn, startHome } from "../home";
import { NewButton, PageHead, PanelForm, Split } from "../panel";
import { Pager, usePages } from "../paging";
import { Empty, ErrorText, Field, Loading, ShareSelect, useAction, useDefaults, useHomeName } from "../ui";
import { t } from "../t";

/** What something costs, such as the household, whoever paid. One tile each. */
export function CostCentres() {
  const go = useNavigate();
  const centres = useCostCentres();
  const [adding, setAdding] = useState(false);
  const home = useHomeName();
  const { shown, pages } = usePages(centres.data ?? []);
  const close = () => setAdding(false);
  return (
    <main className="page">
      <PageHead title={t("Cost centres")}><NewButton onClick={() => setAdding(true)}>{t("New cost centre")}</NewButton></PageHead>
      <Split id={adding ? "new" : ""} onClose={close} panel={adding && <CentreForm centre={null} onClose={close} onSaved={(id) => go(`/cost-centres/${id}`)} />}>
        <p className="muted">{t("Track what something costs you, such as the household or a car, regardless of who pays and from which account. A cost centre does not hold money: payments remain in their accounts.")}</p>
        <ErrorText error={centres.error} />
        {centres.isLoading ? <Loading /> : shown.length ? (<>
          <div className="cards tiles">
            {shown.map((c) => (
              <Link key={c.id} to={`/cost-centres/${c.id}`} className={`card${c.archived ? " finished" : ""}`} aria-label={t("Open {0}", c.name)}>
                <span className="head"><b>{c.name}</b>{c.archived && <span className="chip">{t("Inactive")}</span>}</span>
                <span className="muted small">{home(c)}</span>
                <span className="facts">
                  <span><span className="muted">{t("This month")}</span><b className="num">{money(c.monthMinor, c.currency)}</b></span>
                  <span><span className="muted">{t("Last month")}</span><b className="num">{money(c.previousMinor, c.currency)}</b></span>
                  <span><span className="muted">{t("Last 12 months")}</span><b className="num">{money(c.yearMinor, c.currency)}</b></span>
                </span>
              </Link>
            ))}
          </div>
          <Pager pages={pages} of="cost centres" /></>
        ) : !centres.error && <Empty>{t("No cost centres yet. Add your first cost centre, e.g. Household.")}</Empty>}
      </Split>
    </main>
  );
}

export function CentreForm({ centre: c, onClose, onSaved }: { centre: CostCentre | null; onClose: () => void; onSaved: (id: string) => void }) {
  const defaults = useDefaults();
  const [name, setName] = useState(c?.name ?? "");
  const [note, setNote] = useState(c?.note ?? "");
  const [currency, setCurrency] = useState(c?.currency ?? defaults.defaultCurrency);
  const [community, setCommunity] = useState(startHome(c, defaults.defaultCommunityId));
  const save = useAction((b: object) => (c ? saveIn("cost-centre", `/api/cost-centres/${c.id}`, c.id, b, community, c) : createIn("cost-centre", "/api/cost-centres", b, community)), [["cost-centres"]]);
  return (
    <PanelForm title={c ? t("Edit cost centre") : t("New cost centre")} onClose={onClose} pending={save.isPending} error={save.error} onSubmit={() => save.mutate({ name, note: note || null, currency }, { onSuccess: onSaved })}>
      <div className="fields">
        <Field label={t("Name")} wide><input value={name} onChange={(e) => setName(e.target.value)} maxLength={100} required autoFocus placeholder={t("Household")} /></Field>
        <ShareSelect value={community} onChange={setCommunity} record={c} />
        <Field label={t("Currency")}><CurrencySelect value={currency} onChange={setCurrency} /></Field>
        <Field label={t("Note")} wide><textarea rows={2} value={note} maxLength={2000} onChange={(e) => setNote(e.target.value)} /></Field>
      </div>
      {community && <p className="muted small">{t("All members of the community can view the date, amount and payer of each assigned payment. Shop, category and account are visible only to those who already have access to them.")}</p>}
    </PanelForm>
  );
}
