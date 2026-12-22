/** Ready-made list entries, so nobody starts from an empty list. */
export interface Suggestion { name: string; group: string; income?: boolean; food?: boolean }
export type Language = "en" | "sl";
export type SuggestionList = "categories" | "items" | "locationTypes";

const list = (groups: Record<string, string>, extra: Partial<Suggestion> | ((group: string) => Partial<Suggestion>) = {}): Suggestion[] =>
  Object.entries(groups).flatMap(([group, names]) => names.split(", ").map((name) => ({ name, group, ...(typeof extra === "function" ? extra(group) : extra) })));

export const suggestions: Record<Language, Record<SuggestionList, Suggestion[]>> = {
  en: {
    categories: [
      ...list({
        Housing: "Rent, Mortgage, Electricity, Heating, Water and waste, Internet and phone, Home insurance, Repairs",
        Household: "Groceries, Household supplies, Furniture and appliances",
        Transport: "Fuel, Car insurance and registration, Car service, Parking and tolls, Public transport",
        Health: "Pharmacy, Doctor and dentist, Health insurance",
        Personal: "Clothes and shoes, Hairdresser and care, Gifts, Education",
        "Free time": "Restaurants, Sport, Culture and events, Holidays, Hobbies, Subscriptions",
        Family: "Childcare and school, Pets",
        Finance: "Bank fees, Taxes and duties, Loan interest",
      }),
      ...list({ Income: "Salary, Holiday allowance, Refunds, Interest and dividends, Other income" }, { income: true }),
    ],
    items: list({
      "Fridge and freezer": "Milk, Butter, Eggs, Yoghurt, Cheese, Ham, Frozen vegetables",
      Pantry: "Bread, Flour, Sugar, Salt, Rice, Pasta, Oil, Coffee, Tea, Tomato sauce, Canned tuna",
      "Fruit and vegetables": "Potatoes, Onions, Apples, Bananas",
      Bathroom: "Toilet paper, Toothpaste, Shampoo, Soap",
      Cleaning: "Laundry detergent, Dish soap, Dishwasher tablets, Rubbish bags, Paper towels",
    }, (group) => ({ food: !["Bathroom", "Cleaning"].includes(group) })),
    locationTypes: list({ Food: "Fridge, Freezer, Pantry, Kitchen cupboard", "Rest of the home": "Bathroom, Wardrobe, Basement, Attic, Garage, Garden shed, Office" }),
  },
  sl: {
    categories: [
      ...list({
        Stanovanje: "Najemnina, Stanovanjski kredit, Elektrika, Ogrevanje, Voda in odpadki, Internet in telefon, Zavarovanje doma, Popravila",
        Gospodinjstvo: "Živila, Gospodinjske potrebščine, Pohištvo in aparati",
        Prevoz: "Gorivo, Zavarovanje in registracija avta, Servis avta, Parkirnina in cestnina, Javni prevoz",
        Zdravje: "Lekarna, Zdravnik in zobozdravnik, Zdravstveno zavarovanje",
        Osebno: "Oblačila in obutev, Frizer in nega, Darila, Izobraževanje",
        "Prosti čas": "Restavracije, Šport, Kultura in prireditve, Počitnice, Hobiji, Naročnine",
        Družina: "Vrtec in šola, Hišni ljubljenčki",
        Finance: "Bančni stroški, Davki in dajatve, Obresti kreditov",
      }),
      ...list({ Prihodki: "Plača, Regres, Vračila, Obresti in dividende, Drugi prihodki" }, { income: true }),
    ],
    items: list({
      "Hladilnik in zamrzovalnik": "Mleko, Maslo, Jajca, Jogurt, Sir, Šunka, Zamrznjena zelenjava",
      Shramba: "Kruh, Moka, Sladkor, Sol, Riž, Testenine, Olje, Kava, Čaj, Paradižnikova omaka, Tuna v konzervi",
      "Sadje in zelenjava": "Krompir, Čebula, Jabolka, Banane",
      Kopalnica: "Toaletni papir, Zobna pasta, Šampon, Milo",
      Čiščenje: "Pralni prašek, Detergent za posodo, Tablete za pomivalni stroj, Vreče za smeti, Papirnate brisače",
    }, (group) => ({ food: !["Kopalnica", "Čiščenje"].includes(group) })),
    locationTypes: list({ Živila: "Hladilnik, Zamrzovalnik, Shramba, Kuhinjska omara", "Ostali prostori": "Kopalnica, Garderoba, Klet, Podstrešje, Garaža, Vrtna lopa, Pisarna" }),
  },
};
