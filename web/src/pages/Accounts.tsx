import { useQuery } from "@tanstack/react-query";
import { useState } from "react";
import { Link } from "react-router";
import { api, type Account, type Category } from "../api";
import { parseMoney } from "../format";
import { Empty, ErrorText, Field, Loading, Money, Section, ShareSelect, useAction, useCommunities } from "../ui";

export function Accounts() {
  const accounts = useQuery({ queryKey: ["accounts"], queryFn: () => api.get<Account[]>("/api/accounts") });
  const communities = useCommunities();
  const communityName = (id: string | null) => communities.data?.find((c) => c.id === id)?.name;

  return (
    <main className="page">
      <h1>Accounts</h1>
      <div className="grid">
        <Section title="Your accounts">
          {accounts.isLoading ? <Loading /> : accounts.data?.length ? (
            <div className="stack">
              {accounts.data.map((a) => (
                <div className="card" key={a.id}>
                  <div className="row" style={{ justifyContent: "space-between" }}>
                    <span>
                      <Link to={`/ledger?account=${a.id}`}><b>{a.name}</b></Link><br />
                      <span className="muted">{a.kind === "virtual" ? "Envelope · " : ""}{a.type} · {a.currency} · you are {a.role}</span>
                    </span>
                    <span className="num" style={{ fontSize: 20 }}><Money minor={a.balanceMinor} currency={a.currency} /></span>
                  </div>
                  {a.communityId && <span className="muted">Shared with <b>{communityName(a.communityId) ?? "a community"}</b></span>}
                  {(a.role === "owner" || a.role === "manager") && <Sharing account={a} />}
                </div>
              ))}
            </div>
          ) : <Empty>No accounts yet. Create one on the right.</Empty>}
        </Section>
        <div className="stack" style={{ gap: 28 }}>
          <NewAccount />
          <Categories />
        </div>
      </div>
    </main>
  );
}

function NewAccount() {
  const [name, setName] = useState("");
  const [type, setType] = useState("checking");
  const [currency, setCurrency] = useState("EUR");
  const [opening, setOpening] = useState("");
  const [community, setCommunity] = useState("");
  const create = useAction((b: object) => api.post("/api/accounts", b), [["accounts"], ["networth"]]);
  return (
    <Section title="New account">
      <form
        className="fields"
        onSubmit={(e) => {
          e.preventDefault();
          create.mutate(
            { name, type, currency, openingMinor: parseMoney(opening) ?? 0, communityId: community || null },
            { onSuccess: () => { setName(""); setOpening(""); } },
          );
        }}
      >
        <Field label="Name" wide><input value={name} onChange={(e) => setName(e.target.value)} required placeholder="Joint household" /></Field>
        <Field label="Type">
          <select value={type} onChange={(e) => setType(e.target.value)}>
            {["checking", "savings", "cash", "credit", "investment", "loan"].map((t) => <option key={t}>{t}</option>)}
          </select>
        </Field>
        <Field label="Currency"><input value={currency} onChange={(e) => setCurrency(e.target.value.toUpperCase())} maxLength={3} /></Field>
        <Field label="Opening balance"><input inputMode="decimal" value={opening} onChange={(e) => setOpening(e.target.value)} placeholder="0,00" /></Field>
        <ShareSelect value={community} onChange={setCommunity} />
        <button className="primary" disabled={create.isPending}>Create</button>
      </form>
      <ErrorText error={create.error} />
    </Section>
  );
}

function Sharing({ account }: { account: Account }) {
  const [community, setCommunity] = useState(account.communityId ?? "");
  const [role, setRole] = useState("contributor");
  const [email, setEmail] = useState("");
  const [memberRole, setMemberRole] = useState("contributor");
  const share = useAction((b: object) => api.put(`/api/accounts/${account.id}/community`, b), [["accounts"]]);
  const addMember = useAction((b: object) => api.post(`/api/accounts/${account.id}/members`, b), [["accounts"]]);
  return (
    <details>
      <summary className="muted">Sharing</summary>
      <div className="stack" style={{ marginTop: 10 }}>
        <div className="fields">
          <ShareSelect value={community} onChange={setCommunity} label="Community" />
          <Field label="Their role">
            <select value={role} onChange={(e) => setRole(e.target.value)}>
              <option value="viewer">Viewer</option><option value="contributor">Contributor</option><option value="manager">Manager</option>
            </select>
          </Field>
          <button className="small" onClick={() => share.mutate({ communityId: community || null, role })}>Save</button>
        </div>
        <ErrorText error={share.error} />
        <form className="fields" onSubmit={(e) => { e.preventDefault(); addMember.mutate({ email, role: memberRole }, { onSuccess: () => setEmail("") }); }}>
          <Field label="Or add one person by email" wide><input type="email" value={email} onChange={(e) => setEmail(e.target.value)} required /></Field>
          <Field label="Role">
            <select value={memberRole} onChange={(e) => setMemberRole(e.target.value)}>
              <option value="viewer">Viewer</option><option value="contributor">Contributor</option><option value="manager">Manager</option>
            </select>
          </Field>
          <button className="small">Add</button>
        </form>
        <ErrorText error={addMember.error} />
        {addMember.isSuccess && <p className="muted">Added.</p>}
      </div>
    </details>
  );
}

function Categories() {
  const categories = useQuery({ queryKey: ["categories"], queryFn: () => api.get<Category[]>("/api/categories") });
  const [name, setName] = useState("");
  const [kind, setKind] = useState("expense");
  const [group, setGroup] = useState("");
  const [budget, setBudget] = useState("");
  const [community, setCommunity] = useState("");
  const create = useAction((b: object) => api.post("/api/categories", b), [["categories"]]);
  return (
    <Section title="Categories">
      <form
        className="fields"
        onSubmit={(e) => {
          e.preventDefault();
          create.mutate({ name, kind, group, monthlyBudgetMinor: parseMoney(budget), communityId: community || null }, { onSuccess: () => { setName(""); setBudget(""); } });
        }}
      >
        <Field label="Name"><input value={name} onChange={(e) => setName(e.target.value)} required placeholder="Groceries" /></Field>
        <Field label="Kind"><select value={kind} onChange={(e) => setKind(e.target.value)}><option>expense</option><option>income</option></select></Field>
        <Field label="Group"><input value={group} onChange={(e) => setGroup(e.target.value)} placeholder="Everyday" /></Field>
        <Field label="Monthly budget"><input inputMode="decimal" value={budget} onChange={(e) => setBudget(e.target.value)} /></Field>
        <ShareSelect value={community} onChange={setCommunity} />
        <button className="primary" disabled={create.isPending}>Add</button>
      </form>
      <ErrorText error={create.error} />
      {categories.data?.length ? (
        <div className="list">
          {categories.data.map((c) => (
            <div key={c.id}><span>{c.name} <span className="muted">{c.group}</span></span><span className="muted">{c.kind}{c.monthlyBudgetMinor ? ` · ${(c.monthlyBudgetMinor / 100).toFixed(0)}/month` : ""}</span></div>
          ))}
        </div>
      ) : <p className="muted">No categories yet.</p>}
    </Section>
  );
}
