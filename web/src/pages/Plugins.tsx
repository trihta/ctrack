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
  "read:accounts": t("See the names and currencies of your accounts"), "add:entries": t("Enter payments into accounts you choose"), "add:dates": t("Show dates in your calendar"),
};

const places = {
  computer: [t("On my computer"), t("Only you have what it stores. Nobody who runs the server can get at it. It works while your computer is on, and you install a small program for Windows or Linux.")],
  server: [t("On the server"), t("Nothing to install, and it works also when your computer is off. What it stores is encrypted, and other people and the admin console can't get at it, but whoever has full control of the server could.")],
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
        <p className="muted">{t("Extras for those who want them. Whoever runs this server chooses which ones there are; you choose which ones you use.")}</p>
        <ErrorText error={list.error} />
        {list.isLoading ? <Loading /> : list.data?.length ? <div className="cards wide-cards">{list.data.map((p) => <Card key={p.id} plugin={p} selected={p.id === open} onOpen={() => setOpen(p.id)} />)}</div>
          : !list.error && <Empty>{t("There are no plugins on this server.")}</Empty>}
      </Split>
    </main>
  );
}

function Card({ plugin: p, selected, onOpen }: { plugin: Plugin; selected: boolean; onOpen: () => void }) {
  const off = useAction(() => api.del(`/api/plugins/${p.id}`), [["plugins"]]);
  const gone = useAction(() => api.del<{ say: string | null; command: string | null }>(`/api/plugins/${p.id}/data?language=${language()}`), [["plugins"], ["plugin", p.id], ...sourceKeys]);
  const [state, tone] = p.asks.length ? [t("wants to do more"), "amber"] : p.on ? [t("on"), "green"] : [t("off"), ""];
  return (
    <div className={`card${selected ? " selected" : ""}`} role="group" aria-label={say(p.name)}>
      <div className="row between"><h3>{say(p.name)}</h3><span className={`chip ${tone}`}>{state}</span></div>
      <span className="muted">{say(p.about)}</span>
      {p.toTry && <span className="muted small">{t("To try out, not for daily use.")}</span>}
      <div className="row bottom">
        {(!p.on || p.asks.length > 0) && <button type="button" className="small primary" onClick={onOpen}>{p.on ? t("Look at it") : t("Switch on")}</button>}
        {p.on && p.pages.map((x) => <Link key={x.id} className="btn small" to={`/p/${p.id}/${x.id}`}>{p.pages.length === 1 ? t("Open") : say(x.title)}</Link>)}
        {p.on && <button type="button" className="small" disabled={off.isPending} onClick={() => off.mutate(undefined)}>{t("Switch off")}</button>}
        {(p.on || p.kept) && <button type="button" className="small danger" disabled={gone.isPending} onClick={() => window.confirm(t("Remove everything of yours in {0} and switch it off? It can't be brought back. What it entered into your accounts stays.", say(p.name))) && gone.mutate(undefined)}>{t("Remove my data")}</button>}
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
    <PanelForm title={say(p.name)} submit={p.on ? t("Allow it") : t("Switch on")} onClose={onClose} pending={on.isPending} error={on.error} onSubmit={() => on.mutate(undefined, { onSuccess: onClose })}>
      <p>{say(p.about)}</p>
      <h3>{t("What it may do for you")}</h3>
      <ul className="plain-list">{p.may.length ? p.may.map((m) => <li key={m}>{rights[m] ?? m}{p.asks.includes(m) && <b> · {t("new")}</b>}</li>) : <li>{t("Nothing of yours")}</li>}</ul>
      <p className="muted small">{p.hosts.length ? t("It talks to: {0}.", p.hosts.join(", ")) : t("It sends nothing out of this server.")} {t("It sees nothing else of yours.")}</p>
      {p.storage && <p className="muted small">{t("It keeps something itself, which nobody here can look into:")} {say(p.storage)}</p>}
      {p.runsOn.length > 1 && (p.kept ? <p className="muted small">{p.kept === "computer" ? t("It runs on your computer. To change that, remove your data first.") : t("It runs on the server. To change that, remove your data first.")}</p> : (
        <fieldset className="checks places"><legend><h3>{t("Where should it run?")}</h3></legend>
          {p.runsOn.map((where) => (
            <label key={where} className="check"><input type="radio" name="runs" checked={runs === where} onChange={() => setRuns(where)} /> <span className="stack"><b>{places[where][0]}</b><span className="muted small">{places[where][1]}</span></span></label>
          ))}
        </fieldset>
      ))}
    </PanelForm>
  );
}
