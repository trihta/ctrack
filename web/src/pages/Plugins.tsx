import { useQuery } from "@tanstack/react-query";
import { useState } from "react";
import { api } from "../api";
import { PageHead, PanelForm, Split } from "../panel";
import { Empty, ErrorText, Loading, useAction } from "../ui";
import { language, t } from "../t";

interface Words { en: string; sl: string }
interface Plugin { id: string; name: Words; about: Words; may: string[]; hosts: string[]; storage: Words | null; runsOn: ("server" | "computer")[]; toTry: boolean; on: boolean; since: string | null; asks: string[] }

/** A plugin's own texts come with it, in every language of the app. */
const say = (w: Words) => w[language() as keyof Words] ?? w.en;
/** What can be allowed (src/Ctrack.Plugins/Plugin.cs, Rights). */
const rights: Record<string, string> = {
  "read:accounts": t("See the names and currencies of your accounts"), "add:entries": t("Enter payments into accounts you choose"), "add:dates": t("Show dates in your calendar"),
};

/** Extras the admin has installed. Everybody switches them on for themselves, after seeing what they may do. */
export function Plugins() {
  const list = useQuery({ queryKey: ["plugins"], queryFn: () => api.get<Plugin[]>("/api/plugins") });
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
  const [state, tone] = p.asks.length ? [t("wants to do more"), "amber"] : p.on ? [t("on"), "green"] : [t("off"), ""];
  return (
    <div className={`card${selected ? " selected" : ""}`} role="group" aria-label={say(p.name)}>
      <div className="row between"><h3>{say(p.name)}</h3><span className={`chip ${tone}`}>{state}</span></div>
      <span className="muted">{say(p.about)}</span>
      {p.toTry && <span className="muted small">{t("To try out, not for daily use.")}</span>}
      <div className="row bottom">
        {(!p.on || p.asks.length > 0) && <button type="button" className="small primary" onClick={onOpen}>{p.on ? t("Look at it") : t("Switch on")}</button>}
        {p.on && <button type="button" className="small" disabled={off.isPending} onClick={() => off.mutate(undefined)}>{t("Switch off")}</button>}
      </div>
      <ErrorText error={off.error} />
    </div>
  );
}

function Allow({ plugin: p, onClose }: { plugin: Plugin; onClose: () => void }) {
  const on = useAction(() => api.put(`/api/plugins/${p.id}`, { allow: p.may }), [["plugins"]]);
  return (
    <PanelForm title={say(p.name)} submit={p.on ? t("Allow it") : t("Switch on")} onClose={onClose} pending={on.isPending} error={on.error} onSubmit={() => on.mutate(undefined, { onSuccess: onClose })}>
      <p>{say(p.about)}</p>
      <h3>{t("What it may do for you")}</h3>
      <ul className="plain-list">{p.may.length ? p.may.map((m) => <li key={m}>{rights[m] ?? m}{p.asks.includes(m) && <b> · {t("new")}</b>}</li>) : <li>{t("Nothing of yours")}</li>}</ul>
      <p className="muted small">{p.hosts.length ? t("It talks to: {0}.", p.hosts.join(", ")) : t("It sends nothing out of this server.")} {t("It sees nothing else of yours.")}</p>
      {p.storage && <p className="muted small">{t("It keeps something itself, which nobody here can look into:")} {say(p.storage)}</p>}
    </PanelForm>
  );
}
