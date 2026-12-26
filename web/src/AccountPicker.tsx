import type { Account } from "./api";
import { Picker } from "./Picker";
import { t } from "./t";

/** Chooses one, several or all accounts. */
export function AccountPicker({ accounts, ...rest }: { id?: string; accounts: Account[]; chosen: string[]; onChange: (ids: string[]) => void }) {
  return <Picker {...rest} options={accounts.map((a) => ({ id: a.id, name: a.archived ? t("{0} (inactive)", a.name) : a.name }))} all={t("All accounts")} label={t("Accounts to show")} />;
}
