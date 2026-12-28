using System.Text.RegularExpressions;

namespace IdemCommerce.Api;

/// <summary>Shared validation for money-carrying request bodies.</summary>
public static partial class Money
{
    public const decimal MaxAmount = 1_000_000m;

    [GeneratedRegex("^[A-Z]{3}$")]
    private static partial Regex CurrencyPattern();

    public static void Validate(decimal amount, string? currency, Dictionary<string, string[]> errors)
    {
        if (amount <= 0 || amount > MaxAmount)
        {
            errors["amount"] = [$"Amount must be greater than zero and at most {MaxAmount:0}."];
        }

        if (currency is null || !CurrencyPattern().IsMatch(currency))
        {
            errors["currency"] = ["Currency must be exactly 3 uppercase letters (ISO 4217)."];
        }
    }
}
