using Xunit;
using iucs.ace.api.Data;
using Microsoft.Extensions.Configuration;

namespace iucs.ace.tests;

public class GoLiveTests
{
    private static IConfiguration Config(string? pin, bool reset = false) =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Seed:AdminEmail"] = "admin@example.com",
            ["Seed:AdminPin"] = pin,
            ["Seed:ResetAdminPin"] = reset.ToString(),
        }).Build();

    [Theory]
    [InlineData("1234")]
    [InlineData("0000")]
    [InlineData("4321")]
    [InlineData("12ab")]
    [InlineData("")]
    public void Production_RefusesAWeakOrMissingAdminPin_WhenSeeding(string pin) =>
        Assert.Throws<InvalidOperationException>(() => DatabaseInitializer.RequireSafeAdminPin(Config(pin), adminExists: false));

    [Fact]
    public void Production_AcceptsAStrongPin_AndNeedsNoneOnceTheAdminExists()
    {
        DatabaseInitializer.RequireSafeAdminPin(Config("7391"), adminExists: false);
        DatabaseInitializer.RequireSafeAdminPin(Config(""), adminExists: true);
        Assert.Throws<InvalidOperationException>(() => DatabaseInitializer.RequireSafeAdminPin(Config("", reset: true), adminExists: true));
    }
}
