-- The four places beside the + at the bottom of the screen on a phone, as each person wants them. Null: the usual ones.
-- They are addresses of the app's own pages; the app leaves out what it doesn't know (any more).
alter table app.user_preferences add column phone_bar text[]
  check (phone_bar is null or (cardinality(phone_bar) = 4 and array_position(phone_bar, null) is null and octet_length(phone_bar::text) <= 200));
