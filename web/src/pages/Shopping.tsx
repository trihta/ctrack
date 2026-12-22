import { useQuery } from "@tanstack/react-query";
import { useState } from "react";
import { Link } from "react-router";
import { api, type ShoppingItem } from "../api";
import { money } from "../format";
import { createIn } from "../home";
import { Empty, ErrorText, Field, Loading, ShareSelect, useAction, useDefaults } from "../ui";

const perBase: Record<string, string> = { g: "kg", kg: "kg", ml: "l", l: "l", pcs: "piece" };

export function Shopping() {
  const list = useQuery({ queryKey: ["shopping"], queryFn: () => api.get<ShoppingItem[]>("/api/shopping") });
  const [text, setText] = useState("");
  const [community, setCommunity] = useState(useDefaults().defaultCommunityId ?? "");
  const add = useAction((b: object) => createIn("shopping", "/api/shopping", b, community), [["shopping"]]);
  const done = useAction((id: string) => api.post(`/api/shopping/${id}/done`, {}), [["shopping"]]);
  const remove = useAction((id: string) => api.del(`/api/shopping/${id}`), [["shopping"]]);

  return (
    <main className="page narrow">
      <h1>Shopping list</h1>
      <form className="fields" onSubmit={(e) => { e.preventDefault(); add.mutate({ text }, { onSuccess: () => setText("") }); }}>
        <Field label="Add" wide><input value={text} onChange={(e) => setText(e.target.value)} required placeholder="Lemons" /></Field>
        <ShareSelect value={community} onChange={setCommunity} />
        <button className="primary" disabled={add.isPending}>Add</button>
      </form>
      <ErrorText error={add.error} />
      {list.isLoading ? <Loading /> : list.data?.length ? (
        <div className="list">
          {list.data.map((s) => (
            <div key={s.id}>
              <label className="check" style={{ alignItems: "flex-start" }}>
                <input type="checkbox" onChange={() => done.mutate(s.id)} aria-label={`Bought ${s.text}`} />
                <span>
                  <b>{s.text}</b>{s.qty ? ` × ${s.qty}` : ""}{" "}
                  {s.source === "low_stock" && <span className="chip red">Low stock</span>}
                  {s.source === "recurring" && <span className="chip green">Due</span>}
                  <br />
                  <span className="muted small">
                    {s.cheapestStore && s.cheapestPricePerBaseMinor !== null
                      ? `Cheapest recently: ${s.cheapestStore} ${money(s.cheapestPricePerBaseMinor)}/${perBase[s.unit ?? "pcs"] ?? "unit"}`
                      : s.addedBy ? `Added by ${s.addedBy}` : ""}
                  </span>
                </span>
              </label>
              <button className="small" onClick={() => remove.mutate(s.id)} aria-label={`Remove ${s.text}`}>Remove</button>
            </div>
          ))}
        </div>
      ) : <Empty>The list is empty. Items below their minimum are added automatically.</Empty>}
      <p className="muted">After shopping, <Link to="/receipts">scan the receipt</Link>: it ticks items off and adds them to your consumables.</p>
    </main>
  );
}
