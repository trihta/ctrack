-- The project page: what is committed, buying a line in one step, and offers with a note and files. No new tables. ctrack_admin: nothing new.

-- ---------- totals ----------
-- As in 0026, with committed_minor: what is spent already or decided on. A bought line counts what was paid, or its price while nothing is
-- entered; a decided one the larger of price and spending; an idea only what was spent on it. Never more than the forecast.
create or replace view app.project_line_totals with (security_invoker = true) as
  select x.id, x.project_id, x.section_id, x.state, x.chosen_minor, x.low_minor, x.high_minor, x.spent_minor,
         case when x.state = 'bought' and x.spent_minor + x.ahead_minor > 0 then x.spent_minor + x.ahead_minor
              else greatest(coalesce(x.chosen_minor, 0), x.spent_minor + x.ahead_minor) end as forecast_minor,
         case when x.state = 'bought' then 0 else greatest(coalesce(x.chosen_minor, 0) - greatest(x.spent_minor + x.ahead_minor, 0), 0) end as open_minor,
         x.ahead_minor,
         case when x.state = 'idea' or (x.state = 'bought' and x.spent_minor + x.ahead_minor > 0) then x.spent_minor + x.ahead_minor
              else greatest(coalesce(x.chosen_minor, 0), x.spent_minor + x.ahead_minor) end as committed_minor
  from (
    select l.id, l.project_id, l.section_id, l.state,
           case when l.qty * coalesce(o.chosen, l.unit_price_minor) > 100000000000000 then 100000000000000 else round(l.qty * coalesce(o.chosen, l.unit_price_minor)) end::bigint as chosen_minor,
           case when l.qty * coalesce(o.low, l.unit_price_minor) > 100000000000000 then 100000000000000 else round(l.qty * coalesce(o.low, l.unit_price_minor)) end::bigint as low_minor,
           case when l.qty * coalesce(o.high, l.unit_price_minor) > 100000000000000 then 100000000000000 else round(l.qty * coalesce(o.high, l.unit_price_minor)) end::bigint as high_minor,
           coalesce(s.minor, 0)::bigint as spent_minor, coalesce(s.ahead, 0)::bigint as ahead_minor
    from app.project_lines l
    left join lateral (select min(unit_price_minor) as low, max(unit_price_minor) as high, max(unit_price_minor) filter (where chosen) as chosen
                       from app.project_offers where line_id = l.id) o on true
    left join (select p.id as project_id, g.line_id, sum(g.minor) filter (where g.occurred_on <= current_date) as minor, sum(g.minor) filter (where g.occurred_on > current_date) as ahead
               from app.projects p cross join lateral app.project_spending(p.id) g group by 1, 2) s
      on s.project_id = l.project_id and s.line_id = l.id) x;

create or replace view app.project_totals with (security_invoker = true) as
  select p.id as project_id, t.chosen_minor, t.low_minor, t.high_minor, t.decided_minor, t.bought_minor, t.lines, t.unpriced,
         g.spent_minor, (t.forecast_minor + g.loose_minor)::bigint as forecast_minor,
         (t.forecast_minor + g.loose_minor + round(t.open_minor * p.reserve_percent / 100))::bigint as with_reserve_minor, g.ahead_minor,
         (t.committed_minor + g.loose_minor)::bigint as committed_minor
  from app.projects p
  cross join lateral (
    select coalesce(sum(chosen_minor), 0)::bigint as chosen_minor, coalesce(sum(low_minor), 0)::bigint as low_minor, coalesce(sum(high_minor), 0)::bigint as high_minor,
           coalesce(sum(chosen_minor) filter (where state in ('decided', 'bought')), 0)::bigint as decided_minor,
           coalesce(sum(chosen_minor) filter (where state = 'bought'), 0)::bigint as bought_minor,
           count(*)::int as lines, (count(*) filter (where chosen_minor is null and spent_minor = 0 and ahead_minor = 0))::int as unpriced,
           coalesce(sum(forecast_minor), 0) as forecast_minor, coalesce(sum(open_minor), 0) as open_minor, coalesce(sum(committed_minor), 0) as committed_minor
    from app.project_line_totals where project_id = p.id) t
  cross join lateral (
    select coalesce(sum(minor) filter (where occurred_on <= current_date), 0)::bigint as spent_minor, coalesce(sum(minor) filter (where occurred_on > current_date), 0)::bigint as ahead_minor,
           coalesce(sum(minor) filter (where line_id is null), 0)::bigint as loose_minor from app.project_spending(p.id)) g;

-- ---------- buying a line ----------
-- Bought in the project, so also on the lists it stands on, where the person may tick it. Otherwise somebody buys it again.
create function app.project_line_bought(p_line uuid) returns void
language plpgsql as $$
begin
  update app.project_lines set state = 'bought' where id = p_line and state <> 'bought';
  update app.shopping_items set done_at = now(), done_by = app.current_user_id() where project_line_id = p_line and done_at is null;
end
$$;

-- Counts one purchase as spending of a project: a new entry (p_account is given) or one that is in the ledger already. p_line: null for
-- spending that belongs to no line. p_bought: the line is bought with it. All of it or nothing.
-- 'saved', 'again' (the same was sent before: nothing happens), 'other' (sent before with other values), 'bought' (somebody has entered
-- a purchase of this line already) or 'taken' (the entry counts in a project already).
create function app.project_buy(p_project uuid, p_line uuid, p_entry uuid, p_account uuid, p_amount bigint, p_on date, p_payee text, p_visibility text, p_bought boolean) returns text
language plpgsql as $$
declare
  v_currency text;
  v_line app.project_lines;
  v_there app.project_entries;
  v_payee app.payees;
  v_new uuid;
begin
  select currency::text into v_currency from app.projects where id = p_project and app.can_edit_project(id);
  if not found then raise exception 'not allowed' using errcode = '42501'; end if;
  if p_line is not null then
    -- Two people buying the same line take turns.
    select * into v_line from app.project_lines where id = p_line and project_id = p_project for update;
    if not found then raise exception 'not allowed' using errcode = '42501'; end if;
  end if;

  select * into v_there from app.project_entries where entry_id = p_entry;
  if v_there.entry_id is null then
    if p_bought and v_line.state = 'bought' and exists (select 1 from app.project_entries where line_id = p_line) then return 'bought'; end if;
    if p_account is not null then
      if (select currency::text from app.accounts where id = p_account) <> v_currency then
        raise exception 'Pay from an account in %', v_currency using errcode = '23514';
      end if;
      insert into app.entries (id, account_id, created_by, kind, occurred_on, amount_minor, currency, visibility)
      select p_entry, a.id, app.current_user_id(), 'expense', p_on, p_amount, a.currency, coalesce(p_visibility, a.default_visibility) from app.accounts a where a.id = p_account
      on conflict (id) do nothing returning id into v_new;
      if v_new is null then
        -- The same was sent twice at the same moment, or there is no such account.
        select * into v_there from app.project_entries where entry_id = p_entry;
        if v_there.entry_id is null then
          if exists (select 1 from app.entries where id = p_entry) then return 'other'; end if;
          raise exception 'account not found' using errcode = '42501';
        end if;
      else
        select * into v_payee from app.payees where lower(trim(name)) = lower(trim(p_payee)) order by (owner_id = app.current_user_id()) is true desc, id limit 1;
        insert into app.entry_details (entry_id, category_id, payee_id, payee_text, note, classified_by)
        values (v_new, v_payee.default_category_id, v_payee.id, nullif(trim(p_payee), ''), v_line.text, case when v_payee.default_category_id is not null then 'rule' end);
        perform app.auto_link_entry(v_new);
      end if;
    end if;
  end if;

  if v_there.entry_id is null then
    begin
      insert into app.project_entries (entry_id, project_id, line_id) values (p_entry, p_project, p_line);
    exception when unique_violation then return 'taken'; -- meanwhile, or in a project the person can't see any more
    end;
    if p_bought then perform app.project_line_bought(p_line); end if;
    return 'saved';
  end if;
  if v_there.project_id <> p_project or v_there.line_id is distinct from p_line then return 'taken'; end if;
  if p_account is not null and not exists (select 1 from app.entries e left join app.entry_details d on d.entry_id = e.id
      where e.id = p_entry and e.created_by = app.current_user_id() and e.account_id = p_account and e.amount_minor = p_amount and e.occurred_on = p_on
        and d.payee_text is not distinct from nullif(trim(p_payee), '')) then return 'other'; end if;
  -- Assigned before and only now bought.
  if p_bought then perform app.project_line_bought(p_line); end if;
  return 'again';
end
$$;
revoke execute on function app.project_line_bought(uuid), app.project_buy(uuid, uuid, uuid, uuid, bigint, date, text, text, boolean) from public;
grant execute on function app.project_line_bought(uuid), app.project_buy(uuid, uuid, uuid, uuid, bigint, date, text, text, boolean) to ctrack_app;

-- ---------- offers: a note and files ----------
alter table app.project_offers add column note text;
alter table app.project_offers add constraint project_offers_note_length check (length(note) <= 10000) not valid;

-- A document can be about an offer or a line of a project. The offer goes: only the link goes with it.
alter table app.document_links
  add column project_line_id uuid references app.project_lines (id) on delete cascade,
  add column offer_id uuid references app.project_offers (id) on delete cascade,
  drop constraint document_links_one,
  add constraint document_links_one check (num_nonnulls(account_id, entry_id, planned_id, item_id, project_id, project_line_id, offer_id) = 1);
do $$
begin
  execute (select format('alter table app.document_links drop constraint %I', conname) from pg_constraint where conrelid = 'app.document_links'::regclass and contype = 'u');
end
$$;
alter table app.document_links add constraint document_links_once unique nulls not distinct (document_id, account_id, entry_id, planned_id, item_id, project_id, project_line_id, offer_id);
create index document_links_project_line_idx on app.document_links (project_line_id) where project_line_id is not null;
create index document_links_offer_idx on app.document_links (offer_id) where offer_id is not null;

-- As in 0020, with these two: visible only to who may see both the document and the project.
alter policy document_links_select on app.document_links
  using (app.can_view_document(document_id) and (
    exists (select 1 from app.accounts x where x.id = account_id) or exists (select 1 from app.entry_details x where x.entry_id = document_links.entry_id)
    or exists (select 1 from app.recurring_costs x where x.id = planned_id) or exists (select 1 from app.items x where x.id = item_id)
    or exists (select 1 from app.projects x where x.id = project_id) or exists (select 1 from app.project_lines x where x.id = project_line_id)
    or exists (select 1 from app.project_offers x where x.id = offer_id)));
alter policy document_links_insert on app.document_links
  with check (app.can_edit_document(document_id) and (
    exists (select 1 from app.accounts x where x.id = account_id) or exists (select 1 from app.entry_details x where x.entry_id = document_links.entry_id)
    or exists (select 1 from app.recurring_costs x where x.id = planned_id) or exists (select 1 from app.items x where x.id = item_id)
    or exists (select 1 from app.projects x where x.id = project_id) or exists (select 1 from app.project_lines x where x.id = project_line_id)
    or exists (select 1 from app.project_offers x where x.id = offer_id)));
