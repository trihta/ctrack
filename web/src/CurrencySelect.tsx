import { Choose } from "./Choose";
import { useQuery } from "@tanstack/react-query";
import { api } from "./api";
import { t } from "./t";

export interface Currency { code: string; name: string; type: "fiat" | "crypto"; decimals: number }
const typeNames = { fiat: t("Currencies"), crypto: t("Cryptocurrencies") };

/** The real list of currencies from the server. `follow` adds a first choice with that text, meaning "" (no own choice). */
export function CurrencySelect({ id, value, onChange, follow }: { id?: string; value: string; onChange: (code: string) => void; follow?: string }) {
  const { data } = useQuery({ queryKey: ["currencies"], queryFn: () => api.get<Currency[]>("/api/currencies"), staleTime: Infinity });
  const all = data ?? [];
  const types = (["fiat", "crypto"] as const).filter((t) => all.some((c) => c.type === t));
  const option = (c: Currency) => <option key={c.code} value={c.code}>{c.code} · {c.name}</option>;
  return (
    <Choose id={id} value={value} onChange={(e) => onChange(e.target.value)}>
      {follow !== undefined && <option value="">{follow}</option>}
      {value && !all.some((c) => c.code === value) && <option value={value}>{value}</option>}
      {types.length === 1 ? all.map(option) : types.map((t) => <optgroup key={t} label={typeNames[t]}>{all.filter((c) => c.type === t).map(option)}</optgroup>)}
    </Choose>
  );
}
