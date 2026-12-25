# Sharing and communities
Summary: People share through communities (a household, a family, a building, a club) or directly on one account. A community can also own accounts, assets and lists itself. Per-entry privacy applies on top.
Code: db/migrations/0006_communities.sql, 0013_community_ownership.sql, 0029_security_fixes.sql, 0035_community_links.sql, src/Ctrack.Api/CommunityEndpoints.cs, web/src/home.ts, web/src/pages/CommunityPage.tsx, web/src/pages/Join.tsx, web/src/join.ts
Related: security-privacy.md (how it is enforced), inventory.md, receipt-agent.md
Last updated: 2026-12-23

## Communities

- Anyone can create a community and becomes its **owner**.
- Owners and **admins** invite people by email (`POST /api/communities/{id}/invites`). The invitee sees the invitation after signing in with that email (`GET /api/invitations`) and accepts or declines. Invitations expire after 14 days.
- Or they **make a link** and send it themselves (`POST /api/communities/{id}/links`, 0035), for people whose address nobody has confirmed (auth.md), like everybody with only a password. It leads to `/join#<secret>`: 256 random bits, stored as a hash, once, 7 days, and one hour after somebody who could join opened it. Whoever opens it signs in first, then sees the community, who invites and the role; only *Join* changes something. **It makes no account:** who has none on this server is invited by the server's admin first.
  - The roles are those of an invitation by address. A link is dead as soon as its maker may not invite any more (removed, lowered, left, disabled), and stays dead when they get the right back. When somebody is removed from the community, all its open links are withdrawn, because they may have been sent one. At most ten open ones per community; the page lists them with role and maker, to withdraw.
  - Not for single accounts: adding a person there still needs a confirmed address. Share the account with a community instead.
- Roles: **owner** (one, cannot be removed; can pass the community on to another member and becomes an admin), **admin** (manages members and invitations), **member** (uses and edits shared things), **viewer** (read-only).
- Members can leave at any time; admins can remove members. Leaving removes access to everything of the community immediately, and what they shared with it (their own accounts, lists, receipt agent, and records shared on single accounts there) leaves with them. The same goes for leaving a single account.
- Only the owner deletes a community. What it owns is deleted with it, entries included, so the app lists it first and asks (`DELETE /api/communities/{id}` answers 409 until `?withEverything=true`). What members shared stays theirs, and so do their own planned costs, purchase lines and forecast rows about something that is deleted: they lose the link, and a forecast row keeps the name (`forecast_rows.label`, 0027). A transfer between a personal account and a deleted one becomes an expense or income on the personal account, so its balance does not change.
- A person can be in several communities (e.g. "Home" and "Holiday house").

## Whose a record is

Accounts, categories, payees, locations and their types, assets, items (products), planned costs and shopping list entries have one of three homes. The forms ask for it as "Belongs to":

| Home | `owner_id` | `community_id` | When its owner leaves |
|---|---|---|---|
| Only me | me | empty | |
| Me, shared with Home | me | Home | leaves with me |
| Home | empty | Home | stays |

- Giving something to a community (`POST /api/communities/{id}/hand-over`) is for good, and only the record's owner can do it, to a community where they are at least a member. An account takes its envelopes along, an asset its parts. An envelope can't go without its account.
- New records are created as personal and shared, then handed over. If the second step fails, the record stays shared.
- Who can edit a community's own records: its owner, admins and members. Viewers look.
- On an account the community owns, its owner and admins have the account role *owner*, and members get the account's `community_role`.

## What can be shared, and how

| Thing | Shared with | Field |
|---|---|---|
| Account | individual people (`account_members`, roles owner/manager/contributor/viewer) and/or one community (`accounts.community_id` + `community_role`) | `PUT /api/accounts/{id}/community`, only by the account's owner; managers add and remove people |
| Categories, payees, locations, items (assets), products, recurring costs, shopping list | the members of one account (`shared_account_id`) or one community (`community_id`), or nobody (personal) | `communityId`, `sharedAccountId` in the create/update body. Only the owner changes them; from others `sharedAccountId` is ignored. What a community owns has no `sharedAccountId` |
| Receipt agent | its owner, plus one community | `PUT /api/agents/{id}` |

On an account shared with a community, members get the account's `community_role` (default *contributor*); community viewers are never more than viewer. On a personal account, a direct membership overrides the community role; on one the community owns, the community role decides and direct membership is for people outside it (e.g. an accountant).

## Per-entry privacy

Whoever adds an entry chooses who sees its details: everyone on the account, *amount only* (others see "Private entry" and the amount), or specific people. This applies to community members exactly as to direct members, and also hides what the entry is attached to (items, receipt, stock). One thing does show: a line on a shared purchase list is ticked off when somebody buys it, also from an account that isn't shared, so that nobody buys it twice. The others see that it was bought, not where, for how much or from which account.

One exception: on an account the community owns, its owner and admins see the details of every entry made since it became the community's, because they answer for that money. Entries hidden before the hand-over stay hidden. The community page says so.

## Examples

- **Couple:** community "Home" with both partners as members; joint account, pantry, shopping list and apartment shared with it; each salary account stays personal.
- **Parent who should only look:** invite as *viewer*: sees shared balances and non-private entries, cannot change anything.
- **Flat-share:** community with all flatmates; a "Flat costs" account that belongs to it, splits on each bill; personal accounts never shared.

## Starting again (Profile > Reset my data)

`app.reset_my_data()` deletes what a person owns, also what they share: accounts with all their entries (other people's too), planned costs, assets, stock, lists, documents, projects, forecasts, cost centres, contacts, categories, receipt photos, imports. It asks for a recent sign-in and a typed word, and shows the numbers first (`app.my_data_counts()`). The account with its sign-in, settings and agents stays, and so do communities with what belongs to them, other people's records, and what the person entered on other people's accounts. Others keep their figures: a transfer to or from a deleted account becomes an expense or income on theirs, and records about something deleted only lose the link. A new table with an `owner_id` must be added there.

## Deleting the account (Profile > Delete my account)

`app.delete_my_account()` does the above and then removes the way in, settings, agents, memberships, invitations, name and address. It is refused while the person owns a community with others in it (`app.communities_to_pass_on()`); communities with nobody else are deleted. What they entered for others stays by "Deleted user": only then an empty row with the status `deleted` remains in `app.users`, which the admin console doesn't list. Signing in again makes a new account, under the same rules as for everybody. Backups made earlier hold the old data until they are replaced.
