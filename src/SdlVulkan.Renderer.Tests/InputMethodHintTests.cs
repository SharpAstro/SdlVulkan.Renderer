using System;
using Shouldly;
using Xunit;
using static SDL3.SDL;

namespace SdlVulkan.Renderer.Tests;

/// <summary>
/// SDL's default leaves an input method's composition to the platform, and on Windows it then sends no TEXT_EDITING event, so no
/// handler for it ever ran. The library says before <c>SDL_Init</c> that the app draws the composition, unless somebody said
/// something already. Read back without a window, as <see cref="ClickThroughHintTests"/> does.
/// </summary>
[Collection(SdlProcessStateCollection.Name)]
public class InputMethodHintTests : IDisposable
{
    public InputMethodHintTests()
    {
        Environment.SetEnvironmentVariable("SDL_IME_IMPLEMENTED_UI", null);
        ResetHint(Hints.IMEImplementedUI);
    }

    public void Dispose() => ResetHint(Hints.IMEImplementedUI);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheAppDrawsTheCompositionAndThePlatformTheCandidates(bool clickThroughOnFocus)
    {
        GetHint(Hints.IMEImplementedUI).ShouldBeNull();

        SdlVulkanWindow.ApplyInitHints(clickThroughOnFocus);

        // No "candidates": the platform goes on drawing its own list of them.
        GetHint(Hints.IMEImplementedUI).ShouldBe("composition");
    }

    [Fact]
    public void AValueTheHostSetStands()
    {
        SetHint(Hints.IMEImplementedUI, "none").ShouldBeTrue();

        SdlVulkanWindow.ApplyInitHints(clickThroughOnFocus: true);

        GetHint(Hints.IMEImplementedUI).ShouldBe("none");
    }
}
