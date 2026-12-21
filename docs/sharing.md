# Sharing and communities
Summary: People share through communities (households, families, flat-shares) or directly on one account. A community can hold shared accounts, categories, payees, inventory, pantry, shopping list and a receipt agent. Per-entry privacy always applies on top.
Code: db/migrations/0006_communities.sql, src/Ctrack.Api/CommunityEndpoints.cs
Related: security-privacy.md (how it is enforced), inventory.md, receipt-agent.md
Last updated: 2026-12-21

## Communities

- Anyone can create a community and becomes its **owner**.
- Owners and **admins** invite people by email (`POST /api/communities/{id}/invites`). The invitee sees the invitation after signing in with that email (`GET /api/invitations`) and accepts or declines. Invitations expire after 14 days.
- Roles: **owner** (one, cannot be removed), **admin** (manages members and invitations), **member** (uses and edits shared things), **viewer** (read-only).
- Members can leave at any time; admins can remove members. Leaving removes access to everything shared with the community immediately.
- A person can be in several communities (e.g. "Home" and "Holiday house").

## What can be shared, and how

| Thing | Shared with | Field |
|---|---|---|
| Account | individual people (`account_members`, roles owner/manager/contributor/viewer) and/or one community (`accounts.community_id` + `community_role`) | `PUT /api/accounts/{id}/community` |
| Categories, payees, locations, items (assets), products, recurring costs, shopping list | the members of one account (`shared_account_id`) or one community (`community_id`), or nobody (personal) | `communityId` in the create/update body |
| Receipt agent | its owner, plus one community | `PUT /api/agents/{id}` |

On an account shared with a community, members get the account's `community_role` (default *contributor*); community viewers are never more than viewer. A direct membership on the account overrides the community role.

## Per-entry privacy (unchanged)

Whoever adds an entry chooses who sees its details: everyone on the account, *amount only* (others see "Private entry" and the amount), or specific people. This applies to community members exactly as to direct members, and also hides what the entry is attached to (items, receipt, stock).

## Examples

- **Couple:** community "Home" with both partners as members; joint account, pantry, shopping list and apartment shared with it; each salary account stays personal.
- **Parent who should only look:** invite as *viewer*: sees shared balances and non-private entries, cannot change anything.
- **Flat-share:** community with all flatmates; a "Flat costs" account shared with it, splits on each bill; personal accounts never shared.
