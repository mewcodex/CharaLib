using BaseLib.Config;
using Godot;
using MegaCrit.Sts2.Core.Modding;

namespace CharaLibSettingsFixture;

[ModInitializer(nameof(Initialize))]
public static class NativeConfig
{
    public static void Initialize() => ModConfigRegistry.Register("Mathematician", new ProbeConfig());
}

public sealed class ProbeConfig() : ModConfig("CharaLibSettingsSmoke.cfg")
{
    public static bool FixtureEnabled { get; set; }

    public override void SetupConfigUI(Control host)
    {
        var toggle = new CheckButton
        {
            Name = "NativeSettingsTestToggle",
            Text = "Fixture setting",
            ButtonPressed = FixtureEnabled
        };
        toggle.Toggled += enabled =>
        {
            FixtureEnabled = enabled;
            Changed();
        };
        host.AddChild(toggle);
    }
}
