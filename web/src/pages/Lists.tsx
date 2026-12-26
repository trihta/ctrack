import { Choose } from "../Choose";
import { useQuery } from "@tanstack/react-query";
import { useState, type ReactNode } from "react";
import { useSearchParams } from "react-router";
import { api, type Category, type Location, type LocationType, type Payee, type Product } from "../api";
import { parseQuantity } from "../format";
import { createIn, saveIn, startHome } from "../home";
import { Pager, usePages } from "../paging";
import { useImportExport } from "../ImportExport";
import { NewButton, PageHead, PanelForm, Split } from "../panel";
import { Suggestions } from "../Suggestions";
import { Empty, Field, Loading, ShareSelect, useAction, useDefaults, useHomeName } from "../ui";
import { word } from "../words";
import { t, tx } from "../t";

const lists: [string, string][] = [["categories", t("Categories")], ["items", t("Items")], ["locations", t("Locations")], ["location-types", t("Location types")], ["payees", t("Contacts")]];

/** Everything the user can choose from elsewhere in the app, in one place. */
export function Lists() {
  const [params, setParams] = useSearchParams();
  const list = lists.some(([id]) => id === params.get("list")) ? params.get("list")! : "categories";
  const which = <div className="seg" role="group" aria-label={t("List")}>
    {lists.map(([id, label]) => <button key={id} type="button" aria-pressed={id === list} onClick={() => setParams({ list: id }, { replace: true })}>{label}</button>)}
  </div>;
  return (
    <main className="page">
      {list === "categories" && <Categories which={which} />}
      {list === "items" && <Items which={which} />}
      {list === "locations" && <Locations which={which} />}
      {list === "location-types" && <LocationTypes which={which} />}
      {list === "payees" && <Payees which={which} />}
    </main>
  );
}

interface Which { which: ReactNode }

/** The table on the left, the form for a new or chosen row on the right. */
function ListPage<T extends { id: string; name: string; archived?: boolean }>({ add, rows, loading, empty, columns, cells, form, fill, which, file }: {
  /** The switch between the lists. */ which: ReactNode;
  add: string; rows: T[] | undefined; loading: boolean; empty: string;
  columns: { label: string; num?: boolean; hideSm?: boolean }[]; cells: (row: T) => ReactNode[];
  form: (row: T | null, close: () => void) => ReactNode; fill?: (close: () => void) => ReactNode; /** Its name for export and import. */ file?: string;
}) {
  const [panel, setPanel] = useState<string | null>(null);
  const [showArchived, setShowArchived] = useState(false);
  const archived = rows?.filter((r) => r.archived).length ?? 0;
  const shown = rows?.filter((r) => showArchived || !r.archived) ?? [];
  const chosen = rows?.find((r) => r.id === panel) ?? null;
  const cls = (c: { num?: boolean; hideSm?: boolean }) => `${c.num ? "num" : ""}${c.hideSm ? " hide-sm" : ""}`;
  const { shown: page, pages } = usePages(shown, String(showArchived));
  const close = () => setPanel(null);
  const importExport = useImportExport();
  const io = file && importExport({ list: file, ids: shown.map((r) => r.id) });
  const side = { id: panel ?? "", onClose: close, panel: panel === "new" ? form(null, close) : panel === "fill" ? fill?.(close) : chosen && form(chosen, close) };
  return (
    <>
      <PageHead title={t("Lists")}>
        {io && io.button}
        {fill && <button type="button" onClick={() => setPanel("fill")}>{t("Add several")}</button>}
        <NewButton onClick={() => setPanel("new")}>{add}</NewButton>
      </PageHead>
      <Split {...(io ? io.split(side) : side)}>
        <p className="muted">{t("Values available when you add entries, receipts and stock.")}</p>
        {which}
        {archived > 0 && <label className="check"><input type="checkbox" checked={showArchived} onChange={(e) => setShowArchived(e.target.checked)} />{" "}{tx("Show archived ({0})", archived)}</label>}
        {loading ? <Loading /> : shown.length ? (
          <div className="section">
            <div className="scroll">
              <table>
                <thead><tr><th>{t("Name")}</th>{columns.map((c) => <th key={c.label} className={cls(c)}>{c.label}</th>)}<th aria-label={t("Actions")} /></tr></thead>
                <tbody>
                  {page.map((r) => (
                    <tr key={r.id} className={panel === r.id ? "selected" : undefined}>
                      <td><b>{r.name}</b>{r.archived && <span className="chip">{t("Archived")}</span>}</td>
                      {cells(r).map((cell, i) => <td key={columns[i].label} className={cls(columns[i])}>{cell}</td>)}
                      <td className="right"><button type="button" className="small" aria-label={t("Edit {0}", r.name)} onClick={() => setPanel(r.id)}>{t("Edit")}</button></td>
                    </tr>
                  ))}
                </tbody>
              </table>
            </div>
            <Pager pages={pages} of={t("the list")} />
          </div>
        ) : <Empty>{empty}</Empty>}
      </Split>
    </>
  );
}

function Categories({ which }: Which) {
  const categories = useQuery({ queryKey: ["categories", "all"], queryFn: () => api.get<Category[]>("/api/categories?archived=true") });
  const home = useHomeName();
  return (
    <ListPage file="categories"
      which={which} add={t("New category")} rows={categories.data} loading={categories.isLoading} empty={t("No categories yet. Add your first category, e.g. Groceries.")}
      columns={[{ label: t("Group"), hideSm: true }, { label: t("Type") }, { label: t("Belongs to"), hideSm: true }]}
      cells={(c) => [c.group, c.kind === "income" ? t("Income") : t("Expense"), home(c)]}
      form={(c, close) => <CategoryForm category={c} onClose={close} />}
      fill={(close) => <Suggestions what="categories" existing={categories.data ?? []} onClose={close} keys={[["categories"]]}
        add={(s, home) => createIn("category", "/api/categories", { name: s.name, kind: s.income ? "income" : "expense", group: s.group }, home)} />}
    />
  );
}

function CategoryForm({ category, onClose }: { category: Category | null; onClose: () => void }) {
  const defaults = useDefaults();
  const [name, setName] = useState(category?.name ?? "");
  const [kind, setKind] = useState<string>(category?.kind ?? "expense");
  const [group, setGroup] = useState(category?.group ?? "");
  const [community, setCommunity] = useState(startHome(category, defaults.defaultCommunityId));
  const save = useAction((archived: boolean) => {
    const body = { name, group };
    return category
      ? saveIn("category", `/api/categories/${category.id}`, category.id, { ...body, archived }, community, category)
      : createIn("category", "/api/categories", { ...body, kind }, community);
  }, [["categories"]]);
  const submit = (archived: boolean) => save.mutate(archived, { onSuccess: onClose });
  return (
    <PanelForm
      title={category ? t("Edit category") : t("New category")} onSubmit={() => submit(category?.archived ?? false)} onClose={onClose} pending={save.isPending} error={save.error}
      more={category && <button type="button" onClick={() => submit(!category.archived)}>{category.archived ? t("Restore") : t("Archive")}</button>}
    >
      <div className="fields">
      <Field label={t("Name")} wide><input value={name} onChange={(e) => setName(e.target.value)} required placeholder={t("Groceries")} /></Field>
      {!category && <Field label={t("Type")}><select value={kind} onChange={(e) => setKind(e.target.value)}><option value="expense">{t("Expense")}</option><option value="income">{t("Income")}</option></select></Field>}
      <Field label={t("Group")}><input value={group} onChange={(e) => setGroup(e.target.value)} placeholder={t("Household")} /></Field>
      <ShareSelect value={community} onChange={setCommunity} record={category} />
      </div>
    </PanelForm>
  );
}

function Items({ which }: Which) {
  const products = useQuery({ queryKey: ["products", "all"], queryFn: () => api.get<Product[]>("/api/products?archived=true") });
  const home = useHomeName();
  return (
    <ListPage file="products"
      which={which} add={t("New item")} rows={products.data} loading={products.isLoading} empty={t("No items yet. Items are products that you buy regularly, such as milk, coffee or detergent.")}
      columns={[{ label: t("Unit") }, { label: t("Stock tracked"), hideSm: true }, { label: t("In stock"), num: true }, { label: t("Minimum"), num: true, hideSm: true }, { label: t("Belongs to"), hideSm: true }]}
      cells={(p) => [p.unit, p.trackMode === "stock" ? t("Yes") : t("Prices only"), p.trackMode === "stock" ? p.onHand : "", p.minQty ?? "", home(p)]}
      form={(p, close) => <ItemForm product={p} onClose={close} />}
      fill={(close) => <Suggestions what="items" existing={products.data ?? []} onClose={close} keys={[["products"]]}
        add={(s, home) => createIn("product", "/api/products", { name: s.name, unit: "pcs", trackMode: "stock", isFood: s.food ?? false }, home)} />}
    />
  );
}

function ItemForm({ product, onClose }: { product: Product | null; onClose: () => void }) {
  const defaults = useDefaults();
  const locations = useQuery({ queryKey: ["locations"], queryFn: () => api.get<Location[]>("/api/locations") });
  const [name, setName] = useState(product?.name ?? "");
  const [unit, setUnit] = useState(product?.unit ?? "pcs");
  const [mode, setMode] = useState<string>(product?.trackMode ?? "stock");
  const [wrong, setWrong] = useState("");
  const [min, setMin] = useState(product?.minQty?.toString() ?? "");
  const [keeps, setKeeps] = useState(product?.keepsOpenedDays?.toString() ?? "");
  const [food, setFood] = useState(product?.isFood ?? true);
  const [place, setPlace] = useState(product?.defaultLocationId ?? "");
  const [community, setCommunity] = useState(startHome(product, defaults.defaultCommunityId));
  const keys = [["products"], ["stock"], ["shopping"]];
  const save = useAction((b: object) => (product ? saveIn("product", `/api/products/${product.id}`, product.id, b, community, product) : createIn("product", "/api/products", b, community)), keys);
  const archive = useAction((archived: boolean) => api.post(`/api/products/${product?.id}/archive`, { archived }), keys);
  return (
    <PanelForm
      title={product ? t("Edit item") : t("New item")} onClose={onClose} pending={save.isPending} wrong={wrong} error={save.error ?? archive.error}
      onSubmit={() => {
        const least = min.trim() ? (/^0+([.,]0*)?$/.test(min.trim()) ? 0 : parseQuantity(min)) : null;
        if (min.trim() && least === null) return setWrong(t("The minimum is a quantity, e.g. 1,5"));
        setWrong("");
        save.mutate({
        name, unit, trackMode: mode, isFood: food, minQty: least, keepsOpenedDays: keeps ? parseInt(keeps, 10) : null,
        defaultLocationId: place || null,
        // Kept as they are: this form doesn't show them. The account it is shared on is only its owner's to say.
        brand: product?.brand ?? null, category: product?.category ?? "", barcode: product?.barcode ?? null, sharedAccountId: product?.mine ? product.sharedAccountId : null,
        }, { onSuccess: onClose });
      }}
      more={product && <button type="button" onClick={() => archive.mutate(!product.archived, { onSuccess: onClose })}>{product.archived ? t("Restore") : t("Archive")}</button>}
    >
      <div className="fields">
      <Field label={t("Name")} wide><input value={name} onChange={(e) => setName(e.target.value)} required placeholder={t("Milk 3.5%, 1 l")} /></Field>
      <Field label={t("Unit")}><Choose value={unit} onChange={(e) => setUnit(e.target.value)}>{["pcs", "g", "kg", "ml", "l"].map((u) => <option key={u} value={u}>{word(u)}</option>)}</Choose></Field>
      <Field label={t("Track")}><select value={mode} onChange={(e) => setMode(e.target.value)}><option value="stock">{t("Track stock")}</option><option value="spending">{t("Prices only")}</option></select></Field>
      <Field label={t("Minimum")}><input inputMode="decimal" value={min} onChange={(e) => setMin(e.target.value)} placeholder={t("adds to shopping")} /></Field>
      <Field label={t("Shelf life after opening (days)")}><input inputMode="numeric" value={keeps} onChange={(e) => setKeeps(e.target.value)} /></Field>
      <Field label={t("Usual location")}>
        <Choose value={place} onChange={(e) => setPlace(e.target.value)}>
          <option value="">—</option>
          {locations.data?.map((l) => <option key={l.id} value={l.id}>{l.name}</option>)}
        </Choose>
      </Field>
      <ShareSelect value={community} onChange={setCommunity} record={product} />
      <label className="check"><input type="checkbox" checked={food} onChange={(e) => setFood(e.target.checked)} />{" "}{t("Food")}</label>
      </div>
    </PanelForm>
  );
}

function Locations({ which }: Which) {
  const locations = useQuery({ queryKey: ["locations"], queryFn: () => api.get<Location[]>("/api/locations") });
  const home = useHomeName();
  return (
    <ListPage
      which={which} add={t("New location")} rows={locations.data} loading={locations.isLoading} empty={t("No locations yet. Add storage locations, e.g. the kitchen fridge.")}
      columns={[{ label: t("Type") }, { label: t("Belongs to"), hideSm: true }]}
      cells={(l) => [l.type, home(l)]}
      form={(l, close) => <LocationForm location={l} onClose={close} />}
    />
  );
}

function LocationForm({ location, onClose }: { location: Location | null; onClose: () => void }) {
  const defaults = useDefaults();
  const types = useQuery({ queryKey: ["location-types"], queryFn: () => api.get<LocationType[]>("/api/location-types") });
  const [name, setName] = useState(location?.name ?? "");
  const [type, setType] = useState(location?.typeId ?? "");
  const [community, setCommunity] = useState(startHome(location, defaults.defaultCommunityId));
  const keys = [["locations"], ["stock"], ["products"]];
  const save = useAction((b: object) => (location ? saveIn("location", `/api/locations/${location.id}`, location.id, b, community, location) : createIn("location", "/api/locations", b, community)), keys);
  const remove = useAction(() => api.del(`/api/locations/${location?.id}`), keys);
  return (
    <PanelForm
      title={location ? t("Edit location") : t("New location")} onClose={onClose} pending={save.isPending} error={save.error ?? remove.error}
      onSubmit={() => save.mutate({ name, typeId: type || null }, { onSuccess: onClose })}
      deleting={remove.isPending} onDelete={location ? () => { if (window.confirm(t("Delete {0}? Stock at this location is kept without a location.", location.name))) remove.mutate(undefined, { onSuccess: onClose }); } : undefined}
    >
      <div className="fields">
      <Field label={t("Name")} wide><input value={name} onChange={(e) => setName(e.target.value)} required placeholder={t("Kitchen fridge")} /></Field>
      <Field label={t("Type")}>
        <Choose value={type} onChange={(e) => setType(e.target.value)}>
          <option value="">{t("None")}</option>
          {types.data?.map((t) => <option key={t.id} value={t.id}>{t.name}</option>)}
        </Choose>
      </Field>
      <ShareSelect value={community} onChange={setCommunity} record={location} />
      {types.data?.length === 0 && <p className="muted small">{t("Add types such as Fridge or Garage under Location types.")}</p>}
      </div>
    </PanelForm>
  );
}

function LocationTypes({ which }: Which) {
  const types = useQuery({ queryKey: ["location-types"], queryFn: () => api.get<LocationType[]>("/api/location-types") });
  const home = useHomeName();
  return (
    <ListPage
      which={which} add={t("New location type")} rows={types.data} loading={types.isLoading} empty={t("No types yet. Add your own or use the suggestions.")}
      columns={[{ label: t("Belongs to") }]} cells={(t) => [home(t)]}
      form={(t, close) => <LocationTypeForm type={t} onClose={close} />}
      fill={(close) => <Suggestions what="locationTypes" existing={types.data ?? []} onClose={close} keys={[["location-types"]]}
        add={(s, home) => createIn("location-type", "/api/location-types", { name: s.name }, home)} />}
    />
  );
}

function LocationTypeForm({ type, onClose }: { type: LocationType | null; onClose: () => void }) {
  const defaults = useDefaults();
  const [name, setName] = useState(type?.name ?? "");
  const [community, setCommunity] = useState(startHome(type, defaults.defaultCommunityId));
  const keys = [["location-types"], ["locations"]];
  const save = useAction((b: object) => (type ? saveIn("location-type", `/api/location-types/${type.id}`, type.id, b, community, type) : createIn("location-type", "/api/location-types", b, community)), keys);
  const remove = useAction(() => api.del(`/api/location-types/${type?.id}`), keys);
  return (
    <PanelForm
      title={type ? t("Edit location type") : t("New location type")} onClose={onClose} pending={save.isPending} error={save.error ?? remove.error}
      onSubmit={() => save.mutate({ name }, { onSuccess: onClose })}
      deleting={remove.isPending} onDelete={type ? () => { if (window.confirm(t("Delete {0}? Locations of this type are kept without a type.", type.name))) remove.mutate(undefined, { onSuccess: onClose }); } : undefined}
    >
      <div className="fields">
      <Field label={t("Name")} wide><input value={name} onChange={(e) => setName(e.target.value)} required placeholder={t("Fridge")} /></Field>
      <ShareSelect value={community} onChange={setCommunity} record={type} />
      </div>
    </PanelForm>
  );
}

function Payees({ which }: Which) {
  const payees = useQuery({ queryKey: ["payees"], queryFn: () => api.get<Payee[]>("/api/payees") });
  const categories = useQuery({ queryKey: ["categories", "all"], queryFn: () => api.get<Category[]>("/api/categories?archived=true") });
  const home = useHomeName();
  return (
    <ListPage file="contacts"
      which={which} add={t("New contact")} rows={payees.data} loading={payees.isLoading} empty={t("No contacts yet. A contact is a person or company that you pay or receive money from, such as a merchant, landlord or employer. Set a usual category to have scanned receipts from a merchant categorised automatically.")}
      columns={[{ label: t("Usual category") }, { label: t("Belongs to"), hideSm: true }]}
      cells={(p) => [categories.data?.find((c) => c.id === p.defaultCategoryId)?.name ?? "", home(p)]}
      form={(p, close) => <PayeeForm payee={p} categories={categories.data ?? []} onClose={close} />}
    />
  );
}

function PayeeForm({ payee, categories, onClose }: { payee: Payee | null; categories: Category[]; onClose: () => void }) {
  const defaults = useDefaults();
  const [name, setName] = useState(payee?.name ?? "");
  const [category, setCategory] = useState(payee?.defaultCategoryId ?? "");
  const [community, setCommunity] = useState(startHome(payee, defaults.defaultCommunityId));
  const save = useAction((b: object) => (payee ? saveIn("payee", `/api/payees/${payee.id}`, payee.id, b, community, payee) : createIn("payee", "/api/payees", b, community)), [["payees"]]);
  return (
    <PanelForm
      title={payee ? t("Edit contact") : t("New contact")} onClose={onClose} pending={save.isPending} error={save.error}
      onSubmit={() => save.mutate({
        name, defaultCategoryId: category || null,
        defaultItemId: payee?.defaultItemId ?? null, sharedAccountId: payee?.mine ? payee.sharedAccountId : null,
      }, { onSuccess: onClose })}
    >
      <div className="fields">
      <Field label={t("Name")} wide><input value={name} onChange={(e) => setName(e.target.value)} required placeholder={t("Trgovina Lipa")} /></Field>
      <Field label={t("Usual category")}>
        <Choose value={category} onChange={(e) => setCategory(e.target.value)}>
          <option value="">{t("None")}</option>
          {categories.filter((c) => !c.archived || c.id === category).map((c) => <option key={c.id} value={c.id}>{c.name}</option>)}
        </Choose>
      </Field>
      <ShareSelect value={community} onChange={setCommunity} record={payee} />
      </div>
    </PanelForm>
  );
}
