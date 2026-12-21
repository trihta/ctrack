import { useMutation, useQuery, useQueryClient, type QueryKey } from "@tanstack/react-query";
import { cloneElement, isValidElement, useId, type ReactElement, type ReactNode } from "react";
import { api, type Community } from "./api";
import { money, visibilityLabel } from "./format";

export function Money({ minor, currency, signed, kind }: { minor: number | null | undefined; currency?: string; signed?: boolean; kind?: string }) {
  if (minor === null || minor === undefined) return <span className="muted">—</span>;
  const value = kind === "expense" ? -minor : minor;
  const cls = signed ? (value < 0 ? "neg" : value > 0 ? "pos" : "") : "";
  return <span className={cls}>{signed && value > 0 ? "+" : ""}{money(value, currency)}</span>;
}

export function Section({ title, actions, children }: { title: ReactNode; actions?: ReactNode; children: ReactNode }) {
  return (
    <section className="section">
      <header><h2>{title}</h2>{actions}</header>
      {children}
    </section>
  );
}

/** A labelled control. The label points at the control by id, so a select's options never become part of its name. */
export function Field({ label, wide, children }: { label: string; wide?: boolean; children: ReactElement<{ id?: string }> }) {
  const id = useId();
  return (
    <div className={`f${wide ? " wide" : ""}`}>
      <label htmlFor={id}>{label}</label>
      {isValidElement(children) ? cloneElement(children, { id }) : children}
    </div>
  );
}

export function ErrorText({ error }: { error: unknown }) {
  if (!error) return null;
  return <p className="error" role="alert">{error instanceof Error ? error.message : String(error)}</p>;
}

export function Loading({ what = "Loading" }: { what?: string }) {
  return <p className="muted">{what}…</p>;
}

export function Empty({ children }: { children: ReactNode }) {
  return <div className="empty">{children}</div>;
}

export function VisibilityChip({ v }: { v: string }) {
  const cls = v === "account" ? "chip green" : v === "amount_only" ? "chip" : "chip dark";
  return <span className={cls}>{visibilityLabel[v] ?? v}</span>;
}

/** A mutation that refreshes the given queries when it succeeds. */
export function useAction<TArgs, TResult = unknown>(fn: (args: TArgs) => Promise<TResult>, invalidate: QueryKey[]) {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: fn,
    onSuccess: () => Promise.all(invalidate.map((key) => qc.invalidateQueries({ queryKey: key }))),
  });
}

export function useCommunities() {
  return useQuery({ queryKey: ["communities"], queryFn: () => api.get<Community[]>("/api/communities") });
}

/** "Personal" or one of the user's communities. */
export function ShareSelect({ value, onChange, label = "Shared with" }: { value: string; onChange: (v: string) => void; label?: string }) {
  const { data } = useCommunities();
  return (
    <Field label={label}>
      <select value={value} onChange={(e) => onChange(e.target.value)}>
        <option value="">Only me</option>
        {data?.map((c) => <option key={c.id} value={c.id}>{c.name}</option>)}
      </select>
    </Field>
  );
}
