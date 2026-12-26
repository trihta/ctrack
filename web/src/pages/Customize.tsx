import { Choose } from "../Choose";
import { useQueryClient } from "@tanstack/react-query";
import { api, type Preferences } from "../api";
import { Icon } from "../icons";
import { PageHead } from "../panel";
import { barOf, placeOf, places, usualBar } from "../places";
import { ErrorText, Field, useAction, useDefaults } from "../ui";
import { t } from "../t";

/** How the app looks for this person. So far: which four pages stand beside the + at the bottom on a phone. Saved with every choice, so one sees it in the bar at once. */
export function Customize() {
  const qc = useQueryClient();
  const { phoneBar } = useDefaults();
  const bar = barOf(phoneBar);
  const save = useAction((b: { bar: string[] | null }) => api.put("/api/preferences/phone-bar", b), [["preferences"]]);
  const set = (next: string[] | null) => save.mutate({ bar: next }, {
    onSuccess: () => qc.setQueryData<Preferences>(["preferences"], (p) => p && { ...p, phoneBar: next }),
  });
  // A page that is in the bar already changes places with the one that was here.
  const choose = (i: number, path: string) => set(bar.map((p, j) => (j === i ? path : p === path ? bar[i] : p)));

  return (
    <main className="page">
      <PageHead title={t("UI customization")} />
      <h2>{t("Bottom bar on phones")}</h2>
      <p className="muted">{t("Select the four buttons displayed next to the green + button at the bottom of the screen. All other pages are available from the menu at the top right.")}</p>
      <div className="barview" aria-hidden="true">
        {bar.map((path, i) => {
          const place = placeOf(path)!;
          return [i === 2 && <span key="add" className="plus"><Icon name="plus" size={26} /></span>, <span key={path}><Icon name={place.icon} />{place.short}</span>];
        })}
      </div>
      <div className="barform">
        {bar.map((path, i) => (
          <Field key={i} label={t("Position {0}", i + 1)}>
            <Choose value={path} disabled={save.isPending} onChange={(e) => choose(i, e.target.value)}>
              {places.map((p) => <option key={p.path} value={p.path}>{p.name}</option>)}
            </Choose>
          </Field>
        ))}
      </div>
      {bar.join() !== usualBar.join() && <p><button type="button" disabled={save.isPending} onClick={() => set(null)}>{t("Restore to defaults")}</button></p>}
      <ErrorText error={save.error} />
    </main>
  );
}
