import { useQueryClient, type QueryKey } from "@tanstack/react-query";
import { useState } from "react";
import type { HomeChoice } from "./home";
import { Icon } from "./icons";
import { suggestions, type Language, type Suggestion, type SuggestionList } from "./suggestionLists";
import { ErrorText, Field, ShareSelect, useDefaults } from "./ui";

const same = (a: string, b: string) => a.trim().toLocaleLowerCase() === b.trim().toLocaleLowerCase();

/** Fills a list in one go: tick suggestions, or paste names of your own. What is already in the list is left out. */
export function Suggestions({ what, existing, add, keys, onClose }: {
  what: SuggestionList; existing: { name: string }[]; add: (s: Suggestion, home: HomeChoice) => Promise<unknown>; keys: QueryKey[]; onClose: () => void;
}) {
  const qc = useQueryClient();
  const defaults = useDefaults();
  const [language, setLanguage] = useState<Language>((defaults.locale ?? navigator.language).startsWith("sl") ? "sl" : "en");
  const [chosen, setChosen] = useState<Set<string>>(new Set());
  const [own, setOwn] = useState("");
  const [community, setCommunity] = useState(defaults.defaultCommunityId ?? "");
  const [done, setDone] = useState<number | null>(null);
  const [error, setError] = useState<unknown>(null);

  const missing = (name: string) => !existing.some((e) => same(e.name, name));
  const offered = suggestions[language][what].filter((s) => missing(s.name));
  const groups = [...new Set(offered.map((s) => s.group))];
  const pasted = own.split("\n").map((l) => l.trim()).filter(Boolean)
    .filter((name, i, all) => missing(name) && all.findIndex((x) => same(x, name)) === i)
    .map((name): Suggestion => ({ name, group: "" }));
  const picked = offered.filter((s) => chosen.has(s.name));
  const todo = [...picked, ...pasted.filter((p) => !picked.some((s) => same(s.name, p.name)))];

  const toggle = (names: string[], on: boolean) => {
    const next = new Set(chosen);
    names.forEach((n) => (on ? next.add(n) : next.delete(n)));
    setChosen(next);
  };

  const submit = async () => {
    setError(null);
    let n = 0;
    setDone(0);
    try {
      // One after another; if one fails, those before it are in the list and are no longer offered.
      for (const s of todo) {
        await add(s, community);
        setDone(++n);
      }
      onClose();
    } catch (e) {
      setError(e);
      setDone(null);
    } finally {
      await Promise.all(keys.map((key) => qc.invalidateQueries({ queryKey: key })));
    }
  };

  return (
    <form className="card" aria-label="Add several" onSubmit={(e) => { e.preventDefault(); submit(); }}>
      <div className="head"><h3>Add several</h3><button type="button" className="icon" aria-label="Close" onClick={onClose}><Icon name="close" size={18} /></button></div>
      <div className="seg" role="group" aria-label="Language of the suggestions">
        {([["en", "English"], ["sl", "Slovenščina"]] as const).map(([id, label]) => (
          <button key={id} type="button" aria-pressed={language === id} onClick={() => { setLanguage(id); setChosen(new Set()); }}>{label}</button>
        ))}
      </div>
      {offered.length > 0 ? (
        <div className="suggest">
          <label className="check"><input type="checkbox" checked={picked.length === offered.length} onChange={(e) => toggle(offered.map((s) => s.name), e.target.checked)} /><b>All {offered.length} suggestions</b></label>
          {groups.map((group) => {
            const names = offered.filter((s) => s.group === group).map((s) => s.name);
            return (
              <fieldset key={group}>
                <legend><label className="check"><input type="checkbox" checked={names.every((n) => chosen.has(n))} onChange={(e) => toggle(names, e.target.checked)} /><b>{group}</b></label></legend>
                {names.map((n) => <label key={n} className="check"><input type="checkbox" checked={chosen.has(n)} onChange={(e) => toggle([n], e.target.checked)} />{n}</label>)}
              </fieldset>
            );
          })}
        </div>
      ) : <p className="muted">All suggestions are already in your list.</p>}
      <Field label="Or paste your own, one per line"><textarea value={own} onChange={(e) => setOwn(e.target.value)} rows={3} /></Field>
      <ShareSelect value={community} onChange={setCommunity} />
      <button className="primary" disabled={!todo.length || done !== null}>{done !== null ? `Adding ${done} of ${todo.length}…` : todo.length ? `Add ${todo.length}` : "Choose what to add"}</button>
      <ErrorText error={error} />
    </form>
  );
}
