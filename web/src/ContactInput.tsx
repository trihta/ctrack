import { useQuery } from "@tanstack/react-query";
import { api } from "./api";
import { FreeInput } from "./FreeInput";
import { t, tx } from "./t";

export interface ContactName { name: string; defaultCategoryId: string | null; listed: boolean }

export function useContactNames() {
  return useQuery({ queryKey: ["payees", "names"], queryFn: () => api.get<ContactName[]>("/api/contacts/names") });
}

/** A searchable drop-down of contacts that accepts a new name as it is typed. `onPick` also gets the contact, for its usual category. */
export function ContactInput(props: { id?: string; value: string; onChange: (name: string) => void; onPick?: (contact: ContactName) => void; placeholder?: string; disabled?: boolean }) {
  const { data } = useContactNames();
  return <FreeInput {...props} options={data ?? []} label={t("Contacts")} none={tx("No match. “{0}” is saved as a new name.", props.value.trim())} />;
}
