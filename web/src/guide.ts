import chapters from "./guide/chapters.json";
import { app, language } from "./t";

// The user guide: one text per chapter and language (guide/), the same that the website shows. Loaded when somebody opens it.
export interface Chapter { id: string; title: string; text: string }

const texts: Record<string, () => Promise<Record<string, string>>> = {
  en: async () => (await import("./guide/en")).default,
  sl: async () => (await import("./guide/sl")).default,
};

export async function loadGuide(): Promise<Chapter[]> {
  const all = await (texts[language()] ?? texts.en)();
  return chapters.map(({ id }) => {
    const [, title, text] = /^# (.+)\n([^]*)$/.exec(all[`./${id}.md`].replaceAll("{app}", app()))!;
    return { id, title, text };
  });
}

/** The chapter for a page: the one that names the longest part of its address. */
export function chapterOf(pathname: string): string {
  const fits = chapters.flatMap((c) => c.pages.filter((p) => pathname === p || (p !== "/" && pathname.startsWith(`${p}/`))).map((p) => ({ id: c.id, p })));
  return fits.sort((a, b) => b.p.length - a.p.length)[0]?.id ?? "start";
}
