import { useState } from "react";
import { Link } from "react-router";
import { api } from "../api";
import { PageHead, PanelForm, Split } from "../panel";
import { Empty, ErrorText, Loading, useAction } from "../ui";
import { sourceKeys } from "../sources";
import { say, usePlugins, type Plugin } from "../plugins";
import { language, t, told, tx } from "../t";

/** What can be allowed (src/Ctrack.Plugins/Plugin.cs, Rights). */
const rights: Record<string, string> = {
  "read:accounts": t("View the names and currencies of your accounts"), "add:entries": t("Record payments in the accounts you select"), "add:dates": t("Show dates in your calendar"),
};

const places = {
  computer: [t("On my computer"), t("The stored data remains on your computer and cannot be accessed by the server administrator. The plugin works while your computer is switched on. Requires a small program for Windows or Linux.")],
  server: [t("On the server"), t("No installation required. The plugin also works while your computer is switched off. The stored data is encrypted and cannot be accessed by other users or through the admin console. A person with full control of the server could access it.")],
};

/** Extras the admin has installed. Everybody switches them on for themselves, after seeing what they may do. */
export function Plugins() {
  const list = usePlugins();
  const [open, setOpen] = useState<string | null>(null);
  const close = () => setOpen(null);
  const chosen = list.data?.find((p) => p.id === open);
  return (
    <main className="page">
      <PageHead title={t("Plugins")} />
      <Split id={open ?? ""} onClose={close} panel={chosen && <Allow plugin={chosen} onClose={close} />}>
        <p className="muted">{t("Optional extensions. The server administrator determines which plugins are available. You decide which ones to use.")}</p>
        <ErrorText error={list.error} />
        {list.isLoading ? <Loading /> : list.data?.length ? <div className="cards wide-cards">{list.data.map((p) => <Card key={p.id} plugin={p} selected={p.id === open} onOpen={() => setOpen(p.id)} />)}</div>
          : !list.error && <Empty>{t("No plugins are available on this server.")}</Empty>}
      </Split>
    </main>
  );
}

function Card({ plugin: p, selected, onOpen }: { plugin: Plugin; selected: boolean; onOpen: () => void }) {
  const off = useAction(() => api.del(`/api/plugins/${p.id}`), [["plugins"]]);
  const gone = useAction(() => api.del<{ say: string | null; command: string | null }>(`/api/plugins/${p.id}/data?language=${language()}`), [["plugins"], ["plugin", p.id], ...sourceKeys]);
  const [state, tone] = p.asks.length ? [t("requests more permissions"), "amber"] : p.on ? [t("on"), "green"] : [t("off"), ""];
  return (
    <div className={`card${selected ? " selected" : ""}`} role="group" aria-label={say(p.name)}>
      <div className="row between"><h3>{say(p.name)}</h3><span className={`chip ${tone}`}>{state}</span></div>
      <span className="muted">{say(p.about)}</span>
      {p.toTry && <span className="muted small">{t("For evaluation only. Not intended for daily use.")}</span>}
      <div className="row bottom">
        {(!p.on || p.asks.length > 0) && <button type="button" className="small primary" onClick={onOpen}>{p.on ? t("Show") : t("Turn on")}</button>}
        {p.on && p.pages.map((x) => <Link key={x.id} className="btn small" to={`/p/${p.id}/${x.id}`}>{p.pages.length === 1 ? t("Open") : say(x.title)}</Link>)}
        {p.on && <button type="button" className="small" disabled={off.isPending} onClick={() => off.mutate(undefined)}>{t("Turn off")}</button>}
        {(p.on || p.kept) && <button type="button" className="small danger" disabled={gone.isPending} onClick={() => window.confirm(t("Delete all your data in {0} and turn the plugin off? This action cannot be undone. Entries recorded in your accounts are kept.", say(p.name))) && gone.mutate(undefined)}>{t("Remove my data")}</button>}
      </div>
      {gone.data?.say && <p className="warn small" role="status">{told(gone.data.say)}</p>}
      {gone.data?.command && <p className="warn small" role="status">{tx("The key remains on your computer. To delete it, run {0} there.", <code>{gone.data.command}</code>)}</p>}
      <ErrorText error={off.error ?? gone.error} />
    </div>
  );
}

function Allow({ plugin: p, onClose }: { plugin: Plugin; onClose: () => void }) {
  const [runs, setRuns] = useState(p.kept ?? p.runs ?? p.runsOn[0]);
  const on = useAction(() => api.put(`/api/plugins/${p.id}`, { allow: p.may, runs }), [["plugins"]]);
  return (
    <PanelForm title={say(p.name)} submit={p.on ? t("Allow") : t("Turn on")} onClose={onClose} pending={on.isPending} error={on.error} onSubmit={() => on.mutate(undefined, { onSuccess: onClose })}>
      <p>{say(p.about)}</p>
      <h3>{t("Permissions")}</h3>
      <ul className="plain-list">{p.may.length ? p.may.map((m) => <li key={m}>{rights[m] ?? m}{p.asks.includes(m) && <b> · {t("new")}</b>}</li>) : <li>{t("No access to your data")}</li>}</ul>
      <p className="muted small">{p.hosts.length ? t("Connects to: {0}.", p.hosts.join(", ")) : t("It does not send data outside this server.")} {t("It has no access to your other data.")}</p>
      {p.storage && <p className="muted small">{t("This plugin has its own protected storage:")} {say(p.storage)}</p>}
      {p.runsOn.length > 1 && (p.kept ? <p className="muted small">{p.kept === "computer" ? t("The plugin runs on your computer. To change this, remove your data first.") : t("The plugin runs on the server. To change this, remove your data first.")}</p> : (
        <fieldset className="checks places"><legend><h3>{t("Location")}</h3></legend>
          {p.runsOn.map((where) => (
            <label key={where} className="check"><input type="radio" name="runs" checked={runs === where} onChange={() => setRuns(where)} /> <span className="stack"><b>{places[where][0]}</b><span className="muted small">{places[where][1]}</span></span></label>
          ))}
        </fieldset>
      ))}
    </PanelForm>
  );
}
