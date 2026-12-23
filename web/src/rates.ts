import { useQuery } from "@tanstack/react-query";
import { api } from "./api";
import { date, minorToInput } from "./format";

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
    hint: !needed ? "" : rate.data ? `Suggested from the central bank's rate (${date(rate.data.on)}${rate.data.old ? ", which is old" : ""}).` : rate.isError ? "There is no exchange rate to suggest an amount." : "",
  };
}
