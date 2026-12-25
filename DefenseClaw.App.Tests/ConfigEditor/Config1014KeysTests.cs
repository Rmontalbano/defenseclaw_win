using DefenseClaw.App.ViewModels.ConfigEditor;

namespace DefenseClaw.App.Tests.ConfigEditor;

/// <summary>The <c>emergency_stop</c> keys of 1.0.14 in <see cref="ConfigFieldCatalog"/>.</summary>
public sealed class Config1014KeysTests
{
    private static readonly ConfigChoiceProfile Older = ConfigChoiceProfile.ForHost(config1011Keys: true, config1013Keys: true);
    private static readonly ConfigChoiceProfile Current = ConfigChoiceProfile.ForHost(config1011Keys: true, config1013Keys: true, config1014Keys: true);

    [Theory]
    [InlineData("emergency_stop.enabled", false)]
    [InlineData("emergency_stop.signed_inbox", false)]
    [InlineData("emergency_stop.layers.sandbox", true)]
    [InlineData("emergency_stop.layers.process", true)]
    [InlineData("emergency_stop.layers.kernel", true)]
    [InlineData("emergency_stop.layers.egress", true)]
    public void The_1_0_14_keys_resolve_only_when_Config1014Keys_is_on(string path, bool isChoice)
    {
        var info = ConfigFieldCatalog.Resolve(path, Current);

        Assert.NotNull(info);
        Assert.NotEmpty(info.Hint);
        Assert.Equal(isChoice, info.IsChoice);
        if (isChoice)
        {
            Assert.Equal(["auto", "off"], info.Options);
        }

        Assert.Null(ConfigFieldCatalog.Resolve(path, Older));
        Assert.Null(ConfigFieldCatalog.Resolve(path));
    }
}
