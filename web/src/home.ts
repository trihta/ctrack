import { api, type Home } from "./api";

/**
 * A form's answer to "whose is it": "" for only me, a community's id for shared with it, or "own:<id>" when the community is to own it.
 */
export type HomeChoice = string;
export type RecordKind = "account" | "category" | "payee" | "location" | "location-type" | "item" | "product" | "planned" | "shopping" | "shopping-list" | "project" | "document" | "forecast" | "cost-centre";

const OWN = "own:";

export const startHome = (record: Home | null | undefined, fallback: string | null): HomeChoice =>
  record ? (record.communityOwned ? OWN : "") + (record.communityId ?? "") : fallback ?? "";

export const communityOf = (choice: HomeChoice): string | null => choice.replace(OWN, "") || null;
export const isOwn = (choice: HomeChoice): boolean => choice.startsWith(OWN);
export const own = (community: string): HomeChoice => OWN + community;

/** After saving a record: hands it over when the community is to own it. If this fails, the record stays shared by its owner. */
export async function settle(kind: RecordKind, id: string, choice: HomeChoice, record?: Home | null): Promise<void> {
  if (isOwn(choice) && !record?.communityOwned) await api.post(`/api/communities/${communityOf(choice)}/hand-over`, { kind, recordId: id });
}

/** Creates a record in its home. */
export async function createIn(kind: RecordKind, path: string, body: object, choice: HomeChoice): Promise<string> {
  const { id } = await api.post<{ id: string }>(path, { ...body, communityId: communityOf(choice) });
  await settle(kind, id, choice);
  return id;
}

/** Saves a record, and hands it over if that was chosen. */
export async function saveIn(kind: RecordKind, path: string, id: string, body: object, choice: HomeChoice, record: Home): Promise<string> {
  await api.put(path, { ...body, communityId: communityOf(choice) });
  await settle(kind, id, choice, record);
  return id;
}
