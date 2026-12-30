using iucs.ace.application.Common.Exceptions;
using iucs.ace.domain.Entities.Settings;
using iucs.ace.domain.Repository;
using Microsoft.EntityFrameworkCore;

namespace iucs.ace.application.Common
{
    public static class Currencies
    {
        /// <summary>All have two decimal places, which the gateway adapters assume.</summary>
        public static readonly string[] Supported = ["INR", "USD", "GBP", "EUR", "AED", "SGD", "AUD", "CAD"];

        public static string RateKey(string currency) => $"fx.{currency}";

        /// <summary>The currency and its rupee rate, as set by an admin under "fx.USD" and so on.</summary>
        public static async Task<(string Currency, decimal InrRate)> ResolveAsync(
            IUnitOfWork unitOfWork, string? requested, CancellationToken cancellationToken)
        {
            var currency = string.IsNullOrWhiteSpace(requested) ? "INR" : requested.Trim().ToUpperInvariant();
            if (currency == "INR") return (currency, 1m);
            if (!Supported.Contains(currency)) throw new DomainValidationException($"{currency} isn't a supported currency.");

            var key = RateKey(currency);
            var value = await unitOfWork.Repository<AppSetting>().Query()
                .Where(s => s.Key == key).Select(s => s.Value).FirstOrDefaultAsync(cancellationToken);
            if (!decimal.TryParse(value, System.Globalization.CultureInfo.InvariantCulture, out var rate) || rate <= 0)
                throw new DomainValidationException($"Set the rupee rate for {currency} under Marketing → International first.");
            return (currency, rate);
        }
    }
}
