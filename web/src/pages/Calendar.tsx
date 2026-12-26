import { Choose } from "../Choose";
import { keepPreviousData, useQuery } from "@tanstack/react-query";
import { useState } from "react";
import { Link } from "react-router";
import { api } from "../api";
import { addDays, date, dateTime, money, monthYear, shiftMonth, thisMonth, today } from "../format";
import { Icon } from "../icons";
import { PageHead, PanelCard, Split } from "../panel";
import { ErrorText, Field, Loading, useAction, useCommunities } from "../ui";
import { usePlugins } from "../plugins";
import { Picker } from "../Picker";
import { language, t, tx } from "../t";

type Kind = "planned" | "loan" | "source" | "document" | "notice" | "warranty" | "food" | "project-start" | "project-end" | "plugin";
interface Day { kind: Kind; id: string; on: string; title: string; minor: number | null; currency: string | null; communityId: string | null; mine: boolean }
type Group = "payments" | "documents" | "warranties" | "food" | "projects" | "plugins";

const groups: [Group, string, Kind[]][] = [
  ["payments", t("Payments"), ["planned", "loan", "source"]], ["documents", t("Documents"), ["document", "notice"]], ["warranties", t("Warranties"), ["warranty"]],
  ["food", t("Food"), ["food"]], ["projects", t("Projects"), ["project-start", "project-end"]], ["plugins", t("Plugins"), ["plugin"]],
];
const groupOf = (kind: Kind) => groups.find(([, , kinds]) => kinds.includes(kind))![0];
/** What a date means, where the name alone doesn't say it. */
const means: Record<Kind, string> = {
  planned: "", loan: t("instalment"), source: t("approve access again"), document: t("ends"), notice: t("notice deadline"), warranty: t("warranty ends"), food: t("best before"), "project-start": t("starts"), "project-end": t("target date"), plugin: "",
};
const linkOf = (d: Day) => d.kind === "planned" || d.kind === "loan" ? "/planned" : d.kind === "document" || d.kind === "notice" ? `/documents?open=${d.id}`
  : d.kind === "warranty" ? "/inventory" : d.kind === "food" ? "/consumables" : d.kind === "plugin" ? "/settings/plugins" : d.kind === "source" ? "/accounts" : `/projects/${d.id}`;

/** Monday first. */
const weekdays = Array.from({ length: 7 }, (_, i) => new Date(2024, 0, 1 + i).toLocaleDateString(language(), { weekday: "short" }));
const weekday = (day: string) => (new Date(`${day}T00:00:00`).getDay() + 6) % 7;
const longDay = (day: string) => new Date(`${day}T00:00:00`).toLocaleDateString(language(), { weekday: "long" });

/** Every date the app knows, by month. Made of what is entered elsewhere: nothing is added here. */
export function Calendar() {
  const [month, setMonth] = useState(thisMonth());
  const [off, setOff] = useState<Group[]>([]);
  const [whose, setWhose] = useState("");
  const [panel, setPanel] = useState<string | null>(null); // a day, or "feed"
  const communities = useCommunities();
  const usesPlugins = !!usePlugins().data?.some((p) => p.on);
  const first = `${month}-01`;
  const last = addDays(`${shiftMonth(month, 1)}-01`, -1);
  const from = addDays(first, -weekday(first));
  const to = addDays(last, 6 - weekday(last));
  const days = useQuery({ queryKey: ["calendar", from, to], queryFn: () => api.get<Day[]>(`/api/calendar?from=${from}&to=${to}`), placeholderData: keepPreviousData, staleTime: 0 });

  const shown = groups.filter(([id]) => id !== "plugins" || usesPlugins);
  const all = (days.data ?? []).filter((d) => !off.includes(groupOf(d.kind)) && (!whose || (whose === "me" ? d.communityId === null : d.communityId === whose)));
  const on = (day: string) => all.filter((d) => d.on === day);
  const listed = [...new Set(all.map((d) => d.on))].filter((d) => d >= first && d <= last);
  const grid: string[] = [];
  for (let d = from; d <= to; d = addDays(d, 1)) grid.push(d);
  const go = (m: string) => { setMonth(m); setPanel((p) => (p === "feed" ? p : null)); };
  const close = () => setPanel(null);

  return (
    <main className="page">
      <PageHead title={t("Calendar")}>
        <div className="stepper">
          <button type="button" aria-label={t("Previous month")} onClick={() => go(shiftMonth(month, -1))}><Icon name="left" size={16} /></button>
          <input type="month" aria-label={t("Month")} value={month} onChange={(e) => go(e.target.value || thisMonth())} />
          <button type="button" aria-label={t("Next month")} onClick={() => go(shiftMonth(month, 1))}><Icon name="right" size={16} /></button>
        </div>
        <button type="button" onClick={() => setPanel("feed")}>{t("Add to phone calendar")}</button>
      </PageHead>
      <Split id={panel ?? ""} onClose={close} panel={panel === "feed" ? <Feed onClose={close} /> : panel && (
        <PanelCard title={`${longDay(panel)}, ${date(panel)}`} label={date(panel)} onClose={close}>
          {on(panel).length ? <Dates days={on(panel)} /> : <p className="muted">{t("No dates on this day.")}</p>}
        </PanelCard>
      )}>
        <div className="fields">
          <Field label={t("Content")}>
            <Picker options={shown.map(([id, name]) => ({ id, name, mark: <span className={`caldot ${id}`} aria-hidden="true" /> }))} chosen={shown.map(([id]) => id).filter((id) => !off.includes(id))}
              onChange={(ids) => setOff(shown.map(([id]) => id).filter((id) => !ids.includes(id)))} all={t("All dates")} label={t("Content to show")} />
          </Field>
          {!!communities.data?.length && <Field label={t("Belongs to")}><Choose value={whose} onChange={(e) => setWhose(e.target.value)}>
            <option value="">{t("Everyone")}</option><option value="me">{t("Only me")}</option>
            {communities.data.map((c) => <option key={c.id} value={c.id}>{c.name}</option>)}
          </Choose></Field>}
        </div>
        <ErrorText error={days.error} />
        {days.isLoading ? <Loading /> : <>
          <table className="calendar hide-sm" aria-label={monthYear(month)}>
            <thead><tr>{weekdays.map((d) => <th key={d} scope="col">{d}</th>)}</tr></thead>
            <tbody>
              {Array.from({ length: grid.length / 7 }, (_, w) => (
                <tr key={grid[w * 7]}>
                  {grid.slice(w * 7, w * 7 + 7).map((day) => {
                    const here = on(day);
                    return (
                      <td key={day} className={`${day < first || day > last ? "out" : ""}${day === today() ? " today" : ""}${panel === day ? " selected" : ""}`}>
                        <button type="button" className="calday" aria-label={here.length ? t("{0}, {1} dates", date(day), here.length) : date(day)} onClick={() => setPanel(day)}>
                          <span className="no">{Number(day.slice(8))}</span>
                          {here.slice(0, here.length > 3 ? 2 : 3).map((d) => <span key={d.kind + d.id} className={`calitem ${groupOf(d.kind)}`}>{d.title}</span>)}
                          {here.length > 3 && <span className="muted small">{t("{0} more", here.length - 2)}</span>}
                        </button>
                      </td>
                    );
                  })}
                </tr>
              ))}
            </tbody>
          </table>
          <div className="show-sm caldays">
            {listed.length ? listed.map((day) => (
              <section key={day}>
                <h2 className={day === today() ? "pos" : undefined}>{longDay(day)}, {date(day)}{day === today() && ` · ${t("Today")}`}</h2>
                <Dates days={on(day)} />
              </section>
            )) : <p className="empty">{t("No dates in this month.")}</p>}
          </div>
          <p className="muted small">{t("These dates are taken from planned costs, loans, documents, warranties, stock and projects. Edit them there.")}</p>
        </>}
      </Split>
    </main>
  );
}

function Dates({ days }: { days: Day[] }) {
  return (
    <ul className="caldates">
      {days.map((d) => (
        <li key={d.kind + d.id}>
          <span className={`dot ${groupOf(d.kind)}`} aria-hidden="true" />
          <span className="what"><Link to={linkOf(d)}>{d.title}</Link>{means[d.kind] && <span className="muted small">{means[d.kind]}</span>}</span>
          {d.minor !== null && <span className="num">{money(d.minor, d.currency ?? undefined)}</span>}
        </li>
      ))}
    </ul>
  );
}

interface FeedState { kinds: Group[]; amounts: boolean; createdAt: string; lastReadAt: string | null }

/** An address that the calendar on a phone reads by itself. It has a secret in it and is shown once. */
function Feed({ onClose }: { onClose: () => void }) {
  const state = useQuery({ queryKey: ["calendar-feed"], queryFn: () => api.get<{ feed: FeedState | null }>("/api/calendar/feed") });
  if (!state.data) return <PanelCard title={t("Add to phone calendar")} label={t("Add to phone calendar")} onClose={onClose}>{state.error ? <ErrorText error={state.error} /> : <Loading />}</PanelCard>;
  return <FeedForm feed={state.data.feed} onClose={onClose} />;
}

function FeedForm({ feed, onClose }: { feed: FeedState | null; onClose: () => void }) {
  const [kinds, setKinds] = useState<Group[]>(feed?.kinds ?? groups.map(([id]) => id));
  const [amounts, setAmounts] = useState(feed?.amounts ?? false);
  const [address, setAddress] = useState<string | null>(null);
  const [copied, setCopied] = useState(false);
  const keys = [["calendar-feed"]];
  const make = useAction((b: object) => api.post<{ path: string }>("/api/calendar/feed", b), keys);
  const save = useAction((b: object) => api.put("/api/calendar/feed", b), keys);
  const stop = useAction(() => api.del("/api/calendar/feed"), keys);
  const usesPlugins = !!usePlugins().data?.some((p) => p.on);
  const body = { kinds, amounts };
  const create = () => make.mutate(body, { onSuccess: (r) => { setCopied(false); setAddress(window.location.origin + r.path); } });

  return (
    <PanelCard title={t("Add to phone calendar")} label={t("Add to phone calendar")} onClose={onClose}>
      <form className="stack" aria-label={t("Add to phone calendar")} onSubmit={(e) => { e.preventDefault(); if (feed) save.mutate(body); else create(); }}>
        <p>{t("Display these dates in the calendar on your phone. {app} provides an address for this purpose; changes appear within a few hours.")}</p>
        {address && <>
          <Field label={t("Address")}><input readOnly value={address} onFocus={(e) => e.target.select()} /></Field>
          <div className="row"><button type="button" className="primary" onClick={() => void navigator.clipboard.writeText(address).then(() => setCopied(true), () => { /* not allowed here: it can be marked by hand */ })}>{copied ? t("Copied") : t("Copy")}</button>
            <a className="btn" href={address.replace(/^https?:/, "webcal:")}>{t("Open in the calendar")}</a></div>
          <p className="warn small">{t("This address is displayed only once. Anyone who has it can view these dates without signing in. Do not share it.")}</p>
          <ul className="small">
            <li>{tx("{0} on a computer, open Google Calendar, select + next to Other calendars, then From URL, and enter the address.", <b>{t("Google Calendar:")}</b>)}</li>
            <li>{tx("{0} select Open in the calendar.", <b>iPhone:</b>)}</li>
            <li>{tx("{0} Add calendar, then Subscribe from web.", <b>Outlook:</b>)}</li>
          </ul>
        </>}
        <fieldset className="checks"><legend>{t("Content")}</legend>
          {groups.filter(([id]) => id !== "plugins" || usesPlugins || kinds.includes(id)).map(([id, name]) => (
            <label key={id} className="check"><input type="checkbox" checked={kinds.includes(id)} onChange={(e) => { save.reset(); setKinds(e.target.checked ? [...kinds, id] : kinds.filter((k) => k !== id)); }} /> {name}</label>
          ))}
          <label className="check"><input type="checkbox" checked={amounts} onChange={(e) => { save.reset(); setAmounts(e.target.checked); }} /> {t("Include payment amounts")}</label>
        </fieldset>
        <p className="muted small">{t("Names and dates are transferred to the provider of that calendar, e.g. Google or Apple.")}</p>
        <ErrorText error={make.error ?? save.error ?? stop.error} />
        {feed ? <>
          <div className="row"><button className="primary" disabled={!kinds.length || save.isPending}>{t("Save")}</button>{save.isSuccess && <span className="pos" role="status">{t("The settings have been saved.")}</span>}</div>
          <p className="muted small">{feed.lastReadAt ? t("Last retrieved {0}.", dateTime(feed.lastReadAt)) : t("Not used by a calendar yet.")}</p>
          {!address && <div className="row">
            <button type="button" disabled={!kinds.length || make.isPending} onClick={() => window.confirm(t("Create a new address? Calendars that use the current address will no longer be updated.")) && create()}>{t("New address")}</button>
            <button type="button" className="danger" disabled={stop.isPending} onClick={() => window.confirm(t("Stop sharing? Calendars that use this address will no longer be updated.")) && stop.mutate(undefined, { onSuccess: onClose })}>{t("Stop")}</button>
          </div>}
        </> : <div className="row"><button className="primary" disabled={!kinds.length || make.isPending}>{t("Create address")}</button></div>}
      </form>
    </PanelCard>
  );
}
