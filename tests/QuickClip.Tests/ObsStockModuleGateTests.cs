using QuickClip.Recording.Obs;
using Xunit;

namespace QuickClip.Tests;

public sealed class ObsStockModuleGateTests
{
    private static readonly StockModuleEnvironment Clean = new(false, false, false);

    [Fact]
    public void Win_capture_is_refused_for_every_unapproved_initialization_effect()
    {
        Assert.Equal(
            ["effect:compatibility-updater", "effect:programdata-hook-copy-acl", "effect:vulkan-implicit-layer", "effect:graphics-offsets-helpers"],
            ObsStockModuleGate.Refusals(ObsStockModuleGate.WinCapture, Clean, []));
        Assert.Equal(["effect:vulkan-implicit-layer"],
            ObsStockModuleGate.Refusals(ObsStockModuleGate.WinCapture, Clean, ["compatibility-updater", "programdata-hook-copy-acl", "graphics-offsets-helpers"]));
    }

    [Fact]
    public void Only_the_known_module_name_is_considered()
    {
        string[] all = ObsStockModuleGate.WinCaptureInitEffects;
        Assert.Equal(["unknown-module"], ObsStockModuleGate.Refusals("obs-browser", Clean, all));
        Assert.Equal(["unknown-module"], ObsStockModuleGate.Refusals("Win-Capture", Clean, all));
        Assert.Equal(["unknown-module"], ObsStockModuleGate.Refusals("", Clean, all));
    }

    [Theory]
    [InlineData(true, false, false, "coexist:hook-directory")]
    [InlineData(false, true, false, "coexist:vulkan-layer")]
    [InlineData(false, false, true, "coexist:installed-obs")]
    public void Anything_an_installed_obs_owns_refuses_even_fully_approved_initialization(bool hook, bool layer, bool installed, string reason)
    {
        Assert.Equal([reason], ObsStockModuleGate.Refusals(ObsStockModuleGate.WinCapture, new(hook, layer, installed), ObsStockModuleGate.WinCaptureInitEffects));
    }

    [Fact]
    public void Permitted_only_when_every_effect_is_approved_on_a_clean_machine()
    {
        Assert.Empty(ObsStockModuleGate.Refusals(ObsStockModuleGate.WinCapture, Clean, ObsStockModuleGate.WinCaptureInitEffects));
        Assert.Equal(["coexist:hook-directory", "coexist:vulkan-layer", "coexist:installed-obs"],
            ObsStockModuleGate.Refusals(ObsStockModuleGate.WinCapture, new(true, true, true), ObsStockModuleGate.WinCaptureInitEffects));
    }
}
