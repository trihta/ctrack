// Signing in and how one signs in: the calls, the types, and the words for what can go wrong (docs/auth.md).
import { api } from "./api";
import { t } from "./t";

export interface SignInWays { methods: { id: string; kind: string; name: string; host: string | null }[]; /** What signing in with a password is called; null: not offered. */ password: string | null; dev: boolean; /** A server for looking around: how long a visitor's account lasts. */ demoMinutes: number | null }
export type Step = "done" | "code" | "set-up";
export interface Factor { secret: string; address: string }
export interface MyMethod { id: string; kind: string; name: string; provider: string; connected: boolean; label: string | null; /** Off: switched off on this server at present. */ on: boolean; /** Whose server it is, when the console's user typed its address. */ host: string | null }
export interface MySession { id: string; method: string; device: string; createdAt: string; lastUsedAt: string; current: boolean }
export interface MySignIn {
  methods: MyMethod[];
  /** Signing in with a password as the server offers it; null: switched off. */ password: { name: string; factor: "off" | "optional" | "required" } | null;
  account: { email: string; setAt: string; factorSince: string | null; /** A link made on the server set the password; until the person has read it. */ resetAt: string | null; codesLeft: number } | null;
  /** A provider has confirmed the address, so it can have a password. */ canAddPassword: boolean;
  sessions: MySession[];
  /** Until then the person may change something here; afterwards they confirm again that it is them. */ freshUntil: string;
}

/** The same letters can be typed in two ways, depending on the keyboard. Only the browser can make them one: do it wherever a password is sent. */
export const asTyped = (password: string) => password.normalize("NFKC");

export const auth = {
  ways: () => api.get<SignInWays>("/auth/methods"),
  demo: (language: string) => api.post("/auth/demo", { language }),
  signIn: (email: string, password: string, replace = false) => api.post<{ next: Step }>("/auth/local/sign-in", { email, password: asTyped(password), replace }),
  code: (code: string) => api.post("/auth/local/code", { code }),
  setUp: () => api.post<Factor>("/auth/local/set-up"),
  confirmSetUp: (code: string) => api.post<{ codes: string[] }>("/auth/local/set-up/confirm", { code }),
  recover: (email: string, code: string, password: string) => api.post("/auth/local/recover", { email, code, password: asTyped(password) }),
  link: (token: string) => api.post<{ kind: "invite" | "reset"; email: string; name: string; /** Somebody is signed in in this browser. */ signedInAs: string | null }>("/auth/local/link", { token }),
  acceptLink: (token: string, name: string, password: string, replace: boolean) => api.post<{ codes: string[]; next: Step }>("/auth/local/link/accept", { token, name, password: asTyped(password), replace }),

  mine: () => api.get<MySignIn>("/api/sign-in"),
  confirm: (password: string, code: string) => api.post("/api/sign-in/confirm", { password: asTyped(password), code }),
  /** Both lead to the provider and come back to the profile. */
  confirmWith: (method: string) => api.post<{ url: string }>(`/api/sign-in/confirm/${method}`),
  connect: (method: string) => api.post<{ url: string }>(`/api/sign-in/connect/${method}`),
  disconnect: (provider: string) => api.post("/api/sign-in/disconnect", { provider }),
  setPassword: (password: string) => api.post<{ codes: string[] | null }>("/api/sign-in/password", { password: asTyped(password) }),
  factor: () => api.post<Factor>("/api/sign-in/factor"),
  confirmFactor: (code: string) => api.post<{ codes: string[] }>("/api/sign-in/factor/confirm", { code }),
  factorOff: () => api.post("/api/sign-in/factor/off"),
  newCodes: () => api.post<{ codes: string[] }>("/api/sign-in/recovery-codes"),
  endSessions: (id: string | null) => api.post("/api/sign-in/sessions/end", { id }),
  resetSeen: () => api.post("/api/sign-in/reset-seen"),
};

/** The server sends one word, never a text: a link could put any text here otherwise. */
const refusals: Record<string, string> = {
  closed: t("Registration is not available for your email address. Contact the server administrator."),
  unconfirmed: t("Registration is not available because Google has not verified your email address."),
  untrusted: t("Registration is not available with this sign-in method. Ask the server administrator for an invitation. You can connect this method to your account afterwards."),
  directory: t("Accounts from your organisation are not permitted on this server."),
  disabled: t("This account is disabled. Contact the server administrator."),
  late: t("The sign-in request expired or was opened in another tab. Try again."),
  cancelled: t("Signing in was cancelled."),
  client: t("This sign-in method was changed on the server and the change is awaiting approval. Use another method or contact the server administrator."),
  unreachable: t("The provider is currently unavailable. Try again shortly or use another sign-in method."),
};
export const refusal = (word: string | null) => word === null ? null : refusals[word] ?? t("Sign-in failed. Try again. If the problem persists, contact the server administrator.");

/** What came of a visit to a provider from the profile. */
export const outcome = (word: string | null): { good: boolean; text: string } | null => {
  if (word === null) return null;
  if (word === "connected") return { good: true, text: t("Connected. You can now use this sign-in method.") };
  if (word === "confirmed") return { good: true, text: t("Identity confirmed. You can make changes for 5 minutes.") };
  const bad: Record<string, string> = {
    taken: t("This sign-in method is already connected to another {app} account. Accounts cannot be merged."),
    other: t("Another account of this provider is already connected. Disconnect it first."),
    other_person: t("This is not the account connected here."),
    session: t("The confirmation has expired. Confirm your identity again."),
    old: t("The provider did not ask for your identity. Sign out there, then try again."),
  };
  return { good: false, text: bad[word] ?? refusal(word)! };
};
