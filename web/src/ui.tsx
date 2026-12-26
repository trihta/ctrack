import { Choose } from "./Choose";
import { useMutation, useQuery, useQueryClient, type QueryKey } from "@tanstack/react-query";
import { Fragment, cloneElement, isValidElement, useId, type ReactElement, type ReactNode } from "react";
import { api, type Community, type Home, type Preferences } from "./api";
import { money, visibilityLabel } from "./format";
import { communityOf, isOwn, own, settle, type HomeChoice, type RecordKind } from "./home";
import { Icon } from "./icons";
import { t } from "./t";

export function Money({ minor, currency, signed, kind }: { minor: number | null | undefined; currency?: string; signed?: boolean; kind?: string }) {
  if (minor === null || minor === undefined) return <span className="muted">—</span>;
  const value = kind === "expense" ? -minor : minor;
  const cls = signed ? (value > 0 ? "pos" : "") : "";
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

export function Loading({ what = t("Loading") }: { what?: string }) {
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

/**
 * Deletes the record whose own page is open. The list it was in is asked for again; its page is not, because there is nothing left to show.
 */
export function useRemoval(fn: () => Promise<unknown>, list: string, also: QueryKey[] = []) {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: fn,
    onSuccess: () => Promise.all([qc.invalidateQueries({ queryKey: [list], exact: true, refetchType: "all" }), ...also.map((queryKey) => qc.invalidateQueries({ queryKey }))]),
  });
}

/** The user's defaults. The app loads them before the first page, so they are there when a form opens. */
export function useDefaults(): Preferences {
  const { data } = useQuery({ queryKey: ["preferences"], queryFn: () => api.get<Preferences>("/api/preferences") });
  return data ?? {
    receiptReader: "server", receiptAgentId: null, keepReceipts: false, defaultCurrency: "EUR", defaultVisibility: null,
    defaultAccountId: null, defaultCommunityId: null, ledgerShowsAll: false, locale: null, language: "en",
    own: { defaultCurrency: null, defaultVisibility: null, ledgerShowsAll: null, locale: null, language: null },
    system: { defaultCurrency: "EUR", defaultVisibility: "by_account", ledgerShowsAll: false, locale: "browser", language: "en", languageForced: false }, phoneBar: null,
  };
}

export function useCommunities() {
  return useQuery({ queryKey: ["communities"], queryFn: () => api.get<Community[]>("/api/communities") });
}

/** "Personal" or one of the user's communities. */
/**
 * Whose a record is. Only me, shared with a community (stays mine and leaves with me), or the community's own (stays there).
 * Give the record when editing: only its owner may change this, and handing over can't be undone.
 */
export function ShareSelect({ value, onChange, record, label = t("Belongs to") }: { value: HomeChoice; onChange: (v: HomeChoice) => void; record?: Home | null; label?: string }) {
  const { data } = useCommunities();
  const name = (id: string | null) => data?.find((c) => c.id === id)?.name ?? t("a community");
  const fixed = record?.communityOwned ? name(record.communityId) : record && !record.mine ? (record.communityId ? t("Another person, shared with {0}", name(record.communityId)) : t("Another person")) : null;
  if (fixed) return <Field label={label} wide><select disabled value=""><option value="">{fixed}</option></select></Field>;
  return (
    <Field label={label} wide>
      <Choose value={value} onChange={(e) => {
        const next = e.target.value;
        if (record && isOwn(next) && !window.confirm(giveWarning(name(communityOf(next))))) return;
        onChange(next);
      }}>
        <option value="">{t("Only me")}</option>
        {data?.filter((c) => c.myRole !== "viewer").map((c) => (
          <Fragment key={c.id}>
            <option value={c.id}>{t("Me, shared with {0}", c.name)}</option>
            <option value={own(c.id)}>{c.name}</option>
          </Fragment>
        ))}
      </Choose>
    </Field>
  );
}

/** Hands one of the caller's own records to a community, after a warning. Shows nothing when there is nothing to hand over or nobody to give it to. */
export function GiveTo({ kind, id, record, invalidate }: { kind: RecordKind; id: string; record: Home; invalidate: QueryKey[] }) {
  const { data } = useCommunities();
  const give = useAction((choice: HomeChoice) => settle(kind, id, choice, record), invalidate);
  const mayGet = data?.filter((c) => c.myRole !== "viewer") ?? [];
  if (!record.mine || mayGet.length === 0) return null;
  return (
    <div className="fields">
      <Field label={t("Transfer to a community")}>
        <Choose value="" disabled={give.isPending} onChange={(e) => {
          const c = mayGet.find((x) => x.id === e.target.value);
          if (c && window.confirm(giveWarning(c.name))) give.mutate(own(c.id));
        }}>
          <option value="">{t("Select…")}</option>
          {mayGet.map((c) => <option key={c.id} value={c.id}>{c.name}</option>)}
        </Choose>
      </Field>
      <ErrorText error={give.error} />
    </div>
  );
}

const giveWarning = (name: string) => t("Transfer this record to {0} permanently? It remains there if you leave the community, and the transfer cannot be reversed.", name);

/** For tables: who a record belongs to. */
export function useHomeName() {
  const { data } = useCommunities();
  return (r: Home & { sharedAccountId?: string | null }) => {
    const name = data?.find((c) => c.id === r.communityId)?.name ?? t("A community");
    if (r.communityOwned) return name;
    if (r.communityId) return r.mine ? t("Me, shared with {0}", name) : t("Shared with {0}", name);
    return r.sharedAccountId ? t("Shared on an account") : t("Only me");
  };
}

/** A button that opens the camera (on phones) or the file picker, which takes several files at once. */
export function FileButton({ label, onFiles, camera, primary, disabled, className = "" }: {
  label: ReactNode; onFiles: (files: File[]) => void; camera?: boolean; primary?: boolean; disabled?: boolean; className?: string;
}) {
  return (
    <label className={`btn filebtn${primary ? " primary" : ""}${disabled ? " disabled" : ""} ${className}`}>
      {camera && <Icon name="camera" size={18} />}{label}
      <input type="file" accept="image/*,application/pdf" disabled={disabled} {...(camera ? { capture: "environment" as const } : { multiple: true })}
        onChange={(e) => { const files = Array.from(e.target.files ?? []); e.target.value = ""; onFiles(files); }} />
    </label>
  );
}
