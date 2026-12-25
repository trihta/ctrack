import { useQuery } from "@tanstack/react-query";
import { useMemo } from "react";
import { api, type Fit } from "./api";
import { modules, type Module } from "./places";
import { language } from "./t";

export interface Words { en: string; sl: string }
export interface Plugin {
  id: string; name: Words; about: Words; may: string[]; hosts: string[]; storage: Words | null; runsOn: ("server" | "computer")[]; toTry: boolean; on: boolean; since: string | null; asks: string[];
  /** Where it runs for this person, and where their data of it is already. */ runs: "server" | "computer" | null; kept: "server" | "computer" | null;
  computer: { name: string; version: string | null; online: boolean; lastSeenAt: string | null; fit: Fit | null } | null;
  pages: { id: string; title: Words; place: string; shared: boolean }[];
}

/** A plugin's own texts come with it, in every language of the app. */
export const say = (w: Words) => w[language() as keyof Words] ?? w.en;

export const usePlugins = () => useQuery({ queryKey: ["plugins"], queryFn: () => api.get<Plugin[]>("/api/plugins"), staleTime: 300_000,
  refetchInterval: (q) => (q.state.data?.some((p) => p.on && p.runs === "computer") && window.location.pathname.startsWith("/p/") ? 10_000 : false) });

/** The menu with the pages of the plugins one uses, each at the end of its part. Those under "settings" are opened from the page Plugins. */
export function useModules(): Module[] {
  const { data } = usePlugins();
  return useMemo(() => modules.map((m) => {
    const own = (data ?? []).filter((p) => p.on).flatMap((p) => p.pages.filter((x) => x.place === m.id).map((x): [string, string] => [`/p/${p.id}/${x.id}`, say(x.title)]));
    return m.id === "settings" || !own.length ? m : { ...m, sections: [...m.sections, ...own] };
  }), [data]);
}
