-- Made-up data for one person: two years and the current month of a household, which sample-second.sql then shares. It runs as that person (SampleData.cs), so the database checks it as it checks
-- anybody's input. {{English|Slovenian}} becomes one of the two. All dates count from today; amounts vary by month, but are the same each time.
do $sample$
declare
  me uuid := app.current_user_id();
  today date := current_date;
  this_month date := date_trunc('month', current_date)::date;
  e uuid; r record;
  home_id uuid; shared uuid;
  current_acc uuid; savings uuid; cash uuid; card uuid; loan uuid; holiday uuid;
  salary uuid; extra uuid; food uuid; eating uuid; home uuid; energy uuid; phone uuid; car_cost uuid; health uuid; clothes uuid; fun uuid; travel uuid; interest uuid; renovation uuid;
  house uuid; car uuid; laptop uuid; bike uuid; washer uuid;
  kitchen uuid; bath uuid; p uuid; hardware uuid; proj uuid; s1 uuid; s2 uuid; l uuid; f uuid; centre uuid;
begin
  insert into app.communities (name, created_by) values ('{{Our home|Naš dom}}', me) returning id into home_id;
  insert into app.community_invites (community_id, email, role) values (home_id, 'demo-' || current_setting('app.demo_second') || '@example.invalid', 'member');
  insert into app.accounts (owner_id, name, type, currency, opening_minor) values (me, '{{Current account|Osebni račun}}', 'checking', 'EUR', 143000) returning id into current_acc;
  insert into app.accounts (owner_id, name, type, currency, opening_minor, community_id) values (me, '{{Household account|Gospodinjski račun}}', 'checking', 'EUR', 38000, home_id) returning id into shared;
  insert into app.accounts (owner_id, name, type, currency, opening_minor) values (me, '{{Savings|Varčevanje}}', 'savings', 'EUR', 185000) returning id into savings;
  insert into app.accounts (owner_id, name, type, currency, opening_minor) values (me, '{{Wallet|Denarnica}}', 'cash', 'EUR', 6000) returning id into cash;
  insert into app.accounts (owner_id, name, type, currency) values (me, '{{Credit card|Kreditna kartica}}', 'credit', 'EUR') returning id into card;
  insert into app.accounts (owner_id, name, type, currency, opening_minor) values (me, '{{Home loan|Stanovanjsko posojilo}}', 'loan', 'EUR', -9390000) returning id into loan;
  insert into app.accounts (owner_id, name, kind, type, parent_id, currency) values (me, '{{Holiday|Počitnice}}', 'virtual', 'savings', savings, 'EUR') returning id into holiday;
  insert into app.user_preferences (user_id, default_currency, default_account_id) values (me, 'EUR', current_acc)
    on conflict (user_id) do update set default_currency = 'EUR', default_account_id = current_acc;

  insert into app.categories (owner_id, name, kind, grp) values (me, '{{Salary|Plača}}', 'income', '{{Work|Delo}}') returning id into salary;
  insert into app.categories (community_id, owner_id, name, kind, grp) values (home_id, me, '{{Other income|Drugi prihodki}}', 'income', '{{Work|Delo}}') returning id into extra;
  insert into app.categories (community_id, owner_id, name, grp, monthly_budget_minor) values (home_id, me, '{{Groceries|Živila}}', '{{Household|Gospodinjstvo}}', 45000) returning id into food;
  insert into app.categories (community_id, owner_id, name, grp, monthly_budget_minor) values (home_id, me, '{{Eating out|Restavracije}}', '{{Leisure|Prosti čas}}', 12000) returning id into eating;
  insert into app.categories (community_id, owner_id, name, grp) values (home_id, me, '{{Home|Dom}}', '{{Household|Gospodinjstvo}}') returning id into home;
  insert into app.categories (community_id, owner_id, name, grp) values (home_id, me, '{{Energy|Energija}}', '{{Household|Gospodinjstvo}}') returning id into energy;
  insert into app.categories (community_id, owner_id, name, grp) values (home_id, me, '{{Phone and internet|Telefon in internet}}', '{{Household|Gospodinjstvo}}') returning id into phone;
  insert into app.categories (owner_id, name, grp, monthly_budget_minor) values (me, '{{Car|Avtomobil}}', '{{Transport|Prevoz}}', 15000) returning id into car_cost;
  insert into app.categories (owner_id, name, grp) values (me, '{{Health|Zdravje}}', '{{Personal|Osebno}}') returning id into health;
  insert into app.categories (owner_id, name, grp) values (me, '{{Clothes|Oblačila}}', '{{Personal|Osebno}}') returning id into clothes;
  insert into app.categories (owner_id, name, grp, monthly_budget_minor) values (me, '{{Entertainment|Zabava}}', '{{Leisure|Prosti čas}}', 6000) returning id into fun;
  insert into app.categories (owner_id, name, grp) values (me, '{{Travel|Potovanja}}', '{{Leisure|Prosti čas}}') returning id into travel;
  insert into app.categories (owner_id, name, grp) values (me, '{{Loan interest|Obresti posojila}}', '{{Household|Gospodinjstvo}}') returning id into interest;
  insert into app.categories (owner_id, name, grp) values (me, '{{Renovation|Prenova}}', '{{Household|Gospodinjstvo}}') returning id into renovation;

  insert into app.items (community_id, owner_id, name, category, purchased_on, purchase_minor, valuation, yearly_change) values
    (home_id, me, '{{Flat|Stanovanje}}', '{{Property|Nepremičnine}}', this_month - 1460, 15800000, 'yearly', 3) returning id into house;
  insert into app.items (community_id, owner_id, name, category, purchased_on, purchase_minor, valuation, useful_life_months, residual_minor) values
    (home_id, me, '{{Family car|Družinski avtomobil}}', '{{Vehicles|Vozila}}', this_month - 900, 1690000, 'linear', 120, 200000) returning id into car;
  insert into app.items (community_id, owner_id, name, category, purchased_on, purchase_minor, valuation, useful_life_months, warranty_until, parent_id) values
    (home_id, me, '{{Washing machine|Pralni stroj}}', '{{Appliances|Gospodinjski aparati}}', today - 560, 54900, 'linear', 96, today + 170, house) returning id into washer;
  insert into app.items (community_id, owner_id, name, category, purchased_on, purchase_minor, valuation, useful_life_months, warranty_until) values
    (null, me, '{{Laptop|Prenosni računalnik}}', '{{Electronics|Elektronika}}', today - 330, 119900, 'linear', 60, today + 35) returning id into laptop;
  insert into app.items (community_id, owner_id, name, category, purchased_on, purchase_minor, valuation, useful_life_months) values
    (null, me, '{{Bicycle|Kolo}}', '{{Vehicles|Vozila}}', today - 700, 68000, 'linear', 120) returning id into bike;
  insert into app.cost_centres (owner_id, name, currency) values (me, '{{Family car|Družinski avtomobil}}', 'EUR') returning id into centre;

  -- One line for each payment: k counts the months from two years ago (0) to now (24), y the same month in either year. Nothing is dated after today.
  for r in
    select x.* from generate_series(0, 24) k
    cross join lateral (select (this_month - make_interval(months => 24 - k))::date as m, k % 12 as y, k / 12 as yr) t
    cross join lateral (
      select * from (values
        (m + 4, current_acc, null::uuid, 'income', 212000 + yr * 6000 + case when y >= 6 then 3000 else 0 end, '{{Employer|Delodajalec}}', salary, false),
        (m + 5, current_acc, savings, 'transfer', 40000, null, null, false),
        (m + 5, current_acc, holiday, 'transfer', 10000, null, null, false),
        (m + 5, current_acc, shared, 'transfer', 33000, null, null, false),
        (m + 14, current_acc, loan, 'transfer', 29124 + k * 73, null, null, false),
        (m + 14, current_acc, null, 'expense', 22676 - k * 73, '{{Bank|Banka}}', interest, false),
        (m + 9, current_acc, cash, 'transfer', 3500, null, null, false),
        (m + 7, shared, null, 'expense', 5000 + yr * 200 + (case extract(month from m)::int when 12 then 4100 when 1 then 5200 when 2 then 4300 when 11 then 2600 when 3 then 2200 else 300 end) + k * 37 % 400, '{{Power company|Elektro podjetje}}', energy, false),
        (m + 10, shared, null, 'expense', 4390, '{{Internet provider|Ponudnik interneta}}', phone, false),
        (m + 11, current_acc, null, 'expense', 1499, '{{Mobile operator|Mobilni operater}}', phone, false),
        (m + 14, shared, null, 'expense', 9850, '{{Building manager|Upravnik stavbe}}', home, false),
        (m + 2, card, null, 'expense', 1299, '{{Film streaming|Pretočne vsebine}}', fun, false),
        (m + 6, card, null, 'expense', 5400 + (k * 731) % 1900, '{{Petrol station|Bencinski servis}}', car_cost, true),
        (m + 21, card, null, 'expense', 4900 + (k * 517) % 2300, '{{Petrol station|Bencinski servis}}', car_cost, true),
        (m + 12, card, null, 'expense', 2800 + (k * 911) % 2700, '{{Pizzeria|Picerija}}', eating, false),
        (m + 19, card, null, 'expense', 3400 + (k * 389) % 3100, '{{Restaurant|Gostilna}}', eating, false),
        (m + 23, cash, null, 'expense', 900 + (k * 211) % 700, '{{Café|Kavarna}}', eating, false),
        (m + 16, cash, null, 'expense', 1400 + (k * 347) % 1500, '{{Farmers'' market|Tržnica}}', food, false),
        (m + 17, card, null, 'expense', case when y % 3 = 1 then 4200 + (k * 977) % 6100 end, '{{Clothes shop|Trgovina z oblačili}}', clothes, false),
        (m + 13, current_acc, null, 'expense', case when y % 4 = 2 then 1850 + (k * 433) % 2400 end, '{{Pharmacy|Lekarna}}', health, false),
        (m + 18, current_acc, null, 'expense', case when y = 3 then 31200 + yr * 3600 end, '{{Car service|Avtoservis}}', car_cost, true),
        (m + 8, current_acc, null, 'expense', case when y = 5 then 39800 + yr * 1400 end, '{{Insurance company|Zavarovalnica}}', car_cost, true),
        (m + 15, holiday, null, 'expense', case when y = 7 then 52000 + yr * 6000 end, '{{Seaside apartment|Apartma na morju}}', travel, false),
        (m + 20, card, null, 'expense', case when y = 7 then 18900 + yr * 2500 end, '{{Ferry and trips|Trajekt in izleti}}', travel, false),
        (m + 9, current_acc, null, 'income', case when k = 20 then 32000 end, '{{Bicycle parts sold|Prodani deli za kolo}}', extra, false),
        (m + 12, current_acc, null, 'income', case when y = 10 then 24100 + yr * 2400 end, '{{Tax refund|Vračilo dohodnine}}', extra, false)
      ) one (on_day, account, target, kind, minor, payee, category, for_car)
      union all
      select m + 1 + w * 7, shared, null, 'expense', 5300 + yr * 300 + (k * 1217 + w * 2203) % 3900,
        case (k + w) % 3 when 0 then '{{Supermarket|Supermarket}}' when 1 then '{{Corner shop|Trgovina za vogalom}}' else '{{Discount store|Diskontna trgovina}}' end, food, false
      from generate_series(0, 3) w
    ) x
    where x.minor is not null and x.on_day <= today order by x.on_day
  loop
    insert into app.entries (account_id, to_account_id, created_by, kind, occurred_on, amount_minor, currency) values (r.account, r.target, me, r.kind, r.on_day, r.minor, 'EUR') returning id into e;
    insert into app.entry_details (entry_id, category_id, payee_text) values (e, r.category, r.payee);
    if r.for_car then
      insert into app.entry_item_links (entry_id, item_id) values (e, car);
      insert into app.cost_centre_entries (entry_id, centre_id) values (e, centre);
    end if;
  end loop;
  -- The credit card is paid off on the 28th.
  for r in select date_trunc('month', occurred_on)::date + 27 as on_day, sum(amount_minor)::bigint as minor from app.entries where account_id = card group by 1 having date_trunc('month', min(occurred_on))::date + 27 <= today order by 1 loop
    insert into app.entries (account_id, to_account_id, created_by, kind, occurred_on, amount_minor, currency) values (current_acc, card, me, 'transfer', r.on_day, r.minor, 'EUR');
  end loop;
  -- Paid from the shared account, but not said for what: the second person sees the amount only.
  insert into app.entries (account_id, created_by, kind, occurred_on, amount_minor, currency, visibility) values (shared, me, 'expense', today - 8, 4650, 'EUR', 'amount_only') returning id into e;
  insert into app.entry_details (entry_id, category_id, payee_text, note) values (e, fun, '{{Concert tickets|Vstopnice za koncert}}', '{{A surprise for Marco|Presenečenje za Marca}}');

  perform app.loan_set_terms(loan, 'annuity', (this_month + interval '1 month')::date + 14, 2.9, 216, null, interest, house, current_acc);

  insert into app.recurring_costs (community_id, owner_id, name, interval_unit, interval_count, next_due, expected_minor, currency, category_id, account_id, payee_text, item_id) values
    (home_id, me, '{{Electricity|Elektrika}}', 'month', 1, (this_month + interval '1 month')::date + 7, 7800, 'EUR', energy, shared, '{{Power company|Elektro podjetje}}', null),
    (home_id, me, '{{Internet|Internet}}', 'month', 1, (this_month + interval '1 month')::date + 10, 4390, 'EUR', phone, shared, '{{Internet provider|Ponudnik interneta}}', null),
    (home_id, me, '{{Building costs|Stroški stavbe}}', 'month', 1, (this_month + interval '1 month')::date + 14, 9850, 'EUR', home, shared, '{{Building manager|Upravnik stavbe}}', house),
    (null, me, '{{Dentist|Zobozdravnik}}', null, 1, today + 3, 6500, 'EUR', health, current_acc, '{{Dental practice|Zobna ordinacija}}', null),
    (null, me, '{{Car insurance|Avtomobilsko zavarovanje}}', 'year', 1, today + 24, 41200, 'EUR', car_cost, current_acc, '{{Insurance company|Zavarovalnica}}', car);

  insert into app.locations (community_id, owner_id, name) values (home_id, me, '{{Kitchen|Kuhinja}}') returning id into kitchen;
  insert into app.locations (community_id, owner_id, name) values (home_id, me, '{{Bathroom|Kopalnica}}') returning id into bath;
  insert into app.shopping_lists (community_id, owner_id, name) values (home_id, me, '{{Hardware store|Gradbeni center}}') returning id into hardware;
  insert into app.products (community_id, track_mode, owner_id, name, category, is_food, unit, min_qty, default_location_id) values (home_id, 'stock', me, '{{Milk|Mleko}}', '{{Dairy|Mlečni izdelki}}', true, 'l', 2, kitchen) returning id into p;
  insert into app.product_aliases (product_id, line_text, pack_qty, learned_by) values (p, '{{MILK 3.5% 1L|MLEKO 3,5% 1L}}', 1, me);
  perform app.add_stock(p, 1, 129, today - 4, today + 2, null, '{{Supermarket|Supermarket}}');
  insert into app.shopping_items (community_id, owner_id, list_id, product_id, text, qty, source, position) values (home_id, me, null, p, '{{Milk|Mleko}}', 2, 'low_stock', 1);
  insert into app.products (community_id, track_mode, owner_id, name, category, is_food, unit, min_qty, default_location_id) values (home_id, 'stock', me, '{{Eggs|Jajca}}', '{{Dairy|Mlečni izdelki}}', true, 'pcs', 6, kitchen) returning id into p;
  insert into app.product_aliases (product_id, line_text, pack_qty, learned_by) values (p, '{{EGGS 10 PCS|JAJCA 10 KOS}}', 10, me);
  perform app.add_stock(p, 10, 345, today - 6, today + 11, null, '{{Farmers'' market|Tržnica}}');
  insert into app.products (community_id, track_mode, owner_id, name, category, is_food, unit, min_qty, default_location_id) values (home_id, 'stock', me, '{{Yoghurt|Jogurt}}', '{{Dairy|Mlečni izdelki}}', true, 'pcs', 2, kitchen) returning id into p;
  perform app.add_stock(p, 4, 316, today - 5, today + 1, null, '{{Discount store|Diskontna trgovina}}');
  insert into app.products (community_id, track_mode, owner_id, name, category, is_food, unit, min_qty, default_location_id) values (home_id, 'stock', me, '{{Coffee|Kava}}', '{{Pantry|Shramba}}', true, 'g', 250, kitchen) returning id into p;
  insert into app.product_aliases (product_id, line_text, pack_qty, learned_by) values (p, '{{COFFEE BEANS 500G|KAVA ZRNA 500G}}', 500, me);
  perform app.add_stock(p, 500, 899, today - 12, today + 210, null, '{{Supermarket|Supermarket}}');
  insert into app.products (community_id, track_mode, owner_id, name, category, is_food, unit, min_qty, default_location_id) values (home_id, 'stock', me, '{{Pasta|Testenine}}', '{{Pantry|Shramba}}', true, 'g', 500, kitchen) returning id into p;
  perform app.add_stock(p, 1500, 387, today - 20, today + 400, null, '{{Discount store|Diskontna trgovina}}');
  insert into app.products (community_id, track_mode, owner_id, name, category, is_food, unit, min_qty, default_location_id) values (home_id, 'stock', me, '{{Detergent|Pralni prašek}}', '{{Cleaning|Čistila}}', false, 'pcs', 1, bath) returning id into p;
  perform app.add_stock(p, 2, 1980, today - 30, null, null, '{{Supermarket|Supermarket}}');
  insert into app.shopping_items (community_id, owner_id, list_id, text, qty, note, position) values
    (home_id, me, null, '{{Bread|Kruh}}', 1, null, 2), (home_id, me, null, '{{Apples|Jabolka}}', 2, '{{the local ones|domača}}', 3), (home_id, me, null, '{{Cheese|Sir}}', 1, null, 4),
    (home_id, me, hardware, '{{White paint, 10 l|Bela barva, 10 l}}', 1, null, 1), (home_id, me, hardware, '{{Silicone sealant|Silikon}}', 2, null, 2);

  insert into app.projects (community_id, owner_id, name, note, currency, budget_minor, reserve_percent, starts_on, ends_on, status) values
    (home_id, me, '{{Bathroom renovation|Prenova kopalnice}}', '{{New tiles, a walk-in shower and better light.|Nove ploščice, tuš brez praga in boljša svetloba.}}', 'EUR', 750000, 10, today - 25, today + 50, 'active') returning id into proj;
  insert into app.project_sections (project_id, name, position) values (proj, '{{Work|Dela}}', 1) returning id into s1;
  insert into app.project_sections (project_id, name, position) values (proj, '{{Materials|Material}}', 2) returning id into s2;
  insert into app.project_lines (project_id, section_id, text, qty, unit, unit_price_minor, state, position) values (proj, s1, '{{Removing the old tiles|Odstranitev starih ploščic}}', 1, null, 62000, 'bought', 1) returning id into l;
  insert into app.entries (account_id, created_by, kind, occurred_on, amount_minor, currency) values (current_acc, me, 'expense', today - 11, 64500, 'EUR') returning id into e;
  insert into app.entry_details (entry_id, category_id, payee_text) values (e, renovation, '{{Builder|Gradbenik}}');
  insert into app.project_entries (entry_id, project_id, line_id) values (e, proj, l);
  insert into app.project_lines (project_id, section_id, text, qty, unit, unit_price_minor, state, position) values
    (proj, s1, '{{Plumbing|Vodovodna dela}}', 1, null, 118000, 'decided', 2), (proj, s1, '{{Electrical work|Elektro dela}}', 1, null, 54000, 'decided', 3),
    (proj, s2, '{{Washbasin with cabinet|Umivalnik z omarico}}', 1, null, 38900, 'idea', 2), (proj, s2, '{{Lights|Svetila}}', 4, null, 4500, 'idea', 3);
  insert into app.project_lines (project_id, section_id, text, qty, unit, unit_price_minor, state, position) values (proj, s2, '{{Tiles|Ploščice}}', 24, 'm²', 3290, 'decided', 1) returning id into l;
  insert into app.project_offers (line_id, name, unit_price_minor, chosen, position) values
    (l, '{{Tile studio|Salon keramike}}', 3290, true, 1), (l, '{{Building centre|Gradbeni center}}', 3650, false, 2), (l, '{{Online shop|Spletna trgovina}}', 2990, false, 3);

  insert into app.forecasts (owner_id, name, currency, starts_on, months, parts) values (me, extract(year from today)::text, 'EUR', date_trunc('year', today)::date, 12, 12) returning id into f;
  insert into app.forecast_accounts (forecast_id, account_id) select f, a from unnest(array[current_acc, shared, savings, cash, card, holiday]) a;
  insert into app.forecast_rows (forecast_id, kind, category_id, amounts)
    select f, x.kind, x.category, array_fill(x.minor, array[12])
    from (values ('income', salary, 221000::bigint), ('expense', food, 36000::bigint), ('expense', eating, 9500), ('expense', energy, 7000), ('expense', phone, 5900), ('expense', home, 9850), ('expense', car_cost, 17500), ('expense', fun, 2500)) x (kind, category, minor);
  insert into app.forecast_rows (forecast_id, kind, account_id, amounts) values (f, 'saving', savings, array_fill(40000::bigint, array[12]));
end
$sample$;
