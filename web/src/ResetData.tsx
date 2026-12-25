import { useQuery } from "@tanstack/react-query";
import { useState } from "react";
import { api } from "./api";
import { PanelCard } from "./panel";
import { ErrorText, Field, Loading, Section, useAction } from "./ui";

type Counts = Record<"accounts" | "entries" | "others" | "planned" | "assets" | "documents" | "projects" | "lists" | "shared", number>;

export function ResetSection({ open }: { open: () => void }) {
  return (
    <Section title="Reset my data">
      <p className="muted">Deletes everything you own in cTrack, so that you can start again. Your account, sign-in and settings stay.</p>
      <div className="row"><button type="button" className="danger" onClick={open}>Reset my data</button></div>
    </Section>
  );
}

const named: [keyof Counts, string, string][] = [
  ["accounts", "account", "accounts"], ["entries", "entry", "entries"], ["planned", "planned cost", "planned costs"], ["assets", "asset", "assets"],
  ["documents", "document", "documents"], ["projects", "project", "projects"], ["lists", "purchase list", "purchase lists"],
];

/** Says what goes and what stays before anything happens. There is no way back, so a word has to be typed. */
export function ResetForm({ close }: { close: () => void }) {
  const [word, setWord] = useState("");
  const counts = useQuery({ queryKey: ["my-data"], queryFn: () => api.get<Counts>("/api/sign-in/my-data"), gcTime: 0 });
  // Everything shown anywhere is out of date then: begin with a fresh page.
  const reset = useAction(async () => { await api.post("/api/sign-in/reset-data", { confirm: word }); window.location.replace("/"); }, []);
  const c = counts.data;
  return (
    <PanelCard title="Reset my data" label="Reset my data" onClose={close}>
      <ErrorText error={counts.error} />
      {!c ? !counts.error && <Loading /> : (
        <form className="stack" aria-label="Reset" onSubmit={(e) => { e.preventDefault(); reset.mutate(undefined); }}>
          <p><b>This can't be undone.</b> It deletes:</p>
          <ul>
            {named.filter(([k]) => c[k] > 0).map(([k, one, many]) => <li key={k}><b>{c[k]}</b> {c[k] === 1 ? one : many}{k === "entries" && c.others > 0 && `, ${c.others} of them made by other people`}</li>)}
            <li>your forecasts, stock, contacts, categories, locations and receipt photos</li>
          </ul>
          {c.shared > 0 && <p className="warn">You share {c.shared} of your things with others. They lose them, too.</p>}
          <p>What stays:</p>
          <ul>
            <li>your account, sign-in, settings and agents</li>
            <li>your communities and what belongs to them. To clear those too, delete the community on its page.</li>
            <li>what other people own, and what you entered on their accounts</li>
          </ul>
          <p className="muted">Copies you or the server made before keep the old data. <a href="/api/export" download>Export your data first</a> if you may want it again.</p>
          <Field label="Type RESET to confirm"><input value={word} onChange={(e) => setWord(e.target.value)} autoComplete="off" autoCapitalize="characters" spellCheck={false} /></Field>
          <ErrorText error={reset.error} />
          <div className="row"><button className="danger" disabled={word !== "RESET" || reset.isPending}>{reset.isPending ? "Deleting…" : "Delete my data"}</button><button type="button" onClick={close}>Cancel</button></div>
        </form>
      )}
    </PanelCard>
  );
}
