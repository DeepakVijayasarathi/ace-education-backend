using iucs.ace.application.Common;
using iucs.ace.application.Common.Exceptions;
using iucs.ace.domain.Entities.Settings;
using Xunit;

namespace iucs.ace.tests
{
    public class CurrencyTests : IDisposable
    {
        private readonly TestDatabase _db = new();

        public void Dispose() => _db.Dispose();

        [Fact]
        public async Task Foreign_currency_needs_a_rate_and_rupees_never_do()
        {
            Assert.Equal(("INR", 1m), await Currencies.ResolveAsync(_db.UnitOfWork, null, default));
            await Assert.ThrowsAsync<DomainValidationException>(() => Currencies.ResolveAsync(_db.UnitOfWork, "usd", default));
            await Assert.ThrowsAsync<DomainValidationException>(() => Currencies.ResolveAsync(_db.UnitOfWork, "XYZ", default));

            _db.Context.Add(new AppSetting { Key = "fx.USD", Value = "88.5" });
            await _db.Context.SaveChangesAsync();
            Assert.Equal(("USD", 88.5m), await Currencies.ResolveAsync(_db.UnitOfWork, "usd", default));
        }
    }
}
