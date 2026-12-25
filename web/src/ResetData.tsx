import { useQuery } from "@tanstack/react-query";
import { useState } from "react";
import { Link } from "react-router";
import { api } from "./api";
import { PanelCard } from "./panel";
import { ErrorText, Field, Loading, Section, useAction } from "./ui";
import { language, t, told, tx } from "./t";

type Counts = Record<"accounts" | "entries" | "others" | "planned" | "assets" | "documents" | "projects" | "lists" | "shared", number>;

export function ResetSection({ open }: { open: (what: "reset" | "delete") => void }) {
  return (
    <>
      <Section title={t("Reset my data")}>
        <p className="muted">{t("Deletes everything you own in {app}, so that you can start again. Your account, sign-in and settings stay.")}</p>
        <div className="row"><button type="button" className="danger" onClick={() => open("reset")}>{t("Reset my data")}</button></div>
      </Section>
      <Section title={t("Delete my account")}>
        <p className="muted">{t("Deletes everything you own and your sign-in. Afterwards nobody can sign in with it any more.")}</p>
        <div className="row"><button type="button" className="danger" onClick={() => open("delete")}>{t("Delete my account")}</button></div>
      </Section>
    </>
  );
}

const named: [keyof Counts, (n: number) => string][] = [
  ["accounts", (n) => (n === 1 ? t("1 account") : t("{0} accounts", n))], ["entries", (n) => (n === 1 ? t("1 entry") : t("{0} entries", n))],
  ["planned", (n) => (n === 1 ? t("1 planned cost") : t("{0} planned costs", n))], ["assets", (n) => (n === 1 ? t("1 asset") : t("{0} assets", n))],
  ["documents", (n) => (n === 1 ? t("1 document") : t("{0} documents", n))], ["projects", (n) => (n === 1 ? t("1 project") : t("{0} projects", n))],
  ["lists", (n) => (n === 1 ? t("1 purchase list") : t("{0} purchase lists", n))],
];

type Left = { say: string | null; commands: string[] };
/** What remains elsewhere has to be read before the page is gone, also when the account is: so it stops everything until it is confirmed. */
function leave({ say, commands }: Left) {
  const about = [say && told(say), ...commands.map((c) => t("The key remains on your computer. To delete it, run {0} there.", c))].filter(Boolean);
  if (about.length) window.alert(about.join("\n\n"));
  window.location.replace("/");
}

/** Says what goes and what stays before anything happens. There is no way back, so a word has to be typed. */
export function ResetForm({ close }: { close: () => void }) {
  const [word, setWord] = useState("");
  const counts = useQuery({ queryKey: ["my-data"], queryFn: () => api.get<Counts>("/api/sign-in/my-data"), gcTime: 0 });
  // Everything shown anywhere is out of date then: begin with a fresh page.
  const reset = useAction(async () => { leave(await api.post<Left>("/api/sign-in/reset-data", { confirm: word, language: language() })); }, []);
  const c = counts.data;
  return (
    <PanelCard title={t("Reset my data")} label={t("Reset my data")} onClose={close}>
      <ErrorText error={counts.error} />
      {!c ? !counts.error && <Loading /> : (
        <form className="stack" aria-label={t("Reset")} onSubmit={(e) => { e.preventDefault(); reset.mutate(undefined); }}>
          <p>{tx("{0} It deletes:", <b>{t("This can't be undone.")}</b>)}</p>
          <ul>
            {named.filter(([k]) => c[k] > 0).map(([k, say]) => <li key={k}>{say(c[k])}{k === "entries" && c.others > 0 && t(", {0} of them made by other people", c.others)}</li>)}
            <li>{t("your forecasts, stock, contacts, categories, locations and receipt photos")}</li>
          </ul>
          {c.shared > 0 && <p className="warn">{tx("You share {0} of your things with others. They lose them, too.", c.shared)}</p>}
          <p>{t("What stays:")}</p>
          <ul>
            <li>{t("your account, sign-in, settings and agents")}</li>
            <li>{t("your communities and what belongs to them. To clear those too, delete the community on its page.")}</li>
            <li>{t("what other people own, and what you entered on their accounts")}</li>
          </ul>
          <p className="muted">{tx("Copies you or the server made before keep the old data. {0} if you may want it again.", <a href="/api/export" download>{t("Export your data first")}</a>)}</p>
          <Field label={t("Type RESET to confirm")}><input value={word} onChange={(e) => setWord(e.target.value)} autoComplete="off" autoCapitalize="characters" spellCheck={false} /></Field>
          <ErrorText error={reset.error} />
          <div className="row"><button className="danger" disabled={word !== "RESET" || reset.isPending}>{reset.isPending ? t("Deleting…") : t("Delete my data")}</button><button type="button" onClick={close}>{t("Cancel")}</button></div>
        </form>
      )}
    </PanelCard>
  );
}

/** The same, and the account with it. Communities with other people in them are passed on first, so that nobody loses theirs. */
export function DeleteForm({ close }: { close: () => void }) {
  const [word, setWord] = useState("");
  const counts = useQuery({ queryKey: ["my-data"], queryFn: () => api.get<Counts>("/api/sign-in/my-data"), gcTime: 0 });
  const mine = useQuery({ queryKey: ["to-pass-on"], queryFn: () => api.get<{ id: string; name: string }[]>("/api/sign-in/to-pass-on"), gcTime: 0 });
  const remove = useAction(async () => { leave(await api.post<Left>("/api/sign-in/delete-account", { confirm: word, language: language() })); }, []);
  const c = counts.data;
  return (
    <PanelCard title={t("Delete my account")} label={t("Delete my account")} onClose={close}>
      <ErrorText error={counts.error ?? mine.error} />
      {!c || !mine.data ? !counts.error && !mine.error && <Loading /> : mine.data.length > 0 ? (
        <div className="stack">
          <p>{t("Other people are in communities you own. Pass each on to another member, or delete it, then come back here:")}</p>
          <ul>{mine.data.map((m) => <li key={m.id}><Link to={`/communities/${m.id}`}>{m.name}</Link></li>)}</ul>
        </div>
      ) : (
        <form className="stack" aria-label={t("Delete my account")} onSubmit={(e) => { e.preventDefault(); remove.mutate(undefined); }}>
          <p>{tx("{0} It deletes:", <b>{t("This can't be undone.")}</b>)}</p>
          <ul>
            {named.filter(([k]) => c[k] > 0).map(([k, say]) => <li key={k}>{say(c[k])}</li>)}
            <li>{t("your forecasts, stock, contacts, categories, locations and receipt photos")}</li>
            <li>{t("your sign-in, settings, agents, and communities only you are in")}</li>
          </ul>
          {c.shared > 0 && <p className="warn">{t("You share {0} of your things with others. They lose them, too.", c.shared)}</p>}
          <p>{t("What you entered on other people's accounts and in their communities stays there, without your name.")}</p>
          <p className="muted">{tx("Copies you or the server made before keep the old data. {0} if you may want it again.", <a href="/api/export" download>{t("Export your data first")}</a>)}</p>
          <p className="muted">{t("You can join again later like anybody else, and start from nothing.")}</p>
          <Field label={t("Type DELETE to confirm")}><input value={word} onChange={(e) => setWord(e.target.value)} autoComplete="off" autoCapitalize="characters" spellCheck={false} /></Field>
          <ErrorText error={remove.error} />
          <div className="row"><button className="danger" disabled={word !== "DELETE" || remove.isPending}>{remove.isPending ? t("Deleting…") : t("Delete my account")}</button><button type="button" onClick={close}>{t("Cancel")}</button></div>
        </form>
      )}
    </PanelCard>
  );
}
