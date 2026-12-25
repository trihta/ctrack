import { Choose } from "./Choose";
import { useQuery } from "@tanstack/react-query";
import { api, type Project, type ProjectDetail } from "./api";
import { Field } from "./ui";
import { t, tx } from "./t";

export interface ProjectChoice { projectId: string | null; lineId: string | null }
export const noProject: ProjectChoice = { projectId: null, lineId: null };

/** Assigns an entry after it has been saved. Nothing to do when it had no project and gets none. */
export async function assign(entryId: string, next: ProjectChoice, before: ProjectChoice = noProject): Promise<void> {
  if (next.projectId !== before.projectId || next.lineId !== before.lineId) await api.put(`/api/entries/${entryId}/project`, next);
}

/** Which project the money is for, and optionally which line of its estimate. Hidden for people without open projects. */
export function ProjectSelect({ value, onChange, currency }: { value: ProjectChoice; onChange: (v: ProjectChoice) => void; currency: string }) {
  const projects = useQuery({ queryKey: ["projects"], queryFn: () => api.get<Project[]>("/api/projects") });
  const detail = useQuery({ queryKey: ["projects", value.projectId], queryFn: () => api.get<ProjectDetail>(`/api/projects/${value.projectId}`), enabled: !!value.projectId });
  const open = (projects.data ?? []).filter((p) => p.id === value.projectId || (p.canEdit && p.status !== "done"));
  const chosen = open.find((p) => p.id === value.projectId);
  if (!open.length) return null;
  return (
    <>
      <Field label={t("Project")}>
        <Choose value={value.projectId ?? ""} onChange={(e) => onChange({ projectId: e.target.value || null, lineId: null })}>
          <option value="">{t("None")}</option>
          {open.map((p) => <option key={p.id} value={p.id}>{p.name}</option>)}
        </Choose>
      </Field>
      {value.projectId && (
        <Field label={t("Project line")}>
          <Choose value={value.lineId ?? ""} onChange={(e) => onChange({ ...value, lineId: e.target.value || null })}>
            <option value="">{t("Not in the estimate")}</option>
            {detail.data?.sections.map((s) => (
              <optgroup key={s.id} label={s.name}>{detail.data.lines.filter((l) => l.sectionId === s.id).map((l) => <option key={l.id} value={l.id}>{l.text}</option>)}</optgroup>
            ))}
          </Choose>
        </Field>
      )}
      {chosen && chosen.currency !== currency && <p className="muted small wide">{t("The project counts it in {0}, at the rate of its date.", chosen.currency)}</p>}
      {chosen?.communityId && <p className="muted small wide">{tx("All members of {0} can view the date and amount of this entry.", chosen.name)}</p>}
    </>
  );
}
