namespace Ctrack.Core;

public static class EntryKinds
{
    public const string Expense = "expense";
    public const string Income = "income";
    public const string Transfer = "transfer";
    public static readonly IReadOnlySet<string> All = new HashSet<string> { Expense, Income, Transfer };
}

/// <summary>Who sees an entry's details (payee, category, note, tags, card). Everyone on the account always sees the amount.</summary>
public static class Visibility
{
    public const string Account = "account";
    public const string AmountOnly = "amount_only";
    public const string Custom = "custom";
    public static readonly IReadOnlySet<string> All = new HashSet<string> { Account, AmountOnly, Custom };
}

public static class AccountRoles
{
    public const string Owner = "owner";
    public const string Manager = "manager";
    public const string Contributor = "contributor";
    public const string Viewer = "viewer";
    public static readonly IReadOnlySet<string> Assignable = new HashSet<string> { Manager, Contributor, Viewer };
}

public static class PgErrors
{
    public const string InsufficientPrivilege = "42501";
    public const string ForeignKeyViolation = "23503";
    public const string CheckViolation = "23514";
    public const string UniqueViolation = "23505";
    public const string InvalidAuthorization = "28000";
    public const string InvalidParameter = "22023";
    /// <summary>SQLSTATE class 22, data exceptions (invalid text encoding, numeric or date out of range…).</summary>
    public const string DataExceptionClass = "22";
}
