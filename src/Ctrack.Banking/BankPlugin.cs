using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Ctrack.Plugins;

namespace Ctrack.Banking;

/// <summary>
/// The bank plugin: makes a key, sets up the way to Enable Banking, has the bank ask the person, and reads what is booked. Nothing here gives a key
/// out or could start a payment. docs/bank-plugin.md
/// </summary>
/// <param name="seat">The person's box and part: from the question on the server, from its own folder on a person's computer.</param>
/// <param name="returnsHere">Whether people may be sent back to this address after the approval; null: Talerino is trusted with it.</param>
public sealed class BankPlugin(Vault vault, EnableBanking bank, TimeProvider clock, Func<Ask, Storage?> seat, Func<string, bool>? returnsHere = null) : IPlugin
{
    private const string Setup = "setup", CountryKey = "country";
    private sealed record CountryChoice(string Code);
    /// <summary>The banks of a country: the same for everybody, and asked for with every look at the page.</summary>
    private readonly ConcurrentDictionary<string, (DateTimeOffset Until, List<Bank> Banks)> _banks = new();

    public string Id => "bank";

    private static string L(Ask ask, string en, string sl) => ask.Language == "sl" ? sl : en;

    public async Task<Answer> AnswerAsync(Ask ask, CancellationToken ct)
    {
        if (seat(ask) is not { } at) throw new InvalidOperationException("No storage came with the question");
        if (ask.Read is { } read) return await ReadAsync(at, read);
        if (ask.Forget is { } gone) { await ForgetAsync(at, gone); return new(); }
        if (ask.End) return await EndAsync(at) ? new() : new(Problem: L(ask,
            "The key was deleted, but the end of the approval could not be confirmed. The approval ends on its expiry date. To end it now, delete the application in your Enable Banking account.",
            "Ključ je izbrisan, preklica odobritve pa ni bilo mogoče potrditi. Odobritev preneha veljati z dnem poteka. Če jo želite preklicati takoj, izbrišite aplikacijo v svojem računu Enable Banking."));
        if (ask.Do is null)
        {
            var page = await PageAsync(at, ask);
            return new(ask.MayEdit ? page : new PageView(page.Title, [.. page.Blocks.Where(b => b.Kind == "text")]));
        }
        try
        {
            return ask.Do switch
            {
                "make" => await MakeAsync(at, ask),
                "application" => await ApplicationAsync(at, ask),
                "country" => Countries.ContainsKey(ask.Text("country")) ? new(Put: [Record.Of(Setup, CountryKey, new CountryChoice(ask.Text("country")))]) : new(Problem: L(ask, "Select a country", "Izberite državo")),
                "start" => await StartAsync(at, ask),
                Ask.Back => await BackAsync(at, ask),
                _ => new(Problem: L(ask, "This action is not supported by the bank plugin.", "Vtičnik za banko tega dejanja ne podpira.")),
            };
        }
        catch (BankException e) { return new(Problem: Said(ask, e.Reason)); }
        catch (NoBoxException) { return new(Problem: Said(ask, "gone")); }
    }

    private static string Said(Ask ask, string reason) => reason switch
    {
        BankException.Application => L(ask, "Enable Banking does not recognise this application ID with this certificate. Check that the ID is correct and that the certificate from this page was uploaded.", "Enable Banking ne prepozna tega ID-ja aplikacije s tem potrdilom. Preverite, ali je ID pravilen in ali je naloženo potrdilo s te strani."),
        BankException.Expired => L(ask, "The bank requires you to approve access again.", "Banka zahteva ponovno odobritev dostopa."),
        BankException.Busy => L(ask, "The bank permits only a few requests per day. Try again later.", "Banka dovoljuje le nekaj poizvedb na dan. Poskusite pozneje."),
        BankException.Unreachable => L(ask, "Enable Banking is currently unavailable. Try again shortly.", "Enable Banking trenutno ni dosegljiv. Poskusite znova čez nekaj trenutkov."),
        "gone" => L(ask, "The key for your bank is no longer accessible. Remove your data of this plugin and set it up again.", "Ključ za vašo banko ni več dostopen. Odstranite svoje podatke tega vtičnika in ga nastavite znova."),
        _ => L(ask, "The bank rejected the request. Try again later.", "Banka je zavrnila zahtevo. Poskusite pozneje."),
    };

    // ---------- the page ----------

    private async Task<PageView> PageAsync(Storage at, Ask ask)
    {
        var title = L(ask, "Bank", "Banka");
        Contents? c;
        try { c = await vault.UseAsync(at.Box, at.Part, x => Task.FromResult((new Contents { Certificate = x.Certificate, ApplicationId = x.ApplicationId, Accounts = x.Accounts, PrivateKey = [.. x.PrivateKey] }, false))); }
        catch (NoBoxException) when (!vault.Has(at.Box))
        {
            return new(title,
            [
                new("text", Text: L(ask, "First, create your own key. It is stored encrypted at the selected location and is never displayed. The setup then takes about 15 minutes and is easiest on a computer.",
                    "Najprej ustvarite svoj ključ. Na izbranem mestu je shranjen šifrirano in se nikoli ne prikaže. Nastavitev nato traja približno 15 minut in je najlažja na računalniku.")),
                new("actions", Actions: [new(L(ask, "Create key", "Ustvari ključ"), Do: "make", Tone: "main")]),
            ]);
        }
        catch (NoBoxException) { return new(title, [new("text", Text: Said(ask, "gone"), Tone: "bad")]); }
        try { return c.ApplicationId is null ? SetUp(ask, title, c) : await ReadyAsync(ask, title, c); }
        finally { CryptographicOperations.ZeroMemory(c.PrivateKey); }
    }

    private static PageView SetUp(Ask ask, string title, Contents c) => new(title,
    [
        new("steps", Title: L(ask, "Setup", "Nastavitev"), Steps:
        [
            [new("text", Text: L(ask, "Download your certificate. It does not contain your private key.", "Prenesite svoje potrdilo. Ne vsebuje vašega zasebnega ključa.")),
             new("file", Name: "ctrack-bank-certificate.pem", Text: c.Certificate)],
            [new("text", Text: L(ask, "Create an account at Enable Banking and add an application under API applications. Select the environment Production and upload the certificate; do not generate a new key there.",
                "Ustvarite račun pri Enable Banking in pod API applications dodajte aplikacijo. Izberite okolje Production in naložite potrdilo; novega ključa tam ne ustvarjajte.")),
             new("actions", Actions: [new(L(ask, "Open Enable Banking", "Odpri Enable Banking"), Link: "https://enablebanking.com/sign-in/")])],
            [new("text", Text: L(ask, "Enter this redirect address:", "Vnesite ta naslov za preusmeritev (redirect):")), new("copy", Text: ask.Address ?? "")],
            [new("text", Text: L(ask, "Then select Activate by linking accounts and link the bank accounts that you want to connect to Talerino.", "Nato izberite Activate by linking accounts in povežite bančne račune, ki jih želite povezati z aplikacijo Talerino."))],
            [new("text", Text: L(ask, "Copy the application ID and enter it here.", "Kopirajte ID aplikacije in ga vnesite tukaj.")), new("actions", Actions: [new(L(ask, "Enter the application ID", "Vnesi ID aplikacije"), Form: "application", Tone: "main")])],
        ]),
    ], Forms: [new("application", L(ask, "Application ID", "ID aplikacije"), L(ask, "Check and save", "Preveri in shrani"), "application",
        [new("id", L(ask, "Application ID", "ID aplikacije"), Required: true, Help: "12345678-1234-1234-1234-123456789abc")])]);

    private async Task<PageView> ReadyAsync(Ask ask, string title, Contents c)
    {
        var country = ask.Records.Find(r => r.Kind == Setup && r.Key == CountryKey)?.Value.Deserialize<CountryChoice>(Wire.Json)?.Code is { } saved && Countries.ContainsKey(saved) ? saved : "SI";
        var blocks = new List<Block>();
        var forms = new List<Form>();
        try
        {
            var banks = await BanksAsync(c, country);
            forms.Add(new("bank", L(ask, "Select your bank", "Izberite svojo banko"), L(ask, "Continue to the bank", "Nadaljuj v banko"), "start",
                [new("bank", $"{L(ask, "Your bank", "Vaša banka")} ({Name(ask, country)})", "choice", Required: true, Choices: [.. banks.Select(b => new Choice(b.Name, b.Name))])],
                L(ask, "You approve it at your bank, as for a payment, but only for reading. Select the same accounts there that you linked in Enable Banking. Most banks ask again after half a year; the calendar shows when.",
                    "Odobrite v svoji banki, kot pri plačilu, vendar samo za branje. Tam izberite iste račune, ki ste jih povezali v Enable Banking. Večina bank znova vpraša po pol leta; kdaj, pokaže koledar.")));
        }
        catch (BankException e) { blocks.Add(new("text", Text: Said(ask, e.Reason), Tone: "warn")); }
        forms.Add(new("country", L(ask, "Country of your bank", "Država vaše banke"), L(ask, "Save", "Shrani"), "country",
            [new("country", L(ask, "Country", "Država"), "choice", country, true, Choices: [.. Countries.Select(x => new Choice(x.Key, Name(ask, x.Key))).OrderBy(x => x.Label, StringComparer.Ordinal)])]));
        blocks.Add(new("text", Text: c.Accounts.Count == 0
            ? L(ask, "Everything is ready. Select your bank and approve the access there.", "Vse je pripravljeno. Izberite svojo banko in tam odobrite dostop.")
            : L(ask, "Your accounts are updated twice a day. Select your bank again to add another account or to renew the approval.", "Računi se posodobijo dvakrat na dan. Banko izberite znova, če želite dodati račun ali obnoviti odobritev."), Tone: c.Accounts.Count == 0 ? null : "muted"));
        blocks.Add(new("actions", Actions: [new($"{L(ask, "Country", "Država")}: {Name(ask, country)}", Form: "country")]));
        return new(title, blocks, forms.Exists(f => f.Id == "bank") ? new Act(L(ask, "Select a bank", "Izberi banko"), Form: "bank", Tone: "main") : null, forms);
    }

    private async Task<List<Bank>> BanksAsync(Contents c, string country)
    {
        if (_banks.TryGetValue(country, out var known) && known.Until > clock.GetUtcNow()) return known.Banks;
        var banks = (await bank.BanksAsync(c, country)).DistinctBy(b => b.Name).Take(5000).ToList();
        _banks[country] = (clock.GetUtcNow().AddHours(12), banks);
        return banks;
    }

    // ---------- what is pressed ----------

    /// <summary>A new key pair. The private half is made here and has no way out.</summary>
    public async Task MakeAsync(Storage at)
    {
        using var rsa = RSA.Create(4096);
        var now = clock.GetUtcNow();
        using var certificate = new CertificateRequest("CN=Talerino bank connection", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1).CreateSelfSigned(now.AddDays(-1), now.AddYears(10));
        var contents = new Contents { PrivateKey = rsa.ExportPkcs8PrivateKey(), Certificate = certificate.ExportCertificatePem() + "\n" };
        try { await vault.CreateAsync(at.Box, at.Part, contents); }
        finally { CryptographicOperations.ZeroMemory(contents.PrivateKey); }
    }

    private async Task<Answer> MakeAsync(Storage at, Ask ask)
    {
        try { await MakeAsync(at); }
        catch (BoxThereException) { /* pressed twice makes one */ }
        return new(Say: L(ask, "Your key has been created.", "Vaš ključ je ustvarjen."));
    }

    private bool Here(Ask ask) => ask.Address is { Length: > 0 and <= 500 } address && (returnsHere is null || returnsHere(address));

    private Task<Answer> ApplicationAsync(Storage at, Ask ask) => vault.UseAsync(at.Box, at.Part, async c =>
    {
        if (!Guid.TryParse(ask.Text("id"), out var id)) return (new Answer(Problem: L(ask, "This is not a valid application ID. Example: 12345678-1234-1234-1234-123456789abc", "ID aplikacije ni veljaven. Primer: 12345678-1234-1234-1234-123456789abc")), false);
        if (!Here(ask)) return (NotHere(ask), false);
        var before = c.ApplicationId;
        c.ApplicationId = id.ToString();
        var (active, returns) = await bank.ApplicationAsync(c, ask.Address!);
        if (!returns) return (new Answer(Problem: L(ask, "The redirect address in Enable Banking does not match the address displayed here. Copy it again.", "Naslov za preusmeritev v Enable Banking se ne ujema z naslovom, prikazanim tukaj. Kopirajte ga znova.")), false);
        if (!active) return (new Answer(Problem: L(ask, "The application is not active yet. In Enable Banking, activate it by linking your accounts.", "Aplikacija še ni aktivna. V Enable Banking jo aktivirajte tako, da povežete svoje račune.")), false);
        if (before is not null && before != c.ApplicationId) c.Accounts.Clear(); // they belong to the other one
        return (new Answer(Say: L(ask, "The application is connected. Select your bank.", "Aplikacija je povezana. Izberite svojo banko.")), true);
    });

    private static Answer NotHere(Ask ask) => new(Problem: L(ask, "The address of this page does not match the server that this computer is paired with.", "Naslov te strani se ne ujema s strežnikom, s katerim je povezan ta računalnik."));

    private Task<Answer> StartAsync(Storage at, Ask ask) => vault.UseAsync(at.Box, at.Part, async c =>
    {
        if (!Here(ask)) return (NotHere(ask), false);
        var country = ask.Records.Find(r => r.Kind == Setup && r.Key == CountryKey)?.Value.Deserialize<CountryChoice>(Wire.Json)?.Code ?? "SI";
        // Only a bank from their list, with the time it allows.
        if (!Countries.ContainsKey(country) || (await BanksAsync(c, country)).Find(x => x.Name == ask.Text("bank")) is not { } chosen) return (new Answer(Problem: L(ask, "Select a bank", "Izberite banko")), false);
        var state = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var url = await bank.StartAsync(c, chosen, ask.Address!, state, ask.Language == "sl" ? "sl" : "en");
        c.Pending = new Pending { State = state, Bank = chosen.Name, Country = chosen.Country, Until = clock.GetUtcNow().AddMinutes(30) };
        return (new Answer(Go: url), true);
    });

    /// <summary>Back from the bank. The state ties it to the one approval this person started: nobody can make somebody take a foreign bank account.</summary>
    private async Task<Answer> BackAsync(Storage at, Ask ask)
    {
        var pending = await vault.UseAsync(at.Box, at.Part, c =>
        {
            var p = c.Pending;
            var right = p is not null && p.Until > clock.GetUtcNow() && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(p.State), Encoding.UTF8.GetBytes(ask.Text("state")));
            if (right) c.Pending = null; // once, also when the rest fails
            return Task.FromResult((right ? p : null, right));
        });
        if (pending is null) return new(Problem: L(ask, "This approval has expired or was not started here. Start again.", "Ta odobritev je potekla ali se ni začela tukaj. Začnite znova."));
        if (ask.Text("code") is not { Length: > 0 and <= 2000 } code) return new(Problem: L(ask, "The bank did not grant access. Start again to approve it.", "Banka ni odobrila dostopa. Za odobritev začnite znova."));
        return await vault.UseAsync(at.Box, at.Part, async c =>
        {
            var got = await bank.FinishAsync(c, code, pending);
            if (got.Count == 0) return (new Answer(Problem: L(ask, "The bank did not return any accounts. Link the account to the application in Enable Banking first, then approve access here.", "Banka ni posredovala nobenega računa. V Enable Banking račun najprej povežite z aplikacijo, nato dostop odobrite tukaj.")), false);
            var before = c.Accounts.Select(x => x.Session).ToHashSet();
            var renewed = got.Exists(g => c.Accounts.Exists(x => x.Ref == g.Ref));
            c.Accounts.RemoveAll(x => got.Exists(g => g.Ref == x.Ref));
            c.Accounts.AddRange(got);
            foreach (var session in before.Except(c.Accounts.Select(x => x.Session))) await bank.EndAsync(c, session);
            return (new Answer(Say: renewed ? L(ask, "Access approved. The import of your payments continues.", "Dostop je odobren. Uvoz vaših plačil se nadaljuje.")
                : L(ask, "Access approved. Select the matching Talerino account for each bank account.", "Dostop je odobren. Za vsak bančni račun izberite ustrezni račun v aplikaciji Talerino."), Sources: [.. got.Select(Shown)]), true);
        });
    }

    /// <summary>The end of the account number is enough to know which one it is.</summary>
    private static Source Shown(LinkedAccount a) => new(a.Ref, a.Bank,
        string.Join(", ", new[] { a.Name.Length > 40 ? a.Name[..40] : a.Name, a.Iban.Length > 8 ? $"{a.Iban[..4]} … {a.Iban[^4..]}" : "" }.Where(x => x.Length > 0)), a.Currency.Length == 3 ? a.Currency : null, a.ValidUntil);

    // ---------- without a page ----------

    private async Task<Answer> ReadAsync(Storage at, ReadAsk read)
    {
        try
        {
            return await vault.UseAsync(at.Box, at.Part, async c =>
            {
                if (c.Accounts.Find(x => x.Ref == read.Source) is not { } account || account.ValidUntil <= clock.GetUtcNow()) return (new Answer(Trouble: "expired"), false);
                // The balance after the lines: what is booked in between shows as a difference once, and not as a line that is missing for good.
                var lines = await bank.LinesAsync(c, account, read.From);
                Balance? balance = null;
                try { balance = await bank.BalanceAsync(c, account, lines.Count == 0 ? null : lines.Max(l => l.On)); }
                catch (BankException) { /* the lines count */ }
                return (new Answer(Lines: lines, Balance: balance, ValidUntil: account.ValidUntil), false);
            });
        }
        catch (NoBoxException) { return new(Trouble: "gone"); }
        catch (BankException e)
        {
            return new(Trouble: e.Reason switch { BankException.Expired => "expired", BankException.Application => "gone", BankException.Busy => "busy", BankException.Refused => "refused", BankException.Amounts => "amounts", _ => "unreachable" });
        }
    }

    private async Task ForgetAsync(Storage at, string source)
    {
        try
        {
            await vault.UseAsync(at.Box, at.Part, async c =>
            {
                if (c.Accounts.Find(x => x.Ref == source) is not { } gone) return (true, false);
                c.Accounts.Remove(gone);
                if (!c.Accounts.Exists(x => x.Session == gone.Session)) await bank.EndAsync(c, gone.Session);
                return (true, true);
            });
        }
        catch (NoBoxException) { /* nothing to forget */ }
    }

    public bool HasKey(Storage at) => vault.Has(at.Box);

    /// <summary>Ends the approvals at the bank and deletes the key. False: the key is gone, but not every approval is known to have ended.</summary>
    public async Task<bool> EndAsync(Storage at)
    {
        var ended = true;
        try
        {
            await vault.UseAsync(at.Box, at.Part, async c =>
            {
                foreach (var session in c.Accounts.Select(x => x.Session).Distinct()) ended &= await bank.EndAsync(c, session);
                return (true, false);
            });
            await vault.DeleteAsync(at.Box, at.Part);
        }
        catch (NoBoxException) { /* there is none */ }
        return ended;
    }

    private static string Name(Ask ask, string country) => Countries.TryGetValue(country, out var n) ? L(ask, n.En, n.Sl) : country;

    private static readonly IReadOnlyDictionary<string, (string En, string Sl)> Countries = new Dictionary<string, (string, string)>
    {
        ["AT"] = ("Austria", "Avstrija"), ["BE"] = ("Belgium", "Belgija"), ["BG"] = ("Bulgaria", "Bolgarija"), ["HR"] = ("Croatia", "Hrvaška"), ["CY"] = ("Cyprus", "Ciper"), ["CZ"] = ("Czechia", "Češka"), ["DK"] = ("Denmark", "Danska"),
        ["EE"] = ("Estonia", "Estonija"), ["FI"] = ("Finland", "Finska"), ["FR"] = ("France", "Francija"), ["DE"] = ("Germany", "Nemčija"), ["GR"] = ("Greece", "Grčija"), ["HU"] = ("Hungary", "Madžarska"), ["IS"] = ("Iceland", "Islandija"),
        ["IE"] = ("Ireland", "Irska"), ["IT"] = ("Italy", "Italija"), ["LV"] = ("Latvia", "Latvija"), ["LI"] = ("Liechtenstein", "Lihtenštajn"), ["LT"] = ("Lithuania", "Litva"), ["LU"] = ("Luxembourg", "Luksemburg"), ["MT"] = ("Malta", "Malta"),
        ["NL"] = ("Netherlands", "Nizozemska"), ["NO"] = ("Norway", "Norveška"), ["PL"] = ("Poland", "Poljska"), ["PT"] = ("Portugal", "Portugalska"), ["RO"] = ("Romania", "Romunija"), ["SK"] = ("Slovakia", "Slovaška"),
        ["SI"] = ("Slovenia", "Slovenija"), ["ES"] = ("Spain", "Španija"), ["SE"] = ("Sweden", "Švedska"), ["GB"] = ("United Kingdom", "Združeno kraljestvo"),
    };
}
