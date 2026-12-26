using Ctrack.Core.Import;

namespace Ctrack.Api;

/// <summary>
/// The lists that can be exported and imported, one definition each. The columns are the same both ways, so an exported file can be changed and
/// imported again. A new list is a definition here, a branch in app.import_known and app.import_list, and the button on its page.
/// </summary>
/// <param name="Name">In the file's name and as the sheet's title.</param>
/// <param name="Sql">Gives the columns by their keys, for the ids in @ids (none: all) or what belongs to @into.</param>
/// <param name="Out">Columns that are worked out: only in the exported file.</param>
/// <param name="Into">The rows belong to a record that has to be named: a project, a forecast.</param>
public sealed record ListDefinition(string Key, string Name, Field[] Fields, string Sql, Field[]? Out = null, bool Into = false)
{
    public IEnumerable<Field> Columns => Fields.Concat(Out ?? []);

    private static readonly (string, string[])[] Units = [("pcs", ["pcs", "kos", "kom", "piece"]), ("g", ["g"]), ("kg", ["kg"]), ("ml", ["ml"]), ("l", ["l", "liter"])];
    private static readonly Field Currency = new("currency", "Currency", Names: ["Valuta", "Curr", "Ccy"], Most: 3);
    private static Field Note(string title = "Note") => new("note", title, Names: ["Notes", "Opomba", "Opombe", "Opis"], Most: 10_000);

    public static readonly ListDefinition[] All =
    [
        new("contacts", "Contacts",
        [
            new("name", "Name", Required: true, Names: ["Contact", "Naziv", "Ime", "Stik"]),
            new("category", "Usual category", Names: ["Category", "Kategorija", "Običajna kategorija"], Most: 200),
        ], "select p.name, c.name as category from app.payees p left join app.categories c on c.id = p.default_category_id where (@ids::uuid[] is null or p.id = any (@ids)) order by array_position(@ids, p.id), lower(p.name), p.id"),

        new("categories", "Categories",
        [
            new("name", "Name", Required: true, Names: ["Category", "Kategorija", "Naziv", "Ime"], Most: 200),
            new("kind", "Kind", FieldType.Choice, Names: ["Type", "Vrsta", "Tip"], Choices: [("expense", ["Expense", "Odhodek", "Strošek"]), ("income", ["Income", "Prihodek", "Prejemek"])]),
            new("group", "Group", Names: ["Skupina"], Most: 100),
        ], """select name, kind, nullif(grp, '') as "group" from app.categories x where (@ids::uuid[] is null or id = any (@ids)) order by array_position(@ids, id), kind, lower(name), id"""),

        new("products", "Items",
        [
            new("name", "Name", Required: true, Names: ["Item", "Product", "Izdelek", "Artikel", "Naziv"]),
            new("brand", "Brand", Names: ["Znamka"]),
            new("category", "Category", Names: ["Kategorija"], Most: 200),
            new("food", "Food", FieldType.YesNo, Names: ["Hrana", "Is food"]),
            new("unit", "Unit", FieldType.Choice, Names: ["Enota", "EM"], Choices: Units),
            new("mode", "Followed as", FieldType.Choice, Names: ["Track", "Spremljanje"], Choices: [("stock", ["Stock", "Zaloga"]), ("spending", ["Spending only", "Spending", "Poraba"])]),
            new("minimum", "Minimum", FieldType.Number, Names: ["Min", "Najmanj"]),
            new("location", "Location", Names: ["Usual location", "Lokacija", "Mesto"], Most: 200),
            new("keeps", "Days it keeps after opening", FieldType.Number, Names: ["Keeps", "Dni po odprtju"]),
            new("barcode", "Barcode", Names: ["EAN", "Črtna koda", "GTIN"], Most: 100),
        ], """
            select p.name, p.brand, nullif(p.category, '') as category, p.is_food as food, p.unit, p.track_mode as mode, p.min_qty as minimum, l.name as location, p.keeps_opened_days as keeps, p.barcode
            from app.products p left join app.locations l on l.id = p.default_location_id where (@ids::uuid[] is null or p.id = any (@ids)) order by array_position(@ids, p.id), lower(p.name), p.id
            """),

        new("stock", "Consumables",
        [
            new("item", "Item", Required: true, Names: ["Name", "Product", "Izdelek", "Artikel", "Naziv"]),
            new("qty", "Quantity", FieldType.Number, true, ["Qty", "Količina", "Left"]),
            new("unit", "Unit", FieldType.Choice, Names: ["Enota", "EM"], Choices: Units),
            new("best", "Best before", FieldType.Date, Names: ["Expires", "Expiry", "Rok", "Rok uporabe", "Uporabno do"]),
            new("location", "Location", Names: ["Lokacija", "Mesto"], Most: 200),
            new("bought", "Bought on", FieldType.Date, Names: ["Purchased on", "Date", "Kupljeno", "Datum nakupa"]),
            new("shop", "Shop", Names: ["Store", "Merchant", "Trgovina"]),
            new("price", "Price", FieldType.Money, Names: ["Total", "Cena", "Znesek"]),
            Currency,
        ], """
            select p.name as item, b.qty_left as qty, p.unit, b.best_before as best, l.name as location, b.purchased_on as bought, b.store as shop,
                   round(b.total_minor * b.qty_left / b.qty_initial)::bigint as price, b.currency::text as currency
            from app.stock_batches b join app.products p on p.id = b.product_id left join app.locations l on l.id = b.location_id
            where (@ids::uuid[] is null and b.status = 'active' or b.id = any (@ids)) order by array_position(@ids, b.id), b.best_before nulls last, b.id
            """),

        new("shopping", "Purchase lists",
        [
            new("list", "List", Names: ["Seznam"], Most: 100),
            new("what", "What", Required: true, Names: ["Item", "Name", "Izdelek", "Artikel", "Kaj", "Naziv"], Most: 500),
            new("qty", "Quantity", FieldType.Number, Names: ["Qty", "Količina"]),
            new("done", "Bought", FieldType.YesNo, Names: ["Done", "Kupljeno"]),
        ], """
            select coalesce(l.name, 'General') as list, s.text as what, s.qty, s.done_at is not null as done
            from app.shopping_items s left join app.shopping_lists l on l.id = s.list_id where (@ids::uuid[] is null or s.id = any (@ids)) order by array_position(@ids, s.id), l.created_at nulls first, s.position, s.id
            """),

        new("planned", "Planned",
        [
            new("name", "Name", Required: true, Names: ["Naziv", "Strošek"]),
            new("due", "Next due", FieldType.Date, true, ["Due", "Due on", "Date", "Zapade", "Rok plačila", "Datum"]),
            new("amount", "Amount", FieldType.Money, Names: ["Expected", "Znesek"]),
            Currency,
            new("every", "Repeats every", FieldType.Number, Names: ["Every", "Vsakih"]),
            new("period", "Period", FieldType.Choice, Names: ["Unit", "Obdobje"], Choices: [("day", ["days", "day", "dan", "dni"]), ("week", ["weeks", "week", "teden", "tednov"]), ("month", ["months", "month", "mesec", "mesecev"]), ("year", ["years", "year", "leto", "let"])]),
            new("category", "Category", Names: ["Kategorija"], Most: 200),
            new("account", "Account", Names: ["Račun"], Most: 200),
            new("iban", "IBAN", Names: ["TRR"], Most: 100),
            new("reference", "Reference", Names: ["Sklic", "Referenca"], Most: 200),
            Note(),
        ], """
            select r.name, r.next_due as due, r.expected_minor as amount, r.currency::text as currency, case when r.interval_unit is not null then r.interval_count end as every, r.interval_unit as period,
                   c.name as category, a.name as account, r.iban, r.reference, r.note
            from app.recurring_costs r left join app.categories c on c.id = r.category_id left join app.accounts a on a.id = r.account_id
            where r.kind = 'cost' and (@ids::uuid[] is null and r.active or r.id = any (@ids)) order by array_position(@ids, r.id), r.next_due, r.id
            """),

        new("assets", "Assets",
        [
            new("name", "Name", Required: true, Names: ["Asset", "Item", "Naziv", "Sredstvo"]),
            new("category", "Category", Names: ["Kategorija"], Most: 200),
            new("location", "Location", Names: ["Lokacija", "Mesto"], Most: 200),
            new("bought", "Bought on", FieldType.Date, Names: ["Purchased on", "Datum nakupa", "Kupljeno"]),
            new("price", "Price", FieldType.Money, Names: ["Purchase price", "Cena", "Nabavna vrednost"]),
            Currency,
            new("change", "Value changes", FieldType.Choice, Names: ["Value change"], Choices: [("manual", ["Stays the same", "None"]), ("linear", ["Evenly over the years", "Evenly"]), ("yearly", ["By % a year", "Yearly"])]),
            new("yearly", "% a year", FieldType.Number, Names: ["Percent a year"]),
            new("life", "Months of use", FieldType.Number, Names: ["Useful life"]),
            new("residual", "Worth at the end", FieldType.Money, Names: ["Residual"]),
            new("warranty", "Warranty until", FieldType.Date, Names: ["Warranty", "Garancija", "Garancija do"]),
            new("serial", "Serial number", Names: ["Serial", "Serijska številka"], Most: 200),
            Note(),
        ], """
            select i.name, nullif(i.category, '') as category, l.name as location, i.purchased_on as bought, i.purchase_minor as price, i.currency::text as currency, i.valuation as change, i.yearly_change as yearly,
                   i.useful_life_months as life, case when i.valuation = 'linear' then i.residual_minor end as residual, i.warranty_until as warranty, i.serial, i.notes as note, app.asset_value(i.id) as value, i.status
            from app.items i left join app.locations l on l.id = i.location_id where (@ids::uuid[] is null or i.id = any (@ids)) order by array_position(@ids, i.id), lower(i.name), i.id
            """, [new("value", "Value today", FieldType.Money), new("status", "Status")]),

        new("projects", "Projects",
        [
            new("name", "Name", Required: true, Names: ["Project", "Projekt", "Naziv"], Most: 100),
            new("status", "Status", FieldType.Choice, Names: ["Stanje"], Choices: [("planning", ["Planning", "Načrtovanje"]), ("active", ["In progress", "Active", "V teku"]), ("done", ["Finished", "Done", "Končano"])]),
            Currency,
            new("budget", "Budget", FieldType.Money, Names: ["Proračun"]),
            new("reserve", "Reserve in %", FieldType.Number, Names: ["Reserve", "Rezerva"]),
            new("starts", "Start", FieldType.Date, Names: ["Starts", "Začetek"]),
            new("ends", "Finished by", FieldType.Date, Names: ["End", "Ends", "Konec"]),
            Note(),
        ], """
            select p.name, p.status, p.currency::text as currency, p.budget_minor as budget, p.reserve_percent as reserve, p.starts_on as starts, p.ends_on as ends, p.note,
                   t.chosen_minor as estimate, t.committed_minor as committed, t.spent_minor as paid, t.with_reserve_minor as expected
            from app.projects p join app.project_figures t on t.project_id = p.id where (@ids::uuid[] is null or p.id = any (@ids)) order by array_position(@ids, p.id), p.created_at desc, p.id
            """, [new("estimate", "Estimate", FieldType.Money), new("committed", "Committed", FieldType.Money), new("paid", "Paid so far", FieldType.Money), new("expected", "Expected in the end", FieldType.Money)]),

        new("project-lines", "Project",
        [
            new("section", "Section", Names: ["Sklop", "Poglavje"], Most: 100),
            new("what", "What is needed", Required: true, Names: ["What", "Item", "Name", "Postavka", "Opis postavke", "Naziv", "Kaj"]),
            new("qty", "Quantity", FieldType.Number, Names: ["Qty", "Količina"]),
            new("unit", "Unit", Names: ["Enota", "EM"], Most: 20),
            new("price", "Price each", FieldType.Money, Names: ["Unit price", "Price", "Cena", "Cena na enoto"]),
            Currency,
            new("contact", "Contact", Names: ["Supplier", "Dobavitelj", "Izvajalec"], Most: 1000),
            new("state", "State", FieldType.Choice, Names: ["Status", "Stanje"], Choices: [("idea", ["Idea", "Ideja"]), ("decided", ["Decided", "Odločeno"]), ("bought", ["Bought", "Kupljeno"])]),
            new("link", "Link", Names: ["URL", "Povezava"], Most: 2000),
            Note(),
        ], """
            select s.name as section, l.text as what, l.qty, l.unit, coalesce((select o.unit_price_minor from app.project_offers o where o.line_id = l.id and o.chosen), l.unit_price_minor) as price,
                   case when exists (select 1 from app.project_offers o where o.line_id = l.id) then (select coalesce(o.currency, p.currency) from app.project_offers o where o.line_id = l.id and o.chosen)
                        else coalesce(l.currency, p.currency) end::text as currency, l.contact, l.state, l.link, l.note,
                   t.chosen_minor as total, t.spent_minor as paid, (select string_agg(o.name || case when o.chosen then ' (chosen)' else '' end, ', ' order by o.position) from app.project_offers o where o.line_id = l.id) as offers
            from app.project_lines l join app.projects p on p.id = l.project_id join app.project_sections s on s.id = l.section_id join app.project_line_figures t on t.id = l.id
            where l.project_id = @into and (@ids::uuid[] is null or l.id = any (@ids)) order by s.position, l.position, l.id
            """, [new("total", "Total", FieldType.Money), new("paid", "Paid so far", FieldType.Money), new("offers", "Offers")], Into: true),

        new("forecasts", "Forecasts",
        [
            new("name", "Name", Required: true, Names: ["Forecast", "Napoved", "Naziv"], Most: 100),
            new("starts", "First month", FieldType.Date, true, ["Start", "Starts", "Začetek", "Prvi mesec"]),
            new("months", "Months", FieldType.Number, true, ["Mesecev", "Meseci"]),
            new("parts", "Periods", FieldType.Number, Names: ["Parts", "Obdobij"]),
            Currency,
            new("note", "Note", Names: ["Opomba"], Most: 2000),
        ], "select f.name, f.starts_on as starts, f.months, f.parts, f.currency::text as currency, f.note from app.forecasts f where (@ids::uuid[] is null or f.id = any (@ids)) order by array_position(@ids, f.id), f.starts_on desc, f.id"),

        // The periods follow as columns of their own (ForecastFieldsAsync).
        new("forecast-rows", "Forecast",
        [
            new("kind", "Kind", FieldType.Choice, true, ["Type", "Vrsta"], [("income", ["Income", "Prihodek"]), ("expense", ["Expense", "Odhodek"]), ("saving", ["Saving", "Varčevanje"])]),
            new("name", "Category or account", Required: true, Names: ["Row", "Name", "Category", "Account", "Kategorija", "Račun"], Most: 200),
        ], """
            select r.kind, coalesce(c.name, r.grp, a.name, r.label, 'Hidden') as name, r.amounts from app.forecast_rows r left join app.categories c on c.id = r.category_id left join app.accounts a on a.id = r.account_id
            where r.forecast_id = @into and (@ids::uuid[] is null or r.id = any (@ids)) order by array_position(array['income', 'expense', 'saving'], r.kind), 2, r.id
            """, Into: true),
    ];

    // ---------- the ledger ----------
    private static readonly (string, string[])[] Kinds = [("expense", ["Expense", "Odhodek", "Odliv", "Breme", "Debit", "DBIT", "D"]), ("income", ["Income", "Prihodek", "Prejemek", "Priliv", "Dobro", "Credit", "CRDT", "C", "K"]), ("transfer", ["Transfer", "Prenos"])];

    /// <summary>What a table for the ledger can say. Banks name these in many ways; the signs of the amount, two columns or a word tell in or out.</summary>
    public static readonly Field[] Ledger =
    [
        new("on", "Date", FieldType.Date, true, ["Booking date", "Booked on", "Transaction date", "Posting date", "Datum", "Datum knjiženja", "Datum transakcije", "Datum plačila", "Datum valute", "Value date", "Buchungstag"]),
        new("account", "Account", Names: ["Račun", "Moj račun"], Most: 200),
        new("kind", "Kind", FieldType.Choice, Names: ["Type", "Vrsta", "Debit/Credit", "D/C", "Breme/Dobro", "Smer"], Choices: Kinds),
        new("amount", "Amount", FieldType.Money, Names: ["Znesek", "Znesek transakcije", "Znesek v EUR", "Betrag", "Sum"]),
        new("out", "Money out", FieldType.Money, Names: ["Debit", "Paid out", "Withdrawal", "V breme", "Breme", "Odliv", "Odlivi", "Izdatek"]),
        new("in", "Money in", FieldType.Money, Names: ["Credit", "Paid in", "Deposit", "V dobro", "Dobro", "Priliv", "Prilivi"]),
        Currency,
        new("payee", "Contact", Names: ["Payee", "Counterparty", "Merchant", "Paid to", "Name", "Prejemnik", "Prejemnik / plačnik", "Prejemnik/plačnik", "Plačnik", "Nasprotna stranka", "Naziv", "Naziv partnerja", "Partner", "Trgovec"], Most: 1000),
        new("category", "Category", Names: ["Kategorija"], Most: 200),
        new("note", "Note", Names: ["Description", "Memo", "Purpose", "Details", "Namen", "Namen plačila", "Opis", "Opis transakcije", "Opomba"], Most: 10_000),
        new("iban", "IBAN", Names: ["Counterparty account", "Account number", "Račun prejemnika", "Račun partnerja", "TRR", "Številka računa"], Most: 100),
        new("reference", "Reference", Names: ["Sklic", "Referenca", "Sklic prejemnika"], Most: 200),
        new("tags", "Tags", Names: ["Oznake"], Most: 5000),
        new("refund", "Refund", FieldType.YesNo, Names: ["Vračilo"]),
        new("other", "Other account", Names: ["To account", "Transfer account", "Na račun"], Most: 200),
        new("otherAmount", "Amount there", FieldType.Money, Names: ["Arrived"]),
    ];

    /// <summary>What Talerino writes; the other headings are for the files of others.</summary>
    public static readonly string[] LedgerWritten = ["on", "account", "kind", "amount", "currency", "payee", "category", "note", "tags", "refund", "other", "otherAmount"];

    /// <summary>
    /// Entries as the page shows them: seen from the shown account, money that left is negative; a transfer between two shown accounts stands once,
    /// at the account it left. Details only for those who may see them, like everywhere.
    /// </summary>
    public const string LedgerSql = """
        select e.id, e.occurred_on as "on", case when s.away then a.name else t.name end as account, e.kind, case when s.away then case when e.kind = 'income' then e.amount_minor else -e.amount_minor end else coalesce(e.to_amount_minor, e.amount_minor) end as amount,
               (case when s.away then a.currency else t.currency end)::text as currency, d.payee_text as payee, c.name as category, d.note, array_to_string(d.tags, ', ') as tags, case when e.refund then true end as refund,
               case when e.kind = 'transfer' then case when s.away then t.name else a.name end end as other,
               case when e.to_amount_minor is not null then case when s.away then e.to_amount_minor else e.amount_minor end end as "otherAmount"
        from app.entries e join lateral (select e.account_id = any (@accounts) as away) s on true
        left join app.accounts a on a.id = e.account_id left join app.accounts t on t.id = e.to_account_id
        left join app.entry_details d on d.entry_id = e.id left join app.categories c on c.id = d.category_id
        where (e.id = any (@ids) or @ids::uuid[] is null and e.occurred_on between @from and @to) and (e.account_id = any (@accounts) or e.to_account_id = any (@accounts))
        order by array_position(@ids, e.id), e.occurred_on desc, e.created_at desc, e.id
        """;

    /// <summary>The same for OFX: every account on its own, so a transfer between two of them is in both.</summary>
    public const string OfxSql = """
        select x.account, a.name, a.currency::text as currency, a.type, app.balance_before(a.id, (max(x.on) over (partition by x.account)) + 1) as closing, x.id, x.on, x.minor, d.payee_text as payee, d.note
        from (select e.id, e.occurred_on as on, e.account_id as account, case when e.kind = 'income' then e.amount_minor else -e.amount_minor end as minor from app.entries e where (e.id = any (@ids) or @ids::uuid[] is null and e.occurred_on between @from and @to) and e.account_id = any (@accounts)
              union all select e.id, e.occurred_on, e.to_account_id, coalesce(e.to_amount_minor, e.amount_minor) from app.entries e where (e.id = any (@ids) or @ids::uuid[] is null and e.occurred_on between @from and @to) and e.to_account_id = any (@accounts)) x
        join app.accounts a on a.id = x.account left join app.entry_details d on d.entry_id = x.id order by a.name, x.account, x.on, x.id
        """;
}
