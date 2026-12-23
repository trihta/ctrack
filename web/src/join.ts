// The secret of a link to a community. It stands behind the # of the address, which browsers send to nobody. It waits in this tab only,
// because one may have to sign in first, and that can lead over a provider's page and back.
const key = "ctrack.join";

export function keepJoinSecret(): void {
  if (window.location.pathname !== "/join" || !window.location.hash) return;
  try { sessionStorage.setItem(key, window.location.hash.slice(1)); } catch { /* then it is asked for again */ }
  window.history.replaceState(null, "", "/join");
}
export const joinSecret = (): string => { try { return sessionStorage.getItem(key) ?? ""; } catch { return ""; } };
export const forgetJoinSecret = (): void => { try { sessionStorage.removeItem(key); } catch { /* nothing was kept */ } };
