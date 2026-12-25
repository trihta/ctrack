import { useQueryClient, type QueryKey } from "@tanstack/react-query";
import { useState } from "react";
import type { HomeChoice } from "./home";
import { PanelForm } from "./panel";
import { suggestions, type Language, type Suggestion, type SuggestionList } from "./suggestionLists";
import { Field, ShareSelect, useDefaults } from "./ui";
import { language as spoken, t, tx } from "./t";

const same = (a: string, b: string) => a.trim().toLocaleLowerCase() === b.trim().toLocaleLowerCase();

/** Fills a list in one go: tick suggestions, or paste names of your own. What is already in the list is left out. */
export function Suggestions({ what, existing, add, keys, onClose }: {
  what: SuggestionList; existing: { name: string }[]; add: (s: Suggestion, home: HomeChoice) => Promise<unknown>; keys: QueryKey[]; onClose: () => void;
}) {
  const qc = useQueryClient();
  const defaults = useDefaults();
  const [language, setLanguage] = useState<Language>(spoken() === "sl" ? "sl" : "en");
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
    <PanelForm title={t("Add several")} onClose={onClose} disabled={!todo.length || done !== null} submit={done !== null ? t("Adding {0} of {1}…", done, todo.length) : todo.length ? t("Add {0}", todo.length) : t("Choose what to add")} error={error} onSubmit={() => void submit()}>
      <div className="seg" role="group" aria-label={t("Language of the suggestions")}>
        {([["en", "English"], ["sl", "Slovenščina"]] as const).map(([id, label]) => (
          <button key={id} type="button" aria-pressed={language === id} onClick={() => { setLanguage(id); setChosen(new Set()); }}>{label}</button>
        ))}
      </div>
      {offered.length > 0 ? (
        <div className="suggest">
          <label className="check"><input type="checkbox" checked={picked.length === offered.length} onChange={(e) => toggle(offered.map((s) => s.name), e.target.checked)} /><b>{tx("All {0} suggestions", offered.length)}</b></label>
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
      ) : <p className="muted">{t("All suggestions are already in your list.")}</p>}
      <Field label={t("Or paste your own, one per line")}><textarea value={own} onChange={(e) => setOwn(e.target.value)} rows={3} /></Field>
      <ShareSelect value={community} onChange={setCommunity} />
    </PanelForm>
  );
}
