-- Messages that people read, in the wording of the rest of the app (docs/frontend.md, Wording). Only the texts inside
-- the functions change: each is written again as it is, so that its owner, rights and settings stay.
do $do$
declare w record; f record; q constant text := chr(39);
begin
    for w in select * from (values
        ($t$The account is in %, not in %$t$, $t$The currency of the account is %, not %$t$),
        ($t$The currency of an account with entries can''t change$t$, $t$The currency of an account with entries cannot be changed$t$),
        ($t$These accounts have different currencies (% and %). Enter how much arrived in %.$t$, $t$These accounts have different currencies (% and %). Enter the amount received in %.$t$),
        ($t$Between accounts in the same currency the same amount arrives$t$, $t$Transfers between accounts in the same currency require equal amounts$t$),
        ($t$The category is for the other kind of money$t$, $t$The category does not match the type of the row$t$),
        ($t$Savings need an account in the currency of the forecast$t$, $t$Savings require an account in the currency of the forecast$t$),
        ($t$The receipt is in %, the account in %. Enter how much left the account.$t$, $t$The receipt is in %, the account in %. Enter the amount debited.$t$),
        ($t$A discount or a returned deposit is not an item$t$, $t$A discount or a returned deposit cannot be matched to an item$t$),
        ($t$The currency can''t change while the project has prices, planned payments or spending$t$, $t$The currency cannot be changed while the project has prices, planned payments or spending$t$),
        ($t$Only a loan has instalments$t$, $t$Instalments are available only for loans$t$),
        ($t$Pay a loan from another account$t$, $t$Select a different account for paying this loan$t$),
        ($t$Nothing is owed on this loan$t$, $t$This loan has no outstanding amount$t$),
        ($t$This instalment doesn''t cover the interest, so the loan would never end. Enter more.$t$, $t$This instalment does not cover the interest. Enter a higher amount.$t$),
        ($t$With this instalment the loan would take more than 100 years. Enter more.$t$, $t$With this instalment, repayment would take more than 100 years. Enter a higher amount.$t$),
        ($t$Enter how long the loan runs, or the instalment$t$, $t$Enter the remaining term or the instalment$t$),
        ($t$Enter how much left the account$t$, $t$Enter the amount debited$t$),
        ($t$Interest can''t be below zero$t$, $t$The interest cannot be negative$t$),
        ($t$That is more than what is owed with its interest$t$, $t$The amount exceeds the outstanding amount including interest$t$),
        ($t$Only who entered the payment can change it$t$, $t$Only the person who recorded the payment can change it$t$),
        ($t$The interest is above zero and below the whole instalment$t$, $t$The interest must be above zero and below the total instalment$t$),
        ($t$That is more than what is owed$t$, $t$The amount exceeds the outstanding amount$t$),
        ($t$A loan needs a rate$t$, $t$Enter an interest rate$t$),
        ($t$Pay from an account in %$t$, $t$Select an account in %$t$),
        ($t$An entry needs a day and an amount$t$, $t$An entry requires a date and an amount$t$),
        ($t$An entry has been changed meanwhile. Read the file again.$t$, $t$An entry has been changed since the file was read. Upload the file again.$t$),
        ($t$The forecast has another number of periods$t$, $t$The number of periods does not match the forecast$t$),
        ($t$There are ten open links already. Withdraw one first.$t$, $t$The maximum of ten open links has been reached. Withdraw one first.$t$),
        ($t$A cost centre takes expenses and income in its own currency$t$, $t$A cost centre accepts only expenses and income in its own currency$t$),
        ($t$The parts for cost centres are more than the amount$t$, $t$The parts exceed the amount of the payment$t$),
        ($t$The currency can''t change while payments are counted here$t$, $t$The currency cannot be changed while payments are assigned$t$)
    ) as x(old, new) loop
        if not exists (select 1 from pg_proc p where p.pronamespace = 'app'::regnamespace and strpos(p.prosrc, q || w.old || q) > 0) then
            raise exception 'No function says: %', w.old;
        end if;
        for f in select p.oid from pg_proc p where p.pronamespace = 'app'::regnamespace and strpos(p.prosrc, q || w.old || q) > 0 loop
            execute replace(pg_get_functiondef(f.oid), q || w.old || q, q || w.new || q);
        end loop;
    end loop;
end $do$;

-- Written anew and not replaced: 0027 was changed after servers had run it, so this text is not the same everywhere.
create or replace function app.no_agent_text() returns text language sql immutable as $$
  select 'Your receipt agent is no longer connected. Select a reader under Settings, Agent - OCR, then read the receipt again.'
$$;
