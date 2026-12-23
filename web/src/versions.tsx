import { useQuery } from "@tanstack/react-query";
import { api, type Fit } from "./api";
import { date } from "./format";

/** Which build of a program a computer runs, and what to do about it. */
export function BuildLine({ fit }: { fit: Fit | null }) {
  if (!fit) return null;
  const name = `${fit.build[0].toUpperCase()}${fit.build.slice(1)}`;
  const link = <a href={fit.link} target="_blank" rel="noreferrer">Download</a>;
  if (fit.state === "needed") return <p className="neg" role="alert">{name}: <b>update needed</b>. {fit.hint} {link}</p>;
  if (fit.state === "available") return <span className="muted small">{name} · <b>Update available.</b> {fit.hint} {link}</span>;
  return <span className="muted small">{name}{fit.state === "ok" ? " · Up to date" : ""}</span>;
}

/** Small, at the bottom of the settings: which build the server is. */
export function ServerBuild() {
  const server = useQuery({ queryKey: ["version"], queryFn: () => api.get<{ build: string; date: string | null }>("/api/version"), staleTime: 3_600_000 });
  if (!server.data) return null;
  return <footer className="page muted small server-build">cTrack server, {server.data.build}{server.data.date ? `, ${date(server.data.date)}` : ""}</footer>;
}
