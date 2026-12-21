# 0007 Communities as the unit of sharing
Date: 2026-12-21 · Status: accepted

Context: Sharing was per account, and shared records (categories, pantry, shopping list, inventory) hung off one account's member list. Households with several shared accounts, or people in more than one household, did not fit.
Options: keep per-account sharing only; a single "household" per user; communities that a person can join several of.
Decision: Communities with roles (owner, admin, member, viewer) and email invitations. Accounts and shared records can be shared with one community; direct account membership stays for one-off sharing. Community membership is folded into the existing helpers (`member_role`, `can_view_shared`, `can_edit_shared`), so all row-level security policies keep one shape.
Consequences: Per-entry privacy is unchanged. Records carry either `shared_account_id` or `community_id`. Leaving a community removes access immediately. Phase 2 encryption needs a community key, wrapped per member, analogous to account keys.
