-- The second person of the demo household (0054_demo_household.sql), run as that person: joins the community and uses what is shared there.
do $sample$
declare
  me uuid := app.current_user_id();
  today date := current_date;
  this_month date := date_trunc('month', current_date)::date;
  home_id uuid; shared uuid; food uuid; eating uuid; own uuid; e uuid; r record;
begin
  select app.accept_invite(id) into home_id from app.my_invitations();
  select id into shared from app.accounts where community_id = home_id;
  select id into food from app.categories where community_id = home_id and name = '{{Groceries|Živila}}';
  select id into eating from app.categories where community_id = home_id and name = '{{Eating out|Restavracije}}';
  insert into app.categories (community_id, owner_id, name, kind, grp) values (home_id, me, '{{Marco''s share|Marcov delež}}', 'income', '{{Household|Gospodinjstvo}}') returning id into own;
  for r in
    select x.* from generate_series(0, 24) k
    cross join lateral (select (this_month - make_interval(months => 24 - k))::date as m) t
    cross join lateral (values
      (m + 3, 'income', 27000, 'Marco', own),
      (m + 10, 'expense', 2100 + (k * 613) % 1900, '{{Bakery|Pekarna}}', food),
      (m + 18, 'expense', case when k % 2 = 0 then 3900 + (k * 457) % 2600 end, '{{Pizzeria|Picerija}}', eating)) x (on_day, kind, minor, payee, category)
    where x.minor is not null and x.on_day <= today order by x.on_day
  loop
    insert into app.entries (account_id, created_by, kind, occurred_on, amount_minor, currency) values (shared, me, r.kind, r.on_day, r.minor, 'EUR') returning id into e;
    insert into app.entry_details (entry_id, category_id, payee_text) values (e, r.category, r.payee);
  end loop;
  -- The visitor sees that 38.90 are gone, and not for what.
  insert into app.entries (account_id, created_by, kind, occurred_on, amount_minor, currency, visibility) values (shared, me, 'expense', today - 5, 3890, 'EUR', 'amount_only') returning id into e;
  insert into app.entry_details (entry_id, category_id, payee_text, note) values (e, null, '{{Bookshop|Knjigarna}}', '{{Birthday present|Darilo za rojstni dan}}');
  insert into app.shopping_items (community_id, owner_id, list_id, text, qty, note, position) values (home_id, me, null, '{{Toilet paper|Toaletni papir}}', 1, null, 5), (home_id, me, null, '{{Dark chocolate|Temna čokolada}}', 2, null, 6);
end
$sample$;
