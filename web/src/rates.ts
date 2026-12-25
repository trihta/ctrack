import { useQuery } from "@tanstack/react-query";
import { api } from "./api";
import { date, minorToInput } from "./format";
import { t } from "./t";

/**
 * What an amount is in another currency on a day, as a suggestion for a field: the central bank's rate, not what a bank really charged.
 * Without a second currency, or with the same one, there is nothing to suggest.
 */
export function useSuggestion(minor: number | null, from: string | undefined, to: string | undefined, on: string) {
  const needed = !!from && !!to && from !== to;
  const rate = useQuery({
    queryKey: ["rates", from, to, on],
    queryFn: () => api.get<{ rate: number; on: string; old: boolean }>(`/api/rates?from=${from}&to=${to}&on=${on}`), enabled: needed && !!on, retry: false,
  });
  return {
    needed,
    text: needed && rate.data && minor ? minorToInput(Math.round(minor * rate.data.rate)) : "",
    hint: !needed ? "" : rate.data ? t(rate.data.old ? "Suggested using an older ECB reference rate ({0})." : "Suggested using the ECB reference rate ({0}).", date(rate.data.on)) : rate.isError ? t("No exchange rate is available to suggest an amount.") : "",
  };
}
