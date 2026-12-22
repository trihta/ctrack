import { useQuery } from "@tanstack/react-query";
import { useState, type ReactNode } from "react";
import { useSearchParams } from "react-router";
import { api, type Category, type Location, type LocationType, type Payee, type Product } from "../api";
import { minorToInput, money, parseMoney } from "../format";
import { Icon } from "../icons";
import { Suggestions } from "../Suggestions";
import { Empty, ErrorText, Field, Loading, ShareSelect, useAction, useCommunities, useDefaults } from "../ui";

const lists: [string, string][] = [["categories", "Categories"], ["items", "Items"], ["locations", "Locations"], ["location-types", "Location types"], ["payees", "Payees"]];

/** Everything the user can choose from elsewhere in the app, in one place. */
export function Lists() {
  const [params, setParams] = useSearchParams();
  const list = lists.some(([id]) => id === params.get("list")) ? params.get("list")! : "categories";
  return (
    <main className="page">
      <div>
        <h1>Lists</h1>
        <p className="muted">What you can choose from when you add entries, receipts and stock.</p>
      </div>
      <div className="seg" role="group" aria-label="List">
        {lists.map(([id, label]) => <button key={id} type="button" aria-pressed={id === list} onClick={() => setParams({ list: id }, { replace: true })}>{label}</button>)}
      </div>
      {list === "categories" && <Categories />}
      {list === "items" && <Items />}
      {list === "locations" && <Locations />}
      {list === "location-types" && <LocationTypes />}
      {list === "payees" && <Payees />}
    </main>
  );
}

function useCommunityName() {
  const { data } = useCommunities();
  return (id: string | null, shared?: string | null) => (id ? data?.find((c) => c.id === id)?.name ?? "A community" : shared ? "An account" : "Only me");
}

/** The table on the left, the form for a new or chosen row on the right. */
function ListPage<T extends { id: string; name: string; archived?: boolean }>({ one, rows, loading, empty, columns, cells, form, fill }: {
  one: string; rows: T[] | undefined; loading: boolean; empty: string;
  columns: { label: string; num?: boolean; hideSm?: boolean }[]; cells: (row: T) => ReactNode[];
  form: (row: T | null, close: () => void) => ReactNode; fill?: (close: () => void) => ReactNode;
}) {
  const [panel, setPanel] = useState<string | null>(null);
  const [showArchived, setShowArchived] = useState(false);
  const archived = rows?.filter((r) => r.archived).length ?? 0;
  const shown = rows?.filter((r) => showArchived || !r.archived) ?? [];
  const chosen = rows?.find((r) => r.id === panel) ?? null;
  const cls = (c: { num?: boolean; hideSm?: boolean }) => `${c.num ? "num" : ""}${c.hideSm ? " hide-sm" : ""}`;
  return (
    <>
      <div className="row">
        <button type="button" className="primary" onClick={() => setPanel("new")}><Icon name="plus" size={16} />New {one}</button>
        {fill && <button type="button" onClick={() => setPanel("fill")}>Add several</button>}
        {archived > 0 && <label className="check"><input type="checkbox" checked={showArchived} onChange={(e) => setShowArchived(e.target.checked)} /> Show archived ({archived})</label>}
      </div>
      <div className="split">
        <div className="main">
          {loading ? <Loading /> : shown.length ? (
            <div className="scroll">
              <table>
                <thead><tr><th>Name</th>{columns.map((c) => <th key={c.label} className={cls(c)}>{c.label}</th>)}<th aria-label="Actions" /></tr></thead>
                <tbody>
                  {shown.map((r) => (
                    <tr key={r.id} className={panel === r.id ? "selected" : undefined}>
                      <td><b>{r.name}</b>{r.archived && <span className="chip">Archived</span>}</td>
                      {cells(r).map((cell, i) => <td key={columns[i].label} className={cls(columns[i])}>{cell}</td>)}
                      <td className="right"><button type="button" className="small" aria-label={`Edit ${r.name}`} onClick={() => setPanel(r.id)}>Edit</button></td>
                    </tr>
                  ))}
                </tbody>
              </table>
            </div>
          ) : <Empty>{empty}</Empty>}
        </div>
        {(panel === "new" || chosen) && <div className="panel" key={panel}>{form(panel === "new" ? null : chosen, () => setPanel(null))}</div>}
        {panel === "fill" && fill && <div className="panel">{fill(() => setPanel(null))}</div>}
      </div>
    </>
  );
}

function Form({ title, onSubmit, onClose, pending, error, extra, children }: {
  title: string; onSubmit: () => void; onClose: () => void; pending: boolean; error: unknown; extra?: ReactNode; children: ReactNode;
}) {
  return (
    <form className="card" aria-label={title} onSubmit={(e) => { e.preventDefault(); onSubmit(); }}>
      <div className="head"><h3>{title}</h3><button type="button" className="icon" aria-label="Close" onClick={onClose}><Icon name="close" size={18} /></button></div>
      <div className="fields">{children}</div>
      <div className="row"><button className="primary" disabled={pending}>Save</button>{extra}</div>
      <ErrorText error={error} />
    </form>
  );
}

function Categories() {
  const categories = useQuery({ queryKey: ["categories", "all"], queryFn: () => api.get<Category[]>("/api/categories?archived=true") });
  const sharedWith = useCommunityName();
  return (
    <ListPage
      one="category" rows={categories.data} loading={categories.isLoading} empty="No categories yet. Add the first one, such as Groceries."
      columns={[{ label: "Group", hideSm: true }, { label: "Type" }, { label: "Monthly budget", num: true }, { label: "Shared with", hideSm: true }]}
      cells={(c) => [c.group, c.kind === "income" ? "Income" : "Expense", c.monthlyBudgetMinor ? money(c.monthlyBudgetMinor) : "", sharedWith(c.communityId)]}
      form={(c, close) => <CategoryForm category={c} onClose={close} />}
      fill={(close) => <Suggestions what="categories" existing={categories.data ?? []} onClose={close} keys={[["categories"]]}
        add={(s, communityId) => api.post("/api/categories", { name: s.name, kind: s.income ? "income" : "expense", group: s.group, communityId })} />}
    />
  );
}

function CategoryForm({ category, onClose }: { category: Category | null; onClose: () => void }) {
  const defaults = useDefaults();
  const [name, setName] = useState(category?.name ?? "");
  const [kind, setKind] = useState<string>(category?.kind ?? "expense");
  const [group, setGroup] = useState(category?.group ?? "");
  const [budget, setBudget] = useState(minorToInput(category?.monthlyBudgetMinor));
  const [community, setCommunity] = useState(category ? category.communityId ?? "" : defaults.defaultCommunityId ?? "");
  const save = useAction((archived: boolean) => {
    const body = { name, group, monthlyBudgetMinor: parseMoney(budget), communityId: community || null };
    return category ? api.put(`/api/categories/${category.id}`, { ...body, archived }) : api.post("/api/categories", { ...body, kind });
  }, [["categories"]]);
  const submit = (archived: boolean) => save.mutate(archived, { onSuccess: onClose });
  return (
    <Form
      title={category ? "Edit category" : "New category"} onSubmit={() => submit(category?.archived ?? false)} onClose={onClose} pending={save.isPending} error={save.error}
      extra={category && <button type="button" onClick={() => submit(!category.archived)}>{category.archived ? "Bring back" : "Archive"}</button>}
    >
      <Field label="Name" wide><input value={name} onChange={(e) => setName(e.target.value)} required placeholder="Groceries" /></Field>
      {!category && <Field label="Type"><select value={kind} onChange={(e) => setKind(e.target.value)}><option value="expense">Expense</option><option value="income">Income</option></select></Field>}
      <Field label="Group"><input value={group} onChange={(e) => setGroup(e.target.value)} placeholder="Household" /></Field>
      <Field label="Monthly budget"><input inputMode="decimal" value={budget} onChange={(e) => setBudget(e.target.value)} placeholder="0,00" /></Field>
      <ShareSelect value={community} onChange={setCommunity} />
    </Form>
  );
}

function Items() {
  const products = useQuery({ queryKey: ["products", "all"], queryFn: () => api.get<Product[]>("/api/products?archived=true") });
  const sharedWith = useCommunityName();
  return (
    <ListPage
      one="item" rows={products.data} loading={products.isLoading} empty="No items yet. Items are what you buy again: milk, coffee, detergent."
      columns={[{ label: "Unit" }, { label: "Counted at home", hideSm: true }, { label: "At home", num: true }, { label: "Minimum", num: true, hideSm: true }, { label: "Shared with", hideSm: true }]}
      cells={(p) => [p.unit, p.trackMode === "stock" ? "Yes" : "Prices only", p.trackMode === "stock" ? p.onHand : "", p.minQty ?? "", sharedWith(p.communityId, p.sharedAccountId)]}
      form={(p, close) => <ItemForm product={p} onClose={close} />}
      fill={(close) => <Suggestions what="items" existing={products.data ?? []} onClose={close} keys={[["products"]]}
        add={(s, communityId) => api.post("/api/products", { name: s.name, unit: "pcs", trackMode: "stock", isFood: s.food ?? false, communityId })} />}
    />
  );
}

function ItemForm({ product, onClose }: { product: Product | null; onClose: () => void }) {
  const defaults = useDefaults();
  const locations = useQuery({ queryKey: ["locations"], queryFn: () => api.get<Location[]>("/api/locations") });
  const [name, setName] = useState(product?.name ?? "");
  const [unit, setUnit] = useState(product?.unit ?? "pcs");
  const [mode, setMode] = useState<string>(product?.trackMode ?? "stock");
  const [min, setMin] = useState(product?.minQty?.toString() ?? "");
  const [keeps, setKeeps] = useState(product?.keepsOpenedDays?.toString() ?? "");
  const [food, setFood] = useState(product?.isFood ?? true);
  const [place, setPlace] = useState(product?.defaultLocationId ?? "");
  const [community, setCommunity] = useState(product ? product.communityId ?? "" : defaults.defaultCommunityId ?? "");
  const keys = [["products"], ["stock"], ["shopping"]];
  const save = useAction((b: object) => (product ? api.put(`/api/products/${product.id}`, b) : api.post("/api/products", b)), keys);
  const archive = useAction((archived: boolean) => api.post(`/api/products/${product?.id}/archive`, { archived }), keys);
  return (
    <Form
      title={product ? "Edit item" : "New item"} onClose={onClose} pending={save.isPending} error={save.error ?? archive.error}
      onSubmit={() => save.mutate({
        name, unit, trackMode: mode, isFood: food, minQty: min ? parseFloat(min.replace(",", ".")) : null, keepsOpenedDays: keeps ? parseInt(keeps, 10) : null,
        defaultLocationId: place || null, communityId: community || null,
        // Kept as they are: this form doesn't show them.
        brand: product?.brand ?? null, category: product?.category ?? "", barcode: product?.barcode ?? null, sharedAccountId: product?.sharedAccountId ?? null,
      }, { onSuccess: onClose })}
      extra={product && <button type="button" onClick={() => archive.mutate(!product.archived, { onSuccess: onClose })}>{product.archived ? "Bring back" : "Archive"}</button>}
    >
      <Field label="Name" wide><input value={name} onChange={(e) => setName(e.target.value)} required placeholder="Milk 3.5%, 1 l" /></Field>
      <Field label="Unit"><select value={unit} onChange={(e) => setUnit(e.target.value)}>{["pcs", "g", "kg", "ml", "l"].map((u) => <option key={u}>{u}</option>)}</select></Field>
      <Field label="Track"><select value={mode} onChange={(e) => setMode(e.target.value)}><option value="stock">Count at home</option><option value="spending">Prices only</option></select></Field>
      <Field label="Minimum"><input inputMode="decimal" value={min} onChange={(e) => setMin(e.target.value)} placeholder="adds to shopping" /></Field>
      <Field label="Keeps once opened (days)"><input inputMode="numeric" value={keeps} onChange={(e) => setKeeps(e.target.value)} /></Field>
      <Field label="Usually in">
        <select value={place} onChange={(e) => setPlace(e.target.value)}>
          <option value="">—</option>
          {locations.data?.map((l) => <option key={l.id} value={l.id}>{l.name}</option>)}
        </select>
      </Field>
      <ShareSelect value={community} onChange={setCommunity} />
      <label className="check"><input type="checkbox" checked={food} onChange={(e) => setFood(e.target.checked)} /> Food</label>
    </Form>
  );
}

function Locations() {
  const locations = useQuery({ queryKey: ["locations"], queryFn: () => api.get<Location[]>("/api/locations") });
  const sharedWith = useCommunityName();
  return (
    <ListPage
      one="location" rows={locations.data} loading={locations.isLoading} empty="No locations yet. Add where you keep things, such as the kitchen fridge."
      columns={[{ label: "Type" }, { label: "Shared with", hideSm: true }]}
      cells={(l) => [l.type, sharedWith(l.communityId)]}
      form={(l, close) => <LocationForm location={l} onClose={close} />}
    />
  );
}

function LocationForm({ location, onClose }: { location: Location | null; onClose: () => void }) {
  const defaults = useDefaults();
  const types = useQuery({ queryKey: ["location-types"], queryFn: () => api.get<LocationType[]>("/api/location-types") });
  const [name, setName] = useState(location?.name ?? "");
  const [type, setType] = useState(location?.typeId ?? "");
  const [community, setCommunity] = useState(location ? location.communityId ?? "" : defaults.defaultCommunityId ?? "");
  const keys = [["locations"], ["stock"], ["products"]];
  const save = useAction((b: object) => (location ? api.put(`/api/locations/${location.id}`, b) : api.post("/api/locations", b)), keys);
  const remove = useAction(() => api.del(`/api/locations/${location?.id}`), keys);
  return (
    <Form
      title={location ? "Edit location" : "New location"} onClose={onClose} pending={save.isPending} error={save.error ?? remove.error}
      onSubmit={() => save.mutate({ name, typeId: type || null, communityId: community || null }, { onSuccess: onClose })}
      extra={location && <button type="button" className="danger" onClick={() => {
        if (window.confirm(`Delete ${location.name}? What is kept there stays in stock, without a location.`)) remove.mutate(undefined, { onSuccess: onClose });
      }}>Delete</button>}
    >
      <Field label="Name" wide><input value={name} onChange={(e) => setName(e.target.value)} required placeholder="Kitchen fridge" /></Field>
      <Field label="Type">
        <select value={type} onChange={(e) => setType(e.target.value)}>
          <option value="">None</option>
          {types.data?.map((t) => <option key={t.id} value={t.id}>{t.name}</option>)}
        </select>
      </Field>
      <ShareSelect value={community} onChange={setCommunity} />
      {types.data?.length === 0 && <p className="muted small">Add types such as Fridge or Garage under Location types.</p>}
    </Form>
  );
}

function LocationTypes() {
  const types = useQuery({ queryKey: ["location-types"], queryFn: () => api.get<LocationType[]>("/api/location-types") });
  const sharedWith = useCommunityName();
  return (
    <ListPage
      one="location type" rows={types.data} loading={types.isLoading} empty="No types yet. Add your own, or start from suggestions."
      columns={[{ label: "Shared with" }]} cells={(t) => [sharedWith(t.communityId)]}
      form={(t, close) => <LocationTypeForm type={t} onClose={close} />}
      fill={(close) => <Suggestions what="locationTypes" existing={types.data ?? []} onClose={close} keys={[["location-types"]]}
        add={(s, communityId) => api.post("/api/location-types", { name: s.name, communityId })} />}
    />
  );
}

function LocationTypeForm({ type, onClose }: { type: LocationType | null; onClose: () => void }) {
  const defaults = useDefaults();
  const [name, setName] = useState(type?.name ?? "");
  const [community, setCommunity] = useState(type ? type.communityId ?? "" : defaults.defaultCommunityId ?? "");
  const keys = [["location-types"], ["locations"]];
  const save = useAction((b: object) => (type ? api.put(`/api/location-types/${type.id}`, b) : api.post("/api/location-types", b)), keys);
  const remove = useAction(() => api.del(`/api/location-types/${type?.id}`), keys);
  return (
    <Form
      title={type ? "Edit location type" : "New location type"} onClose={onClose} pending={save.isPending} error={save.error ?? remove.error}
      onSubmit={() => save.mutate({ name, communityId: community || null }, { onSuccess: onClose })}
      extra={type && <button type="button" className="danger" onClick={() => {
        if (window.confirm(`Delete ${type.name}? Locations of this type stay, without a type.`)) remove.mutate(undefined, { onSuccess: onClose });
      }}>Delete</button>}
    >
      <Field label="Name" wide><input value={name} onChange={(e) => setName(e.target.value)} required placeholder="Fridge" /></Field>
      <ShareSelect value={community} onChange={setCommunity} />
    </Form>
  );
}

function Payees() {
  const payees = useQuery({ queryKey: ["payees"], queryFn: () => api.get<Payee[]>("/api/payees") });
  const categories = useQuery({ queryKey: ["categories", "all"], queryFn: () => api.get<Category[]>("/api/categories?archived=true") });
  const sharedWith = useCommunityName();
  return (
    <ListPage
      one="payee" rows={payees.data} loading={payees.isLoading} empty="No payees yet. A payee is whoever you pay or get money from: a store, landlord or employer. Add a store and its usual category, and scanned receipts from it are filed there."
      columns={[{ label: "Usual category" }, { label: "Shared with", hideSm: true }]}
      cells={(p) => [categories.data?.find((c) => c.id === p.defaultCategoryId)?.name ?? "", sharedWith(p.communityId, p.sharedAccountId)]}
      form={(p, close) => <PayeeForm payee={p} categories={categories.data ?? []} onClose={close} />}
    />
  );
}

function PayeeForm({ payee, categories, onClose }: { payee: Payee | null; categories: Category[]; onClose: () => void }) {
  const defaults = useDefaults();
  const [name, setName] = useState(payee?.name ?? "");
  const [category, setCategory] = useState(payee?.defaultCategoryId ?? "");
  const [community, setCommunity] = useState(payee ? payee.communityId ?? "" : defaults.defaultCommunityId ?? "");
  const save = useAction((b: object) => (payee ? api.put(`/api/payees/${payee.id}`, b) : api.post("/api/payees", b)), [["payees"]]);
  return (
    <Form
      title={payee ? "Edit payee" : "New payee"} onClose={onClose} pending={save.isPending} error={save.error}
      onSubmit={() => save.mutate({
        name, defaultCategoryId: category || null, communityId: community || null,
        defaultItemId: payee?.defaultItemId ?? null, sharedAccountId: payee?.sharedAccountId ?? null,
      }, { onSuccess: onClose })}
    >
      <Field label="Name" wide><input value={name} onChange={(e) => setName(e.target.value)} required placeholder="Trgovina Lipa" /></Field>
      <Field label="Usual category">
        <select value={category} onChange={(e) => setCategory(e.target.value)}>
          <option value="">None</option>
          {categories.filter((c) => !c.archived || c.id === category).map((c) => <option key={c.id} value={c.id}>{c.name}</option>)}
        </select>
      </Field>
      <ShareSelect value={community} onChange={setCommunity} />
    </Form>
  );
}
